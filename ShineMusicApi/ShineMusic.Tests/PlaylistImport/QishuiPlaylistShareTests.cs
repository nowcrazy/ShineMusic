using System.Net;
using System.Text.Json;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class QishuiPlaylistShareTests
{
    // 2026-12-06：实测此官方短链落到下方歌单；SSR 标题“经典怀旧女声老歌”，46 项。
    private const string RealShortUrl = "https://qishui.douyin.com/s/im8xQawE/";
    private const string Id = "7520496089171230720";
    private const string LongUrl = "https://music.douyin.com/qishui/share/playlist?playlist_id=" + Id;

    [Theory]
    [InlineData(LongUrl, false)]
    [InlineData("http://music.douyin.com/qishui/share/playlist/?playlist_id=" + Id + "&from=share", false)]
    [InlineData("分享歌单：经典怀旧女声老歌 " + LongUrl + " （来自汽水音乐）", false)]
    [InlineData(RealShortUrl, true)]
    [InlineData("分享歌单：经典怀旧女声老歌 " + RealShortUrl + " (@汽水音乐)", true)]
    [InlineData("[歌单](" + RealShortUrl + ")", true)]
    [InlineData(" " + RealShortUrl + "\u00a0", true)]
    public async Task Long_short_and_share_text_resolve_the_same_playlist(string input, bool shortLink)
    {
        using var factory = new Factory((name, request) =>
        {
            if (name == PlaylistShareLink.HttpClientName) return Redirect(LongUrl + "&sec_sharer_id=example");
            Assert.Equal(QishuiPlaylistParser.HttpClientName, name);
            Assert.Equal(LongUrl, request.RequestUri!.AbsoluteUri);
            return Page();
        });
        var parser = new QishuiPlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        var result = await parser.ParseAsync(input, default);
        Assert.Equal("Test playlist", result.Name);
        Assert.Equal("123", Assert.Single(result.Tracks).SourceTrackId);
        Assert.Equal(shortLink ? 2 : 1, factory.Names.Count);
    }

    [Fact]
    public async Task Album_share_uses_album_id_instead_of_unrelated_playlist_id()
    {
        using var factory = new Factory((name, request) =>
        {
            Assert.Equal(QishuiPlaylistParser.HttpClientName, name);
            Assert.Equal("https://music.douyin.com/qishui/share/album?album_id=456", request.RequestUri!.AbsoluteUri);
            return Page(album: true);
        });
        var result = await new QishuiPlaylistParser(factory).ParseAsync(
            "分享专辑 https://music.douyin.com/qishui/share/album?playlist_id=999&album_id=456", default);
        Assert.Single(result.Tracks);
    }

    [Theory]
    [InlineData("https://music.douyin.com.evil.test/qishui/share/playlist?playlist_id=123")]
    [InlineData("https://qishui.douyin.com.evil.test/s/test/")]
    [InlineData("https://user:pass@qishui.douyin.com/s/test/")]
    [InlineData("https://qishui.douyin.com:444/s/test/")]
    [InlineData("https://qishui.douyin.com/s/")]
    [InlineData("https://music.douyin.com/qishui/share/track?track_id=123")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?album_id=123")]
    [InlineData("https://music.douyin.com/qishui/share/album?playlist_id=123")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?playlist_id=0")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?playlist_id=123abc")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?playlist_id=%2B123")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?playlist_id=%20123")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?playlist_id=123&playlist_id=456")]
    public async Task Invalid_inputs_do_not_make_requests(string input)
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("Unexpected request"));
        var parser = new QishuiPlaylistParser(factory);
        Assert.False(parser.CanHandle(input));
        await Assert.ThrowsAsync<PlaylistParseException>(() => parser.ParseAsync(input, default));
        Assert.Empty(factory.Names);
    }

    [Theory]
    [InlineData("https://evil.test/qishui/share/playlist?playlist_id=123")]
    [InlineData("http://127.0.0.1/qishui/share/playlist?playlist_id=123")]
    [InlineData("https://music.douyin.com/qishui/share/track?track_id=123")]
    [InlineData("https://music.douyin.com/qishui/share/playlist?album_id=123")]
    public async Task Invalid_redirects_never_reach_the_platform_client(string target)
    {
        using var factory = new Factory((name, _) =>
        {
            Assert.Equal(PlaylistShareLink.HttpClientName, name);
            return Redirect(target);
        });
        await Assert.ThrowsAsync<PlaylistParseException>(() => new QishuiPlaylistParser(factory).ParseAsync(RealShortUrl, default));
        Assert.DoesNotContain(QishuiPlaylistParser.HttpClientName, factory.Names);
    }

    [Fact]
    public async Task Partial_embedded_playlist_is_still_rejected()
    {
        using var factory = new Factory((_, _) => Page(count: 2));
        var error = await Assert.ThrowsAsync<PlaylistParseException>(() => new QishuiPlaylistParser(factory).ParseAsync(LongUrl, default));
        Assert.Contains("完整", error.Message);
    }

    private static HttpResponseMessage Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(target);
        return response;
    }

    private static HttpResponseMessage Page(bool album = false, int count = 1)
    {
        var track = new { id = "123", name = "Track", artists = new[] { new { name = "Artist" } }, duration = 120000 };
        object data = album
            ? new { loaderData = new { album_page = new { albumInfo = new { name = "Album", count_tracks = count }, trackList = new[] { track } } } }
            : new { loaderData = new { playlist_page = new { playlistInfo = new { title = "Test playlist", count_tracks = count },
                medias = new[] { new { type = "track", entity = new { track } } } } } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<script>window._ROUTER_DATA = " + JsonSerializer.Serialize(data) + ";</script>")
        };
    }

    private sealed class Factory(Func<string, HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory, IDisposable
    {
        private readonly List<HttpClient> clients = [];
        public List<string> Names { get; } = [];
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new Handler(request => { Names.Add(name); return response(name, request); }));
            clients.Add(client);
            return client;
        }
        public void Dispose() { foreach (var client in clients) client.Dispose(); }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }
}
