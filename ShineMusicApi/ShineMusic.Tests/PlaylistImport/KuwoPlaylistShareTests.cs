using System.Net;
using System.Text.Json;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class KuwoPlaylistShareTests
{
    // 2026-12-06：官网真实歌单；移动端 h5app 地址跳到同 ID 的 playlist_detail 页面。
    private const string Id = "2648040171";

    [Theory]
    [InlineData("https://www.kuwo.cn/playlist_detail/" + Id)]
    [InlineData("https://kuwo.cn/playlist/" + Id)]
    [InlineData("https://m.kuwo.cn/h5app/playlist/" + Id)]
    [InlineData("http://www.kuwo.cn/playlist_detail/" + Id + "/?from=share")]
    [InlineData("分享歌单：马拉松必备！中文跑步歌单 https://m.kuwo.cn/h5app/playlist/" + Id + " （来自酷我音乐）")]
    [InlineData("[歌单](https://www.kuwo.cn/playlist_detail/" + Id + ")")]
    [InlineData(" https://www.kuwo.cn/playlist_detail/" + Id + "\u00a0")]
    public async Task Website_mobile_and_share_text_use_the_same_playlist(string input)
    {
        using var factory = new Factory((name, request) =>
        {
            Assert.Equal(KuwoSourceProvider.HttpClientName, name);
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("www.kuwo.cn", request.RequestUri.Host);
            if (request.RequestUri.AbsolutePath.StartsWith("/playlist_detail/", StringComparison.Ordinal))
            {
                Assert.Equal("/playlist_detail/" + Id, request.RequestUri.AbsolutePath);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html></html>") };
                response.Headers.TryAddWithoutValidation("Set-Cookie", "Hm_Iuvt_cdb524f42f23cer9b268564v7y735ewrq2324=anonymous-test; Path=/");
                return response;
            }
            Assert.Contains("pid=" + Id, request.RequestUri.Query);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = 200,
                    data = new { total = 1, name = "Test playlist", musicList = new[] { new { rid = 123, name = "Track", artist = "Artist", duration = 120 } } } }))
            };
        });
        var parser = new KuwoPlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        var result = await parser.ParseAsync(input, default);
        Assert.Equal("Test playlist", result.Name);
        Assert.Equal("MUSIC_123", Assert.Single(result.Tracks).SourceTrackId);
        Assert.Equal(2, factory.Calls);
    }

    [Theory]
    [InlineData("https://www.kuwo.cn.evil.test/playlist_detail/123")]
    [InlineData("https://evil.test/?url=https%3A%2F%2Fwww.kuwo.cn%2Fplaylist_detail%2F123")]
    [InlineData("https://www.kuwo.cn@evil.test/playlist_detail/123")]
    [InlineData("https://user:pass@www.kuwo.cn/playlist_detail/123")]
    [InlineData("https://www.kuwo.cn:444/playlist_detail/123")]
    [InlineData("https://www.kuwo.cn/play_detail/123")]
    [InlineData("https://www.kuwo.cn/playlist_detail/123abc")]
    [InlineData("https://www.kuwo.cn/playlist_detail/0")]
    public async Task Invalid_or_non_playlist_links_are_not_fetched(string input)
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("Unexpected request"));
        var parser = new KuwoPlaylistParser(factory);
        Assert.False(parser.CanHandle(input));
        await Assert.ThrowsAsync<PlaylistParseException>(() => parser.ParseAsync(input, default));
        Assert.Equal(0, factory.Calls);
    }

    private sealed class Factory(Func<string, HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory, IDisposable
    {
        private readonly List<HttpClient> clients = [];
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new Handler(request => { Calls++; return response(name, request); }));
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
