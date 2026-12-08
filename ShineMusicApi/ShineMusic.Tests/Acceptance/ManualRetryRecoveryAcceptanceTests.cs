using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Tests.SourceProviders;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class ManualRetryRecoveryAcceptanceTests
{
    [Fact]
    public async Task Manual_retry_starts_new_discovery_and_keeps_prior_failure_evidence()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<AdminAuditEntry>();
        f.Primary.Candidates = [];
        f.Legacy.Add(new LadderProvider("migu") { Candidates = [] });
        var searches = 0;
        f.SearchProviders.Add(new FakeV2Provider("migu") { OnSearch = _ =>
        {
            searches++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>(searches == 1
                ? [] : [FrameworkFixtures.Track("migu")]);
        }});
        var task = f.Seed();
        await f.Job().ProcessAsync(task.Id, default);
        var original = f.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, original.Status);
        Assert.Equal(1, searches);
        using var originalErrors = JsonDocument.Parse(original.AttemptErrorsJson!);
        var priorOutcome = originalErrors.RootElement[0].GetProperty("FallbackDiscoveryOutcome").GetString();
        var priorReason = originalErrors.RootElement[0].GetProperty("ReasonCode").GetString();

        var response = await Controller(task.CreatedByUserId).RetryTask(task.Id, f.Db, f.Bus, f.Access(), default);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        await f.Job().ProcessAsync(task.Id, default);

        var switched = f.Reload(task.Id);
        Assert.Equal(2, searches);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, switched.Status);
        Assert.Equal("migu", switched.SourceProvider);
        Assert.Equal(task.Id, switched.Id);
        Assert.Equal(1, f.Db.Queryable<ExternalDownloadTask>().Count());
        using var errors = JsonDocument.Parse(switched.AttemptErrorsJson!);
        Assert.Contains(errors.RootElement.EnumerateArray(), error =>
            error.GetProperty("ReasonCode").GetString() == priorReason
            && error.GetProperty("FallbackDiscoveryOutcome").GetString() == priorOutcome);
        Assert.True(errors.RootElement.GetArrayLength() >= 2);
        Assert.Single(f.Db.Queryable<AdminAuditEntry>().ToList());

        // A recovered execution in this new round must still respect its once-only discovery marker.
        await f.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, f.Reload(task.Id).Status);
        f.Db.Updateable<ExternalDownloadTask>()
            .SetColumns(row => row.Status == ExternalDownloadTaskStatuses.Queued)
            .Where(row => row.Id == task.Id).ExecuteCommand();
        await f.Job().ProcessAsync(task.Id, default);
        Assert.Equal(2, searches);
    }

    [Fact]
    public async Task Retry_round_keeps_legacy_diagnostics_out_of_current_api_and_final_error()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<AdminAuditEntry>();
        f.Primary.Candidates = [];
        var task = f.Seed(ExternalDownloadTaskStatuses.Failed);
        var originalJson = JsonSerializer.Serialize(new[]
        {
            new { Provider = "qq", AttemptIndex = 0, ErrorCode = "source_download_failed",
                Message = "prior resolver outage", ReasonCode = "resolver_service_unavailable",
                FallbackDiscoveryAttempted = true, FallbackDiscoveryOutcome = "identity_no_match" }
        });
        task.AttemptErrorsJson = originalJson;
        f.Db.Updateable(task).ExecuteCommand();
        var controller = Controller(task.CreatedByUserId);

        var response = await controller.RetryTask(task.Id, f.Db, f.Bus, f.Access(), default);

        var queued = Assert.IsType<ExternalDownloadTaskDto>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        Assert.Empty(queued.AttemptErrors!);
        Assert.NotNull(f.Reload(task.Id).RetryRoundId);
        Assert.Equal(originalJson, f.Reload(task.Id).AttemptErrorsJson);
        await f.Job().ProcessAsync(task.Id, default);

        var detail = await controller.GetTask(task.Id, f.Db, default);
        var current = Assert.IsType<ExternalDownloadTaskDto>(Assert.IsAssignableFrom<IValueHttpResult>(detail).Value);
        Assert.Equal("resolution_no_candidates", Assert.Single(current.AttemptErrors!).ReasonCode);
        Assert.DoesNotContain("prior resolver outage", current.ErrorMessage!);
        using var history = JsonDocument.Parse(f.Reload(task.Id).AttemptErrorsJson!);
        Assert.Equal(2, history.RootElement.GetArrayLength());
        Assert.Equal("resolver_service_unavailable", history.RootElement[0].GetProperty("ReasonCode").GetString());
    }

    private static SourceDownloadController Controller(Guid userId) => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", userId.ToString()), new Claim(ClaimTypes.Role, "admin")], "test"))
            }
        }
    };
}
