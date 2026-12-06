extern alias ResolverProbe;

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using ShineMusic.Tests.SourceProviders;
using Xunit;
using ProbeRunner = ResolverProbe::ProbeRunner;
using Sample = ResolverProbe::Sample;

namespace ShineMusic.Tests.Rules;

// Exercise the real probe with production registry, orchestration, access and search services; all providers are offline.
public sealed class CandidateDiscoveryBudgetTests
{
    private const string OriginalTrackId = "9999";
    private static readonly string[] ProviderNames = ["netease", "migu", "audius", "jamendo"];

    [Fact]
    public async Task Later_sources_receive_metadata_budget_and_yield_matching_candidates()
    {
        using var fixture = new DiscoveryFixture(laterSourcesMatch: true);
        var sample = CreateSample();

        var result = await ProbeRunner.DiscoverCandidatesAsync(fixture.Services, sample,
            originalOnly: false, CancellationToken.None);

        fixture.AssertBudgetLimits();
        Assert.Contains(result.AcceptedMatches, match =>
            match.Candidate is { Provider: "audius", ProviderTrackId: "audius-1" });
        Assert.Contains(result.AcceptedMatches, match =>
            match.Candidate is { Provider: "jamendo", ProviderTrackId: "jamendo-1" });
        Assert.Equal(2, result.AcceptedMatches.Count);
        fixture.AssertEverySourceSearched();
        var original = Assert.Single(result.Outcomes, outcome => outcome.OriginalCandidate);
        Assert.Equal(OriginalTrackId, original.ProviderTrackId);
        Assert.Equal("metadata_identity_rejected", original.Status);
        Assert.All(result.Outcomes.Where(outcome => outcome.IdentityAccepted), outcome =>
            Assert.Equal(sample.ExpectedArtists.Count, outcome.ExpectedArtistsChecked));
        Assert.Equal("metadata_matches_found_requires_media_health", result.Status);
        Assert.False(result.DiscoveryComplete);
    }

    [Fact]
    public async Task Budget_truncated_rejections_report_incomplete_instead_of_no_accepted_candidate()
    {
        using var fixture = new DiscoveryFixture(laterSourcesMatch: false);

        var result = await ProbeRunner.DiscoverCandidatesAsync(fixture.Services, CreateSample(),
            originalOnly: false, CancellationToken.None);

        fixture.AssertBudgetLimits();
        Assert.Empty(result.AcceptedMatches);
        Assert.Equal("candidate_discovery_incomplete", result.Status);
        Assert.False(result.DiscoveryComplete);
    }

    [Fact]
    public async Task Accepted_original_does_not_hide_incomplete_discovery()
    {
        using var fixture = new DiscoveryFixture(laterSourcesMatch: false, originalMatches: true);

        var result = await ProbeRunner.DiscoverCandidatesAsync(fixture.Services, CreateSample(),
            originalOnly: false, CancellationToken.None);

        fixture.AssertBudgetLimits();
        var accepted = Assert.Single(result.AcceptedMatches);
        Assert.Equal("netease", accepted.Candidate?.Provider);
        Assert.Equal(OriginalTrackId, accepted.Candidate?.ProviderTrackId);
        Assert.Equal("metadata_matches_found_requires_media_health", result.Status);
        Assert.False(result.DiscoveryComplete);
    }

