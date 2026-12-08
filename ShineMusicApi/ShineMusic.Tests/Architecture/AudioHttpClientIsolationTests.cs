using Microsoft.Extensions.DependencyInjection;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Options;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Architecture;

public sealed class AudioHttpClientIsolationTests
{
    [Theory]
    [InlineData(HttpAudioUrlResolver.HttpClientName, false)]
    [InlineData(HttpAudioUrlResolver.DownloadHttpClientName, true)]
    [InlineData(NeteasePlaylistParser.ShareHttpClientName, false)]
    [InlineData(PlaylistShareLink.HttpClientName, false)]
    public void Audio_clients_use_the_public_transport_without_platform_credentials(string name, bool allowRedirect)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<SourceDownloadOptions>(_ => { });
        services.AddShineMusicMetadataModule();
        services.AddShineMusicMediaModule();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var metadata = factory.CreateClient("netease");
        Assert.False(metadata.DefaultRequestHeaders.Contains("Cookie"));
        Assert.False(metadata.DefaultRequestHeaders.Contains("Authorization"));
        using var client = factory.CreateClient(name);
        Assert.False(client.DefaultRequestHeaders.Contains("Cookie"));
        Assert.False(client.DefaultRequestHeaders.Contains("Authorization"));

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;
        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(transport.UseCookies);
        Assert.False(transport.UseProxy);
        Assert.Equal(allowRedirect, transport.AllowAutoRedirect);
        Assert.NotNull(transport.ConnectCallback);
    }
}
