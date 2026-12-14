using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Service.Media;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Tests.SourceProviders;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class MetadataLookupTests
{
    private static readonly TrackIdentity Expected = new("Example", ["Artist"], 200000);
    private static object Row(long id, string album = "First", string? url = null) =>
        new { trackId = id, trackName = Expected.Title, artistName = "Artist", trackTimeMillis = 200000,
            collectionName = album, releaseDate = "2008-05-01", artworkUrl100 = url };
    private static HttpResponseMessage Reply(params object[] results) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { results })) };

    [Fact]
    public void OptionalFieldsDoNotJustifyRequestsAndLocksProtectEmptyFields()
    {
        var item = new LibraryImportItem { AlbumTitle = "First", ReleaseYear = 2008, ArtworkStorageKey = "cover.jpg" };
        Assert.False(ImportMetadataEnricher.NeedsEnrichment(item));
        item.AlbumTitle = null;
        Assert.True(ImportMetadataEnricher.NeedsEnrichment(item));
        MetadataMerge.Manual(item, "album", null);
        Assert.False(ImportMetadataEnricher.NeedsEnrichment(item));
    }

    [Fact]
    public async Task BatchMatchesReplyByIdAndOnlyRetriesMissingIds()
    {
        var factory = new LocalFactory(i => i == 1 ? Reply(Row(33), Row(11), Row(11), Row(44), Row(44, "Other")) : Reply(Row(22)));
        using var fetcher = factory.Create();
        var result = await fetcher.LookupBatchAsync([(11, Expected), (22, Expected), (11, Expected), (33, Expected), (44, Expected)], default);
        Assert.Equal(new long?[] { 11, 22, 11, 33, null }, result.Select(r => r.ItunesTrackId));
        Assert.Equal("metadata_ambiguous", result[4].Error);
        Assert.Equal(2, factory.Urls.Count);
        Assert.Contains("/lookup?id=11,22,33,44&country=TW", factory.Urls[0]);
        Assert.Contains("/lookup?id=22&country=TW", factory.Urls[1]);
    }

    [Fact]
    public async Task KnownIdAndDuplicateReadersShareOneDetailCallAndNoCoverRequest()
    {
        var factory = new LocalFactory(_ => Reply(Row(42, url: "https://is1.mzstatic.com/image.jpg")));
        using var fetcher = factory.Create();
        var result = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            fetcher.FetchMatchedAsync("Example", ["Artist"], null, 200000, "art", "unused", false, 42)));
        Assert.All(result, row => { Assert.True(row.Success); Assert.True(row.ArtworkAvailable); Assert.Null(row.StorageKey); });
        Assert.Contains("/lookup?id=42&country=TW", Assert.Single(factory.Urls));
    }

    [Fact]
    public async Task SecondMarketIsOnlyUsedForAMissAndAmbiguousReleaseStopsWrites()
    {
        var factory = new LocalFactory(i => i == 1 ? Reply() : Reply(Row(1), Row(2, "Other")));
        using var fetcher = factory.Create("HK");
        var result = await fetcher.FetchMatchedAsync("Example", ["Artist"], null, 200000, "art", "unused");
        Assert.Equal("metadata_ambiguous", result.Error);
        Assert.Equal(2, result.Candidates!.Count);
        Assert.Equal(2, factory.Urls.Count);
        Assert.Contains("country=TW", factory.Urls[0]);
        Assert.Contains("country=HK", factory.Urls[1]);
    }

    [Fact]
    public async Task RateLimitIsNotAMissAndAnotherRequestCanCancelDuringCooldown()
    {
        var factory = new LocalFactory(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
            return response;
        });
        using var fetcher = factory.Create("HK");
        var first = await fetcher.FetchMatchedAsync("Example", ["Artist"], null, 200000, "art", "unused");
        Assert.Equal("metadata_source_unavailable", first.Error);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fetcher.FetchMatchedAsync("Example", ["Artist"], null, 200000, "art", "unused", cancel.Token));
        Assert.Single(factory.Urls);
    }

    [Theory]
    [InlineData("https://is1.mzstatic.com/image.jpg", 2)]
    [InlineData("https://is1.mzstatic.com.invalid/image.jpg", 1)]
    [InlineData("http://is1.mzstatic.com/image.jpg", 1)]
    public async Task InvalidArtworkCannotDiscardConfirmedRelease(string url, int requests)
    {
        var factory = new LocalFactory(i => i == 1 ? Reply(Row(1, url: url)) : Reply());
        using var fetcher = factory.Create();
        var result = await fetcher.FetchMatchedAsync("Example", ["Artist"], null, 200000, "art", "unused");
        Assert.True(result.Success);
        Assert.Equal("First", result.AlbumTitle);
        Assert.Equal(2008, result.ReleaseYear);
        Assert.Equal("artwork_unavailable", result.Error);
        Assert.Null(result.StorageKey);
        Assert.Equal(requests, factory.Urls.Count);
    }

    [Fact]
    public async Task ProviderEnrichmentResolvesAlbumlessIdentityAndRecordsEvidence()
    {
        var source = new MetadataRole();
        var (registry, health, orchestrator) = FrameworkFixtures.Build(FrameworkFixtures.Options(), source);
        var aggregate = new SearchAggregator(orchestrator, registry, []);
        var access = new ProviderAccessService(registry, orchestrator, health, NullLogger<ProviderAccessService>.Instance);
        using var enricher = new ProviderMetadataEnricher(aggregate, access,
            Options.Create(new MetadataLookupOptions { ProviderIntervalMilliseconds = 0 }));
        var item = new LibraryImportItem { Title = "晴天", ArtistsJson = "[\"周杰伦\"]", AlbumTitle = null,
            DurationMs = 269000, ContentHash = "known-file-hash", SourceProvider = "other" };
        MetadataMerge.RecordExisting(item, "title", item.Title, "embedded");
        MetadataMerge.RecordExisting(item, "artists", new[] { "周杰伦" }, "embedded");
        MetadataMerge.RecordExisting(item, "durationMs", item.DurationMs, "ffprobe");
        var result = await enricher.EnrichAsync(item, default);
        Assert.Contains("album", result);
        Assert.Equal("叶惠美", item.AlbumTitle);
        Assert.True(ImportScoringPolicy.HasCurrentMachineEvidence(item));
        Assert.Equal(1, source.Searches);
        Assert.Equal(1, source.Details);
    }

    private sealed class MetadataRole : IMusicProvider, IMusicSearchProvider, IMusicMetadataProvider
    {
        public int Searches { get; private set; }
        public int Details { get; private set; }
        public string ProviderName => "netease";
        public string TrackIdNamespace => "netease";
        public string? ConfigDisabledReason => null;
        public bool IsConfigEnabled => true;
        public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => FrameworkFixtures.AllCapabilities();
        public Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
        {
            Searches++;
            return Task.FromResult<IReadOnlyList<MusicTrack>>([FrameworkFixtures.Track(ProviderName)]);
        }
        public Task<MusicTrack?> GetTrackAsync(string id, CancellationToken cancellationToken = default)
        {
            Details++;
            return Task.FromResult<MusicTrack?>(FrameworkFixtures.Track(ProviderName));
        }
    }

    private sealed class LocalFactory(Func<int, HttpResponseMessage> respond) : IHttpClientFactory, IArtworkRenditionEncoder
    {
        public List<string> Urls { get; } = [];
        public ArtworkFetcher Create(string? fallback = null) => new(this, NullLogger<ArtworkFetcher>.Instance,
            Options.Create(new MetadataLookupOptions { ItunesFallbackMarket = fallback, ItunesIntervalMilliseconds = 0 }), this);
        public HttpClient CreateClient(string name) => new(new Handler(Urls, respond));
        public Task EncodeAsync(string source, string destination, int size, CancellationToken cancellationToken) =>
            throw new IOException("simulated decode failure");

        private sealed class Handler(List<string> urls, Func<int, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                urls.Add(request.RequestUri!.ToString());
                await Task.Yield();
                return respond(urls.Count);
            }
        }
    }
}
