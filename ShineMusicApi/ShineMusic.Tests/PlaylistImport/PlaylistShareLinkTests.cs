using System.Net;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class PlaylistShareLinkTests
{
    [Theory]
    [InlineData("分享歌单：https://y.qq.com/n/ryqq/playlist/123（@QQ音乐）")]
    [InlineData("[歌单](https://y.qq.com/n/ryqq/playlist/123)")]
    [InlineData("\nhttps://y.qq.com/n/ryqq/playlist/123\u00a0")]
    [InlineData("https://evil.test/ignore https://y.qq.com/n/ryqq/playlist/123。")]
    public void Extracts_only_the_supported_url_from_share_text(string text)
    {
        var uri = PlaylistShareLink.Extract(text, u => PlaylistShareLink.IsHost(u, "y.qq.com"));
        Assert.Equal("https://y.qq.com/n/ryqq/playlist/123", uri?.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://y.qq.com.evil.test/playlist?id=1")]
    [InlineData("https://y.qq.com@evil.test/playlist?id=1")]
    [InlineData("https://user:secret@y.qq.com/playlist?id=1")]
    [InlineData("https://y.qq.com:444/playlist?id=1")]
    [InlineData("https://evil.test/?url=https://y.qq.com/playlist?id=1")]
    public void Rejects_spoofed_or_embedded_urls(string text) =>
        Assert.Null(PlaylistShareLink.Extract(text, u => PlaylistShareLink.IsHost(u, "y.qq.com")));

    [Theory]
    [InlineData("?userid=9&id=123", "123")]
    [InlineData("?%69d=123", "123")]
    [InlineData("?id=123&id=456", null)]
    [InlineData("?redirect=https%3A%2F%2Fy.qq.com%2F%3Fid%3D123", null)]
    public void Query_uses_exact_unambiguous_keys(string query, string? expected) =>
        Assert.Equal(expected, PlaylistShareLink.Query(new Uri("https://y.qq.com/" + query), "id"));

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Follows_relative_redirects_and_stops_before_fetching_the_terminal(int status)
    {
        using var factory = new Factory(_ => Redirect("/playlist?id=123", status));
        var uri = await Resolve(factory);
        Assert.Equal("https://y.qq.com/playlist?id=123", uri.AbsoluteUri);
        Assert.Equal(1, factory.Calls);
    }

    [Theory]
    [InlineData("http://127.0.0.1/playlist?id=1")]
    [InlineData("https://y.qq.com.evil.test/playlist?id=1")]
    [InlineData("https://user:secret@y.qq.com/playlist?id=1")]
    [InlineData("https://y.qq.com:444/playlist?id=1")]
    public async Task Checks_every_redirect_before_making_the_next_request(string target)
    {
        using var factory = new Factory(_ => Redirect(target));
        await Assert.ThrowsAsync<PlaylistParseException>(() => Resolve(factory));
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task Stops_redirect_loops()
    {
        using var factory = new Factory(_ => Redirect("/short"));
        await Assert.ThrowsAsync<PlaylistParseException>(() => Resolve(factory));
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task Bounds_redirect_chains()
    {
        var next = 0;
        using var factory = new Factory(_ => Redirect("/hop" + ++next));
        await Assert.ThrowsAsync<PlaylistParseException>(() => Resolve(factory));
        Assert.Equal(5, factory.Calls);
    }

    [Fact]
    public async Task Preserves_caller_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var factory = new Factory(_ => { cancellation.Cancel(); throw new TaskCanceledException(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(factory, cancellation.Token));
    }

    private static Task<Uri> Resolve(Factory factory, CancellationToken token = default) =>
        PlaylistShareLink.ResolveAsync(factory, new Uri("https://y.qq.com/short"),
            u => PlaylistShareLink.IsHost(u, "y.qq.com"), u => u.AbsolutePath == "/playlist", "QQ 音乐", token);

    private static HttpResponseMessage Redirect(string target, int status = 302)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(PlaylistShareLink.HttpClientName, name);
            return new(this, false);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("Authorization"));
            return Task.FromResult(response(request));
        }
    }
}
