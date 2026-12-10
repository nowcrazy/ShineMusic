using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ShineMusic.Tools.ApiProbe;
using Xunit;

namespace ShineMusic.Tools.Tests;

public sealed class ApiProbeTests
{
    private const string Password = "synthetic-test-password";
    private const string Token = "synthetic-test-token";

    [Fact]
    public async Task Smoke_checks_authenticated_requests_and_cleans_up_its_playlist()
    {
        using var handler = new FakeApiHandler();
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials()).RunSmokeAsync();

        Assert.Equal(0, result);
        Assert.Contains(handler.Requests, request => request is { Method: "DELETE", Path: "/api/v1/me/playlists/test-playlist" });
        Assert.Equal(2, handler.LoginCount);
        Assert.Contains(handler.Requests, request => request.Path == "/api/v1/admin/mq/queues");
        Assert.Contains(handler.Requests, request => request.Path == "/api/v1/admin/source-downloads/search");
        Assert.DoesNotContain(Password, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Smoke_returns_missing_credentials_and_only_calls_anonymous_endpoints()
    {
        using var handler = new FakeApiHandler();
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, new ProbeOptions()).RunSmokeAsync();

        Assert.Equal(2, result);
        Assert.Equal(0, handler.LoginCount);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Fact]
    public async Task Smoke_returns_failure_when_supplied_credentials_are_rejected()
    {
        using var handler = new FakeApiHandler { RejectLogin = true };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials()).RunSmokeAsync();

        Assert.Equal(1, result);
        Assert.DoesNotContain(handler.Requests, request => request.Method == "DELETE");
        Assert.DoesNotContain(Password, output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/v1/admin/mq/queues")]
    [InlineData("/api/v1/admin/source-downloads/search")]
    public async Task Smoke_rejects_5xx_even_for_dependency_endpoints(string failingPath)
    {
        using var handler = new FakeApiHandler { FailingPath = failingPath };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials()).RunSmokeAsync();

        Assert.Equal(1, result);
        Assert.Contains(handler.Requests, request => request.Path == failingPath);
    }

    [Fact]
    public async Task Upload_checks_multipart_private_import_polling_and_exact_range_response()
    {
        using var fixture = new AudioFixture();
        using var handler = new FakeApiHandler { PollBeforeReady = true };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials(fixture.Path)).RunUploadToStreamAsync();

        Assert.Equal(0, result);
        Assert.True(handler.UploadVerified);
        Assert.True(handler.PollCount >= 2);
        Assert.Equal(new string?[] { null, "bytes=0-15" }, handler.StreamRanges);
        Assert.Contains(handler.Requests, request => request.Path == "/api/v1/me/uploads/test-batch");
        Assert.Contains(handler.Requests, request => request.Path == "/api/v1/me/library");
        Assert.DoesNotContain(handler.Requests, request => request.Path.StartsWith("/api/v1/admin/", StringComparison.Ordinal));
        Assert.DoesNotContain(Password, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upload_distinguishes_missing_credentials_from_login_failure(bool missingCredentials)
    {
        using var handler = new FakeApiHandler { RejectLogin = true };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var options = missingCredentials ? new ProbeOptions() : Credentials();
        var result = await new ProbeRunner(client, output, options).RunUploadToStreamAsync();

        Assert.Equal(missingCredentials ? 2 : 1, result);
        Assert.DoesNotContain(handler.Requests, request => request.Path == "/api/v1/me/uploads");
    }

    [Fact]
    public async Task Upload_cannot_pass_without_a_published_track_id()
    {
        using var fixture = new AudioFixture();
        using var handler = new FakeApiHandler { MissingTrackId = true };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials(fixture.Path)).RunUploadToStreamAsync();

        Assert.Equal(1, result);
        Assert.Empty(handler.StreamRanges);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("html")]
    [InlineData("ignored-range")]
    [InlineData("wrong-content-range")]
    public async Task Upload_rejects_invalid_audio_or_range_responses(string streamFailure)
    {
        using var fixture = new AudioFixture();
        using var handler = new FakeApiHandler { StreamFailure = streamFailure };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials(fixture.Path)).RunUploadToStreamAsync();

