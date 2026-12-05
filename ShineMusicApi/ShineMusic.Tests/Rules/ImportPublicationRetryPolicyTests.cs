using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ImportPublicationRetryPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 4, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Permanent_identity_conflict_stops_without_spending_processing_retries()
    {
        var item = Item();
        item.ProcessingRetryCount = 2;
        item.ExtensionMetadataJson = """{"mood":"calm","custom":{"nested":true}}""";

        ImportPublicationRetryPolicy.RecordFailure(item,
            new(ImportPublishErrorKind.Conflict, "identity_metadata_conflict"), Now);

        var state = Assert.IsType<ImportPublicationRetryPolicy.RetryState>(ImportPublicationRetryPolicy.Read(item));
        Assert.Equal("manual_review", state.Disposition);
        Assert.Equal("identity_metadata_conflict", state.Reason);
        Assert.Null(state.NextRetryAtUtc);
        Assert.False(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddDays(1)));
        Assert.Equal(2, item.ProcessingRetryCount);
        using var metadata = JsonDocument.Parse(item.ExtensionMetadataJson!);
        Assert.Equal("calm", metadata.RootElement.GetProperty("mood").GetString());
        Assert.True(metadata.RootElement.GetProperty("custom").GetProperty("nested").GetBoolean());
    }

    [Fact]
    public void Transient_publication_failures_have_durable_backoff_and_a_separate_limit()
    {
        var item = Item();
        var error = new ImportPublishError(ImportPublishErrorKind.Internal, "temporary storage error", "internal_error");
        ImportPublicationRetryPolicy.RecordFailure(item, error, Now);
        Assert.Equal(Now.AddMinutes(5), ImportPublicationRetryPolicy.Read(item)!.NextRetryAtUtc);
        Assert.False(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddMinutes(4)));
        Assert.True(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddMinutes(5)));

        ImportPublicationRetryPolicy.RecordFailure(item, error, Now.AddMinutes(5));
        Assert.Equal(Now.AddMinutes(15), ImportPublicationRetryPolicy.Read(item)!.NextRetryAtUtc);
        Assert.False(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddMinutes(14)));
        ImportPublicationRetryPolicy.RecordFailure(item, error, Now.AddMinutes(15));

        Assert.Equal(3, ImportPublicationRetryPolicy.Read(item)!.Attempts);
        Assert.Equal(ImportPublicationRetryPolicy.ExhaustedCode, item.ErrorCode);
        Assert.Null(ImportPublicationRetryPolicy.Read(item)!.NextRetryAtUtc);
        Assert.False(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddYears(1)));
        Assert.Equal(0, item.ProcessingRetryCount);
    }

    [Fact]
    public void Only_relevant_input_edits_invalidate_a_failure_decision()
    {
        var item = Item();
        ImportPublicationRetryPolicy.RecordFailure(item, new(ImportPublishErrorKind.Conflict, "identity_metadata_conflict"), Now);
        item.UpdatedAtUtc = Now.AddHours(1);
        item.IsMetadataReviewed = true;
        Assert.False(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddHours(1)));

        item.AlbumTitle = "Corrected album";
        Assert.True(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddHours(1)));
        ImportPublicationRetryPolicy.Reset(item);
        Assert.Null(ImportPublicationRetryPolicy.Read(item));
        Assert.Null(item.ErrorCode);
        Assert.Null(item.ErrorMessage);
        Assert.True(ImportPublicationRetryPolicy.CanAttempt(item, Now.AddHours(1)));
    }

    [Fact]
    public void Operational_state_is_not_copied_into_public_track_metadata()
    {
        var item = Item();
        item.ExtensionMetadataJson = """{"custom":[1,2]}""";
        ImportPublicationRetryPolicy.RecordFailure(item, new(ImportPublishErrorKind.Internal, "temporary"), Now);

        using var metadata = JsonDocument.Parse(ImportPublicationRetryPolicy.PublicMetadata(item)!);
        Assert.False(metadata.RootElement.TryGetProperty(ImportPublicationRetryPolicy.MetadataKey, out _));
        Assert.Equal(2, metadata.RootElement.GetProperty("custom").GetArrayLength());
        Assert.NotNull(ImportPublicationRetryPolicy.Read(item));
        ImportPublicationRetryPolicy.Reset(item);
        Assert.Equal("{\"custom\":[1,2]}", item.ExtensionMetadataJson);
    }

    [Fact]
    public void Missing_retry_state_cannot_reset_an_existing_retry_limit()
    {
        var item = Item();
        item.ErrorCode = ImportPublicationRetryPolicy.ScheduledCode;
        item.ExtensionMetadataJson = """{"_autoPublicationRetry":{"attempts":2}}""";
        Assert.False(ImportPublicationRetryPolicy.CanAttempt(item, Now));
        ImportPublicationRetryPolicy.Reset(item);
        Assert.True(ImportPublicationRetryPolicy.CanAttempt(item, Now));
    }

    private static LibraryImportItem Item() => new()
    {
        DisplayName = "song.mp3", SourceStorageKey = "song.mp3", TranscodedStorageKey = "song.mp3",
        ContentHash = "hash", Title = "Song", ArtistsJson = "[\"Artist\"]", AlbumTitle = "Album",
        DurationMs = 200000, TranscodeStatus = "succeeded", AutoScore = 100
    };
}