    [Fact]
    public async Task Original_only_skips_search_and_keeps_one_successful_original_candidate()
    {
        using var fixture = new DiscoveryFixture(laterSourcesMatch: true, originalMatches: true);
        var sample = CreateSample();

        var result = await ProbeRunner.DiscoverCandidatesAsync(fixture.Services, sample,
            originalOnly: true, CancellationToken.None);

        fixture.AssertBudgetLimits();
        Assert.Single(fixture.MetadataCalls);
        Assert.Empty(fixture.Search.RequestedLimits);
        Assert.All(fixture.Providers, provider => Assert.Equal(0, provider.SearchCallCount));
        var accepted = Assert.Single(result.AcceptedMatches);
        Assert.Equal("netease", accepted.Candidate?.Provider);
        Assert.Equal(OriginalTrackId, accepted.Candidate?.ProviderTrackId);
        var outcome = Assert.Single(result.Outcomes);
        Assert.True(outcome.OriginalCandidate);
        Assert.True(outcome.IdentityAccepted);
        Assert.Equal(sample.ExpectedArtists.Count, outcome.ExpectedArtistsChecked);
        Assert.Equal("Matched", outcome.TitleStatus);
        Assert.Equal("Matched", outcome.ArtistsStatus);
        Assert.Equal("Matched", outcome.AlbumStatus);
        Assert.Equal("Matched", outcome.DurationStatus);
        Assert.Equal(OriginalTrackId, Assert.Single(fixture.Providers[0].DownloadPrechecks));
        Assert.Equal("metadata_matches_found_requires_media_health", result.Status);
        Assert.True(result.DiscoveryComplete);
    }

    [Fact]
    public async Task Exhausted_empty_searches_report_complete_with_no_accepted_candidate()
    {
        using var fixture = new DiscoveryFixture(laterSourcesMatch: false, includeSearchResults: false);

        var result = await ProbeRunner.DiscoverCandidatesAsync(fixture.Services, CreateSample(),
            originalOnly: false, CancellationToken.None);

        fixture.AssertBudgetLimits();
        fixture.AssertEverySourceSearched();
        Assert.Single(fixture.MetadataCalls);
        Assert.Empty(result.AcceptedMatches);
        Assert.Equal("no_accepted_candidate", result.Status);
        Assert.True(result.DiscoveryComplete);
    }

    private static Sample CreateSample() => new()
    {
        TaskId = "candidate-discovery-budget",
        Kind = "resolver_503",
        Provider = "netease",
        ProviderTrackId = OriginalTrackId,
        ExpectedTitle = "晴天",
        ExpectedArtists = ["周杰伦", "温岚"],
        ExpectedAlbum = "叶惠美",
        ExpectedDurationMs = 269000,
        ExpectedUpdatedAtUtc = "2026-01-01T00:00:00Z"
    };

    private static MusicTrack Track(string provider, string trackId, bool matches)
    {
        var track = FrameworkFixtures.Track(provider);
        return track with
        {
            ProviderTrackId = trackId,
            Identity = track.Identity with
            {
                Title = matches ? "晴天" : "完全不同的歌曲",
                Artists = ["周杰伦", "温岚"]
            }
        };
    }

    private sealed class DiscoveryFixture : IDisposable
    {
        public ServiceProvider Services { get; }
        public DiscoveryProvider[] Providers { get; }
        public RecordingSearchAggregator Search { get; }
        public ConcurrentQueue<(string Provider, string TrackId)> MetadataCalls { get; } = new();

        public DiscoveryFixture(bool laterSourcesMatch, bool originalMatches = false, bool includeSearchResults = true)
        {
            Providers = ProviderNames.Select(provider =>
            {
                // All four sources have six distinct candidates. Only the first Audius/Jamendo rows can match.
                var results = includeSearchResults
                    ? Enumerable.Range(1, 6).Select(index => Track(provider,
                        provider == "netease" ? (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture)
                            : $"{provider}-{index}",
                        laterSourcesMatch && (provider is "audius" or "jamendo") && index == 1)).ToArray()
                    : Array.Empty<MusicTrack>();
                return new DiscoveryProvider(provider, results, MetadataCalls);
            }).ToArray();
            Providers[0].Details.Add(OriginalTrackId, Track("netease", OriginalTrackId, originalMatches));
            var (registry, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), Providers);
            var legacyProviders = Providers.Cast<IMusicSourceProvider>().ToArray();
            Search = new RecordingSearchAggregator(new SearchAggregator(orchestrator, registry, legacyProviders));
            Services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(health)
                .AddSingleton(orchestrator)
                .AddSingleton(new ProviderAccessService(registry, orchestrator, health, legacyProviders,
                    NullLogger<ProviderAccessService>.Instance))
                .AddSingleton<ISearchAggregator>(Search)
                .BuildServiceProvider();
        }

