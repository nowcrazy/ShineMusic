using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class BodianSourceProviderTests
{
    private const string SafeMessage = "Bodian 音源暂不可用。";

    [Fact]
    public async Task Disabled_by_default_and_all_operations_avoid_http()
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("HTTP must not run"));
        using var provider = new BodianSourceProvider(factory, Options.Create(new BodianSourceOptions()));
        Assert.Equal("bodian", provider.Provider);
        Assert.False(provider.IsEnabled);
        Assert.NotNull(provider.DisabledReason);
        await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.SearchAsync("query", 5, CancellationToken.None));
        await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.GetTrackAsync("123", CancellationToken.None));
        await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.False(await provider.CanDownloadAsync("123", CancellationToken.None));
        Assert.Empty(factory.Names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Comprehensive_search_preserves_platform_identity_regardless_of_content_order(bool musicFirst)
    {
        const string music = """
            {"musicpage":{"abslist":[
              {"MUSICRID":"MUSIC_123","SONGNAME":"<em>Real</em> title","ARTIST":" First &amp; Second && Third ","ALBUM":"Real album","DURATION":"201"},
              {"MUSICRID":"MUSIC_124","SONGNAME":"Minimal"},
              {"MUSICRID":"MUSIC_125","SONGNAME":"Missing optional","ARTIST":null,"DURATION":"overflow"},
              {"MUSICRID":"MUSIC_not-a-number","SONGNAME":"Invalid"},
              {"MUSICRID":"MUSIC_126"},
              {"MUSICRID":"123","SONGNAME":"Missing prefix"},null
            ]}}
            """;
        using var factory = new Factory((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("search.kuwo.cn", request.RequestUri!.Host);
            Assert.Contains("stype=comprehensive", request.RequestUri.Query, StringComparison.Ordinal);
            Assert.Contains("searchapi=6", request.RequestUri.Query, StringComparison.Ordinal);
            Assert.Contains("show_copyright_off=1", request.RequestUri.Query, StringComparison.Ordinal);
            Assert.Contains("all=User%20query", request.RequestUri.Query, StringComparison.Ordinal);
            return Task.FromResult(Json("{\"content\":[" + (musicFirst ? music + ",{}" : "{},null,{} ," + music) + "]}"));
        });
        using var provider = Enabled(factory);
        var tracks = await provider.SearchAsync("User - query", 10, CancellationToken.None);
        Assert.Equal(3, tracks.Length);
        var track = tracks[0];
        Assert.Equal("bodian", track.Provider);
        Assert.Equal("123", track.ProviderTrackId);
        Assert.Equal("Real title", track.Title);
        Assert.Equal(new[] { "First", "Second", "Third" }, track.Artists);
        Assert.Equal("Real album", track.AlbumTitle);
        Assert.Equal(201000L, track.DurationMs);
        Assert.Equal("unknown", track.Quality);
        Assert.False(track.IsLosslessAvailable);
        Assert.Empty(tracks[1].Artists);
        Assert.Null(tracks[1].AlbumTitle);
        Assert.Null(tracks[1].DurationMs);
        Assert.Null(tracks[2].DurationMs);
        Assert.Equal("bodian", Assert.Single(factory.Names));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"content\":[]}")]
    [InlineData("{\"content\":[{\"musicpage\":null},{\"musicpage\":{\"abslist\":{}}}]}")]
    public async Task Search_handles_missing_musicpage(string json)
    {
        using var factory = new Factory((_, _) => Task.FromResult(Json(json)));
        using var provider = Enabled(factory);
        Assert.Empty(await provider.SearchAsync("anything", 5, CancellationToken.None));
    }

    [Fact]
    public async Task Detail_uses_independent_wapi_request_and_real_metadata()
    {
        using var factory = new Factory((request, _) =>
        {
            Assert.Equal("wapi.kuwo.cn", request.RequestUri!.Host);
            Assert.Equal("/api/www/music/musicInfo", request.RequestUri.AbsolutePath);
            Assert.Equal("?mid=123", request.RequestUri.Query);
            return Task.FromResult(Json("""{"code":200,"data":{"rid":123,"name":"Detail title","artist":"One&Two","album":"Detail album","duration":202}}"""));
        });
        using var provider = Enabled(factory);
        var track = await provider.GetTrackAsync("MUSIC_123", CancellationToken.None);
        Assert.NotNull(track);
        Assert.Equal("123", track.ProviderTrackId);
        Assert.Equal("Detail title", track.Title);
        Assert.Equal(new[] { "One", "Two" }, track.Artists);
        Assert.Equal("Detail album", track.AlbumTitle);
        Assert.Equal(202000L, track.DurationMs);
        Assert.Single(factory.Names);
    }

    [Theory]
    [InlineData("123&mid=456")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("MUSIC_-1")]
    [InlineData("MUSIC_１２３")]
    [InlineData("0")]
    [InlineData("")]
    public async Task Invalid_ids_never_reach_http(string id)
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("Invalid ID reached HTTP"));
        using var provider = Enabled(factory);
        Assert.Equal(SafeMessage, (await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.GetTrackAsync(id, CancellationToken.None))).Message);
        await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.ResolveDownloadAsync(id, CancellationToken.None));
        Assert.False(await provider.CanDownloadAsync(id, CancellationToken.None));
        Assert.Empty(factory.Names);
    }

    [Theory]
    [InlineData("{\"code\":200,\"data\":{\"rid\":456,\"name\":\"Wrong track\"}}")]
    [InlineData("{\"code\":200,\"data\":{\"rid\":123}}")]
    [InlineData("{\"code\":404,\"data\":null}")]
    public async Task Missing_or_mismatched_detail_is_not_replaced_by_search_cache(string detail)
    {
        var calls = 0;
        using var factory = new Factory((_, _) => Task.FromResult(Json(++calls == 1
            ? """{"content":[{"musicpage":{"abslist":[{"MUSICRID":"MUSIC_123","SONGNAME":"Cached title"}]}}]}"""
            : detail)));
        using var provider = Enabled(factory);
        Assert.Single(await provider.SearchAsync("query", 1, CancellationToken.None));
        Assert.Null(await provider.GetTrackAsync("123", CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Resolve_obeys_advert_then_signed_320kmp3_protocol_and_keeps_unknown_bitrate()
    {
        var calls = 0;
        string? deviceId = null;
        using var factory = new Factory(async (request, token) =>
        {
            calls++;
            Assert.Equal("bd-api.kuwo.cn", request.RequestUri!.Host);
            Assert.Equal("Dart/2.19 (dart:io)", request.Headers.UserAgent.ToString());
            Assert.Equal("ar", Assert.Single(request.Headers.GetValues("plat")));
            Assert.Equal("aliopen", Assert.Single(request.Headers.GetValues("channel")));
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("Authorization"));
            if (calls == 1)
            {
                deviceId = Assert.Single(request.Headers.GetValues("devid"));
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/api/service/advert/watch", request.RequestUri.AbsolutePath);
                Assert.Contains("uid=-1&token=", request.RequestUri.Query, StringComparison.Ordinal);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal(5, body.RootElement.GetProperty("type").GetInt32());
                Assert.Equal(5, body.RootElement.GetProperty("subType").GetInt32());
                Assert.Equal(0, body.RootElement.GetProperty("musicId").GetInt32());
                Assert.Equal(string.Empty, body.RootElement.GetProperty("adToken").GetString());
                return Json("{\"code\":200}");
            }
            Assert.Equal(2, calls);
            Assert.Equal(deviceId, Assert.Single(request.Headers.GetValues("devid")));
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/play/music/v2/audioUrl", request.RequestUri.AbsolutePath);
            Assert.Contains("br=320kmp3&musicId=123&timestamp=", request.RequestUri.Query, StringComparison.Ordinal);
            var unsigned = request.RequestUri.Query[1..].Split("&sign=", StringSplitOptions.None)[0];
            var timestamp = unsigned.Split("timestamp=", StringSplitOptions.None)[1];
            Assert.InRange(long.Parse(timestamp, CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
            var characters = unsigned.Where(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9').ToArray();
            Array.Sort(characters);
#pragma warning disable CA5351
            var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("kuwotest" + new string(characters) + request.RequestUri.AbsolutePath))).ToLowerInvariant();
#pragma warning restore CA5351
            Assert.EndsWith("&sign=" + digest, request.RequestUri.Query, StringComparison.Ordinal);
            return Json("""{"code":200,"data":{"audioUrl":"http://media.example/song.mp3?signature=secret"}}""");
        });
        using var provider = Enabled(factory);
        var result = await provider.ResolveDownloadAsync("MUSIC_123", CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.True(result.UseIsolatedDownloadClient);
        Assert.Equal("mp3", result.Container);
        Assert.False(result.IsLossless);
        Assert.Null(result.BitrateKbps);
        Assert.Equal("unknown", result.Quality);
        Assert.Equal("bodian:123:mp3:unknown", result.ResolverId);
        Assert.Equal(result.ResolverId, result.ResourceId);
        Assert.Null(result.RequestHeaders);
        Assert.True(await provider.CanDownloadAsync("123", CancellationToken.None));
        Assert.Equal(2, calls);
        Assert.All(factory.Names, name => Assert.Equal("bodian", name));
    }

    [Theory]
    [InlineData("\"bitrate\":128000", 128, "standard")]
    [InlineData("\"bitrate\":320", 320, "high")]
    [InlineData("\"bitrateKbps\":256", 256, "high")]
    public async Task Only_response_declared_bitrate_sets_quality_and_stable_identity(string field, int bitrate, string quality)
    {
        var calls = 0;
        using var factory = new Factory((_, _) => Task.FromResult(Json(++calls % 2 == 1 ? "{\"code\":200}" :
            "{\"code\":200,\"data\":{\"audioUrl\":\"https://media.example/song.mp3?token=" + calls + "\"," + field + "}}")));
        using var provider = Enabled(factory);
        var first = await provider.ResolveDownloadAsync("123", CancellationToken.None);
        var second = await provider.ResolveDownloadAsync("123", CancellationToken.None);
        Assert.Equal(bitrate, first.BitrateKbps);
        Assert.Equal(quality, first.Quality);
        Assert.Equal("bodian:123:mp3:" + bitrate.ToString(CultureInfo.InvariantCulture) + "kbps", first.ResourceId);
        Assert.Equal(first.ResourceId, second.ResourceId);
        Assert.Equal(first.ResolverId, second.ResolverId);
        Assert.NotEqual(first.DownloadUrl, second.DownloadUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://127.0.0.1/a.mp3")]
    [InlineData("http://10.0.0.1/a.mp3")]
    [InlineData("http://169.254.169.254/latest")]
    [InlineData("http://[::1]/a.mp3")]
    [InlineData("http://[::ffff:127.0.0.1]/a.mp3")]
    [InlineData("http://2130706433/a.mp3")]
    [InlineData("http://music.internal/a.mp3")]
    [InlineData("http://localhost/a.mp3")]
    [InlineData("http://user:secret@media.example/a.mp3")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://media.example:22/a.mp3")]
    [InlineData("https://media.example/a.mp3#secret")]
    [InlineData("https://media.example/a.flac")]
    [InlineData("https://media.example/a.m3u8")]
    public async Task Empty_private_or_malicious_audio_addresses_are_rejected(string url)
    {
        var calls = 0;
        using var factory = new Factory((_, _) => Task.FromResult(Json(++calls == 1 ? "{\"code\":200}" :
            JsonSerializer.Serialize(new { code = 200, data = new { audioUrl = url } }))));
        using var provider = Enabled(factory);
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.Equal(SafeMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(1, "", 200)]
    [InlineData(1, "{\"code\":403,\"secret\":\"private response\"}", 200)]
    [InlineData(1, "private response", 503)]
    [InlineData(2, "{\"code\":200,\"data\":{}}", 200)]
    [InlineData(2, "{\"code\":500,\"secret\":\"private response\"}", 200)]
    [InlineData(2, "", 200)]
    [InlineData(2, "<html>private response</html>", 200)]
    [InlineData(2, "private response", 502)]
    [InlineData(2, "private response", 302)]
    public async Task Protocol_or_http_failure_returns_only_safe_error(int failureStep, string body, int status)
    {
        var calls = 0;
        using var factory = new Factory((_, _) =>
        {
            if (++calls != failureStep) return Task.FromResult(Json("{\"code\":200}"));
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        });
        using var provider = Enabled(factory);
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.Equal(SafeMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(failureStep, calls);
    }

    [Fact]
    public async Task Transport_exception_does_not_expose_signed_url_or_credentials()
    {
        using var factory = new Factory((_, _) => throw new HttpRequestException("http://secret/?sign=credential"));
        using var provider = Enabled(factory);
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.ResolveDownloadAsync("123", CancellationToken.None));
        Assert.Equal(SafeMessage, error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task Caller_cancellation_is_preserved_before_and_during_http()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new Factory(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        });
        using var provider = Enabled(factory);
        var task = provider.ResolveDownloadAsync("123", cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SearchAsync("query", 1, cancellation.Token));
        Assert.Single(factory.Names);
    }

    [Fact]
    public async Task Internal_timeout_is_bounded_and_sanitized()
    {
        using var factory = new Factory(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        });
        using var provider = Enabled(factory, new BodianSourceOptions { Enabled = true, TimeoutSeconds = -1 });
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.SearchAsync("query", 1, CancellationToken.None));
        Assert.Equal(SafeMessage, error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_protocol_response_is_rejected_with_or_without_content_length(bool unknownLength)
    {
        using var factory = new Factory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = unknownLength ? new UnknownLengthContent(new string('x', 6000)) : new StringContent(new string('x', 6000))
        }));
        using var provider = Enabled(factory, new BodianSourceOptions { Enabled = true, MaxResponseBytes = 1 });
        var error = await Assert.ThrowsAsync<SourceUnavailableException>(() => provider.SearchAsync("query", 1, CancellationToken.None));
        Assert.Equal(SafeMessage, error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task Requests_are_serialized_and_rate_interval_has_a_lower_bound()
    {
        var starts = new List<long>();
        using var factory = new Factory((_, _) =>
        {
            starts.Add(Stopwatch.GetTimestamp());
            return Task.FromResult(Json("{\"content\":[]}"));
        });
        using var provider = Enabled(factory, new BodianSourceOptions { Enabled = true, MinRequestIntervalMilliseconds = -1 });
        await Task.WhenAll(provider.SearchAsync("one", 1, CancellationToken.None), provider.SearchAsync("two", 1, CancellationToken.None));
        Assert.Equal(2, starts.Count);
        Assert.True(Stopwatch.GetElapsedTime(starts[0], starts[1]).TotalMilliseconds >= 90);
    }

    private static BodianSourceProvider Enabled(Factory factory, BodianSourceOptions? options = null) =>
        new(factory, Options.Create(options ?? new BodianSourceOptions { Enabled = true, MinRequestIntervalMilliseconds = 100 }));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : IHttpClientFactory, IDisposable
    {
        private readonly Handler _handler = new(respond);
        public List<string> Names { get; } = [];
        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(_handler, disposeHandler: false);
        }
        public void Dispose() => _handler.Dispose();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class UnknownLengthContent(string body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(body)).AsTask();
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
