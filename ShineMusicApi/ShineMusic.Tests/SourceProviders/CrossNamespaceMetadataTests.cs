using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class CrossNamespaceMetadataTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Cross_catalogue_details_use_target_search_id_and_require_matching_identity_and_id(
        bool wrongIdentity, bool wrongReturnedId, bool accepted)
    {
        var origin = new SearchRole("search-a", "catalogue-a", "a123");
        var target = new SearchRole("search-b", "catalogue-b", "b789");
        var metadata = new MetadataRole(wrongIdentity, wrongReturnedId);
        var (registry, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), origin, target, metadata);
        var access = new ProviderAccessService(registry, orchestrator, health, NullLogger<ProviderAccessService>.Instance);
        var expected = FrameworkFixtures.Track(origin.ProviderName).Identity;

        var result = await access.GetMetadataForIdentityAsync(origin.ProviderName, "a123", expected, default);

        Assert.Equal(accepted, result is not null);
        Assert.Equal("b789", Assert.Single(metadata.ReceivedIds));
        Assert.DoesNotContain("a123", metadata.ReceivedIds);
        Assert.Equal(0, origin.Calls);
        Assert.Equal(1, target.Calls);
        if (result is not null)
        {
            Assert.Equal(metadata.ProviderName, result.Provider);
            Assert.Equal("b789", result.ProviderTrackId);
            Assert.Equal(2003, result.ReleaseYear);
        }
    }

    [Fact]
    public async Task Unmapped_target_namespace_never_receives_origin_id()
    {
        var origin = new SearchRole("search-a", "catalogue-a", "a123");
        var metadata = new MetadataRole(false, false);
        var (registry, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), origin, metadata);
        var access = new ProviderAccessService(registry, orchestrator, health, NullLogger<ProviderAccessService>.Instance);

        var result = await access.GetMetadataForIdentityAsync(origin.ProviderName, "a123",
            FrameworkFixtures.Track(origin.ProviderName).Identity, default);

        Assert.Null(result);
        Assert.Empty(metadata.ReceivedIds);
        Assert.Equal(0, origin.Calls);
    }

    private sealed class SearchRole(string name, string idNamespace, string id) : IMusicSearchProvider
    {
        public string ProviderName => name;
        public string TrackIdNamespace => idNamespace;
        public bool IsConfigEnabled => true;
        public string? ConfigDisabledReason => null;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities { get; } =
            [new(ProviderCapability.Search, ProviderStatus.Available)];
        public int Calls { get; private set; }

        public Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>(
                [FrameworkFixtures.Track(ProviderName) with { ProviderTrackId = id }]);
        }
    }

    private sealed class MetadataRole(bool wrongIdentity, bool wrongReturnedId) : IMusicMetadataProvider
    {
        public string ProviderName => "metadata-b";
        public string TrackIdNamespace => "catalogue-b";
        public bool IsConfigEnabled => true;
        public string? ConfigDisabledReason => null;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities { get; } =
            [new(ProviderCapability.Metadata, ProviderStatus.Available)];
        public List<string> ReceivedIds { get; } = [];

        public Task<MusicTrack?> GetTrackAsync(string id, CancellationToken cancellationToken = default)
        {
            ReceivedIds.Add(id);
            return Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(ProviderName,
                wrongIdentity ? "其他歌曲" : "晴天") with
            {
                ProviderTrackId = wrongReturnedId ? "different-id" : id,
                ReleaseYear = 2003
            });
        }
    }
}
