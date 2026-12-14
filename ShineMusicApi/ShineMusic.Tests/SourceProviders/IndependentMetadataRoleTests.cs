using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class IndependentMetadataRoleTests
{
    [Theory]
    [InlineData("catalogue", "晴天", 269000, true, 1)]
    [InlineData("other-catalogue", "晴天", 269000, false, 0)]
    [InlineData("catalogue", "晴天 (Live)", 269000, false, 1)]
    [InlineData("catalogue", "错误歌曲", 269000, false, 1)]
    [InlineData("catalogue", "晴天", 90000, false, 1)]
    public async Task Metadata_reuses_ids_only_in_shared_namespace_and_requires_identity(
        string idNamespace, string title, long duration, bool accepted, int expectedCalls)
    {
        var metadata = new MetadataOnly(idNamespace, title, duration);
        var (registry, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(),
            new SearchOnly(), metadata);
        var access = new ProviderAccessService(registry, orchestrator, health, NullLogger<ProviderAccessService>.Instance);
        var result = await access.GetMetadataForIdentityAsync("search", "track-1",
            new TrackIdentity("晴天", ["周杰伦"], 269000, "叶惠美"), default);
        Assert.Equal(accepted, result is not null);
        Assert.Equal(expectedCalls, metadata.Calls);
        if (accepted) Assert.Equal(2003, result!.ReleaseYear);
    }

    [Fact]
    public async Task Enricher_searches_one_role_and_fills_fields_from_separate_metadata_role()
    {
        var search = new SearchOnly();
        var metadata = new MetadataOnly("catalogue", "晴天", 269000);
        var (registry, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), search, metadata);
        var aggregator = new SearchAggregator(orchestrator, registry, []);
        var access = new ProviderAccessService(registry, orchestrator, health, NullLogger<ProviderAccessService>.Instance);
        var item = new LibraryImportItem
        {
            Title = "晴天", ArtistsJson = "[\"周杰伦\"]", AlbumTitle = "叶惠美", DurationMs = 269000,
        };
        var filled = await new ProviderMetadataEnricher(aggregator, access).EnrichAsync(item, default);
        Assert.Contains("releaseYear", filled);
        Assert.Contains("originalGenres", filled);
        Assert.Equal(2003, item.ReleaseYear);
        Assert.Equal("[\"Pop\"]", item.OriginalGenresJson);
        Assert.Equal(1, search.Calls);
        Assert.Equal(1, metadata.Calls);
    }

    private abstract class Role : IMusicProvider
    {
        public abstract string ProviderName { get; }
        public virtual string TrackIdNamespace => "catalogue";
        public bool IsConfigEnabled => true;
        public string? ConfigDisabledReason => null;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => FrameworkFixtures.AllCapabilities();
        public int Calls { get; protected set; }
    }

    private sealed class SearchOnly : Role, IMusicSearchProvider
    {
        public override string ProviderName => "search";
        public Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track(ProviderName)]);
        }
    }

    private sealed class MetadataOnly(string idNamespace, string title, long duration) : Role, IMusicMetadataProvider
    {
        public override string ProviderName => "metadata";
        public override string TrackIdNamespace => idNamespace;
        public Task<MusicTrack?> GetTrackAsync(string id, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(ProviderName, title) with
            {
                ProviderTrackId = id,
                Identity = new(title, ["周杰伦"], duration, "叶惠美"),
                ReleaseYear = 2003,
                Genres = ["Pop"],
            });
        }
    }
}
