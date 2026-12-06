// 职责：离线调用真实管理端 Search，锁定可下载性过滤后的同源补位、数量上限与来源隔离。

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class SourceSearchAvailabilityTests
{
    [Fact]
    public async Task Search_backfills_unavailable_first_match_before_applying_per_provider_limit()
    {
        var provider = new AvailabilityProvider("migu",
            [Candidate("migu", "A"), Candidate("migu", "B")], "B");
        var harness = new SearchHarness(provider);

        var response = await harness.SearchAsync();

        var result = Assert.Single(response.Results);
        Assert.Equal("migu", result.Provider);
        Assert.Equal("B", result.ProviderTrackId);
        Assert.Equal("晴天", result.Title);
        Assert.Equal(new[] { "周杰伦" }, result.Artists);
        Assert.Equal("叶惠美", result.AlbumTitle);
        Assert.Equal(269000L, result.DurationMs);
        Assert.Equal(1, response.FilteredCount);
        Assert.Empty(response.ProviderErrors);
        Assert.Contains("A", provider.CheckedTrackIds);
        Assert.Contains("B", provider.CheckedTrackIds);
        Assert.Equal("晴天", harness.FixedAggregator.Keyword);
        Assert.Equal(new[] { "migu" }, harness.FixedAggregator.RequestedProviders);
        Assert.InRange(harness.FixedAggregator.RequestedLimit, 2, 50);
    }

    [Fact]
    public async Task Search_returns_empty_when_all_matching_candidates_are_unavailable()
    {
        var provider = new AvailabilityProvider("migu",
            [Candidate("migu", "A"), Candidate("migu", "B")]);
        var harness = new SearchHarness(provider);

        var response = await harness.SearchAsync();

        Assert.Empty(response.Results);
        Assert.Empty(response.ProviderErrors);
        Assert.Contains("A", provider.CheckedTrackIds);
    }

    [Fact]
    public async Task Search_keeps_limit_and_ranking_when_multiple_candidates_are_downloadable()
    {
        var provider = new AvailabilityProvider("migu",
            [Candidate("migu", "A"), Candidate("migu", "B")], "A", "B");
        var harness = new SearchHarness(provider);

        var response = await harness.SearchAsync();

        Assert.Equal("A", Assert.Single(response.Results).ProviderTrackId);
        Assert.Equal(0, response.FilteredCount);
        Assert.Empty(response.ProviderErrors);
    }

    [Fact]
    public async Task Search_does_not_backfill_from_another_source_when_provider_is_explicit()
    {
        var migu = new AvailabilityProvider("migu", [Candidate("migu", "A")]);
        var netease = new AvailabilityProvider("netease", [Candidate("netease", "B")], "B");
        var harness = new SearchHarness(migu, netease);

        // 来源过滤由真实聚合器执行，验证补位不会重新跨源搜索。
        var response = await harness.SearchAsync(harness.RealAggregator);

        Assert.Empty(response.Results);
        Assert.Empty(response.ProviderErrors);
        Assert.Equal(1, migu.SearchCallCount);
        Assert.Contains("A", migu.CheckedTrackIds);
        Assert.Equal(0, netease.SearchCallCount);
        Assert.Empty(netease.CheckedTrackIds);
    }

    [Fact]
    public async Task Search_propagates_caller_cancellation_during_availability_check()
    {
        using var caller = new CancellationTokenSource();
        var provider = new AvailabilityProvider("migu", [Candidate("migu", "A")], "A")
        {
            OnAvailabilityCheck = token =>
            {
                caller.Cancel();
                return Task.FromCanceled<bool>(token);
            },
        };
        var harness = new SearchHarness(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await harness.SearchAsync(cancellationToken: caller.Token));
    }

    private static SourceSearchResult Candidate(string provider, string trackId) =>
        FrameworkFixtures.Result(provider) with { ProviderTrackId = trackId };

    private sealed class SearchHarness
    {
        private readonly IOptions<SourceDownloadOptions> _options;
        private readonly ProviderAccessService _providerAccess;

        public SearchHarness(params AvailabilityProvider[] providers)
        {
            var options = FrameworkFixtures.Options();
            _options = Options.Create(options);
            var (registry, health, orchestrator) = FrameworkFixtures.Build(options, providers);
            _providerAccess = new ProviderAccessService(registry, orchestrator, health, providers,
                NullLogger<ProviderAccessService>.Instance);
            Assert.All(providers, provider => Assert.True(_providerAccess.IsDownloadConfigured(provider.Provider)));
            FixedAggregator = new FixedSearchAggregator(registry, providers);
            RealAggregator = new SearchAggregator(orchestrator, registry, providers);
        }

        public FixedSearchAggregator FixedAggregator { get; }

        public SearchAggregator RealAggregator { get; }

        public async Task<SourceSearchResponse> SearchAsync(
            ISearchAggregator? aggregator = null,
            CancellationToken cancellationToken = default)
        {
            var controller = new SourceDownloadController
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
            var result = await controller.Search(
                query: "晴天", provider: "migu", limit: 1, mode: "title",
                searchAggregator: aggregator ?? FixedAggregator,
                options: _options, providerAccess: _providerAccess, cancellationToken: cancellationToken);

            Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
            return Assert.IsType<SourceSearchResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        }
    }

    // 只返回预先固定的候选，不实现匹配、可下载性过滤或 limit 算法。
    private sealed class FixedSearchAggregator(ProviderRegistry registry, AvailabilityProvider[] providers)
        : ISearchAggregator
    {
        public IReadOnlyList<ProviderDescriptor> Providers => registry.List();

        public string? Keyword { get; private set; }

        public IReadOnlyCollection<string>? RequestedProviders { get; private set; }

        public int RequestedLimit { get; private set; }

        public Task<AggregateSearchResult> SearchAsync(
            string keyword,
            IReadOnlyCollection<string>? providerNames = null,
            int maxResultsPerProvider = 50,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Keyword = keyword;
            RequestedProviders = providerNames?.ToArray();
            RequestedLimit = maxResultsPerProvider;
            return Task.FromResult(new AggregateSearchResult(providers.Select(provider =>
                new ProviderSearchOutcome(provider.Provider, provider.SearchResults, null, null, provider)).ToArray()));
        }

        public IMusicSourceProvider? FindLegacyProvider(string providerName) =>
            providers.FirstOrDefault(provider =>
                string.Equals(provider.Provider, providerName, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class AvailabilityProvider(
        string provider,
        IReadOnlyList<SourceSearchResult> searchResults,
        params string[] downloadableTrackIds) : IMusicSourceProvider, IMusicSearchProvider, IMusicDownloadProvider
    {
        public string Provider => provider;

        public string ProviderName => Provider;

        public bool IsEnabled => true;

        public bool IsConfigEnabled => true;

        public string? DisabledReason => null;

        public string? ConfigDisabledReason => null;

        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities { get; } =
            FrameworkFixtures.Capabilities(
                (ProviderCapability.Search, ProviderStatus.Available),
                (ProviderCapability.Resolve, ProviderStatus.Available));

        public IReadOnlyList<SourceSearchResult> SearchResults => searchResults;

        public List<string> CheckedTrackIds { get; } = [];

        public int SearchCallCount { get; private set; }

        public Func<CancellationToken, Task<bool>>? OnAvailabilityCheck { get; init; }

        public Task<IReadOnlyList<MusicTrack>> SearchAsync(
            string keyword, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SearchCallCount++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>(SearchResults.Select(MusicTrack.From).ToArray());
        }

        public Task<bool> CanDownloadAsync(string providerTrackId, CancellationToken cancellationToken)
        {
            CheckedTrackIds.Add(providerTrackId);
            cancellationToken.ThrowIfCancellationRequested();
            return OnAvailabilityCheck?.Invoke(cancellationToken)
                ?? Task.FromResult(downloadableTrackIds.Contains(providerTrackId, StringComparer.Ordinal));
        }

        public Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Controller search must use ISearchAggregator, not legacy search.");

        public Task<SourceSearchResult?> GetTrackAsync(string providerTrackId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Search must use candidate metadata without fetching track details.");

        public Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Availability checks must not resolve or download audio.");

        public Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Search must not download audio.");
    }
}
