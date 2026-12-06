using System.Net;
using System.Text.Json;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class QQMusicPlaylistShareTests
{
    // 2026-12-06 实测：该官方短链经 i.y.qq.com、i2.y.qq.com 跳转至 ryqq_v2 歌单页。
    private const string RealShortUrl = "https://c6.y.qq.com/base/fcgi-bin/u?__=ydKD1qUQ0Sd7";
    private const string Id = "3805603854";

    [Theory]
    [InlineData("https://y.qq.com/n/ryqq/playlist/" + Id)]
    [InlineData("https://y.qq.com/n/ryqq_v2/playlist/" + Id + "?ADTAG=h5_share_playlist")]
    [InlineData("https://y.qq.com/n/yqq/playlist/" + Id + ".html")]
    [InlineData("https://y.qq.com/playlist/detail/" + Id)]
    [InlineData("https://y.qq.com/n/yqq/playsquare.html?playlistid=" + Id)]
    [InlineData("https://i.y.qq.com/n2/m/share/details/taoge.html?ADTAG=pc_v17&id=" + Id)]
    [InlineData("https://i2.y.qq.com/n3/other/pages/details/playlist.html?id=" + Id)]
    [InlineData("http://y.qq.com/n/ryqq/playlist/" + Id)]
    [InlineData("分享歌单：测试歌单 https://i.y.qq.com/n2/m/share/details/taoge.html?ADTAG=pc_v17&amp;id=" + Id + "（来自QQ音乐）")]
    public async Task Long_links_and_share_text_use_the_fixed_playlist_api(string input)
    {
        using var factory = new Factory((name, request) =>
        {
            Assert.Equal(QQMusicPlaylistParser.HttpClientName, name);
            Assert.Equal("c.y.qq.com", request.RequestUri!.Host);
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.Contains("id=" + Id, request.RequestUri.Query);
            return Playlist();
        });
        var parser = new QQMusicPlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        var result = await parser.ParseAsync(input, default);
        Assert.Equal("Test playlist", result.Name);
        Assert.Single(result.Tracks);
        Assert.Single(factory.Requests);
    }

    [Theory]
    [InlineData(RealShortUrl)]
    [InlineData("分享歌单：周杰伦歌曲大全 " + RealShortUrl + " (@QQ音乐)")]
    [InlineData(" " + RealShortUrl + "\u00a0")]
    public async Task Official_short_link_forms_resolve_to_the_same_playlist(string input)
    {
        using var factory = new Factory((name, request) =>
        {
            if (name == QQMusicPlaylistParser.HttpClientName)
            {
                Assert.Contains("id=" + Id, request.RequestUri!.Query);
                return Playlist();
            }
            Assert.Equal("playlist-share", name);
            return Redirect("https://i.y.qq.com/n2/m/share/details/taoge.html?ADTAG=pc_v17&id=" + Id);
        });
        var parser = new QQMusicPlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        Assert.Single((await parser.ParseAsync(input, default)).Tracks);
        Assert.Equal(2, factory.Requests.Count);
    }

    [Fact]
    public async Task Short_link_does_not_use_unrelated_query_id_and_allows_relative_redirects()
    {
        var redirects = 0;
        using var factory = new Factory((name, request) =>
        {
            if (name == QQMusicPlaylistParser.HttpClientName)
            {
                Assert.Contains("id=" + Id, request.RequestUri!.Query);
                return Playlist();
            }
            return Redirect(++redirects == 1 ? "/base/fcgi-bin/u?__=next" : "https://y.qq.com/n/ryqq_v2/playlist/" + Id);
        });
        Assert.Single((await new QQMusicPlaylistParser(factory).ParseAsync(RealShortUrl + "&id=123", default)).Tracks);
        Assert.Equal(2, redirects);
    }

    [Theory]
    [InlineData("https://y.qq.com.evil.test/n/ryqq/playlist/123")]
    [InlineData("https://y.qq.com@evil.test/n/ryqq/playlist/123")]
    [InlineData("https://c6.y.qq.com.evil.test/base/fcgi-bin/u?__=abc")]
    [InlineData("https://user:password@c6.y.qq.com/base/fcgi-bin/u?__=abc")]
    [InlineData("https://c6.y.qq.com:444/base/fcgi-bin/u?__=abc")]
    [InlineData("https://y.qq.com/n/ryqq/songDetail/123?id=456")]
    [InlineData("https://y.qq.com/n/ryqq/albumDetail/123?id=456")]
    [InlineData("https://y.qq.com/n/ryqq/profile/123?id=456")]
    [InlineData("https://y.qq.com/n/yqq/playsquare.html?playlistid=123oops")]
    [InlineData("https://y.qq.com/n/ryqq/playlist/0")]
    public async Task Invalid_or_non_playlist_links_never_make_requests(string input)
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("Unexpected request"));
        var parser = new QQMusicPlaylistParser(factory);
        Assert.False(parser.CanHandle(input));
        await Assert.ThrowsAsync<PlaylistParseException>(() => parser.ParseAsync(input, default));
        Assert.Empty(factory.Requests);
    }

    [Theory]
    [InlineData("https://evil.test/n/ryqq/playlist/123")]
    [InlineData("http://127.0.0.1/playlist/123")]
    [InlineData("https://y.qq.com/n/ryqq/songDetail/123")]
    public async Task Short_links_cannot_escape_the_platform_or_target_a_song(string target)
    {
        using var factory = new Factory((_, _) => Redirect(target));
        await Assert.ThrowsAsync<PlaylistParseException>(() => new QQMusicPlaylistParser(factory).ParseAsync(RealShortUrl, default));
        // A valid QQ song page can be visited but must never be used as a playlist API ID.
        Assert.DoesNotContain(factory.Requests, request => request.Name == QQMusicPlaylistParser.HttpClientName);
    }

    private static HttpResponseMessage Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Playlist() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { cdlist = new[] { new
        {
            dissname = "Test playlist", songnum = 1, cur_song_num = 1,
            songlist = new[] { new { songname = "Track", songmid = "mid1", singer = new[] { new { name = "Artist" } } } }
        } } }))
    };

    private sealed class Factory(Func<string, HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory, IDisposable
    {
        public List<(string Name, string Url)> Requests { get; } = [];
        private readonly List<HttpClient> clients = [];
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new Handler(request =>
            {
                Requests.Add((name, request.RequestUri!.AbsoluteUri));
                return respond(name, request);
            }));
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
