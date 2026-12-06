using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Tests.SourceProviders;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class SourceDownloadRecoveryBoundaryTests
{
    [Fact]
    public async Task Fallback_accepts_candidate_album_when_original_album_is_unspecified()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Primary.Candidates = [];
        f.Options.ProviderFramework.Providers["qq"] = new() { MetadataEnabled = false };
        f.Legacy.Add(new LadderProvider("migu"));
        f.SearchProviders.Add(new FakeV2Provider("migu"));
        var task = f.Seed();
        Assert.Null(task.AlbumTitle);

        await f.Job().ProcessAsync(task.Id, default);

        var queued = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, queued.Status);
        Assert.Equal("migu", queued.SourceProvider);
        Assert.Null(queued.ExpectedAlbumTitle);
        Assert.Equal("叶惠美", queued.AlbumTitle);
        await f.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, f.Reload(task.Id).Status);
        Assert.Single(f.Db.Queryable<LibraryImportItem>().ToList());
    }

    [Fact]
    public async Task Import_handoff_rollback_does_not_leave_a_phantom_import_link()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        var task = f.Seed();
        task.AutoRetryCount = 3;
        f.Db.Updateable(task).ExecuteCommand();
        var injected = false;
        f.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (!injected && sql.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("outbox", StringComparison.OrdinalIgnoreCase))
            {
                injected = true;
                throw new InvalidOperationException("Injected import handoff outbox failure.");
            }
        };
        try { await f.Job().ProcessAsync(task.Id, default); }
        finally { f.Db.Aop.OnLogExecuting = null; }

        Assert.True(injected, "The failure must occur inside the import transaction.");
        Assert.Empty(f.Db.Queryable<LibraryImportBatch>().ToList());
        Assert.Empty(f.Db.Queryable<LibraryImportItem>().ToList());
        Assert.Empty(f.Db.Queryable<MessageOutboxEntry>().ToList());
        var failed = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        Assert.Null(failed.ImportItemId);

        var error = await new SourceDownloadRecoveryService(f.Db, f.Access()).PrepareCandidateAsync(failed,
            new SourceDownloadRetryRequest(new DateTimeOffset(failed.UpdatedAtUtc), new("qq", "track-1")), default);
        Assert.Null(error);
    }
}
