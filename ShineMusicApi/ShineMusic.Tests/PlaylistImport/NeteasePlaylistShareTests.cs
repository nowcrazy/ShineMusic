using System.Net;
using System.Text.Json;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class NeteasePlaylistShareTests
{
    private const string LongUrl = "https://music.163.com/m/playlist?app_version=9.6.32&id=13806256752&userid=390378168&dlt=0846&creatorId=12697137396";
    private const string ShortUrl = "https://163cn.tv/bmCRFfs7";

    [Theory]
    [InlineData(LongUrl, 0)]
    [InlineData("分享歌单: 强节奏BGM｜鼓点炸裂 电子律动，带感100% " + ShortUrl + " (@网易云音乐)", 1)]
    [InlineData(" " + ShortUrl + "\u00a0", 1)]
    [InlineData("分享歌单：" + ShortUrl + "（@网易云音乐）", 1)]
    [InlineData("[歌单](" + ShortUrl + ")", 1)]
    [InlineData("https://music.163.com/#/playlist?id=13806256752", 0)]
    [InlineData("https://music.163.com/playlist/13806256752", 0)]
    [InlineData("http://music.163.com/playlist?id=13806256752", 0)]
    [InlineData("https://music.163.com/playlist?x=1&amp;id=13806256752", 0)]
    public async Task Share_forms_resolve_the_same_playlist(string input, int shareRequests)
    {
        using var factory = new Factory((name, request) =>
        {
            if (name == NeteasePlaylistParser.ShareHttpClientName)
            {
                Assert.Equal(ShortUrl, request.RequestUri!.AbsoluteUri);
                return Redirect(LongUrl);
            }
            Assert.Equal(NeteasePlaylistParser.HttpClientName, name);
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Contains("id=13806256752", request.RequestUri!.Query);
            return PlaylistResponse(request);
        });
        var parser = new NeteasePlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        var result = await parser.ParseAsync(input, default);
        Assert.Equal("Test playlist", result.Name);
        Assert.Equal("1", Assert.Single(result.Tracks).SourceTrackId);
        Assert.Equal(shareRequests, factory.Names.Count(n => n == NeteasePlaylistParser.ShareHttpClientName));
    }

    [Theory]
    [InlineData("https://music.163.com.evil.test/playlist?id=1")]
    [InlineData("https://163cn.tv.evil.test/bmCRFfs7")]
    [InlineData("https://music.163.com@evil.test/playlist?id=1")]
    [InlineData("https://evil.test/?url=https%3A%2F%2Fmusic.163.com%2Fplaylist%3Fid%3D1")]
    [InlineData("https://163cn.tv:444/bmCRFfs7")]
    [InlineData("https://user:password@163cn.tv/bmCRFfs7")]
    [InlineData("https://music.163.com/song?id=1")]
    [InlineData("https://music.163.com/playlist?id=0")]
    [InlineData("https://music.163.com/playlist?id=1abc")]
    public async Task Unsupported_inputs_do_not_make_requests(string input)
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("Unexpected request"));
        var parser = new NeteasePlaylistParser(factory);
        Assert.False(parser.CanHandle(input));
        await Assert.ThrowsAsync<PlaylistParseException>(() => parser.ParseAsync(input, default));
        Assert.Empty(factory.Names);
    }

    [Theory]
    [InlineData("https://evil.test/playlist?id=1")]
    [InlineData("http://127.0.0.1/playlist?id=1")]
    [InlineData("https://music.163.com.evil.test/playlist?id=1")]
    [InlineData("https://music.163.com:444/playlist?id=1")]
    [InlineData("http://music.163.com/playlist?id=1")]
    [InlineData("https://music.163.com/song?id=1")]
    [InlineData("https://163cn.tv/bmCRFfs7")]
    public async Task Invalid_redirects_and_loops_stop_before_following(string target)
    {
        using var factory = new Factory((_, _) => Redirect(target));
        await Assert.ThrowsAsync<PlaylistParseException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default));
        Assert.Single(factory.Names);
    }

    [Fact]
    public async Task Relative_short_redirect_is_followed_without_using_its_query_as_playlist_id()
    {
        var calls = 0;
        using var factory = new Factory((name, request) =>
        {
            if (name != NeteasePlaylistParser.ShareHttpClientName) return PlaylistResponse(request);
            calls++;
            return Redirect(calls == 1 ? "/second?id=999" : LongUrl);
        });
        var result = await new NeteasePlaylistParser(factory).ParseAsync(ShortUrl + "?id=123", default);
        Assert.Single(result.Tracks);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Endless_redirect_chain_is_bounded()
    {
        var calls = 0;
        using var factory = new Factory((_, _) => Redirect("/hop" + ++calls));
        await Assert.ThrowsAsync<PlaylistParseException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default));
        Assert.Equal(5, calls);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Standard_redirect_statuses_are_supported(int status)
    {
        using var factory = new Factory((name, request) =>
        {
            if (name != NeteasePlaylistParser.ShareHttpClientName) return PlaylistResponse(request);
            var response = Redirect(LongUrl);
            response.StatusCode = (HttpStatusCode)status;
            return response;
        });
        Assert.Single((await new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default)).Tracks);
    }

    [Fact]
    public async Task Each_redirect_target_is_checked()
    {
        var calls = 0;
        using var factory = new Factory((_, _) => Redirect(++calls == 1 ? "/second" : "https://evil.test/playlist?id=1"));
        await Assert.ThrowsAsync<PlaylistParseException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Transport_timeout_has_a_readable_error()
    {
        using var factory = new Factory((_, _) => throw new TaskCanceledException());
        var error = await Assert.ThrowsAsync<PlaylistParseException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default));
        Assert.Contains("超时", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task Missing_redirect_has_a_readable_error(HttpStatusCode status)
    {
        using var factory = new Factory((_, _) => new HttpResponseMessage(status));
        var error = await Assert.ThrowsAsync<PlaylistParseException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default));
        Assert.Contains("跳转", error.Message);
        Assert.Single(factory.Names);
    }

    [Fact]
    public async Task Network_failure_has_a_readable_error()
    {
        using var factory = new Factory((_, _) => throw new HttpRequestException());
        var error = await Assert.ThrowsAsync<PlaylistParseException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, default));
        Assert.Contains("无法展开", error.Message);
    }

    [Fact]
    public async Task Caller_cancellation_is_preserved()
    {
        using var cancellation = new CancellationTokenSource();
        using var factory = new Factory((_, _) => { cancellation.Cancel(); throw new TaskCanceledException(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new NeteasePlaylistParser(factory).ParseAsync(ShortUrl, cancellation.Token));
        Assert.Single(factory.Names);
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage PlaylistResponse(HttpRequestMessage request) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(request.RequestUri!.AbsolutePath == "/playlist" ? "{}" : JsonSerializer.Serialize(new
        {
            playlist = new { name = "Test playlist", trackCount = 1, trackIds = new[] { new { id = 1 } },
                tracks = new[] { new { id = 1, name = "Track", ar = new[] { new { name = "Artist" } } } } }
        }))
    };

    private sealed class Factory(Func<string, HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory, IDisposable
    {
        public List<string> Names { get; } = [];
        private readonly List<HttpClient> clients = [];
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new Handler(request => { Names.Add(name); return respond(name, request); }));
            clients.Add(client);
            return client;
        }
        public void Dispose() { foreach (var client in clients) client.Dispose(); }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
