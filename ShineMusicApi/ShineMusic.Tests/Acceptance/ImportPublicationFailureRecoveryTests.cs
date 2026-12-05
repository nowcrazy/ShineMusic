using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Media;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class ImportPublicationFailureRecoveryTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("media_processor_unavailable")]
    [InlineData("media_processing_timeout")]
    public void Operational_media_errors_preserve_their_reason_and_use_bounded_retries(string code)
    {
        var error = ImportPublicationRetryPolicy.TransientFailure(new MediaProcessingException(code, "processor temporarily unavailable"));
        Assert.NotNull(error);
        Assert.Equal(ImportPublishErrorKind.Internal, error.Kind);
        Assert.Equal(code, error.Code);
        Assert.Equal("processor temporarily unavailable", error.Message);
        Assert.Null(ImportPublicationRetryPolicy.TransientFailure(new MediaProcessingException(ErrorCodes.MediaCorrupt, "damaged frames")));
        Assert.Null(ImportPublicationRetryPolicy.TransientFailure(new OperationCanceledException()));
        Assert.Null(ImportPublicationRetryPolicy.TransientFailure(new MediaLeaseLostException("import", Guid.NewGuid())));
    }

    [Theory]
    [InlineData("unavailable", "media_processor_unavailable", "scheduled")]
    [InlineData("io", "publication_io_failure", "scheduled")]
    [InlineData("damaged", ErrorCodes.MediaParseFailed, "manual_review")]
    public async Task Publication_validation_distinguishes_operational_failures_from_damaged_media(
        string failure, string reason, string disposition)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(f);
        var item = await ImportPublicationRetryTests.SeedAsync(f);
        var path = Path.Combine(f.Root, item.SourceStorageKey);
        var mediaOptions = TestFfmpeg.Options();
        if (failure == "unavailable")
            mediaOptions.ExecutablePath = Path.Combine(f.Root, "missing-ffmpeg.exe");
        if (failure == "damaged")
            await File.WriteAllTextAsync(path, "This is a damaged audio input, not a playable stream.");
        await using var locked = failure == "io"
            ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)
            : null;

        await ImportPublicationRetryTests.Sweep(f, mediaOptions).SweepAsync(default);

        var failed = Reload(f, item.Id);
        var state = Assert.IsType<ImportPublicationRetryPolicy.RetryState>(ImportPublicationRetryPolicy.Read(failed));
        Assert.Equal(reason, state.Reason);
        Assert.Equal(disposition, state.Disposition);
        Assert.Equal(1, state.Attempts);
        Assert.Equal(LibraryImportItemStatuses.PendingReview, failed.Status);
        Assert.False(failed.IsMetadataReviewed);
        Assert.Null(failed.PublishedTrackId);
        Assert.Null(failed.WorkerId);
        Assert.Null(failed.LeaseUntilUtc);
        Assert.Equal(0, f.Db.Queryable<Track>().Count());
        if (disposition == "scheduled")
        {
            Assert.True(state.NextRetryAtUtc > DateTime.UtcNow);
            Assert.Equal(ImportPublicationRetryPolicy.ScheduledCode, failed.ErrorCode);
            Assert.DoesNotContain("audio_validation_failed", failed.WarningsJson ?? "");
        }
        else
        {
            Assert.Null(state.NextRetryAtUtc);
            Assert.Equal(ImportPublicationRetryPolicy.ReviewRequiredCode, failed.ErrorCode);
            Assert.Equal("The media file could not be parsed.", state.Message);
            Assert.Equal(state.Message, failed.ErrorMessage);
            Assert.DoesNotContain(f.Root, state.Message);
        }
        Assert.NotEqual("audio_validation_failed", state.Message);
    }

    [Fact]
    public async Task Early_publication_io_failure_restores_review_releases_ownership_and_exhausts_the_bounded_retry()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(f);
        var item = await ImportPublicationRetryTests.SeedAsync(f);
        var failures = 0;
        f.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (IsExpectedIdentityQuery(sql))
            {
                failures++;
                throw new IOException("temporary identity lookup storage failure");
            }
        };
        try
        {
            for (var attempt = 1; attempt <= ImportPublicationRetryPolicy.MaxAttempts; attempt++)
            {
                if (attempt > 1) await MakeRetryDueAsync(f, item.Id);
                await ImportPublicationRetryTests.Sweep(f).SweepAsync(default);
                var failed = Reload(f, item.Id);
                var state = ImportPublicationRetryPolicy.Read(failed)!;
                Assert.Equal(attempt, state.Attempts);
                Assert.Equal("publication_io_failure", state.Reason);
                Assert.Equal("temporary identity lookup storage failure", state.Message);
                Assert.Equal(LibraryImportItemStatuses.PendingReview, failed.Status);
                Assert.False(failed.IsMetadataReviewed);
                Assert.Null(failed.WorkerId);
                Assert.Null(failed.LeaseUntilUtc);
                Assert.Null(failed.PublishedTrackId);
                Assert.Equal(0, failed.ProcessingRetryCount);
                Assert.Equal(attempt < ImportPublicationRetryPolicy.MaxAttempts ? "scheduled" : "exhausted", state.Disposition);
            }
            await ImportPublicationRetryTests.Sweep(f).SweepAsync(default);
            Assert.Equal(ImportPublicationRetryPolicy.MaxAttempts, failures);
            Assert.Equal(ImportPublicationRetryPolicy.ExhaustedCode, Reload(f, item.Id).ErrorCode);
            Assert.Equal(0, f.Db.Queryable<Track>().Count());
        }
        finally { f.Db.Aop.OnLogExecuting = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Early_publication_cancellation_and_lost_ownership_propagate_without_scheduling_a_retry(bool leaseLost)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(f);
        var item = await ImportPublicationRetryTests.SeedAsync(f);
        f.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (IsExpectedIdentityQuery(sql))
            {
                if (leaseLost) throw new MediaLeaseLostException("import", item.Id);
                throw new OperationCanceledException("publication cancelled");
            }
        };
        try
        {
            if (leaseLost)
                await Assert.ThrowsAsync<MediaLeaseLostException>(() => ImportPublicationRetryTests.Sweep(f).SweepAsync(default));
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImportPublicationRetryTests.Sweep(f).SweepAsync(default));
            Assert.Null(ImportPublicationRetryPolicy.Read(Reload(f, item.Id)));
            Assert.Equal(0, f.Db.Queryable<Track>().Count());
        }
        finally { f.Db.Aop.OnLogExecuting = null; }
    }

    private static bool IsExpectedIdentityQuery(string sql) =>
        sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && sql.Contains("\"external_download_tasks\"", StringComparison.OrdinalIgnoreCase);

    private static LibraryImportItem Reload(SourceDownloadAcceptanceFixture f, Guid id) =>
        f.Db.Queryable<LibraryImportItem>().Single(row => row.Id == id);

    private static async Task MakeRetryDueAsync(SourceDownloadAcceptanceFixture f, Guid id)
    {
        var item = Reload(f, id);
        var state = ImportPublicationRetryPolicy.Read(item)!;
        var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.ExtensionMetadataJson!)!;
        metadata[ImportPublicationRetryPolicy.MetadataKey] = JsonSerializer.SerializeToElement(
            state with { NextRetryAtUtc = DateTime.UtcNow.AddMinutes(-1) }, JsonOptions);
        item.ExtensionMetadataJson = JsonSerializer.Serialize(metadata);
        item.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-10);
        await f.Db.Updateable(item).ExecuteCommandAsync();
    }
}
