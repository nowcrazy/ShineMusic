using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Acceptance;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class CatalogMetadataMaintenanceTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly Guid actor = Guid.NewGuid();
    private readonly string root = Directory.CreateTempSubdirectory("shine-maintenance-").FullName;
    private readonly CatalogMetadataMaintenanceService service;
    private readonly FakeSource source = new();

    public CatalogMetadataMaintenanceTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(TrackArtist), typeof(Artist), typeof(TrackGenre),
            typeof(Genre), typeof(Album), typeof(Artwork), typeof(MediaAsset), typeof(LibraryImportItem),
            typeof(CatalogMetadataOperation));
        var paths = new LibraryStoragePaths(Options.Create(new StorageOptions { LibraryRoot = root }),
            new TestEnvironment { ContentRootPath = root });
        service = new(db, new ArtworkFetcher(source, NullLogger<ArtworkFetcher>.Instance),
            paths, Options.Create(new SourceDownloadOptions()), NullLogger<CatalogMetadataMaintenanceService>.Instance,
            Options.Create(new MetadataLookupOptions { ItunesIntervalMilliseconds = 0 }));
    }

    [Fact]
    public async Task PreviewIsReadOnlyAndScopedAndApplyIsIdempotent()
    {
        var (track, linked) = Seed();
        var untouched = Seed();
        var namesake = new Album { Title = "Edition" };
        db.Insertable(namesake).ExecuteCommand();
        var row = await Preview(track.Id);
        Assert.Equal("preview", row.Status);
        Assert.Equal(41, row.OriginalScore);
        Assert.NotNull(row.EstimatedScore);
        Assert.Null(db.Queryable<Track>().Single(t => t.Id == track.Id).AlbumId);
        Assert.Empty(db.Queryable<CatalogMetadataOperation>().ToList());
        Assert.Equal(41, db.Queryable<LibraryImportItem>().Single(i => i.Id == linked.Id).AutoScore);
        Assert.Single(source.Paths);

        var applied = await Apply(row);
        Assert.Equal("applied", applied.Status);
        Assert.Equal(row.EstimatedScore, applied.EstimatedScore);
        var current = db.Queryable<Track>().Single(t => t.Id == track.Id);
        Assert.NotNull(current.AlbumId);
        Assert.NotEqual(namesake.Id, current.AlbumId);
        Assert.Equal(2021, current.ReleaseYear);
        Assert.Equal(track.PublishedAt, current.PublishedAt);
        Assert.NotNull(current.MetadataAuditJson);
        Assert.Null(db.Queryable<Track>().Single(t => t.Id == untouched.Track.Id).ReleaseYear);
        var item = db.Queryable<LibraryImportItem>().Single(i => i.Id == linked.Id);
        Assert.Equal(2021, item.ReleaseYear);
        Assert.Equal("Edition", item.AlbumTitle);
        Assert.Equal(linked.SourceStorageKey, item.SourceStorageKey);
        Assert.Equal(row.EstimatedScore, item.AutoScore);
        using var assessment = JsonDocument.Parse(item.AutoScoreBreakdownJson!);
        Assert.Equal(41, assessment.RootElement.GetProperty("publishedScore").GetProperty("total").GetInt32());
        Assert.Equal("already_applied", (await Apply(row)).Status);
        Assert.Single(db.Queryable<CatalogMetadataOperation>().ToList());
        Assert.Equal(applied.OperationId, (await Preview(track.Id)).OperationId);

        db.Updateable<Track>().SetColumns(t => t.RegionCategory == "华语").Where(t => t.Id == track.Id).ExecuteCommand();
        var rollback = await Undo(applied);
        Assert.Equal("rolled_back", rollback.Status);
        Assert.Equal("rolled_back", (await Undo(applied)).Status);
        var restored = db.Queryable<Track>().Single(t => t.Id == track.Id);
        Assert.Equal("华语", restored.RegionCategory);
        Assert.Null(restored.AlbumId);
        Assert.Null(restored.ReleaseYear);
        Assert.Null(restored.MetadataAuditJson);
        Assert.Empty(db.Queryable<TrackGenre>().Where(t => t.TrackId == track.Id).ToList());
        var restoredItem = db.Queryable<LibraryImportItem>().Single(i => i.Id == item.Id);
        Assert.Null(restoredItem.AlbumTitle);
        Assert.Equal(41, restoredItem.AutoScore);
        Assert.Equal(linked.AutoScoreBreakdownJson, restoredItem.AutoScoreBreakdownJson);
        Assert.Equal("conflict", (await Apply(row)).Status);
    }

    [Fact]
    public async Task LaterEditsInvalidatePreviewAndPreventRollbackOfModifiedValues()
    {
        var (track, _) = Seed();
        var row = await Preview(track.Id);
        db.Updateable<Track>().SetColumns(t => t.TrackNumber == 8).Where(t => t.Id == track.Id).ExecuteCommand();
        Assert.Equal("conflict", (await Apply(row)).Status);
        Assert.Empty(db.Queryable<CatalogMetadataOperation>().ToList());
        var applied = await Apply(await Preview(track.Id));
        Assert.Equal("applied", applied.Status);
        db.Updateable<Track>().SetColumns(t => t.ReleaseYear == 2010).Where(t => t.Id == track.Id).ExecuteCommand();
        var rollback = await Undo(applied);
        Assert.Equal("conflict", rollback.Status);
        Assert.Contains("later_edit", rollback.Issues);
        Assert.Equal(2010, db.Queryable<Track>().Single(t => t.Id == track.Id).ReleaseYear);
    }

    [Fact]
    public async Task LockedFieldsAndPrivateTracksAreExcludedAndInvalidLinksAreReported()
    {
        var (track, linked) = Seed();
        MetadataMerge.Manual(linked, "releaseYear", null);
        db.Updateable(linked).UpdateColumns(i => i.MetadataAuditJson).ExecuteCommand();
        var invalid = Seed();
        db.Updateable<LibraryImportItem>().SetColumns(i => i.ContentHash == "other")
            .Where(i => i.Id == invalid.Linked.Id).ExecuteCommand();
        var priv = new Track { Title = "Private", OwnerUserId = Guid.NewGuid() };
        db.Insertable(priv).ExecuteCommand();
        var preview = await service.PreviewAsync(new([priv.Id, invalid.Track.Id, track.Id]), default);
        Assert.Equal("unavailable", preview.Items[0].Status);
        Assert.Contains("invalid_link", preview.Items[1].Issues);
        Assert.DoesNotContain(preview.Items[2].Changes, c => c.Field.EndsWith("releaseYear", StringComparison.Ordinal));
        Assert.Equal("applied", (await Apply(preview.Items[2])).Status);
        Assert.Null(db.Queryable<Track>().Single(t => t.Id == track.Id).ReleaseYear);
        Assert.Null(db.Queryable<LibraryImportItem>().Single(i => i.Id == linked.Id).ReleaseYear);
        Assert.DoesNotContain(source.Paths, p => p.Contains("Private", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedImportIsOnlyRepairedByExplicitChoiceWithVerifiedOriginal(bool hasAttempt)
    {
        var (track, item) = Seed();
        item.Status = LibraryImportItemStatuses.ProcessingFailed;
        item.ErrorCode = "old_failure";
        item.AttemptId = hasAttempt ? Guid.NewGuid() : null;
        db.Updateable(item).UpdateColumns(i => new { i.Status, i.ErrorCode, i.AttemptId }).ExecuteCommand();
        var preview = await Preview(track.Id);
        Assert.True(preview.CanRepairStatus);
        Assert.Null(preview.OriginalScore);
        Assert.Equal("applied", (await Apply(preview)).Status);
        Assert.Equal(LibraryImportItemStatuses.ProcessingFailed, db.Queryable<LibraryImportItem>().Single(i => i.Id == item.Id).Status);
        var applied = await Apply(await Preview(track.Id), true);
        Assert.Equal("applied", applied.Status);
        var repaired = db.Queryable<LibraryImportItem>().Single(i => i.Id == item.Id);
        Assert.Equal(LibraryImportItemStatuses.Published, repaired.Status);
        Assert.Null(repaired.ErrorCode);
        Assert.Equal(item.AttemptId, repaired.AttemptId);
        Assert.Equal("rolled_back", (await Undo(applied)).Status);
        var reverted = db.Queryable<LibraryImportItem>().Single(i => i.Id == item.Id);
        Assert.Equal(LibraryImportItemStatuses.ProcessingFailed, reverted.Status);
        Assert.Equal("old_failure", reverted.ErrorCode);
        Assert.Equal(item.AttemptId, reverted.AttemptId);
        var valid = await Preview(track.Id);
        Assert.True(valid.CanRepairStatus);
        File.WriteAllText(Path.Combine(root, item.OriginalStorageKey!), "different bytes");
        Assert.False((await Preview(track.Id)).CanRepairStatus);
        var before = Snapshot(db);
        Assert.Equal("conflict", (await Apply(valid, true)).Status);
        Assert.Equal(before, Snapshot(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveLeaseBlocksBothStaleAndFreshMaintenanceWithoutChangingTheCatalog(bool repair)
    {
        var (track, item) = Seed();
        if (repair)
        {
            item.Status = LibraryImportItemStatuses.ProcessingFailed;
            item.ErrorCode = "old_failure";
            db.Updateable(item).UpdateColumns(i => new { i.Status, i.ErrorCode }).ExecuteCommand();
        }
        var preview = await Preview(track.Id);
        Assert.Equal(repair, preview.CanRepairStatus);
        SetLease(item, DateTime.UtcNow.AddMinutes(5));
        var before = Snapshot(db);
        var rejected = await Apply(preview, repair);
        Assert.Equal("conflict", rejected.Status);
        Assert.Contains("version_conflict", rejected.Issues);
        var leased = await Preview(track.Id);
        Assert.Equal("conflict", leased.Status);
        Assert.False(leased.CanRepairStatus);
        Assert.Empty(leased.Changes);
        Assert.Equal("conflict", (await Apply(leased)).Status);
        Assert.Equal(before, Snapshot(db));

        SetLease(item, DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal("applied", (await Apply(await Preview(track.Id), repair)).Status);
    }

    [Fact]
    public async Task RollbackCannotOverwriteAnActiveWorkerLease()
    {
        var (track, item) = Seed();
        var applied = await Apply(await Preview(track.Id));
        Assert.Equal("applied", applied.Status);
        SetLease(item, DateTime.UtcNow.AddMinutes(5));
        var before = Snapshot(db);
        var rejected = await Undo(applied);
        Assert.Equal("conflict", rejected.Status);
        Assert.Contains("version_conflict", rejected.Issues);
        Assert.Equal(before, Snapshot(db));
    }

    [Fact]
    public async Task ConcurrentClaimDuringApplyRollsBackTrackAlbumScoreAndAuditWrites()
    {
        var (track, item) = Seed();
        var preview = await Preview(track.Id);
        Assert.Contains(preview.Changes, change => change.Field == "album");
        string? expected = null;
        // Claim on a second connection after the maintenance transaction wrote its catalog changes.
        db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (expected is not null || !sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("library_import_items", StringComparison.OrdinalIgnoreCase)) return;
            using var worker = database.CreateClient();
            var attempt = Guid.NewGuid();
            Assert.Equal(1, worker.Updateable<LibraryImportItem>().SetColumns(i => i.AttemptId == attempt)
                .Where(i => i.Id == item.Id).ExecuteCommand());
            expected = Snapshot(worker);
        };

        var result = await Apply(preview);
        Assert.NotNull(expected);
        Assert.Equal("conflict", result.Status);
        Assert.Contains("version_conflict", result.Issues);
        Assert.Equal(expected, Snapshot(db));
    }

    private void SetLease(LibraryImportItem item, DateTime until)
    {
        item.AttemptId ??= Guid.NewGuid();
        item.WorkerId = "test-worker";
        item.LeaseUntilUtc = until;
        db.Updateable(item).UpdateColumns(i => new { i.AttemptId, i.WorkerId, i.LeaseUntilUtc }).ExecuteCommand();
    }

    private static string Snapshot(SqlSugarClient client) => JsonSerializer.Serialize(new
    {
        Track = client.Queryable<Track>().Single(),
        Import = client.Queryable<LibraryImportItem>().Single(),
        Albums = client.Queryable<Album>().ToList(),
        Genres = client.Queryable<Genre>().ToList(),
        Links = client.Queryable<TrackGenre>().ToList(),
        Artwork = client.Queryable<Artwork>().ToList(),
        Operations = client.Queryable<CatalogMetadataOperation>().OrderBy(row => row.Id).ToList()
    });

    [Fact]
    public async Task InvalidScopeRejectedAndSingleConflictDoesNotBlockOtherSelectedRows()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => service.PreviewAsync(new([]), default));
        var a = Seed();
        var b = Seed();
        var preview = await service.PreviewAsync(new([a.Track.Id, b.Track.Id]), default);
        db.Updateable<Track>().SetColumns(t => t.IsRecycled == true).Where(t => t.Id == a.Track.Id).ExecuteCommand();
        var rows = await service.ApplyAsync(new(preview.Items.Select(i => new CatalogMetadataSelection(i.TrackId, i.Version)).ToArray()), actor, default);
        Assert.Equal("unavailable", rows.Items[0].Status);
        Assert.Equal("applied", rows.Items[1].Status);
        Assert.Single(db.Queryable<CatalogMetadataOperation>().ToList());
    }

    private (Track Track, LibraryImportItem Linked) Seed()
    {
        var artist = new Artist { Name = "Singer" };
        db.Insertable(artist).ExecuteCommand();
        var track = new Track { Title = "Song", PublishedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z"), DurationMs = 180000 };
        db.Insertable(track).ExecuteCommand();
        db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        var key = $"{track.Id:N}.mp3";
        var bytes = track.Id.ToByteArray();
        File.WriteAllBytes(Path.Combine(root, key), bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        db.Insertable(new MediaAsset { TrackId = track.Id, IsPublished = true, IsPrimary = true, IsOriginal = true,
            StorageKey = key, Container = "mp3", Codec = "mp3", ContentHash = hash }).ExecuteCommand();
        var linked = new LibraryImportItem { DisplayName = "sample.mp3", SourceStorageKey = "quarantine/input.mp3",
            ContentHash = hash, OriginalStorageKey = key, PublishedTrackId = track.Id, Status = LibraryImportItemStatuses.Published,
            AutoScore = 41, Title = track.Title, ArtistsJson = "[\"Singer\"]", DurationMs = track.DurationMs };
        db.Insertable(linked).ExecuteCommand();
        return (track, linked);
    }

    private async Task<CatalogMetadataRow> Preview(Guid id) =>
        Assert.Single((await service.PreviewAsync(new([id]), default)).Items);
    private async Task<CatalogMetadataRow> Apply(CatalogMetadataRow row, bool repair = false) =>
        Assert.Single((await service.ApplyAsync(new([new(row.TrackId, row.Version, repair)]), actor, default)).Items);
    private async Task<CatalogMetadataRow> Undo(CatalogMetadataRow row) =>
        Assert.Single((await service.RollbackAsync(new([row.OperationId!.Value]), actor, default)).Items);

    private sealed class FakeSource : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Paths { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"resultCount":1,"results":[{"trackId":1234,"artistName":"Singer","trackName":"Song",
                    "collectionName":"Edition","releaseDate":"2021-04-01","trackTimeMillis":180000,
                    "primaryGenreName":"Pop","trackNumber":1,"discNumber":2}]}
                    """)
            });
        }
    }

    public void Dispose()
    {
        source.Dispose();
        db.Dispose();
        database.Dispose();
        Directory.Delete(root, recursive: true);
    }
}
