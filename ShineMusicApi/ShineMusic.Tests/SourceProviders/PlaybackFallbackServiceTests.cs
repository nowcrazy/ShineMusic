using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class PlaybackFallbackServiceTests
{
    [Fact]
    public async Task Matched_candidate_is_cached_and_uses_measured_quality_without_platform_credentials()
    {
        using var test = new Harness();
        var result = await test.Service.ResolveAsync(test.Track, CancellationToken.None);
        Assert.Equal("mp3", result.Container);
        Assert.False(result.IsLossless);
        Assert.Equal(192, result.BitrateKbps);
        Assert.Equal("unm-migu", result.ResolverId);
        Assert.NotNull(result.VerifiedPlaybackFilePath);
        Assert.True(File.Exists(result.VerifiedPlaybackFilePath));
        Assert.Equal(new[] { "fallback", "media" }, test.Calls);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("wrong-title")]
    [InlineData("wrong-artist")]
    [InlineData("wrong-duration")]
    [InlineData("live")]
    [InlineData("unsupported-source")]
    [InlineData("private-url")]
    public async Task Rejects_unmatched_or_unsafe_candidates_before_downloading(string problem)
    {
        using var test = new Harness();
        test.Problem = problem;
        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            test.Service.ResolveAsync(test.Track, CancellationToken.None));
        Assert.Equal(new[] { "fallback" }, test.Calls);
        Assert.Equal(0, test.Media.Calls);
    }

    [Fact]
    public async Task Actual_preview_duration_is_rejected_even_when_candidate_metadata_matches()
    {
        using var test = new Harness();
        test.Media.Duration = 30000;
        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            test.Service.ResolveAsync(test.Track, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(test.Root, "*.cache*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Caller_cancellation_propagates_without_trying_media()
    {
        using var test = new Harness();
        using var cancellation = new CancellationTokenSource();
        test.OnResolve = token => { cancellation.Cancel(); token.ThrowIfCancellationRequested(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Service.ResolveAsync(test.Track, cancellation.Token));
        Assert.Equal(new[] { "fallback" }, test.Calls);
    }

    [Fact]
    public async Task Resolver_timeout_is_bounded_and_has_a_safe_error()
    {
        using var test = new Harness();
        test.OnResolve = _ => throw new TaskCanceledException("https://upstream.invalid/secret");
        var error = await Assert.ThrowsAsync<AudioUrlResolutionException>(() =>
            test.Service.ResolveAsync(test.Track, CancellationToken.None));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Equal("resolver_timeout", error.ReasonCode);
    }

    [Fact]
    public async Task Official_playback_success_does_not_query_replacements()
    {
        using var test = new Harness();
        test.OfficialAudio = true;
        var result = await test.Provider.ResolvePlaybackAsync("123", CancellationToken.None);
        Assert.Null(result.VerifiedPlaybackFilePath);
        Assert.Equal(new[] { "official:exhigh" }, test.Calls);
    }

    [Fact]
    public async Task Three_empty_official_levels_then_anonymous_metadata_then_replacement()
    {
        using var test = new Harness();
        var result = await test.Provider.ResolvePlaybackAsync("123", CancellationToken.None);
        Assert.NotNull(result.VerifiedPlaybackFilePath);
        Assert.Equal(new[] { "official:exhigh", "official:higher", "official:standard", "detail", "fallback", "media" },
            test.Calls);
    }

    [Fact]
    public async Task Download_does_not_fall_back_to_playback_replacements()
    {
        using var test = new Harness();
        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            test.Provider.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.Equal(new[] { "download" }, test.Calls);
    }

    [Fact]
    public async Task Disabled_replacement_does_not_fetch_metadata_or_replacements()
    {
        using var test = new Harness();
        test.Settings.PlaybackFallback.Enabled = false;
        await Assert.ThrowsAsync<SourceUnavailableException>(() =>
            test.Provider.ResolvePlaybackAsync("123", CancellationToken.None));
        Assert.Equal(new[] { "official:exhigh", "official:higher", "official:standard" }, test.Calls);
    }

    [Fact]
    public async Task Null_and_empty_artist_candidates_are_safely_rejected()
    {
        using var test = new Harness();
        test.Problem = "null-candidates";
        await Assert.ThrowsAsync<SourceUnavailableException>(() => test.Service.ResolveAsync(test.Track, CancellationToken.None));
        Assert.Equal(new[] { "fallback" }, test.Calls);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task Official_http_failure_can_use_anonymous_replacement(int status)
    {
        using var test = new Harness();
        test.OfficialStatus = (HttpStatusCode)status;
        var result = await test.Provider.ResolvePlaybackAsync("123", CancellationToken.None);
        Assert.NotNull(result.VerifiedPlaybackFilePath);
        Assert.Equal(new[] { "official:exhigh", "detail", "fallback", "media" }, test.Calls);
    }

    private sealed class Harness : IHttpClientFactory, IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "fallback-test-" + Guid.NewGuid().ToString("N"));
        public List<string> Calls { get; } = [];
        public SourceDownloadOptions Settings { get; } = new();
        public Media Media { get; } = new();
        public PlaybackFallbackService Service { get; }
        public NeteaseEnhancedSourceProvider Provider { get; }
        public VerifiedPlaybackCache Cache { get; }
        public string? Problem { get; set; }
        public Action<CancellationToken>? OnResolve { get; set; }
        public bool OfficialAudio { get; set; }
        public HttpStatusCode? OfficialStatus { get; set; }
        public SourceSearchResult Track { get; } = new("netease", "123", "十年", ["陈奕迅"], "黑白灰", 200000,
            [], null, null, null, "standard", false);

        public Harness()
        {
            Directory.CreateDirectory(Root);
            Settings.NeteaseEnhanced.Enabled = true;
            Settings.NeteaseEnhanced.Cookie = "platform-secret";
            Settings.PlaybackFallback.Enabled = true;
            Settings.PlaybackFallback.CacheDirectory = "cache";
            var options = Options.Create(Settings);
            Cache = new VerifiedPlaybackCache(this, Media, options, new Host(Root));
            Service = new(this, options, Cache);
            Provider = new(this, options, playbackFallback: Service);
        }

        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new Handler((request, token) => Respond(name, request, token)));
            if (name == PlaybackFallbackService.HttpClientName)
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "factory-secret");
                client.DefaultRequestHeaders.Add("Cookie", "factory-secret");
            }
            return client;
        }

        private async Task<HttpResponseMessage> Respond(string name, HttpRequestMessage request, CancellationToken token)
        {
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Null(request.Headers.Authorization);
            if (name == PublicAudioHttpTransport.DownloadHttpClientName)
            {
                Calls.Add("media");
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            }
            var body = await request.Content!.ReadAsStringAsync(token);
            if (name == PlaybackFallbackService.HttpClientName)
            {
                Calls.Add("fallback");
                Assert.DoesNotContain("secret", body);
                OnResolve?.Invoke(token);
                if (Problem == "null-candidates")
                    return Json("""{"code":200,"candidates":[null,{"source":"migu","id":"1","title":"十年","artists":[null," "],"durationMs":200000,"albumTitle":"黑白灰","url":"https://media.example/song.mp3"}]}""");
                return Json(JsonSerializer.Serialize(new { code = 200, candidates = new[] { new
                {
                    source = Problem == "unsupported-source" ? "unknown" : "migu", id = "candidate1",
                    title = Problem == "wrong-title" ? "其他歌曲" : Problem == "live" ? "十年 (Live)" : "十年",
                    artists = new[] { Problem == "wrong-artist" ? "其他歌手" : "陈奕迅" },
                    albumTitle = "黑白灰", durationMs = Problem == "wrong-duration" ? 30000 : 200000,
                    url = Problem == "private-url" ? "http://127.0.0.1/audio" : "https://media.example/song.flac",
                    type = "flac", level = "lossless",
                } } }));
            }
            Assert.Equal(NeteaseEnhancedSourceProvider.HttpClientName, name);
            using var document = JsonDocument.Parse(body);
            if (request.RequestUri!.AbsolutePath == "/song/detail")
            {
                Calls.Add("detail");
                Assert.False(document.RootElement.TryGetProperty("cookie", out _));
                return Json("""{"code":200,"songs":[{"id":123,"name":"十年","ar":[{"name":"陈奕迅"}],"al":{"name":"黑白灰"},"dt":200000}]}""");
            }
            Assert.Equal("platform-secret", document.RootElement.GetProperty("cookie").GetString());
            if (request.RequestUri.AbsolutePath == "/song/download/url/v1")
            {
                Calls.Add("download");
                return Json("""{"code":200,"data":{"id":123,"code":-101,"url":null}}""");
            }
            Assert.Equal("/song/url/v1", request.RequestUri.AbsolutePath);
            Assert.Equal("false", document.RootElement.GetProperty("unblock").GetString());
            Calls.Add("official:" + document.RootElement.GetProperty("level").GetString());
            if (OfficialStatus is { } status) return new(status);
            return Json(OfficialAudio
                ? """{"code":200,"data":[{"id":123,"code":200,"url":"https://media.example/official.mp3","type":"mp3","br":320000}]}"""
                : """{"code":200,"data":[{"id":123,"code":-101,"url":null}]}""");
        }

        public void Dispose() { Cache.Dispose(); Directory.Delete(Root, recursive: true); }
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class Media : IMediaTranscoder
    {
        public int Calls { get; private set; }
        public long Duration { get; set; } = 200000;
        public Task<MediaProbe> ProbeAsync(string sourcePath, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new MediaProbe("mp3", "mp3", 192, Duration, "mp3"));
        }
        public Task TranscodeToAacAsync(string sourcePath, string destinationPath, int bitrateKbps, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class Host(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Tests";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
