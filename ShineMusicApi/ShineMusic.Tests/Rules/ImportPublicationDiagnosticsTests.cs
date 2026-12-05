using System.Text.Json;
using ShineMusic.Api.Application;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ImportPublicationDiagnosticsTests
{
    [Theory]
    [InlineData(false, 1, "manual_review", "identity_metadata_conflict")]
    [InlineData(true, 1, "scheduled", "internal_error")]
    [InlineData(true, 3, "exhausted", "internal_error")]
    public void Admin_diagnostics_distinguish_publication_from_processing_and_hide_internal_state(
        bool transient, int attempts, string disposition, string reason)
    {
        var now = new DateTime(2026, 12, 5, 4, 0, 0, DateTimeKind.Utc);
        var item = new LibraryImportItem
        {
            DisplayName = "song.mp3", SourceStorageKey = "song.mp3", ContentHash = "hash",
            TranscodeStatus = "succeeded", ExtensionMetadataJson = """{"mood":"calm"}"""
        };
        var error = transient
            ? new ImportPublishError(ImportPublishErrorKind.Internal, @"private exception at C:\secret\song.mp3", reason)
            : new ImportPublishError(ImportPublishErrorKind.Conflict, "Identity metadata conflicts require manual review.", reason);
        for (var i = 0; i < attempts; i++)
            ImportPublicationRetryPolicy.RecordFailure(item, error, now);
        var originalMetadata = item.ExtensionMetadataJson;

        var dto = LibraryImportDtoMapper.ToDto(item, null, new SongRequestFulfillmentOptions());

        Assert.Equal("succeeded", dto.Transcode.Status);
        var retry = Assert.IsType<ShineMusic.Model.Contracts.ImportPublicationRetryDto>(dto.PublicationRetry);
        Assert.Equal(attempts, retry.Attempts);
        Assert.Equal(ImportPublicationRetryPolicy.MaxAttempts, retry.MaxAttempts);
        Assert.Equal(disposition, retry.Disposition);
        Assert.Equal(reason, retry.Reason);
        Assert.Equal(disposition == "scheduled" ? (DateTime?)now.AddMinutes(5) : null, retry.NextRetryAtUtc);
        if (retry.NextRetryAtUtc is { } next) Assert.Equal(DateTimeKind.Utc, next.Kind);
        Assert.False(string.IsNullOrWhiteSpace(retry.Message));
        var serialized = JsonSerializer.Serialize(dto);
        Assert.DoesNotContain("secret", serialized);
        Assert.DoesNotContain("InputFingerprint", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ImportPublicationRetryPolicy.MetadataKey, serialized);
        Assert.Equal("calm", dto.Metadata.ExtensionMetadata!["mood"].GetString());
        Assert.Equal(originalMetadata, item.ExtensionMetadataJson);
    }

    [Fact]
    public void Items_without_publication_failures_have_no_retry_diagnostics()
    {
        var item = new LibraryImportItem { DisplayName = "song.mp3", SourceStorageKey = "song.mp3", ContentHash = "hash" };
        Assert.Null(LibraryImportDtoMapper.ToDto(item, null, new SongRequestFulfillmentOptions()).PublicationRetry);
    }
}
