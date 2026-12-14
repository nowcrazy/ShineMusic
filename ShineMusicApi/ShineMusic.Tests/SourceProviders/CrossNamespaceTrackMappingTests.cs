using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class CrossNamespaceTrackMappingTests
{
    private static readonly TrackIdentity Expected = new("晴天", ["周杰伦"], 269000, "叶惠美");

    [Fact]
    public async Task Mapping_searches_target_catalogue_and_returns_its_own_track_id()
    {
        var source = new SearchOnly("source-search", "source");
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789")] };
        var mapping = Mapping(source, target);

        var result = await mapping.FindAsync(Expected, ["target"], default);

        var match = Assert.Single(result.Matches);
        Assert.Equal("target-search", match.Provider);
        Assert.Equal("target-789", match.ProviderTrackId);
        Assert.Equal(0, source.Calls);
        Assert.Equal(1, target.Calls);
        Assert.Contains("晴天", target.Keyword);
        Assert.Contains("周杰伦", target.Keyword);
    }

    [Fact]
    public async Task Cross_catalogue_download_routing_uses_target_id_and_download_role()
    {
        var source = new SearchOnly("source-search", "source");
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789")] };
        var download = new DownloadOnly("target-download", "target");

        var candidates = await Mapping(source, target, download).ResolveDownloadsAsync(Selected(), default);

        var candidate = Assert.Single(candidates);
        Assert.Equal("target-download", candidate.Provider);
        Assert.Equal("target-789", candidate.ProviderTrackId);
        Assert.NotEqual("source-123", candidate.ProviderTrackId);
        Assert.Equal(Expected.Title, candidate.Title);
        Assert.Equal(0, source.Calls);
        Assert.Equal(1, target.Calls);
    }

    [Fact]
    public async Task Shared_catalogue_download_routing_does_not_search_or_replace_the_id()
    {
        var source = new SearchOnly("source-search", "source");
        var unrelated = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789")] };

        var candidates = await Mapping(source, unrelated, new DownloadOnly("source-download", "source"))
            .ResolveDownloadsAsync(Selected(), default);

        var candidate = Assert.Single(candidates);
        Assert.Equal("source-download", candidate.Provider);
        Assert.Equal("source-123", candidate.ProviderTrackId);
        Assert.Equal(0, source.Calls);
        Assert.Equal(0, unrelated.Calls);
    }

    [Theory]
    [InlineData("晴天 (Live)", "周杰伦", 269000, "叶惠美")]
    [InlineData("错误歌曲", "周杰伦", 269000, "叶惠美")]
    [InlineData("晴天", "其他艺人", 269000, "叶惠美")]
    [InlineData("晴天", "周杰伦", 90000, "叶惠美")]
    [InlineData("晴天", "周杰伦", 269000, "其他专辑")]
    public async Task Incompatible_identity_cannot_map_a_cross_catalogue_id(
        string title, string artist, long duration, string album)
    {
        var target = new SearchOnly("target-search", "target")
        {
            Results = [Track("target-search", "target-789") with
                { Identity = new(title, [artist], duration, album) }],
        };

        var result = await Mapping(target).FindAsync(Expected, ["target"], default);

        Assert.Empty(result.Matches);
        Assert.Equal(1, target.Calls);
    }

    [Fact]
    public async Task Different_matching_ids_in_one_catalogue_are_ambiguous()
    {
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789"), Track("target-search", "target-790")] };

        var result = await Mapping(target).FindAsync(Expected, ["target"], default);

        Assert.Empty(result.Matches);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "mapping_ambiguous");
    }

    [Fact]
    public async Task Repeated_identical_target_id_is_one_mapping_instead_of_ambiguity()
    {
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789"), Track("target-search", "target-789")] };

        var result = await Mapping(target).FindAsync(Expected, ["target"], default);

        Assert.Equal("target-789", Assert.Single(result.Matches).ProviderTrackId);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "mapping_ambiguous");
    }

    [Fact]
    public async Task Target_cannot_claim_results_belong_to_another_provider()
    {
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("unregistered-foreign-search", "target-789")] };

        var result = await Mapping(target).FindAsync(Expected, ["target"], default);

        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task Disabled_target_search_is_not_called_or_mapped()
    {
        var target = new SearchOnly("target-search", "target")
            { Enabled = false, Results = [Track("target-search", "target-789")] };

        var result = await Mapping(target).FindAsync(Expected, ["target"], default);

        Assert.Empty(result.Matches);
        Assert.Equal(0, target.Calls);
    }

    [Fact]
    public async Task Disabled_download_role_does_not_trigger_target_catalogue_lookup()
    {
        var source = new SearchOnly("source-search", "source");
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789")] };
        var download = new DownloadOnly("target-download", "target") { Enabled = false };

        var result = await Mapping(source, target, download).ResolveDownloadsAsync(Selected(), default);

        Assert.Empty(result);
        Assert.Equal(0, target.Calls);
    }

    [Theory]
    [InlineData("", "周杰伦", 269000)]
    [InlineData("晴天", "", 269000)]
    [InlineData("晴天", "周杰伦", 0)]
    public async Task Incomplete_identity_does_not_guess_a_target_id(string title, string artist, long duration)
    {
        var target = new SearchOnly("target-search", "target")
            { Results = [Track("target-search", "target-789")] };
        var expected = new TrackIdentity(title, string.IsNullOrWhiteSpace(artist) ? [] : [artist], duration, "叶惠美");

        var result = await Mapping(target).FindAsync(expected, ["target"], default);

        Assert.Empty(result.Matches);
        Assert.Equal(0, target.Calls);
    }

    [Fact]
    public async Task Failed_target_lookup_does_not_map_or_call_download()
    {
        var source = new SearchOnly("source-search", "source");
        var target = new SearchOnly("target-search", "target") { Failure = new HttpRequestException("unavailable") };

        var result = await Mapping(source, target, new DownloadOnly("target-download", "target"))
            .ResolveDownloadsAsync(Selected(), default);

        Assert.Empty(result);
        Assert.Equal(1, target.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_stops_mapping_before_search()
    {
        var target = new SearchOnly("target-search", "target");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Mapping(target).FindAsync(Expected, ["target"], cancellation.Token));

        Assert.Equal(0, target.Calls);
    }

    [Fact]
    public async Task Multiple_target_catalogues_share_the_configured_search_concurrency_limit()
    {
        var options = FrameworkFixtures.Options(value => value.ProviderFramework.Search.MaxConcurrentProviders = 1);
        var active = 0;
        var peak = 0;
        async Task ObserveConcurrency(CancellationToken token)
        {
            var current = Interlocked.Increment(ref active);
            var observed = Volatile.Read(ref peak);
            while (current > observed)
            {
                var previous = Interlocked.CompareExchange(ref peak, current, observed);
                if (previous == observed) break;
                observed = previous;
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(50), token); }
            finally { Interlocked.Decrement(ref active); }
        }
        var first = new SearchOnly("first-search", "first")
            { Results = [Track("first-search", "first-789")], BeforeReturn = ObserveConcurrency };
        var second = new SearchOnly("second-search", "second")
            { Results = [Track("second-search", "second-789")], BeforeReturn = ObserveConcurrency };

        var result = await Mapping(options, first, second).FindAsync(Expected, ["first", "second"], default);

        Assert.Equal(2, result.Matches.Count);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal(1, peak);
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task Truncated_target_catalogue_cannot_claim_its_matching_id_is_unique()
    {
        var roles = Enumerable.Range(0, 11).Select(index => new SearchOnly($"target-search-{index:D2}", "target")
        {
            Results = [Track($"target-search-{index:D2}", index == 10 ? "hidden-conflicting-id" : "visible-id")],
        }).ToArray();

        var result = await Mapping(roles).FindAsync(Expected, ["target"], default);

        Assert.Empty(result.Matches);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Namespace == "target"
            && diagnostic.Code == "mapping_search_unavailable");
    }

    private static SourceSearchItemDto Selected() => new("source-search", "source-123", Expected.Title,
        Expected.Artists, Expected.AlbumTitle, Expected.DurationMs, [], null, null, null, SourceQualities.Lossless, true);

    private static MusicTrack Track(string provider, string id) =>
        new(provider, id, Expected, SourceQualities.Lossless, true);

    private static TrackMappingService Mapping(params IMusicProvider[] providers)
        => Mapping(FrameworkFixtures.Options(), providers);

    private static TrackMappingService Mapping(SourceDownloadOptions options, params IMusicProvider[] providers)
    {
        var (registry, _, orchestrator) = FrameworkFixtures.Build(options, providers);
        return new TrackMappingService(new SearchAggregator(orchestrator, registry, []));
    }

    private abstract class Role(string name, string idNamespace) : IMusicProvider
    {
        public string ProviderName => name;
        public string TrackIdNamespace => idNamespace;
        public bool Enabled { get; init; } = true;
        public bool IsConfigEnabled => Enabled;
        public string? ConfigDisabledReason => Enabled ? null : "disabled";
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => FrameworkFixtures.AllCapabilities();
    }

    private sealed class SearchOnly(string name, string idNamespace) : Role(name, idNamespace), IMusicSearchProvider
    {
        public IReadOnlyList<MusicTrack> Results { get; init; } = [];
        public Exception? Failure { get; init; }
        public Func<CancellationToken, Task>? BeforeReturn { get; init; }
        public int Calls { get; private set; }
        public string Keyword { get; private set; } = "";
        public async Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Keyword = keyword;
            if (BeforeReturn is not null) await BeforeReturn(cancellationToken);
            if (Failure is not null) throw Failure;
            return Results;
        }
    }

    private sealed class DownloadOnly(string name, string idNamespace) : Role(name, idNamespace), IMusicDownloadProvider
    {
        public Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Mapping must not request audio or download files.");
    }
}
