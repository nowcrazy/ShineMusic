using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using ShineMusic.Tests.SourceProviders;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class PlaylistImportCandidateDiagnosticsAcceptanceTests
{
    [Theory]
    [InlineData("晴天", false)]
    [InlineData("晴天 - Live", true)]
    public async Task Core_title_retry_preserves_the_original_recording_version(string candidateTitle, bool accepted)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<UserPlaylist, UserPlaylistPendingTrack, UserPlaylistTrack, Track>();
        f.SearchProviders.Clear();
        f.SearchProviders.Add(new FakeV2Provider("migu"));
        var legacy = new LadderProvider("migu") { OnGetTrack = _ =>
            Task.FromResult<SourceSearchResult?>(FrameworkFixtures.Result("migu") with { Title = candidateTitle }) };
        f.Legacy.Add(legacy);
        var queries = new List<string>();
        var aggregator = new QuerySearch(f.Aggregator(), keyword =>
        {
            queries.Add(keyword);
            IReadOnlyList<SourceSearchResult> results = keyword == "晴天 周杰伦"
                ? [FrameworkFixtures.Result("migu") with { Title = candidateTitle }]
                : [];
            return new AggregateSearchResult([new ProviderSearchOutcome("migu", results, null, null, legacy)]);
        });
        var parsed = new ParsedPlaylist("test", null, null,
            [new("晴天 - Live", ["周杰伦"], "叶惠美", 269000, null, null)]);
        var cache = new PlaylistParseCache();
        cache.Set(Guid.Empty, "https://example.test/playlist", "test", parsed);
        var service = new PlaylistImportService(f.Db, [new Parser(parsed)], f.Legacy, aggregator,
            new SourceDownloadService(f.Db, f.Legacy, f.Bus, f.Access()), cache, Options.Create(f.Options),
            NullLogger<PlaylistImportService>.Instance);

        await service.ImportAsync("https://example.test/playlist", null, Guid.Empty, true, default);
        await service.BackfillPendingAsync(1, TimeSpan.FromSeconds(10), default);

        Assert.Equal(new[] { "晴天 - Live 周杰伦", "晴天 周杰伦" }, queries);
        var pending = Assert.Single(f.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        if (accepted)
        {
            var task = Assert.Single(f.Db.Queryable<ExternalDownloadTask>().ToList());
            Assert.Equal("晴天 - Live", task.ExpectedTitle);
            Assert.Equal("晴天 - Live", task.Title);
            Assert.Equal(PlaylistImportService.PendingStatuses.Downloading, pending.Status);
        }
        else
        {
            Assert.Empty(f.Db.Queryable<ExternalDownloadTask>().ToList());
            Assert.Equal(PlaylistImportService.PendingStatuses.NoSource, pending.Status);
            using var diagnostics = JsonDocument.Parse(pending.SearchDiagnosticsJson!);
            var retry = diagnostics.RootElement.EnumerateArray().Last();
            Assert.Equal("no_match", retry.GetProperty("outcome").GetString());
            Assert.Equal("identity_ambiguous", retry.GetProperty("reasonCode").GetString());
            Assert.Equal("identity_filter", retry.GetProperty("stage").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_does_not_report_a_match_for_missing_or_disabled_file_download_pipeline(bool legacyExists)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<UserPlaylist, UserPlaylistPendingTrack, UserPlaylistTrack, Track>();
        f.SearchProviders.Clear();
        f.SearchProviders.Add(new FakeV2Provider("migu"));
        if (legacyExists) f.Legacy.Add(new LadderProvider("migu") { IsEnabled = false });
        var parsed = new ParsedPlaylist("test", null, null,
            [new("晴天", ["周杰伦"], "叶惠美", 269000, null, null)]);
        var cache = new PlaylistParseCache();
        cache.Set(Guid.Empty, "https://example.test/playlist", "test", parsed);
        var service = new PlaylistImportService(f.Db, [new Parser(parsed)], f.Legacy, f.Aggregator(),
            new SourceDownloadService(f.Db, f.Legacy, f.Bus, f.Access()), cache, Options.Create(f.Options),
            NullLogger<PlaylistImportService>.Instance);

        await service.ImportAsync("https://example.test/playlist", null, Guid.Empty, true, default);
        await service.BackfillPendingAsync(1, TimeSpan.FromSeconds(10), default);

        Assert.Empty(f.Db.Queryable<ExternalDownloadTask>().ToList());
        var pending = Assert.Single(f.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        Assert.Equal(PlaylistImportService.PendingStatuses.NoSource, pending.Status);
        using var diagnostics = JsonDocument.Parse(pending.SearchDiagnosticsJson!);
        var migu = Assert.Single(diagnostics.RootElement.EnumerateArray());
        Assert.Equal("unavailable", migu.GetProperty("outcome").GetString());
        Assert.Equal("download_provider_unavailable", migu.GetProperty("reasonCode").GetString());
        Assert.Equal("candidate_filter", migu.GetProperty("stage").GetString());
    }

    [Theory]
    [InlineData(" 叶惠美 ", true)]
    [InlineData("叶 惠美", false)]
    [InlineData("另一专辑", false)]
    public async Task Search_diagnostics_describe_the_same_identity_filter_used_to_persist_candidates(string candidateAlbum, bool accepted)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<UserPlaylist, UserPlaylistPendingTrack, UserPlaylistTrack, Track>();
        f.Legacy.Add(new LadderProvider("migu"));
        f.SearchProviders.Add(new FakeV2Provider("migu")
        {
            OnSearch = _ => Task.FromResult<IReadOnlyList<MusicTrack>>([
                FrameworkFixtures.Track("migu") with { Identity = new("晴天", ["周杰伦"], 269000, candidateAlbum) }])
        });
        var parsed = new ParsedPlaylist("test", null, null,
            [new("晴天", ["周杰伦"], "叶惠美", 269000, null, null)]);
        var cache = new PlaylistParseCache();
        cache.Set(Guid.Empty, "https://example.test/playlist", "test", parsed);
        var service = new PlaylistImportService(f.Db, [new Parser(parsed)], f.Legacy, f.Aggregator(),
            new SourceDownloadService(f.Db, f.Legacy, f.Bus, f.Access()), cache, Options.Create(f.Options),
            NullLogger<PlaylistImportService>.Instance);
        await service.ImportAsync("https://example.test/playlist", null, Guid.Empty, true, default);
        await service.BackfillPendingAsync(1, TimeSpan.FromSeconds(10), default);
        var pending = Assert.Single(f.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        using var diagnostics = JsonDocument.Parse(pending.SearchDiagnosticsJson!);
        var migu = Assert.Single(diagnostics.RootElement.EnumerateArray(), item => item.GetProperty("provider").GetString() == "migu");
        var task = Assert.Single(f.Db.Queryable<ExternalDownloadTask>().ToList());
        if (accepted)
        {
            Assert.Equal("matched", migu.GetProperty("outcome").GetString());
            using var candidates = JsonDocument.Parse(task.CandidateProvidersJson!);
            Assert.Contains(candidates.RootElement.EnumerateArray(), candidate => candidate.GetProperty("Provider").GetString() == "migu");
        }
        else
        {
            Assert.Equal("no_match", migu.GetProperty("outcome").GetString());
            Assert.Equal("album_mismatch", migu.GetProperty("reasonCode").GetString());
            Assert.Equal("identity_filter", migu.GetProperty("stage").GetString());
            Assert.DoesNotContain("不可下载", migu.GetProperty("message").GetString()!);
            Assert.Null(task.CandidateProvidersJson);
        }
    }

    [Theory]
    [InlineData("Luxurious")]
    [InlineData("Babygirl")]
    [InlineData("We Belong Together")]
    [InlineData("Press Play")]
    public async Task Matched_migu_candidate_is_persisted_when_verified_netease_original_is_primary(string title)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        f.Db.CodeFirst.InitTables<UserPlaylist, UserPlaylistPendingTrack, UserPlaylistTrack, Track>();
        f.Legacy.Clear();
        f.SearchProviders.Clear();
        // Historical titles identify the regression cases; identities and availability are synthetic,
        // not a reconstruction of the legacy exclusion reasons or a claim of upstream availability.
        var original = FrameworkFixtures.Result("netease") with
        {
            ProviderTrackId = "original-netease", Title = title,
            Artists = ["regression artist"], AlbumTitle = "regression album"
        };
        var fallback = original with { Provider = "migu", ProviderTrackId = "fallback-migu" };
        f.Legacy.Add(new LadderProvider("netease") { OnGetTrack = _ => Task.FromResult<SourceSearchResult?>(original) });
        f.Legacy.Add(new LadderProvider("migu") { OnGetTrack = _ => Task.FromResult<SourceSearchResult?>(fallback) });
        f.SearchProviders.Add(new FakeV2Provider("netease")
        {
            OnSearch = _ => Task.FromResult<IReadOnlyList<MusicTrack>>([])
        });
        f.SearchProviders.Add(new FakeV2Provider("migu")
        {
            OnSearch = _ => Task.FromResult<IReadOnlyList<MusicTrack>>([
                FrameworkFixtures.Track("migu") with
                {
                    ProviderTrackId = fallback.ProviderTrackId,
                    Identity = new(title, fallback.Artists, fallback.DurationMs, fallback.AlbumTitle)
                }])
        });
        var parsed = new ParsedPlaylist("candidate persistence", null, null,
            [new(title, original.Artists, original.AlbumTitle, checked((int?)original.DurationMs), original.ProviderTrackId, null)]);
        var cache = new PlaylistParseCache();
        cache.Set(Guid.Empty, "https://example.test/playlist", "netease", parsed);
        var service = new PlaylistImportService(f.Db, [new Parser(parsed)], f.Legacy, f.Aggregator(),
            new SourceDownloadService(f.Db, f.Legacy, f.Bus, f.Access()), cache, Options.Create(f.Options),
            NullLogger<PlaylistImportService>.Instance);

        var imported = await service.ImportAsync("https://example.test/playlist", null, Guid.Empty, true, default);
        await service.BackfillPendingAsync(1, TimeSpan.FromSeconds(10), default);

        var pending = Assert.Single(f.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        var task = Assert.Single(f.Db.Queryable<ExternalDownloadTask>().ToList());
        Assert.Equal(imported.PlaylistId, pending.PlaylistId);
        Assert.Equal(task.Id, pending.DownloadTaskId);
        Assert.Equal(PlaylistImportService.PendingStatuses.Downloading, pending.Status);
        Assert.Equal("netease", task.SourceProvider);
        Assert.Equal(original.ProviderTrackId, task.ProviderTrackId);
        Assert.Equal(title, task.ExpectedTitle);
        Assert.Equal(original.Artists, JsonSerializer.Deserialize<string[]>(task.ExpectedArtistsJson!));
        Assert.Equal(original.AlbumTitle, task.ExpectedAlbumTitle);
        Assert.Equal(original.DurationMs, task.ExpectedDurationMs);
        using var candidates = JsonDocument.Parse(task.CandidateProvidersJson!);
        Assert.Equal(new[] { "netease", "migu" }, candidates.RootElement.EnumerateArray()
            .Select(candidate => candidate.GetProperty("Provider").GetString()).ToArray());
        Assert.Equal(fallback.ProviderTrackId, candidates.RootElement[1].GetProperty("ProviderTrackId").GetString());
        using var diagnostics = JsonDocument.Parse(pending.SearchDiagnosticsJson!);
        var migu = Assert.Single(diagnostics.RootElement.EnumerateArray(), item => item.GetProperty("provider").GetString() == "migu");
        Assert.Equal("matched", migu.GetProperty("outcome").GetString());
        Assert.Equal(1, migu.GetProperty("resultCount").GetInt32());
    }

    private sealed class Parser(ParsedPlaylist parsed) : IPlaylistParser
    {
        public string Platform => "test";
        public bool CanHandle(string url) => true;
        public Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken) => Task.FromResult(parsed);
    }

    private sealed class QuerySearch(ISearchAggregator inner, Func<string, AggregateSearchResult> search) : ISearchAggregator
    {
        public IReadOnlyList<ProviderDescriptor> Providers => inner.Providers;
        public IMusicSourceProvider? FindLegacyProvider(string name) => inner.FindLegacyProvider(name);
        public Task<AggregateSearchResult> SearchAsync(string keyword, IReadOnlyCollection<string>? providerNames = null,
            int maxResultsPerProvider = 50, CancellationToken cancellationToken = default) => Task.FromResult(search(keyword));
    }
}
