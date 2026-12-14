using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Tests.SourceProviders;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class SourceDownloadDiagnosticPersistenceTests
{
    [Theory]
    [InlineData("empty_url", "empty_or_invalid_url")]
    [InlineData("missing_data", "empty_or_invalid_url")]
    [InlineData("http_error", "http_error")]
    [InlineData("timeout", "timeout")]
    public async Task Lazy_download_persists_safe_resolution_evidence(string scenario, string expectedCode)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ConfigureProvider(fixture, "first");
        fixture.Http.Respond = _ => scenario switch
        {
            "empty_url" => Json("{\"url\":null}"),
            "missing_data" => Json("{}"),
            "http_error" => new HttpResponseMessage(HttpStatusCode.Forbidden)
                { Content = new StringContent("sensitive-response-do-not-persist") },
            _ => throw new TaskCanceledException("https://secret.example/token?cookie=do-not-persist")
        };
        var task = Seed(fixture);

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
        ConfigureProvider(fixture, "first", "after-yield");
        fixture.Media.Probe = _ => ScriptedMedia.Mp3(duration: 11000);
        fixture.Http.Respond = path => path switch
        {
            "/preview.mp3" => Audio(),
            "/after-yield" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => Json("{\"url\":\"https://audio.example.test/preview.mp3\"}")
        };
        var task = Seed(fixture);

        await fixture.Job().ProcessAsync(task.Id, default);

        using var errors = JsonDocument.Parse(fixture.Reload(task.Id).AttemptErrorsJson!);
        var attempt = Assert.Single(errors.RootElement.EnumerateArray());
        Assert.Equal("preview_fragment", attempt.GetProperty("ReasonCode").GetString());
        var events = attempt.GetProperty("Diagnostics").GetProperty("Resolution").EnumerateArray().ToArray();
        Assert.Contains(events, entry => entry.GetProperty("Stage").GetString() == "resolver_http"
            && entry.GetProperty("HttpStatus").ValueKind == JsonValueKind.Number
            && entry.GetProperty("HttpStatus").GetInt32() == 403);
        Assert.Contains(events, entry => entry.GetProperty("Stage").GetString() == "resolution"
            && entry.GetProperty("Code").GetString() == "candidates");
    }

    [Fact]
    public async Task First_valid_candidate_does_not_resolve_later_endpoints_for_diagnostics()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ConfigureProvider(fixture, "first", "must-not-request");
        fixture.Media.Probe = _ => ScriptedMedia.Mp3();
        fixture.Http.Respond = path => path switch
        {
            "/full.mp3" => Audio(),
            "/must-not-request" => throw new InvalidOperationException("Later endpoints must remain deferred."),
            _ => Json("{\"url\":\"https://audio.example.test/full.mp3\"}")
        };
        var task = Seed(fixture);

        await fixture.Job().ProcessAsync(task.Id, default);

        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, fixture.Reload(task.Id).Status);
        Assert.DoesNotContain("/must-not-request", fixture.Http.Requests);
        Assert.Single(fixture.Http.Requests, path => path == "/first");
    }

    [Fact]
    public async Task Resolver_503_is_durably_retried_and_the_same_task_recovers()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ConfigureProvider(fixture, "recover");
        fixture.Media.Probe = _ => ScriptedMedia.Mp3();
        var recovered = false;
        fixture.Http.Respond = path => path switch
        {
            "/recover" when !recovered => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/full.mp3" => Audio(),
            _ => Json("{\"url\":\"https://audio.example.test/full.mp3\"}")
        };
        var task = Seed(fixture);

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
    public async Task Resolver_retry_after_is_persisted_with_the_outbox_and_exhaustion_is_bounded(int status)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ConfigureProvider(fixture, "unavailable");
        var earliest = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
        fixture.Http.Respond = _ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(earliest);
            return response;
        };
        var task = Seed(fixture);
        await fixture.Job().ProcessAsync(task.Id, default);
        var retry = fixture.Reload(task.Id);
        Assert.Equal(ExternalDownloadTaskStatuses.Queued, retry.Status);
        Assert.True(retry.NextRetryAtUtc >= earliest.UtcDateTime);
        Assert.Equal(1, retry.AutoRetryCount);
        Assert.Equal(retry.NextRetryAtUtc, Assert.Single(fixture.Db.Queryable<MessageOutboxEntry>().ToList()).AvailableAtUtc);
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
        ConfigureProvider(fixture, "broken", "healthy");
        fixture.Media.Probe = _ => ScriptedMedia.Mp3();
        fixture.Http.Respond = path => path switch
        {
            "/broken" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/full.mp3" => Audio(),
            _ => Json("{\"url\":\"https://audio.example.test/full.mp3\"}")
        };
        var task = Seed(fixture);
        await fixture.Job().ProcessAsync(task.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.ImportQueued, fixture.Reload(task.Id).Status);
        Assert.Equal(0, fixture.Reload(task.Id).AutoRetryCount);
        Assert.Single(fixture.Http.Requests, path => path == "/broken");
        Assert.Single(fixture.Http.Requests, path => path == "/healthy");
        Assert.Equal(1, fixture.Db.Queryable<LibraryImportItem>().Count());
    }

    private static void ConfigureProvider(SourceDownloadAcceptanceFixture fixture, params string[] paths)
    {
        fixture.Legacy.Clear();
        fixture.Legacy.Add(new DiagnosticProvider(fixture.Http, paths));
    }

    private static ExternalDownloadTask Seed(SourceDownloadAcceptanceFixture fixture)
    {
        var task = fixture.Seed();
        task.SourceProvider = "custom";
        fixture.Db.Updateable(task).ExecuteCommand();
        return task;
    }

    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent(new byte[4096]) };
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class DiagnosticProvider(IHttpClientFactory http, string[] paths) : IMusicSourceProvider, ILazySourceDownloadProvider
    {
        public string Provider => "custom";
        public bool IsEnabled => true;
        public string? DisabledReason => null;
        public Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Array.Empty<SourceSearchResult>());
        public Task<SourceSearchResult?> GetTrackAsync(string providerTrackId, CancellationToken cancellationToken) =>
            Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result(Provider) with { CoverUrl = null });
        public Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The job must use lazy resolution.");
        public Task<SourceDownloadInfo?> RefreshDownloadAsync(string providerTrackId, SourceDownloadInfo previous, CancellationToken cancellationToken) =>
            Task.FromResult<SourceDownloadInfo?>(null);
        public IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(string providerTrackId,
            IReadOnlyList<AudioQualityLevel> qualityChain, CancellationToken cancellationToken) =>
            ResolveDownloadCandidatesLazilyWithDiagnosticsAsync(providerTrackId, qualityChain, _ => { }, cancellationToken);

        public async IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyWithDiagnosticsAsync(
            string providerTrackId, IReadOnlyList<AudioQualityLevel> qualityChain, Action<AudioUrlResolveDiagnostic> diagnostic,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var failures = new List<AudioUrlResolutionException>();
            var count = 0;
            try
            {
                foreach (var path in paths)
                {
                    var resolverId = "custom:" + path;
                    SourceDownloadInfo? candidate;
                    try
                    {
                        candidate = await ResolveScriptedCandidateAsync(path, providerTrackId, resolverId, diagnostic, cancellationToken);
                    }
                    catch (AudioUrlResolutionException failure)
                    {
                        failures.Add(failure);
                        continue;
                    }
                    if (candidate is null) continue;
                    count++;
                    yield return candidate;
                }
                var relevant = failures.FirstOrDefault(failure => failure.IsTransient)
                    ?? (count == 0 ? failures.FirstOrDefault() : null);
                if (relevant is not null) throw relevant;
            }
            finally
            {
                diagnostic(new("resolution", count == 0 ? "no_candidates" : "candidates", CandidateCount: count));
            }
        }

        // This fixture exercises durable task diagnostics, independently of any production source protocol.
        private async Task<SourceDownloadInfo?> ResolveScriptedCandidateAsync(string path, string trackId,
            string resolverId, Action<AudioUrlResolveDiagnostic> diagnostic, CancellationToken cancellationToken)
        {
            using var client = http.CreateClient("scripted-diagnostic-provider");
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync("https://resolver.example.test/" + path, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                diagnostic(new("resolution", "timeout", ResolverId: resolverId));
                throw new AudioUrlResolutionException("resolver_timeout", resolverId, true);
            }
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    diagnostic(new("resolver_http", "http_error", (int)response.StatusCode, ResolverId: resolverId));
                    throw AudioUrlResolutionException.FromStatus(response.StatusCode, resolverId,
                        AudioUrlResolutionException.ReadRetryAfter(response, DateTimeOffset.UtcNow));
                }
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (!document.RootElement.TryGetProperty("url", out var value)
                    || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                {
                    diagnostic(new("resolution", "empty_or_invalid_url", ResolverId: resolverId));
                    return null;
                }
                diagnostic(new("resolution", "candidate", ResolverId: resolverId));
                return new SourceDownloadInfo(value.GetString()!, "mp3", false, 320, SourceQualities.High)
                {
                    ResolverId = resolverId,
                    ResourceId = $"{Provider}:{trackId}:320",
                    UseIsolatedDownloadClient = true
                };
            }
        }
    }
}
