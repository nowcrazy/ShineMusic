using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class NeteaseDownloadDiagnosticPersistenceTests
{
    [Theory]
    [InlineData("empty_url", "empty_url")]
    [InlineData("missing_data", "missing_data")]
    [InlineData("http_error", "http_error")]
    [InlineData("timeout", "timeout")]
    public async Task Lazy_production_download_persists_safe_resolution_evidence(string scenario, string expectedCode)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        fixture.Options.Netease.Enabled = true;
        fixture.Options.Netease.VipFallback.Enabled = false;
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new NeteaseSourceProvider(fixture.Http, Options.Create(fixture.Options),
            NullLogger<NeteaseSourceProvider>.Instance));
        fixture.Http.Respond = path =>
        {
            if (!path.Contains("player/url", StringComparison.Ordinal))
                return Json("{\"songs\":[]}");
            return scenario switch
            {
                "empty_url" => Json("{\"data\":[{\"url\":null}]}"),
                "missing_data" => Json("{}"),
                "http_error" => new HttpResponseMessage(HttpStatusCode.Forbidden)
                    { Content = new StringContent("sensitive-response-do-not-persist") },
                _ => throw new TaskCanceledException("https://secret.example/token?cookie=do-not-persist")
            };
        };
        var task = fixture.Seed();
        task.SourceProvider = "netease";
        task.ProviderTrackId = "1";
        fixture.Db.Updateable(task).ExecuteCommand();

        await fixture.Job().ProcessAsync(task.Id, default);

        var failed = fixture.Reload(task.Id);
        Assert.Equal(scenario == "timeout" ? ExternalDownloadTaskStatuses.Queued : ExternalDownloadTaskStatuses.Failed, failed.Status);
        using var errors = JsonDocument.Parse(failed.AttemptErrorsJson!);
        var attempt = Assert.Single(errors.RootElement.EnumerateArray());
        Assert.Equal(scenario switch { "timeout" => "resolver_timeout", "http_error" => "resolver_access_denied",
            _ => "resolution_no_candidates" }, attempt.GetProperty("ReasonCode").GetString());
        Assert.Equal("resolve", attempt.GetProperty("Stage").GetString());
        var diagnostics = attempt.GetProperty("Diagnostics");
        Assert.Equal(0, diagnostics.GetProperty("DownloadAttempts").GetInt32());
        var resolution = diagnostics.GetProperty("Resolution").EnumerateArray().ToArray();
        Assert.Contains(resolution, entry => entry.GetProperty("Code").GetString() == expectedCode);
        if (scenario == "http_error")
            Assert.Contains(resolution, entry => entry.GetProperty("HttpStatus").ValueKind == JsonValueKind.Number
                && entry.GetProperty("HttpStatus").GetInt32() == 403);
        Assert.DoesNotContain("do-not-persist", failed.AttemptErrorsJson!);
        Assert.DoesNotContain("https://", failed.AttemptErrorsJson!);
        Assert.DoesNotContain("试听", failed.ErrorMessage!);
    }
    [Fact]
    public async Task Resolution_events_after_rejected_first_candidate_are_persisted()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        fixture.Options.Netease.Enabled = true;
        fixture.Options.Netease.VipFallback.Enabled = true;
        fixture.Options.Netease.VipFallback.Endpoints =
        [new NeteaseVipFallbackEndpoint { Type = VipFallbackEndpointTypes.GdStudio,
            Url = "https://resolver.example.test/after-yield?id={id}", Levels = ["320", "999"] }];
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new NeteaseSourceProvider(fixture.Http, Options.Create(fixture.Options),
            NullLogger<NeteaseSourceProvider>.Instance));
        fixture.Media.Probe = _ => ScriptedMedia.Mp3(duration: 11000);
        fixture.Http.Respond = path => path switch
        {
            "/preview.mp3" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) },
            "/after-yield" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ when path.Contains("player/url", StringComparison.Ordinal) =>
                Json("{\"data\":[{\"url\":\"https://audio.example.test/preview.mp3\",\"br\":320000,\"type\":\"mp3\"}]}"),
            _ => Json("{\"songs\":[]}")
        };
        var task = fixture.Seed();
        task.SourceProvider = "netease";
        task.ProviderTrackId = "1";
        fixture.Db.Updateable(task).ExecuteCommand();

        await fixture.Job().ProcessAsync(task.Id, default);

        using var errors = JsonDocument.Parse(fixture.Reload(task.Id).AttemptErrorsJson!);
        var attempt = Assert.Single(errors.RootElement.EnumerateArray());
        Assert.Equal("preview_fragment", attempt.GetProperty("ReasonCode").GetString());
        var events = attempt.GetProperty("Diagnostics").GetProperty("Resolution").EnumerateArray().ToArray();
        Assert.Contains(events, entry => entry.GetProperty("Stage").GetString() == "fallback_http"
            && entry.GetProperty("HttpStatus").ValueKind == JsonValueKind.Number
            && entry.GetProperty("HttpStatus").GetInt32() == 403);
        Assert.Contains(events, entry => entry.GetProperty("Stage").GetString() == "resolution"
            && entry.GetProperty("Code").GetString() == "candidates");
    }


    [Fact]
    public async Task First_valid_official_candidate_does_not_resolve_fallback_endpoints_for_diagnostics()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        fixture.Options.Netease.Enabled = true;
        fixture.Options.Netease.VipFallback.Enabled = true;
        fixture.Options.Netease.VipFallback.Endpoints =
        [new NeteaseVipFallbackEndpoint { Type = VipFallbackEndpointTypes.GdStudio,
            Url = "https://resolver.example.test/must-not-request?id={id}", Levels = ["320", "999"] }];
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new NeteaseSourceProvider(fixture.Http, Options.Create(fixture.Options),
            NullLogger<NeteaseSourceProvider>.Instance));
        fixture.Media.Probe = _ => ScriptedMedia.Mp3();
        fixture.Http.Respond = path => path switch
        {
            "/full.mp3" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) },
            _ when path.Contains("player/url", StringComparison.Ordinal) =>
                Json("{\"data\":[{\"url\":\"https://audio.example.test/full.mp3\",\"br\":320000,\"type\":\"mp3\"}]}"),
            "/must-not-request" => throw new InvalidOperationException("Fallback must remain deferred."),
            _ => Json("{\"songs\":[]}")
        };
        var task = fixture.Seed();
        task.SourceProvider = "netease";
        task.ProviderTrackId = "1";
        fixture.Db.Updateable(task).ExecuteCommand();

        await fixture.Job().ProcessAsync(task.Id, default);

        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, fixture.Reload(task.Id).Status);
        Assert.DoesNotContain("/must-not-request", fixture.Http.Requests);
        Assert.Single(fixture.Http.Requests, path => path.Contains("player/url", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fallback_503_is_durably_retried_and_the_same_task_recovers()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        fixture.Options.Netease.Enabled = true;
        fixture.Options.Netease.VipFallback.Endpoints =
        [new NeteaseVipFallbackEndpoint { Type = VipFallbackEndpointTypes.GdStudio,
            Url = "https://resolver.example.test/recover?id={id}", Levels = ["320"] }];
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new NeteaseSourceProvider(fixture.Http, Options.Create(fixture.Options),
            NullLogger<NeteaseSourceProvider>.Instance));
        fixture.Media.Probe = _ => ScriptedMedia.Mp3();
        var recovered = false;
        fixture.Http.Respond = path => path switch
        {
            "/recover" when !recovered => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/recover" => Json("{\"url\":\"https://audio.example.test/full.mp3\"}"),
            "/full.mp3" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) },
            _ when path.Contains("player/url", StringComparison.Ordinal) => Json("{\"data\":[{\"url\":null}]}"),
            _ => Json("{\"songs\":[]}")
        };
        var task = fixture.Seed();
        task.SourceProvider = "netease";
        task.ProviderTrackId = "1";
        fixture.Db.Updateable(task).ExecuteCommand();

        await fixture.Job().ProcessAsync(task.Id, default);

        var retry = fixture.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, retry.Status);
        Assert.Equal(1, retry.AutoRetryCount);
        Assert.NotNull(retry.NextRetryAtUtc);
        Assert.Null(retry.ImportItemId);
        var outbox = Assert.Single(fixture.Db.Queryable<MessageOutboxEntry>().ToList());
        Assert.Equal(retry.NextRetryAtUtc, outbox.AvailableAtUtc);
        using var errors = JsonDocument.Parse(retry.AttemptErrorsJson!);
        var attempt = Assert.Single(errors.RootElement.EnumerateArray());
        Assert.Equal("resolver_service_unavailable", attempt.GetProperty("ReasonCode").GetString());
        Assert.Contains(attempt.GetProperty("Diagnostics").GetProperty("Resolution").EnumerateArray(),
            entry => entry.GetProperty("HttpStatus").ValueKind == JsonValueKind.Number
                && entry.GetProperty("HttpStatus").GetInt32() == 503);

        // Advance the persisted scheduler boundary without sleeping or touching another task.
        recovered = true;
        fixture.Db.Updateable<ExternalDownloadTask>()
            .SetColumns(row => row.NextRetryAtUtc == DateTime.UtcNow.AddSeconds(-1))
            .Where(row => row.Id == task.Id).ExecuteCommand();
        await fixture.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, fixture.Reload(task.Id).Status);
        Assert.Equal(1, fixture.Db.Queryable<ExternalDownloadTask>().Count());
        Assert.Equal(1, fixture.Db.Queryable<LibraryImportItem>().Count());
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task Fallback_retry_after_is_persisted_with_the_outbox_and_exhaustion_is_bounded(int status)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        fixture.Options.Netease.VipFallback.Endpoints =
        [new NeteaseVipFallbackEndpoint { Type = VipFallbackEndpointTypes.GdStudio,
            Url = "https://resolver.example.test/unavailable?id={id}", Levels = ["320"] }];
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new NeteaseSourceProvider(fixture.Http, Options.Create(fixture.Options),
            NullLogger<NeteaseSourceProvider>.Instance));
        var earliest = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
        fixture.Http.Respond = path =>
        {
            if (path != "/unavailable") return Json("{\"data\":[{\"url\":null}]}");
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(earliest);
            return response;
        };
        var task = fixture.Seed();
        task.SourceProvider = "netease";
        task.ProviderTrackId = "1";
        fixture.Db.Updateable(task).ExecuteCommand();
        await fixture.Job().ProcessAsync(task.Id, default);
        var retry = fixture.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, retry.Status);
        Assert.True(retry.NextRetryAtUtc >= earliest.UtcDateTime);
        Assert.Equal(1, retry.AutoRetryCount);
        Assert.Equal(retry.NextRetryAtUtc, Assert.Single(fixture.Db.Queryable<MessageOutboxEntry>().ToList()).AvailableAtUtc);
        // Exhaustion is terminal even while an endpoint is cooling; no infinite automatic retry.
        retry.AutoRetryCount = 3;
        retry.NextRetryAtUtc = DateTime.UtcNow.AddSeconds(-1);
        fixture.Db.Updateable(retry).ExecuteCommand();
        await fixture.Job().ProcessAsync(task.Id, default);
        var failed = fixture.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Failed, failed.Status);
        Assert.Equal("source_download_failed", failed.ErrorCode);
        Assert.Null(failed.NextRetryAtUtc);
    }

    [Fact]
    public async Task Failed_endpoint_does_not_prevent_a_later_endpoint_delivering_valid_audio()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        fixture.Options.Netease.VipFallback.Endpoints =
        [new NeteaseVipFallbackEndpoint { Type = VipFallbackEndpointTypes.GdStudio,
            Url = "https://resolver.example.test/broken?id={id}", Levels = ["320"] },
         new NeteaseVipFallbackEndpoint { Type = VipFallbackEndpointTypes.GdStudio,
            Url = "https://resolver.example.test/healthy?id={id}", Levels = ["320"] }];
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new NeteaseSourceProvider(fixture.Http, Options.Create(fixture.Options),
            NullLogger<NeteaseSourceProvider>.Instance));
        fixture.Media.Probe = _ => ScriptedMedia.Mp3();
        fixture.Http.Respond = path => path switch
        {
            "/broken" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/healthy" => Json("{\"url\":\"https://audio.example.test/full.mp3\"}"),
            "/full.mp3" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) },
            _ => Json("{\"data\":[{\"url\":null}]}")
        };
        var task = fixture.Seed();
        task.SourceProvider = "netease";
        task.ProviderTrackId = "1";
        fixture.Db.Updateable(task).ExecuteCommand();
        await fixture.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, fixture.Reload(task.Id).Status);
        Assert.Equal(0, fixture.Reload(task.Id).AutoRetryCount);
        Assert.Single(fixture.Http.Requests, path => path == "/broken");
        Assert.Single(fixture.Http.Requests, path => path == "/healthy");
        Assert.Equal(1, fixture.Db.Queryable<LibraryImportItem>().Count());
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
}
