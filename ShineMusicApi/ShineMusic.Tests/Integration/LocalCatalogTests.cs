using ShineMusic.Model.Entities;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Repository.Storage;
using ShineMusic.Service;
using ShineMusic.Tests.Acceptance;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>
/// The local-catalog read is deliberately exercised without an HTTP client or a
/// provider fake.  A successful result therefore proves that a caller can stop
/// before the first external search or download request.
/// </summary>
public sealed class LocalCatalogTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly string root = Path.Combine(Path.GetTempPath(), "shine-local-catalog-" + Guid.NewGuid().ToString("N"));

    public LocalCatalogTests()
    {
        db = database.CreateClient();
        Directory.CreateDirectory(root);
        db.CodeFirst.InitTables(typeof(Track), typeof(Artist), typeof(TrackArtist), typeof(Album),
            typeof(MediaAsset), typeof(CatalogMapping), typeof(LibraryImportItem), typeof(Lyric), typeof(Artwork));
    }

    [Fact]
    public async Task Verified_provider_mapping_and_content_hash_return_the_same_playable_track()
    {
        var track = SeedTrack("Local song", "Local artist", 180_000, published: true);
        var storage = Storage("audio/local.mp3");
        db.Insertable(new MediaAsset
        {
            TrackId = track.Id, StorageKey = "audio/local.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-local", BitrateKbps = 320, IsOriginal = true,
            IsPublished = true, IsPrimary = true
        }).ExecuteCommand();
        var mapping = CatalogKey.Create("itunes", "12345")!;
        Assert.Equal("confirmed", await CatalogMappings.ConfirmAsync(
            db, mapping, track.Id, "integration-test", default));

        var requests = new LocalCatalogRequest[]
        {
            new("Local song", ["Local artist"], null, 180_000, "itunes", "12345"),
            new(null, [], null, null, Hash: "hash-local")
        };
        var results = await LocalCatalog.LookupAsync(db, storage, requests, default);

        Assert.Equal(2, results.Count);
        Assert.All(results, result =>
        {
            Assert.Equal(track.Id, result.TrackId);
            Assert.Equal(track.Id, result.PlayableTrackId);
            Assert.False(result.StorageUnavailable);
            Assert.False(result.Ambiguous);
        });
    }

    [Fact]
    public async Task Private_mapping_is_reusable_only_by_its_owner()
    {
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var track = SeedTrack("Private song", "Owner", 200_000, published: false, owner);
        var storage = Storage("audio/private.mp3");
        db.Insertable(new MediaAsset
        {
            TrackId = track.Id, StorageKey = "audio/private.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-private", BitrateKbps = 256, IsOriginal = true,
            IsPublished = true, IsPrimary = true
        }).ExecuteCommand();
        var mapping = CatalogKey.Create("qq", "private-mid")!;
        Assert.Equal("confirmed", await CatalogMappings.ConfirmAsync(
            db, mapping, track.Id, "owner-review", default, owner));

        var ownerResult = Assert.Single(await LocalCatalog.LookupAsync(db, storage,
            [new("Private song", ["Owner"], null, 200_000, "qq", "private-mid", OwnerId: owner)], default));
        Assert.Equal(track.Id, ownerResult.TrackId);
        Assert.Equal(track.Id, ownerResult.PlayableTrackId);

        var batch = await LocalCatalog.LookupAsync(db, storage,
            [new("Private song", ["Owner"], null, 200_000, "qq", "private-mid", OwnerId: stranger),
             new(null, [], null, null, Hash: "hash-private", OwnerId: owner),
             new(null, [], null, null, Hash: "hash-private", OwnerId: stranger),
             new(null, [], null, null, Hash: "hash-private"),
             new("Private song", ["Owner"], null, 200_000, "qq", "private-mid", OwnerId: owner),
             new("Private song", ["Owner"], null, 200_000, "qq", "private-mid")], default);
        Assert.Equal(track.Id, batch[1].PlayableTrackId);
        Assert.Equal(track.Id, batch[4].PlayableTrackId);
        Assert.True(batch[4].VerifiedMapping);
        foreach (var index in new[] { 0, 2, 3, 5 })
        {
            Assert.Null(batch[index].TrackId);
            Assert.Null(batch[index].PlayableTrackId);
            Assert.Empty(batch[index].CandidateTrackIds ?? []);
        }
    }

    [Fact]
    public async Task A_missing_file_and_an_unavailable_library_root_have_different_retry_semantics()
    {
        var track = SeedTrack("Unavailable song", "Local artist", 180_000, published: true);
        db.Insertable(new MediaAsset
        {
            TrackId = track.Id, StorageKey = "audio/missing.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-missing", BitrateKbps = 192, IsOriginal = true,
            IsPublished = true, IsPrimary = true
        }).ExecuteCommand();

        var storage = Storage();
        var request = new LocalCatalogRequest("Unavailable song", ["Local artist"], null, 180_000, Hash: "hash-missing");
        var missing = Assert.Single(await LocalCatalog.LookupAsync(db, storage, [request], default));
        Assert.Equal(track.Id, missing.TrackId);
        Assert.Null(missing.PlayableTrackId);
        Assert.False(missing.StorageUnavailable);
        Assert.Equal("missing", missing.AudioStatus);

        Directory.Delete(storage.LibraryRoot);
        var result = Assert.Single(await LocalCatalog.LookupAsync(db, storage, [request], default));
        Assert.Equal(track.Id, result.TrackId);
        Assert.Null(result.PlayableTrackId);
        Assert.True(result.StorageUnavailable);
    }

    [Fact]
    public async Task Low_quality_asset_is_not_reused_when_the_request_requires_a_higher_bitrate()
    {
        var track = SeedTrack("Low bitrate song", "Local artist", 180_000, published: true);
        var storage = Storage("audio/low.mp3");
        db.Insertable(new MediaAsset
        {
            TrackId = track.Id, StorageKey = "audio/low.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-low", BitrateKbps = 128, IsOriginal = true,
            IsPublished = true, IsPrimary = true
        }).ExecuteCommand();

        var result = Assert.Single(await LocalCatalog.LookupAsync(db, storage,
            [new("Low bitrate song", ["Local artist"], null, 180_000,
                MinimumBitrateKbps: 320, RequireOriginal: true)], default));

        Assert.Equal(track.Id, result.TrackId);
        Assert.Null(result.PlayableTrackId);
        Assert.Equal("quality_low", result.AudioStatus);
    }

    [Fact]
    public async Task Two_visible_recordings_with_the_same_identity_are_ambiguous()
    {
        var first = SeedTrack("Ambiguous song", "Same artist", 210_000, published: true);
        var second = SeedTrack("Ambiguous song", "Same artist", 210_000, published: true);
        var storage = Storage("audio/ambiguous-1.mp3", "audio/ambiguous-2.mp3");
        db.Insertable(new MediaAsset
        {
            TrackId = first.Id, StorageKey = "audio/ambiguous-1.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-ambiguous-1", IsOriginal = true, IsPublished = true, IsPrimary = true
        }).ExecuteCommand();
        db.Insertable(new MediaAsset
        {
            TrackId = second.Id, StorageKey = "audio/ambiguous-2.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-ambiguous-2", IsOriginal = true, IsPublished = true, IsPrimary = true
        }).ExecuteCommand();

        var result = Assert.Single(await LocalCatalog.LookupAsync(db, storage,
            [new("Ambiguous song", ["Same artist"], null, 210_000)], default));

        Assert.True(result.Ambiguous);
        Assert.Null(result.PlayableTrackId);
    }

    [Fact]
    public async Task Recycled_track_is_not_returned_from_a_stale_mapping()
    {
        var track = SeedTrack("Recycled song", "Local artist", 180_000, published: true);
        var mapping = CatalogKey.Create("netease", "9988")!;
        Assert.Equal("confirmed", await CatalogMappings.ConfirmAsync(
            db, mapping, track.Id, "integration-test", default));
        track.IsRecycled = true;
        db.Updateable(track).UpdateColumns(item => item.IsRecycled).ExecuteCommand();

        var result = Assert.Single(await LocalCatalog.LookupAsync(db, null,
            [new("Recycled song", ["Local artist"], null, 180_000, "netease", "9988")], default));
        Assert.Null(result.TrackId);
        Assert.Null(result.PlayableTrackId);
    }

    [Theory]
    [InlineData("Different song", "Expected artist", 180_000)]
    [InlineData("Mapped song", "Different artist", 180_000)]
    [InlineData("Mapped song", "Expected artist", 190_001)]
    public async Task Verified_mapping_does_not_override_conflicting_requested_identity(
        string title, string artist, long durationMs)
    {
        var track = SeedTrack("Mapped song", "Expected artist", 180_000, published: true);
        var storage = Storage("audio/mapped.mp3");
        db.Insertable(new MediaAsset
        {
            TrackId = track.Id, StorageKey = "audio/mapped.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = "hash-mapped", BitrateKbps = 320, IsOriginal = true,
            IsPublished = true, IsPrimary = true
        }).ExecuteCommand();
        var mapping = CatalogKey.Create("netease", "mapping-identity-check")!;
        Assert.Equal("confirmed", await CatalogMappings.ConfirmAsync(
            db, mapping, track.Id, "integration-test", default));

        var result = Assert.Single(await LocalCatalog.LookupAsync(db, storage,
            [new(title, [artist], null, durationMs, "netease", "mapping-identity-check")], default));

        Assert.Null(result.PlayableTrackId);
        Assert.True(result.Ambiguous || result.TrackId is null,
            "A persisted provider mapping must never silence contradictory title, artist or duration evidence.");
    }

    private Track SeedTrack(string title, string artistName, long durationMs, bool published, Guid? owner = null)
    {
        var artist = new Artist { Name = artistName };
        var track = new Track
        {
            Title = title, DurationMs = durationMs, PublishedAt = published ? DateTimeOffset.UtcNow : null,
            OwnerUserId = owner
        };
        db.Insertable(artist).ExecuteCommand();
        db.Insertable(track).ExecuteCommand();
        db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        return track;
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    private LocalAudioStorage Storage(params string[] availableKeys)
    {
        var options = Options.Create(new StorageOptions
        {
            LibraryRoot = Path.Combine(root, "library"),
            QuarantineRoot = Path.Combine(root, "quarantine")
        });
        var environment = new TestEnvironment { ContentRootPath = root };
        Directory.CreateDirectory(options.Value.LibraryRoot);
        foreach (var key in availableKeys)
        {
            var path = Path.Combine(options.Value.LibraryRoot, key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [0x49, 0x44, 0x33]);
        }
        return new LocalAudioStorage(new LibraryStoragePaths(options, environment),
            new QuarantineStoragePaths(options, environment));
    }
}
