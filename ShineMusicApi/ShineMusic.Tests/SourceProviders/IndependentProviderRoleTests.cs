using Microsoft.Extensions.DependencyInjection;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class IndependentProviderRoleTests
{
    [Fact]
    public async Task Single_role_implementations_register_and_dispatch_independently()
    {
        var search = new SearchOnly();
        var metadata = new MetadataOnly();
        var download = new DownloadOnly();
        var services = new ServiceCollection();
        services.AddMusicProvider<SearchOnly>(_ => search);
        services.AddMusicProvider<MetadataOnly>(_ => metadata);
        services.AddMusicProvider<DownloadOnly>(_ => download);
        using var serviceProvider = services.BuildServiceProvider();
        var providers = serviceProvider.GetServices<IMusicProvider>().ToArray();
        var (registry, _, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), providers);

        Assert.Same(search, Assert.Single(registry.Resolve<IMusicSearchProvider>(ProviderCapability.Search)));
        Assert.Same(metadata, Assert.Single(registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata)));
        Assert.Same(download, Assert.Single(registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Resolve)));

        var searchResult = Assert.Single(await orchestrator.SearchAsync("晴天"));
        Assert.True(searchResult.Success);
        var metadataResult = await orchestrator.InvokeAsync<IMusicMetadataProvider, MusicTrack>("metadata",
            async (provider, token) => (await provider.GetTrackAsync("track-1", token))!);
        var downloadResult = await orchestrator.DownloadAsync("download",
            new("track-1", AudioQualityLevel.Lossless, Path.GetTempPath(), "test"));
        Assert.True(metadataResult.Success);
        Assert.True(downloadResult.Success);
        Assert.Equal(1, search.Calls);
        Assert.Equal(1, metadata.Calls);
        Assert.Equal(1, download.Calls);

        Assert.False((await orchestrator.DownloadAsync("search",
            new("track-1", AudioQualityLevel.Lossless, Path.GetTempPath(), "test"))).Success);
        Assert.Equal(1, download.Calls);
    }

    [Fact]
    public void Declaring_other_roles_does_not_make_unimplemented_capabilities_available()
    {
        // AllCapabilities deliberately lies: actual implemented interfaces are authoritative.
        var (registry, _, _) = FrameworkFixtures.Build(FrameworkFixtures.Options(), new SearchOnly());
        Assert.True(registry.IsConfigured("search", ProviderCapability.Search));
        Assert.False(registry.IsConfigured("search", ProviderCapability.Metadata));
        Assert.False(registry.IsConfigured("search", ProviderCapability.Resolve));
        Assert.False(registry.IsConfigured("search", ProviderCapability.Download320));
        Assert.False(registry.IsConfigured("search", ProviderCapability.DownloadLossless));
        var descriptor = Assert.Single(registry.List());
        Assert.False(descriptor.Declares(ProviderCapability.Metadata));
        Assert.False(descriptor.Declares(ProviderCapability.Resolve));
    }

    [Fact]
    public void Separate_role_names_can_share_track_ids_only_by_explicit_namespace()
    {
        var (registry, _, _) = FrameworkFixtures.Build(FrameworkFixtures.Options(),
            new SearchOnly(), new MetadataOnly(), new DownloadOnly(), new FakeV2Provider("unrelated"));
        Assert.Equal("catalogue", registry.List().Single(item => item.ProviderName == "search").TrackIdNamespace);
        Assert.Equal("catalogue", registry.List().Single(item => item.ProviderName == "metadata").TrackIdNamespace);
        Assert.Equal("catalogue", registry.List().Single(item => item.ProviderName == "download").TrackIdNamespace);
        Assert.Equal("unrelated", registry.List().Single(item => item.ProviderName == "unrelated").TrackIdNamespace);
    }

    private abstract class RoleProvider : IMusicProvider
    {
        public abstract string ProviderName { get; }
        public string TrackIdNamespace => " catalogue ";
        public bool IsConfigEnabled => true;
        public string? ConfigDisabledReason => null;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => FrameworkFixtures.AllCapabilities();
        public int Calls { get; protected set; }
    }

    private sealed class SearchOnly : RoleProvider, IMusicSearchProvider
    {
        public override string ProviderName => "search";
        public Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track(ProviderName)]);
        }
    }

    private sealed class MetadataOnly : RoleProvider, IMusicMetadataProvider
    {
        public override string ProviderName => "metadata";
        public Task<MusicTrack?> GetTrackAsync(string trackId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(ProviderName));
        }
    }

    private sealed class DownloadOnly : RoleProvider, IMusicDownloadProvider
    {
        public override string ProviderName => "download";
        public Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new DownloadResult
            {
                Stage = DownloadStage.Resolved,
                ProviderName = ProviderName,
                ProviderTrackId = request.ProviderTrackId,
                DownloadUrl = "https://example.test/audio.flac",
            });
        }
    }
}
