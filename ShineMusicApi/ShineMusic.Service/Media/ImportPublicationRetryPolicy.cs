using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;

namespace ShineMusic.Service;

/// <summary>Durable publication retries, separate from audio processing retries.</summary>
public static class ImportPublicationRetryPolicy
{
    public const string MetadataKey = "_autoPublicationRetry";
    public const string ScheduledCode = "publication_retry_scheduled";
    public const string ReviewRequiredCode = "publication_review_required";
    public const string ExhaustedCode = "publication_retry_exhausted";
    public const int MaxAttempts = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Only operational failures are retried; cancellation and lost ownership always propagate.</summary>
    internal static ImportPublishError? TransientFailure(Exception exception) => exception switch
    {
        MediaProcessingException { Code: "media_processor_unavailable" or "media_processing_timeout" } media =>
            new(ImportPublishErrorKind.Internal, media.Message, media.Code),
        IOException => new(ImportPublishErrorKind.Internal, exception.Message, "publication_io_failure"),
        UnauthorizedAccessException => new(ImportPublishErrorKind.Internal, exception.Message, "publication_storage_unavailable"),
        TimeoutException => new(ImportPublishErrorKind.Internal, exception.Message, "publication_timeout"),
        SqlSugar.SqlSugarException or System.Data.Common.DbException =>
            new(ImportPublishErrorKind.Internal, "The publication database operation failed.", "publication_database_failure"),
        _ => null
    };

    public sealed record RetryState(int Attempts, string Disposition, string Reason, string Message,
        DateTime? NextRetryAtUtc, string InputFingerprint);

    public static RetryState? Read(LibraryImportItem item)
    {
        var metadata = ExtensionMetadataDocument.Read(item.ExtensionMetadataJson);
        if (!metadata.TryGetValue(MetadataKey, out var value)) return null;
        try
        {
            var state = value.Deserialize<RetryState>(JsonOptions);
            return state is { Attempts: > 0 } && !string.IsNullOrWhiteSpace(state.InputFingerprint)
                && state.Disposition is "scheduled" or "manual_review" or "exhausted" ? state : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Relevant edits invalidate old failure decisions without resetting processing retries.</summary>
    public static bool CanAttempt(LibraryImportItem item, DateTime now)
    {
        var state = Read(item);
        if (state is null)
            return item.ErrorCode is not (ScheduledCode or ReviewRequiredCode or ExhaustedCode);
        if (state.InputFingerprint != Fingerprint(item)) return true;
        return state.Disposition == "scheduled" && state.Attempts < MaxAttempts
            && state.NextRetryAtUtc is { } retryAt && retryAt <= now;
    }

    public static void RecordFailure(LibraryImportItem item, ImportPublishError error, DateTime now,
        RetryState? previousState = null)
    {
        var fingerprint = Fingerprint(item);
        var previous = previousState ?? Read(item);
        var attempts = previous?.InputFingerprint == fingerprint ? previous.Attempts + 1 : 1;
        var transient = error.Kind == ImportPublishErrorKind.Internal || error.Message == "replacement_failed";
        var disposition = !transient ? "manual_review" : attempts >= MaxAttempts ? "exhausted" : "scheduled";
        var reason = error.Code ?? (error.Message.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
            ? error.Message : transient ? "publication_transient_failure" : "publication_requires_review");
        DateTime? nextRetryAt = disposition == "scheduled" ? now.AddMinutes(5 * attempts) : null;
        var state = new RetryState(attempts, disposition, reason, error.Message, nextRetryAt, fingerprint);
        var metadata = ExtensionMetadataDocument.Read(item.ExtensionMetadataJson);
        metadata[MetadataKey] = JsonSerializer.SerializeToElement(state, JsonOptions);
        item.ExtensionMetadataJson = ExtensionMetadataDocument.Write(metadata);
        item.ErrorCode = disposition switch
        {
            "scheduled" => ScheduledCode,
            "exhausted" => ExhaustedCode,
            _ => ReviewRequiredCode
        };
        item.ErrorMessage = error.Message;
    }

    /// <summary>Called after explicit metadata edits and successful publication.</summary>
    public static void Reset(LibraryImportItem item)
    {
        var metadata = ExtensionMetadataDocument.Read(item.ExtensionMetadataJson);
        if (metadata.Remove(MetadataKey))
            item.ExtensionMetadataJson = ExtensionMetadataDocument.Write(metadata);
        if (item.ErrorCode is ScheduledCode or ReviewRequiredCode or ExhaustedCode)
        {
            item.ErrorCode = null;
            item.ErrorMessage = null;
        }
    }

    /// <summary>Operational retry metadata must not become public track metadata.</summary>
    public static string? PublicMetadata(LibraryImportItem item)
    {
        var metadata = ExtensionMetadataDocument.Read(item.ExtensionMetadataJson);
        return metadata.Remove(MetadataKey) ? ExtensionMetadataDocument.Write(metadata) : item.ExtensionMetadataJson;
    }

    private static string Fingerprint(LibraryImportItem item) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            item.Title, item.ArtistsJson, item.AlbumTitle, item.AlbumArtistsJson, item.Isrc,
            item.DurationMs, item.SourceProvider, item.AutoScore, item.MetadataAuditJson,
            item.Codec, item.Container, item.BitrateKbps, item.TranscodeStatus,
            item.SourceStorageKey, item.TranscodedStorageKey, item.ContentHash, item.SongRequestId
        }))));
}
