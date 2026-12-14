using ShineMusic.Model.Contracts;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class SearchDownloadRoutingTests
{
    [Fact]
    public void Search_only_role_routes_to_download_role_with_shared_namespace()
    {
        ISearchAggregator search = new RoutingFixture([
            Descriptor("search", "catalogue", search: true),
            Descriptor("download", " catalogue ", download: true),
            Descriptor("unrelated", "other", download: true)]);
        var original = FrameworkFixtures.Track("search").ToLegacy();
        var routed = Assert.Single(search.RouteDownloadCandidates(original));
        Assert.Equal("download", routed.Provider);
        Assert.Equal(original.ProviderTrackId, routed.ProviderTrackId);
        Assert.Equal(original.Title, routed.Title);
        Assert.Equal("search", original.Provider);
        Assert.Equal("download", Assert.Single(search.GetDownloadProviders("search")).ProviderName);
        Assert.Equal("search", Assert.Single(search.GetSearchProviderNames("catalogue")));
        Assert.Equal("search", Assert.Single(search.GetSearchProviderNames("download")));
    }

    [Fact]
    public void Unrelated_or_disabled_downloads_never_receive_search_ids()
    {
        ISearchAggregator search = new RoutingFixture([
            Descriptor("search", null, search: true),
            Descriptor("other", null, download: true),
            Descriptor("disabled", "search", download: true) with { DownloadEnabled = false }]);
        Assert.Empty(search.RouteDownloadCandidates(FrameworkFixtures.Track("search").ToLegacy()));
        Assert.Empty(search.GetDownloadProviders("unknown"));
    }

    [Fact]
    public void Dto_routing_preserves_identity_and_uses_download_priority()
    {
        ISearchAggregator search = new RoutingFixture([
            Descriptor("search", "catalogue", search: true),
            Descriptor("low", "catalogue", download: true),
            Descriptor("high", "catalogue", download: true) with { Priority = 50 }]);
        var item = new SourceSearchItemDto("search", "1", "Song", ["Artist"], "Album", 200000,
            [], null, null, null, "lossless", true);
        var routed = search.RouteDownloadCandidates(item);
        Assert.Equal(new[] { "high", "low" }, routed.Select(result => result.Provider));
        Assert.All(routed, result => Assert.Equal(item with { Provider = result.Provider }, result));
    }

    private static ProviderDescriptor Descriptor(string name, string? idNamespace, bool search = false, bool download = false) =>
        new(name, 0, true, search, download,
            [new(search ? ProviderCapability.Search : ProviderCapability.Resolve, ProviderStatus.Degraded)],
            TrackIdNamespace: idNamespace);

    private sealed class RoutingFixture(IReadOnlyList<ProviderDescriptor> providers) : ISearchAggregator
    {
        public IReadOnlyList<ProviderDescriptor> Providers => providers;
        public IMusicSourceProvider? FindLegacyProvider(string providerName) => null;
        public Task<AggregateSearchResult> SearchAsync(string keyword,
            IReadOnlyCollection<string>? providerNames = null, int maxResultsPerProvider = 50,
            CancellationToken cancellationToken = default) => Task.FromResult(new AggregateSearchResult([]));
    }
}
