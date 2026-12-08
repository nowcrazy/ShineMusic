using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Tests.SourceProviders;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class SourceDownloadCandidateRecoveryAcceptanceTests
{
    [Fact]
    public async Task Candidate_retry_uses_verified_alternative_on_same_task_and_hands_off_to_import()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<AdminAuditEntry>();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu")
        {
            OnGetTrack = _ => Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result("migu") with
            {
                ProviderTrackId = "migu-recovered", DurationMs = 269000, CoverUrl = null
            })
        });
        var task = f.Reload(f.Seed(ExternalDownloadTaskStatuses.Failed).Id);
        task.AttemptErrorsJson = JsonSerializer.Serialize(new[]
        {
            new { Provider = "qq", AttemptIndex = 0, ReasonCode = "resolver_service_unavailable",
                FallbackDiscoveryAttempted = true, FallbackDiscoveryOutcome = "identity_no_match" }
        });
        f.Db.Updateable(task).ExecuteCommand();
        var history = task.AttemptErrorsJson;
        var request = new SourceDownloadRetryRequest(new DateTimeOffset(task.UpdatedAtUtc), new("migu", "migu-recovered"));

        var response = await Controller(f, task.CreatedByUserId).RetryTask(task.Id, f.Db, f.Bus, f.Access(), default, request);

        Assert.True(Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode == 200,
            JsonSerializer.Serialize((response as IValueHttpResult)?.Value));
        var recovered = f.Reload(task.Id);
        var reply = Assert.IsType<ExternalDownloadTaskDto>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.Equal(recovered.UpdatedAtUtc, reply.UpdatedAtUtc);
        Assert.Equal("migu", recovered.SourceProvider);
        Assert.Equal("migu-recovered", recovered.ProviderTrackId);
        Assert.Equal(task.Id, recovered.Id);
        Assert.Equal("晴天", recovered.ExpectedTitle);
        Assert.Equal(task.ArtistsJson, recovered.ExpectedArtistsJson);
        Assert.Equal(task.DurationMs, recovered.ExpectedDurationMs);
        Assert.Equal(history, recovered.AttemptErrorsJson);
        Assert.NotNull(recovered.RetryRoundId);
        Assert.Equal(1, f.Db.Queryable<ExternalDownloadTask>().Count());
        Assert.Single(f.Db.Queryable<AdminAuditEntry>().ToList());
        Assert.Single(f.Bus.Messages);

        await f.Job().ProcessAsync(task.Id, default);

        var downloaded = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, downloaded.Status);
        Assert.NotNull(downloaded.ImportItemId);
        Assert.Single(f.Db.Queryable<LibraryImportItem>().ToList());
        Assert.Equal(history, downloaded.AttemptErrorsJson);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("artist")]
    [InlineData("missing_artist")]
    [InlineData("album")]
    [InlineData("version")]
    [InlineData("duration")]
    [InlineData("timestamp")]
    [InlineData("lease")]
    [InlineData("disabled")]
    [InlineData("duplicate")]
    [InlineData("candidate_missing")]
    public async Task Invalid_candidate_recovery_keeps_task_history_and_outbox_unchanged(string reason)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<AdminAuditEntry>();
        var detail = FrameworkFixtures.Result("migu") with { ProviderTrackId = "recovery-id", CoverUrl = null };
        var alternative = new LadderProvider("migu") { OnGetTrack = _ => Task.FromResult<SourceSearchResult?>(detail) };
        f.Legacy.Add(alternative);
        var task = f.Reload(f.Seed(ExternalDownloadTaskStatuses.Failed).Id);
        task.ExpectedTitle = task.Title;
        task.ExpectedArtistsJson = reason == "missing_artist" ? "[\"周杰伦\",\"另一艺人\"]" : task.ArtistsJson;
        task.ExpectedDurationMs = task.DurationMs;
        task.ExpectedAlbumTitle = "叶惠美";
        task.AttemptErrorsJson = "[]";
        if (reason == "lease") task.LeaseUntilUtc = DateTime.UtcNow.AddMinutes(1);
        if (reason == "title") detail = detail with { Title = "另一首歌" };
        if (reason == "artist") detail = detail with { Artists = ["其他艺人"] };
        if (reason == "album") detail = detail with { AlbumTitle = "不同专辑" };
        if (reason == "version") detail = detail with { Title = "晴天 (Live)" };
        if (reason == "duration") detail = detail with { DurationMs = 30000 };
        if (reason == "disabled") alternative.IsEnabled = false;
        if (reason == "duplicate") f.Db.Insertable(new ExternalDownloadTask
        {
            SourceProvider = "migu", ProviderTrackId = "recovery-id", Status = ExternalDownloadTaskStatuses.Completed
        }).ExecuteCommand();
        f.Db.Updateable(task).ExecuteCommand();
        task = f.Reload(task.Id);
        var timestamp = new DateTimeOffset(task.UpdatedAtUtc).AddTicks(reason == "timestamp" ? 1 : 0);
        var request = new SourceDownloadRetryRequest(timestamp, reason == "candidate_missing" ? null : new("migu", "recovery-id"));

        var response = await Controller(f, task.CreatedByUserId).RetryTask(task.Id, f.Db, f.Bus, f.Access(), default, request);

        Assert.Equal(reason == "candidate_missing" ? 400 : 409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        var saved = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, saved.Status);
        Assert.Equal(task.UpdatedAtUtc, saved.UpdatedAtUtc);
        Assert.Equal(task.SourceProvider, saved.SourceProvider);
        Assert.Equal(task.AttemptErrorsJson, saved.AttemptErrorsJson);
        Assert.Null(saved.RetryRoundId);
        Assert.Empty(f.Bus.Messages);
        Assert.Empty(f.Db.Queryable<MessageOutboxEntry>().ToList());
        Assert.Empty(f.Db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Metadata_lookup_race_cannot_overwrite_a_concurrently_changed_task()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<AdminAuditEntry>();
        var task = f.Reload(f.Seed(ExternalDownloadTaskStatuses.Failed).Id);
        var changedAt = task.UpdatedAtUtc.AddSeconds(1);
        f.Legacy.Add(new LadderProvider("migu") { OnGetTrack = _ =>
        {
            f.Db.Updateable<ExternalDownloadTask>().SetColumns(row => row.UpdatedAtUtc == changedAt)
                .Where(row => row.Id == task.Id).ExecuteCommand();
            return Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result("migu") with { ProviderTrackId = "alternative" });
        }});
        var response = await Controller(f, task.CreatedByUserId).RetryTask(task.Id, f.Db, f.Bus, f.Access(), default,
            new(new DateTimeOffset(task.UpdatedAtUtc), new("migu", "alternative")));
        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        Assert.Equal(changedAt, f.Reload(task.Id).UpdatedAtUtc);
        Assert.Equal("qq", f.Reload(task.Id).SourceProvider);
        Assert.Empty(f.Db.Queryable<MessageOutboxEntry>().ToList());
        Assert.Empty(f.Db.Queryable<AdminAuditEntry>().ToList());
    }

    [Fact]
    public async Task Audit_failure_rolls_back_candidate_and_queued_state()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        var task = f.Reload(f.Seed(ExternalDownloadTaskStatuses.Failed).Id);
        f.Legacy.Add(new LadderProvider("migu") { OnGetTrack = _ => Task.FromResult<SourceSearchResult?>(
            FrameworkFixtures.Result("migu") with { ProviderTrackId = "alternative" }) });
        await Assert.ThrowsAnyAsync<Exception>(() => Controller(f, task.CreatedByUserId).RetryTask(task.Id, f.Db, f.Bus, f.Access(), default,
            new(new DateTimeOffset(task.UpdatedAtUtc), new("migu", "alternative"))));
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, f.Reload(task.Id).Status);
        Assert.Equal("qq", f.Reload(task.Id).SourceProvider);
        Assert.Null(f.Reload(task.Id).RetryRoundId);
        Assert.Empty(f.Db.Queryable<MessageOutboxEntry>().ToList());
        Assert.Empty(f.Bus.Messages);
    }

    private static SourceDownloadController Controller(SourceDownloadAcceptanceFixture fixture, Guid userId)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISqlSugarClient>(fixture.Db);
        services.AddSingleton(new SourceDownloadRecoveryService(fixture.Db, fixture.Access()));
        services.AddSingleton(fixture.Access());
        return new SourceDownloadController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = services.BuildServiceProvider(),
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", userId.ToString()), new Claim(ClaimTypes.Role, "admin")], "test"))
                }
            }
        };
    }
}
