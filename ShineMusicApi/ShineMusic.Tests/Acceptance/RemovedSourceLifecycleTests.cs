using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.Media;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class RemovedSourceLifecycleTests
{
    [Theory]
    [InlineData(ExternalDownloadTaskStatuses.Queued)]
    [InlineData(ExternalDownloadTaskStatuses.Downloading)]
    public async Task Missing_source_delivery_keeps_history_and_does_not_claim_or_retry(string status)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var task = fixture.Seed(status);
        fixture.Legacy.Clear();
        fixture.SearchProviders.Clear();
        var before = JsonSerializer.Serialize(fixture.Reload(task.Id));

        await fixture.Job().ProcessAsync(task.Id, default);

        Assert.Equal(before, JsonSerializer.Serialize(fixture.Reload(task.Id)));
        Assert.Empty(fixture.Bus.Messages);
        Assert.Empty(fixture.Db.Queryable<MessageOutboxEntry>().ToList());
        Assert.Empty(fixture.Db.Queryable<LibraryImportItem>().ToList());
    }

    [Fact]
    public async Task Missing_source_manual_retry_returns_conflict_without_mutation()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var task = fixture.Seed(ExternalDownloadTaskStatuses.Failed);
        fixture.Legacy.Clear();
        fixture.SearchProviders.Clear();
        var before = JsonSerializer.Serialize(fixture.Reload(task.Id));
        var controller = new SourceDownloadController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.RetryTask(task.Id, fixture.Db, fixture.Bus, fixture.Access(), default);

        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var error = Assert.IsType<ApiErrorResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(ErrorCodes.SourceUnavailable, error.Error.Code);
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Reload(task.Id)));
        Assert.Empty(fixture.Bus.Messages);
        Assert.Empty(fixture.Db.Queryable<MessageOutboxEntry>().ToList());
    }

    [Fact]
    public async Task Empty_registry_recovery_and_retry_sweeps_do_not_reschedule_old_downloads()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        var task = fixture.Seed(ExternalDownloadTaskStatuses.Downloading);
        var queued = new ExternalDownloadTask
        {
            SourceProvider = "removed-source", ProviderTrackId = "old-track", Status = ExternalDownloadTaskStatuses.Queued,
            UpdatedAtUtc = DateTime.UtcNow.AddHours(-1), NextRetryAtUtc = DateTime.UtcNow.AddMinutes(-1),
        };
        fixture.Db.Insertable(queued).ExecuteCommand();
        var beforeDownloading = JsonSerializer.Serialize(fixture.Reload(task.Id));
        var beforeQueued = JsonSerializer.Serialize(fixture.Reload(queued.Id));
        var registry = new ProviderRegistry([], Options.Create(fixture.Options), new ProviderHealthTracker());
        var sweep = new SourceDownloadRetrySweepJob(fixture.Db, fixture.Bus,
            NullLogger<SourceDownloadRetrySweepJob>.Instance, registry);
        var recovery = new MediaQueueRecoveryJob(fixture.Db, fixture.Bus, Options.Create(new MediaLeaseOptions()),
            NullLogger<MediaQueueRecoveryJob>.Instance, providerRegistry: registry);

        await sweep.SweepAsync(default);
        await recovery.RecoverAsync(true, default);

        Assert.Equal(beforeDownloading, JsonSerializer.Serialize(fixture.Reload(task.Id)));
        Assert.Equal(beforeQueued, JsonSerializer.Serialize(fixture.Reload(queued.Id)));
        Assert.Empty(fixture.Bus.Messages);
        Assert.Empty(fixture.Db.Queryable<MessageOutboxEntry>().ToList());
    }
}
