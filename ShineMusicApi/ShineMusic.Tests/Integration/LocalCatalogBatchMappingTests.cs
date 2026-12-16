using System.Diagnostics;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Repository.Storage;
using ShineMusic.Service;
using ShineMusic.Tests.Acceptance;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;
using Xunit.Abstractions;

namespace ShineMusic.Tests.Integration;

[Collection("Source download database acceptance")]
public sealed class LocalCatalogBatchMappingTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly ITestOutputHelper output;
    private readonly string root = Path.Combine(Path.GetTempPath(), "shine-local-mapping-batch-" + Guid.NewGuid().ToString("N"));
    private readonly LocalAudioStorage storage;

    public LocalCatalogBatchMappingTests(ITestOutputHelper output)
    {
        this.output = output;
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(Artist), typeof(TrackArtist), typeof(Album),
            typeof(MediaAsset), typeof(CatalogMapping));
        SqlSugarSchemaBootstrap.EnsureCatalogMappingIndexes(db);
        var options = Options.Create(new StorageOptions
        {
            LibraryRoot = Path.Combine(root, "library"), QuarantineRoot = Path.Combine(root, "quarantine")
        });
        Directory.CreateDirectory(options.Value.LibraryRoot);
        File.WriteAllBytes(Path.Combine(options.Value.LibraryRoot, "fixture.mp3"), [0x49, 0x44, 0x33]);
        var environment = new TestEnvironment { ContentRootPath = root };
        storage = new LocalAudioStorage(new LibraryStoragePaths(options, environment),
            new QuarantineStoragePaths(options, environment));
    }

    [Fact]
    public async Task Mapped_batch_crosses_400_keys_preserving_order_duplicates_and_verified_results()
    {
        var tracks = await SeedMappedTracksAsync(401);
        // Title and mapping reads both collect these tracks. Duplicate collection must not
        // cause duplicate-key errors when indexing, nor change the request result order.
        var ordered = tracks.Reverse().Concat([tracks[200], tracks[0]]).ToArray();
        var requests = ordered.Select(track => Request(track)).ToArray();
        var results = await LocalCatalog.LookupAsync(db, storage, requests, default);

        Assert.Equal(ordered.Select(track => (Guid?)track.Id), results.Select(result => result.PlayableTrackId));
        Assert.All(results, AssertVerifiedPlayable);
    }

    [Fact]
    public async Task Same_provider_key_keeps_public_and_owner_private_bindings_separate_in_one_batch()
    {
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var publicTrack = (await SeedMappedTracksAsync(1))[0];
        var privateTrack = new Track
        {
            Title = publicTrack.Title, DurationMs = publicTrack.DurationMs, OwnerUserId = owner
        };
        db.Insertable(privateTrack).ExecuteCommand();
        var artistId = db.Queryable<Artist>().Single().Id;
        db.Insertable(new TrackArtist { TrackId = privateTrack.Id, ArtistId = artistId }).ExecuteCommand();
        db.Insertable(Asset(privateTrack.Id)).ExecuteCommand();
        var key = CatalogKey.Create("netease", publicTrack.Id.ToString("N"))!;
        Assert.Equal("confirmed", await CatalogMappings.ConfirmAsync(db, key, privateTrack.Id,
            "batch-owner-test", default, owner));

        var results = await LocalCatalog.LookupAsync(db, storage,
            [Request(publicTrack, owner), Request(publicTrack, stranger), Request(publicTrack),
             Request(publicTrack, owner)], default);

        Assert.Equal(new Guid?[] { privateTrack.Id, publicTrack.Id, publicTrack.Id, privateTrack.Id },
            results.Select(result => result.PlayableTrackId));
        Assert.All(results, AssertVerifiedPlayable);
    }

    [Theory]
    [InlineData("audio_hash")]
    [InlineData("title")]
    public async Task Id_lookup_still_rejects_a_mapping_whose_recording_evidence_changed(string changedField)
    {
        var tracks = await SeedMappedTracksAsync(3);
        var stale = tracks[1];
        if (changedField == "audio_hash")
            db.Updateable<MediaAsset>().SetColumns(asset => asset.ContentHash == "replacement-hash")
                .Where(asset => asset.TrackId == stale.Id).ExecuteCommand();
        else
        {
            stale.Title = "Current title after verification";
            db.Updateable(stale).UpdateColumns(track => track.Title).ExecuteCommand();
        }

        // The request agrees with the current track, so rejection proves that ID lookup
        // still checks the saved verification evidence, rather than only request identity.
        var results = await LocalCatalog.LookupAsync(db, storage, tracks.Select(track => Request(track)).ToArray(), default);

        AssertVerifiedPlayable(results[0]);
        AssertVerifiedPlayable(results[2]);
        Assert.Null(results[1].TrackId);
        Assert.Null(results[1].PlayableTrackId);
        Assert.False(results[1].VerifiedMapping);
        Assert.Equal("identity_conflict", results[1].Reason);
        Assert.Equal(new[] { stale.Id }, results[1].CandidateTrackIds);
    }

    [Theory]
    [Trait("Category", "Scale")]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(5000)]
    public async Task Mapped_batch_reports_repeated_cpu_and_allocation_samples_with_chunk_bounded_reads(int size)
    {
        var tracks = await SeedMappedTracksAsync(size);
        var requests = tracks.Reverse().Select(track => Request(track)).ToArray();
        var expected = tracks.Reverse().Select(track => (Guid?)track.Id).ToArray();
        await LocalCatalog.LookupAsync(db, storage, requests, default);
        var samples = new List<(double ElapsedMs, double CpuMs, long AllocatedBytes)>();
        using var process = Process.GetCurrentProcess();
        for (var iteration = 0; iteration < 5; iteration++)
        {
            var selects = 0;
            db.Aop.OnLogExecuting = (sql, _) =>
            {
                if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) selects++;
            };
            try
            {
                process.Refresh();
                var cpuBefore = process.TotalProcessorTime;
                var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                var stopwatch = Stopwatch.StartNew();
                var results = await LocalCatalog.LookupAsync(db, storage, requests, default);
                stopwatch.Stop();
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                process.Refresh();
                samples.Add((stopwatch.Elapsed.TotalMilliseconds,
                    (process.TotalProcessorTime - cpuBefore).TotalMilliseconds, allocated));
                Assert.Equal(expected, results.Select(result => result.PlayableTrackId));
                Assert.All(results, AssertVerifiedPlayable);
                // Mapping, title, mapped-ID, artist and asset reads each use 400-key batches.
                Assert.InRange(selects, 1, 5 * ((size + 399) / 400));
            }
            finally { db.Aop.OnLogExecuting = null; }
        }

        output.WriteLine($"Mapped batch size={size}; warmup=1, samples=5; unique titles, one mapping and published asset per track; reversed request order.");
        output.WriteLine($"median elapsedMs={samples.Select(sample => sample.ElapsedMs).Order().ElementAt(2):F3}; median processCpuMs={samples.Select(sample => sample.CpuMs).Order().ElementAt(2):F3}; median managedAllocatedBytes={samples.Select(sample => sample.AllocatedBytes).Order().ElementAt(2)}");
        output.WriteLine("Observations include SQL, identity checks and local file reads. Process CPU/allocation counters include test-host activity; they exclude the separate PostgreSQL process and native allocations. No timing or allocation threshold is asserted.");
    }

    private async Task<Track[]> SeedMappedTracksAsync(int count)
    {
        var artist = new Artist { Name = "Batch mapping artist" };
        var tracks = Enumerable.Range(0, count).Select(index => new Track
        {
            Title = "Batch mapping song " + index, DurationMs = 180_000,
            PublishedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
        }).ToArray();
        db.Insertable(artist).ExecuteCommand();
        foreach (var batch in tracks.Chunk(400))
        {
            db.Insertable(batch).ExecuteCommand();
            db.Insertable(batch.Select(track => new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ToArray())
                .ExecuteCommand();
            db.Insertable(batch.Select(track => Asset(track.Id)).ToArray()).ExecuteCommand();
        }
        var confirmed = await CatalogMappings.ConfirmBatchAsync(db, tracks.Select(track =>
            (CatalogKey.Create("netease", track.Id.ToString("N"))!, track.Id)), "batch-mapping-test", default);
        Assert.Equal(count, confirmed.Count);
        Assert.All(confirmed, outcome => Assert.Equal("confirmed", outcome));
        return tracks;
    }

    private static MediaAsset Asset(Guid trackId) => new()
    {
        TrackId = trackId, StorageKey = "fixture.mp3", Container = "mp3", Codec = "mp3",
        ContentHash = trackId.ToString("N"), BitrateKbps = 320, IsOriginal = true,
        IsPublished = true, IsPrimary = true
    };

    private static LocalCatalogRequest Request(Track track, Guid? owner = null) =>
        new(track.Title, ["Batch mapping artist"], null, track.DurationMs, "netease", track.Id.ToString("N"), OwnerId: owner);

    private static void AssertVerifiedPlayable(LocalCatalogResult result)
    {
        Assert.True(result.VerifiedMapping);
        Assert.True(result.Matched);
        Assert.False(result.Ambiguous);
        Assert.Equal(result.TrackId, result.PlayableTrackId);
        Assert.Equal("playable", result.AudioStatus);
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }
}