        Assert.Equal(1, result);
    }

    [Theory]
    [InlineData("processing_failed")]
    [InlineData("validation_failed")]
    public async Task Upload_reports_unexpected_terminal_processing_states(string terminalStatus)
    {
        using var fixture = new AudioFixture();
        using var handler = new FakeApiHandler { TerminalStatus = terminalStatus };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials(fixture.Path)).RunUploadToStreamAsync();

        Assert.Equal(1, result);
    }

    [Fact]
    public async Task Upload_does_not_treat_an_existing_reference_as_a_new_processing_chain()
    {
        using var fixture = new AudioFixture();
        using var handler = new FakeApiHandler { ReusedUpload = true };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials(fixture.Path)).RunUploadToStreamAsync();

        Assert.Equal(1, result);
        Assert.Equal(0, handler.PollCount);
        Assert.Empty(handler.StreamRanges);
        Assert.Contains("复用", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("reused-private-track", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Upload_stops_polling_when_the_upload_batch_cannot_be_accessed(HttpStatusCode pollFailure)
    {
        using var fixture = new AudioFixture();
        using var handler = new FakeApiHandler { PollFailure = pollFailure };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials(fixture.Path)).RunUploadToStreamAsync();

        Assert.Equal(1, result);
        Assert.Equal(1, handler.PollCount);
        Assert.Empty(handler.StreamRanges);
    }

    [Fact]
    public async Task Smoke_rejects_successful_legacy_json_without_the_response_envelope()
    {
        using var handler = new FakeApiHandler { LegacyEnvelope = true };
        using var client = CreateClient(handler);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var result = await new ProbeRunner(client, output, Credentials()).RunSmokeAsync();

        Assert.Equal(1, result);
        Assert.Contains("响应不符合统一 JSON", output.ToString(), StringComparison.Ordinal);
    }

    private static ProbeOptions Credentials(string? audioPath = null) => new(
        Username: "test-admin", Password: Password, TestAudio: audioPath,
        PollTimeout: TimeSpan.FromSeconds(2), PollInterval: TimeSpan.FromMilliseconds(1));

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        BaseAddress = new Uri("http://localhost:5180")
    };

    private sealed class AudioFixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"probe-test-{Guid.NewGuid():N}.flac");

        public AudioFixture() => File.WriteAllBytes(Path, Encoding.ASCII.GetBytes("fLaC-test-upload-payload"));

        public void Dispose() => File.Delete(Path);
    }

    private sealed record SeenRequest(string Method, string Path);

    private sealed class FakeApiHandler : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];
        public List<string?> StreamRanges { get; } = [];
        public bool RejectLogin { get; init; }
        public bool LegacyEnvelope { get; init; }
        public bool MissingTrackId { get; init; }
        public bool PollBeforeReady { get; init; }
        public bool ReusedUpload { get; init; }
        public HttpStatusCode? PollFailure { get; init; }
        public string? FailingPath { get; init; }
        public string? StreamFailure { get; init; }
        public string TerminalStatus { get; init; } = "published";
        public int LoginCount { get; private set; }
        public int PollCount { get; private set; }
        public bool UploadVerified { get; private set; }
        private string playlistName = "E2E-Smoke-Playlist";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(new SeenRequest(request.Method.Method, path));
            if (path == "/health")
                return Json(HttpStatusCode.OK, "{\"status\":\"ok\"}");
            if (path == "/api/v1/auth/login")
            {
                LoginCount++;
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (RejectLogin || body?["password"]?.GetValue<string>() != Password)
                    return Json(HttpStatusCode.Unauthorized, "{}");
                return Json(HttpStatusCode.OK, $"{{\"accessToken\":\"{Token}\"}}");
            }
            if (path == "/api/v1/tracks")
                return Json(HttpStatusCode.OK, "{\"total\":1,\"items\":[]}");
            if (path.StartsWith("/api/v1/admin/", StringComparison.Ordinal)
                || path.StartsWith("/api/v1/me/", StringComparison.Ordinal))
            {
                if (request.Headers.Authorization?.ToString() != $"Bearer {Token}")
                    return Json(HttpStatusCode.Unauthorized, "{}");
            }
            if (path == FailingPath)
                return Json(HttpStatusCode.ServiceUnavailable, "{\"error\":\"synthetic secret body must not leak\"}");
            if (path == "/api/v1/me/playlists" && request.Method == HttpMethod.Post)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                playlistName = body?["name"]?.GetValue<string>() ?? playlistName;
                return Json(HttpStatusCode.Created, "{\"playlistId\":\"test-playlist\"}");
            }
            if (path == "/api/v1/me/playlists")
                return Json(HttpStatusCode.OK, new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = "test-playlist", ["name"] = playlistName }) }.ToJsonString());
            if (path == "/api/v1/me/playlists/test-playlist" && request.Method == HttpMethod.Delete)
                return Json(HttpStatusCode.NoContent, "");
            if (path == "/api/v1/me/uploads")
            {
                Assert.IsType<MultipartFormDataContent>(request.Content);
                var multipart = (MultipartFormDataContent)request.Content!;
                var file = Assert.Single(multipart);
                Assert.Equal("files", file.Headers.ContentDisposition?.Name?.Trim('"'));
                Assert.EndsWith(".flac", file.Headers.ContentDisposition?.FileName?.Trim('"'), StringComparison.Ordinal);
                Assert.Equal("fLaC-test-upload-payload", await file.ReadAsStringAsync(cancellationToken));
                UploadVerified = true;
                if (ReusedUpload)
                    return Json(HttpStatusCode.Accepted, "{\"batchId\":null,\"queued\":[],\"referenced\":[{\"trackId\":\"reused-private-track\"}]}");
                return Json(HttpStatusCode.Accepted, "{\"queued\":[{\"itemId\":\"test-item\"}],\"batchId\":\"test-batch\"}");
            }
            if (path == "/api/v1/me/uploads/test-batch" && request.Method == HttpMethod.Get)
            {
                PollCount++;
                if (PollFailure is { } failure)
                    return Json(failure, "{}");
                var state = PollBeforeReady && PollCount == 1 ? "processing" : TerminalStatus;
                var item = new JsonObject
                {
                    ["itemId"] = "test-item", ["status"] = state,
                    ["trackId"] = MissingTrackId ? null : "test-track"
                };
                return Json(HttpStatusCode.OK, new JsonObject { ["id"] = "test-batch", ["items"] = new JsonArray(item) }.ToJsonString());
            }
            if (path == "/api/v1/me/library")
                return Json(HttpStatusCode.OK, "{\"total\":1,\"items\":[{\"trackId\":\"test-track\"}]}");
            if (path == "/api/v1/tracks/test-track/stream")
            {
                var range = request.Headers.Range?.ToString();
                StreamRanges.Add(range);
                Assert.Equal($"Bearer {Token}", request.Headers.Authorization?.ToString());
                var response = new HttpResponseMessage(range is null || StreamFailure == "ignored-range" ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(StreamFailure == "empty" ? [] : Enumerable.Range(0, range is null ? 32 : 16).Select(value => (byte)value).ToArray())
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(StreamFailure == "html" ? "text/html" : "audio/aac");
                if (range is not null)
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(StreamFailure == "wrong-content-range" ? 1 : 0, StreamFailure == "wrong-content-range" ? 16 : 15, 32);
                return response;
            }
            return Json(HttpStatusCode.OK, "{}");
        }

        private HttpResponseMessage Json(HttpStatusCode status, string body)
        {
            if (status != HttpStatusCode.NoContent && !LegacyEnvelope)
            {
                var payload = JsonNode.Parse(body);
                var error = (int)status >= 400 ? new JsonObject
                {
                    ["code"] = status == HttpStatusCode.Unauthorized ? "authentication_required" : "internal_error",
                    ["message"] = "Synthetic request failed.", ["traceId"] = "test-trace"
                } : null;
                body = new JsonObject { ["data"] = error is null ? payload : null, ["error"] = error }.ToJsonString();
            }
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