        public void AssertBudgetLimits()
        {
            var calls = MetadataCalls.ToArray();
            Assert.InRange(calls.Length, 1, 8);
            Assert.Equal(("netease", OriginalTrackId), calls[0]);
            Assert.Single(calls, call => call == ("netease", OriginalTrackId));
            Assert.All(Search.RequestedLimits, limit => Assert.InRange(limit, 1, 6));
            Assert.All(Search.ReturnedCounts.GroupBy(item => item.Provider), source =>
                Assert.InRange(source.Sum(item => item.Count), 0, 6));
        }

        public void AssertEverySourceSearched() => Assert.All(Providers, provider =>
            Assert.True(provider.SearchCallCount > 0, $"Search skipped {provider.ProviderName}."));

        public void Dispose() => Services.Dispose();
    }

    private sealed class RecordingSearchAggregator(ISearchAggregator inner) : ISearchAggregator
    {
        public ConcurrentQueue<int> RequestedLimits { get; } = new();
        public ConcurrentQueue<(string Provider, int Count)> ReturnedCounts { get; } = new();
        public IReadOnlyList<ProviderDescriptor> Providers => inner.Providers;
        public IMusicSourceProvider? FindLegacyProvider(string providerName) => inner.FindLegacyProvider(providerName);

        public async Task<AggregateSearchResult> SearchAsync(string keyword,
            IReadOnlyCollection<string>? providerNames = null, int maxResultsPerProvider = 50,
            CancellationToken cancellationToken = default)
        {
            RequestedLimits.Enqueue(maxResultsPerProvider);
            var result = await inner.SearchAsync(keyword, providerNames, maxResultsPerProvider, cancellationToken);
            foreach (var outcome in result.Outcomes)
                ReturnedCounts.Enqueue((outcome.ProviderName, outcome.Results.Count));
            return result;
        }
    }

    private sealed class DiscoveryProvider(
        string name,
        IReadOnlyList<MusicTrack> searchResults,
        ConcurrentQueue<(string Provider, string TrackId)> metadataCalls)
        : IMusicSearchProvider, IMusicMetadataProvider, IMusicDownloadProvider, IMusicSourceProvider
    {
        private int searchCalls;
        public string ProviderName => name;
        public string Provider => name;
        public bool IsConfigEnabled => true;
        public bool IsEnabled => true;
        public string? ConfigDisabledReason => null;
        public string? DisabledReason => null;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => FrameworkFixtures.AllCapabilities();
        public int SearchCallCount => Volatile.Read(ref searchCalls);
        public Dictionary<string, MusicTrack> Details { get; } = searchResults.ToDictionary(track => track.ProviderTrackId);
        public ConcurrentQueue<string> DownloadPrechecks { get; } = new();

        public Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref searchCalls);
            return Task.FromResult(searchResults);
        }

        public Task<MusicTrack?> GetTrackAsync(string trackId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            metadataCalls.Enqueue((name, trackId));
            return Task.FromResult<MusicTrack?>(Details.GetValueOrDefault(trackId));
        }

        async Task<SourceSearchResult[]> IMusicSourceProvider.SearchAsync(string query, int limit,
            CancellationToken cancellationToken) =>
            (await SearchAsync(query, cancellationToken)).Take(limit).Select(track => track.ToLegacy()).ToArray();

        async Task<SourceSearchResult?> IMusicSourceProvider.GetTrackAsync(string providerTrackId,
            CancellationToken cancellationToken) =>
            (await GetTrackAsync(providerTrackId, cancellationToken))?.ToLegacy();

        public Task<bool> CanDownloadAsync(string providerTrackId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DownloadPrechecks.Enqueue(providerTrackId);
            return Task.FromResult(true);
        }

        public Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Candidate discovery must not resolve or download media.");

        public Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Candidate discovery must not resolve or download media.");
    }
}
