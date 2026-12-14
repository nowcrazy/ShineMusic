using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class RemovedSourceCompositionTests
{
    private static readonly string[] ExpectedRoles = ["netease", "netease-search", "netease-metadata"];

    [Theory]
    [InlineData("netease")]
    [InlineData("migu")]
    [InlineData("kuwo")]
    [InlineData("kugou")]
    [InlineData("qq")]
    [InlineData("qishui")]
    [InlineData("qianqian")]
    [InlineData("audius")]
    [InlineData("jamendo")]
    [InlineData("bilibili")]
    [InlineData("ytmusic")]
    [InlineData("bodian")]
    public void Old_configuration_cannot_reintroduce_a_removed_source(string name)
    {
        using var services = Build(name);
        var source = Assert.IsType<NeteaseEnhancedSourceProvider>(Assert.Single(services.GetServices<IMusicSourceProvider>()));
        Assert.Equal("netease", source.Provider);
        Assert.False(source.IsEnabled);
        Assert.False(services.GetRequiredService<IOptions<SourceDownloadOptions>>().Value.NeteaseEnhanced.Enabled);
        var providers = services.GetServices<IMusicProvider>().ToArray();
        Assert.Equal(ExpectedRoles, providers.Select(provider => provider.ProviderName));
        Assert.All(providers, provider => Assert.False(provider.IsConfigEnabled));
        var registry = services.GetRequiredService<ProviderRegistry>();
        var descriptors = registry.List();
        Assert.Equal(ExpectedRoles, descriptors.Select(descriptor => descriptor.ProviderName));
        Assert.All(descriptors, descriptor =>
        {
            Assert.False(descriptor.ConfigEnabled);
            Assert.Null(registry.Find(descriptor.ProviderName));
        });
        Assert.Null(registry.Find(name));
        Assert.Empty(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search));
        Assert.Empty(registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata));
        Assert.Empty(registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Resolve));
        Assert.False(services.GetRequiredService<ProviderAccessService>().IsDownloadConfigured(name));
        Assert.False(services.GetRequiredService<ProviderAccessService>().IsDownloadConfigured("netease"));
        Assert.Empty(ProviderMetadataCatalog.ProviderNames);
        var listed = new SourceProvidersController().List(registry);
        Assert.Equal(ExpectedRoles, listed.Select(item => item.Provider));
        Assert.All(listed, item =>
        {
            Assert.False(item.Enabled);
            Assert.False(item.Metadata.Enabled);
            Assert.False(item.Search.Enabled);
            Assert.False(item.Download.Enabled);
            Assert.Empty(item.MetadataFields);
        });
        Assert.Equal(0, services.GetRequiredService<NoNetworkHttpFactory>().RequestCount);
    }

    [Fact]
    public async Task Disabled_production_registry_supports_empty_search_and_rejects_metadata_without_network()
    {
        using var services = Build("netease");
        var registry = services.GetRequiredService<ProviderRegistry>();
        var access = services.GetRequiredService<ProviderAccessService>();
        var search = services.GetRequiredService<ISearchAggregator>();
        var controller = new SourceDownloadController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var result = await controller.Search("测试", "all", 20, "title", search,
            services.GetRequiredService<IOptions<SourceDownloadOptions>>(), access, default);
        var response = Assert.IsType<SourceSearchResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Empty(response.Results);
        Assert.Empty(response.ProviderErrors);
        var metadata = new SourceProvidersController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var unavailable = await metadata.GetMetadata("netease", "123", registry, access, default);
        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(unavailable).StatusCode);
        var disabled = await metadata.GetMetadata("netease-metadata", "123", registry, access, default);
        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(disabled).StatusCode);
        Assert.Equal(0, services.GetRequiredService<NoNetworkHttpFactory>().RequestCount);
    }

    private static ServiceProvider Build(string name)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"SourceDownload:{name}:Enabled"] = "true",
            [$"SourceDownload:ProviderFramework:Providers:{name}:Enabled"] = "true",
            [$"SourceDownload:ProviderFramework:Providers:{name}:MetadataEnabled"] = "true",
            [$"SourceDownload:ProviderFramework:Providers:{name}:SearchEnabled"] = "true",
            [$"SourceDownload:ProviderFramework:Providers:{name}:DownloadEnabled"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new Acceptance.TestEnvironment { ContentRootPath = AppContext.BaseDirectory });
        services.Configure<SourceDownloadOptions>(configuration.GetSection(SourceDownloadOptions.SectionName));
        services.AddShineMusicInfrastructurePorts();
        services.AddShineMusicMediaModule();
        services.AddSingleton<NoNetworkHttpFactory>();
        services.AddSingleton<IHttpClientFactory>(provider => provider.GetRequiredService<NoNetworkHttpFactory>());
        return services.BuildServiceProvider();
    }

    private sealed class NoNetworkHttpFactory : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient client;
        public int RequestCount { get; private set; }

        public NoNetworkHttpFactory() => client = new HttpClient(new NoNetworkHandler(this));

        public HttpClient CreateClient(string name) => client;

        public void Dispose() => client.Dispose();

        private sealed class NoNetworkHandler(NoNetworkHttpFactory factory) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                factory.RequestCount++;
                throw new InvalidOperationException("Disabled providers must not send HTTP requests.");
            }
        }
    }
}
