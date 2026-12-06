using System.Net;
using System.Text.Json;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class KugouPlaylistShareTests
{
    // 官方公开首页 2026-12-06 提供的真实样例；短链接短码仅为离线传输测试夹具。
    private const string GcidUrl = "https://www.kugou.com/songlist/gcid_3zcmg6dpz17sz033/";
    private const string EncodedUrl = "https://m.kugou.com/plist/list/5iujfa2/";
    private const string ShortUrl = "https://t1.kugou.com/test-playlist";

    [Theory]
    [InlineData("https://www.kugou.com/yy/special/single/9277467.html", "9277467")]
    [InlineData("http://www.kugou.com/yy/special/single/9277467.html", "9277467")]
    [InlineData(EncodedUrl, "5iujfa2")]
    [InlineData("分享歌单：2026店铺播放 " + EncodedUrl + " （@酷狗音乐）", "5iujfa2")]
    [InlineData("[歌单](" + EncodedUrl + ")", "5iujfa2")]
    public async Task Long_links_and_share_text_preserve_canonical_special_id(string input, string encodedId)
    {
        using var factory = new Factory((name, request) =>
        {
            Assert.Equal(KugouSourceProvider.HttpClientName, name);
            Assert.Equal("https", request.RequestUri!.Scheme);
            if (request.RequestUri.AbsolutePath.StartsWith("/plist/", StringComparison.Ordinal))
            {
                Assert.Equal($"/plist/list/{encodedId}/", request.RequestUri.AbsolutePath);
                return Metadata(9277467, 1);
            }
            Assert.Contains("specialid=9277467", request.RequestUri.Query);
            return Songs(1, 1, 1);
        });
        var parser = new KugouPlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        Assert.Single((await parser.ParseAsync(input, default)).Tracks);
        Assert.Equal(2, factory.Requests);
    }

    [Theory]
    [InlineData(GcidUrl)]
    [InlineData("分享歌单：港式R&B " + GcidUrl + " (@酷狗音乐)")]
    [InlineData("https://m.kugou.com/songlist/gcid_3zcmg6dpz17sz033/")]
    public async Task Gcid_uses_official_declared_specialid_and_restores_all_pages(string input)
    {
        using var factory = new Factory((_, request) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.StartsWith("/songlist/", StringComparison.Ordinal))
            {
                Assert.Equal("m.kugou.com", uri.Host);
                // Sanitized fixture of the actual official window.$output shape; extra script is not JSON.
                return Text("<script>window.$output = {\"encode_gic\":\"gcid_3zcmg6dpz17sz033\",\"info\":{\"listinfo\":{\"specialid\":7523662,\"name\":\"港式R&B\",\"count\":101}}};</script><script>window.$output=window.$output||{}</script>");
            }
            if (uri.AbsolutePath.StartsWith("/plist/", StringComparison.Ordinal))
            {
                Assert.Equal("/plist/list/7523662/", uri.AbsolutePath);
                return Metadata(7523662, 101);
            }
            Assert.Contains("specialid=7523662", uri.Query);
            return uri.Query.Contains("page=1&") ? Songs(101, 1, 100) : Songs(101, 101, 1);
        });
        var parser = new KugouPlaylistParser(factory);
        Assert.True(parser.CanHandle(input));
        var result = await parser.ParseAsync(input, default);
        Assert.Equal(101, result.Tracks.Count);
        Assert.Equal("hash-101", result.Tracks[^1].SourceTrackId);
        Assert.Equal(4, factory.Requests);
    }

    [Fact]
    public async Task Short_share_text_is_expanded_on_isolated_client()
    {
        using var factory = new Factory((name, request) =>
        {
            if (name == PlaylistShareLink.HttpClientName)
            {
                Assert.Equal(ShortUrl, request.RequestUri!.AbsoluteUri);
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri(EncodedUrl);
                return response;
            }
            Assert.Equal(KugouSourceProvider.HttpClientName, name);
            return request.RequestUri!.AbsolutePath.StartsWith("/plist/", StringComparison.Ordinal) ? Metadata(9277467, 1) : Songs(1, 1, 1);
        });
        var parser = new KugouPlaylistParser(factory);
        var input = "分享歌单：测试 " + ShortUrl + " (@酷狗音乐)";
        Assert.True(parser.CanHandle(input));
        Assert.Single((await parser.ParseAsync(input, default)).Tracks);
        Assert.Equal(3, factory.Requests);
    }

    [Theory]
    [InlineData("https://www.kugou.com.evil.test/yy/special/single/123.html")]
    [InlineData("https://t1.kugou.com.evil.test/share")]
    [InlineData("https://www.kugou.com@evil.test/yy/special/single/123.html")]
    [InlineData("https://www.kugou.com:444/yy/special/single/123.html")]
    [InlineData("https://www.kugou.com/song/#hash=123")]
    [InlineData("https://m.kugou.com/plist/list/123/extra")]
    public async Task Invalid_urls_are_not_requested(string input)
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("No network expected"));
        var parser = new KugouPlaylistParser(factory);
        Assert.False(parser.CanHandle(input));
        await Assert.ThrowsAsync<PlaylistParseException>(() => parser.ParseAsync(input, default));
        Assert.Equal(0, factory.Requests);
    }

    [Theory]
    [InlineData("<html>not a collection</html>")]
    [InlineData("<script>window.$output = {bad}</script>")]
    [InlineData("<script>window.$output = {\"info\":false};</script>")]
    [InlineData("<script>window.$output = {\"info\":{\"listinfo\":{\"specialid\":0}}};</script>")]
    public async Task Missing_or_invalid_gcid_mapping_never_becomes_specialid(string html)
    {
        using var factory = new Factory((_, _) => Text(html));
        await Assert.ThrowsAsync<PlaylistParseException>(() => new KugouPlaylistParser(factory).ParseAsync(GcidUrl, default));
        Assert.Equal(1, factory.Requests);
    }

    [Fact]
    public async Task Unmapped_collection_id_is_explained_without_requesting_it_as_specialid()
    {
        using var factory = new Factory((_, _) => throw new InvalidOperationException("No network expected"));
        var error = await Assert.ThrowsAsync<PlaylistParseException>(() => new KugouPlaylistParser(factory)
            .ParseAsync("https://www.kugou.com/yy/special/single/collection_3_520032091_161_0.html", default));
        Assert.Contains("collection_", error.Message);
        Assert.Equal(0, factory.Requests);
    }

    [Fact]
    public async Task Gcid_does_not_allow_partial_song_pages()
    {
        using var factory = new Factory((_, request) => request.RequestUri!.AbsolutePath.StartsWith("/songlist/", StringComparison.Ordinal)
            ? Text("<script>window.$output={\"info\":{\"listinfo\":{\"specialid\":7523662}}};</script>")
            : request.RequestUri.AbsolutePath.StartsWith("/plist/", StringComparison.Ordinal) ? Metadata(7523662, 2) : Songs(2, 1, 1));
        var error = await Assert.ThrowsAsync<PlaylistParseException>(() => new KugouPlaylistParser(factory).ParseAsync(GcidUrl, default));
        Assert.Contains("完整", error.Message);
    }

    private static HttpResponseMessage Metadata(int id, int count) => Json(new
    {
        info = new { list = new { specialid = id, specialname = "Playlist", songcount = count } }
    });
    private static HttpResponseMessage Songs(int total, int start, int count) => Json(new
    {
        data = new { total, info = Enumerable.Range(start, count).Select(i => new { hash = "hash-" + i, filename = "Artist - Track " + i, duration = 180 }) }
    });
    private static HttpResponseMessage Json(object value) => Text(JsonSerializer.Serialize(value));
    private static HttpResponseMessage Text(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };
    private sealed class Factory(Func<string, HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory, IDisposable
    {
        private readonly List<HttpClient> clients = [];
        public int Requests { get; private set; }
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new Handler(request => { Requests++; return respond(name, request); }));
            clients.Add(client);
            return client;
        }
        public void Dispose() { foreach (var client in clients) client.Dispose(); }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
