using ShineMusic.Model.Entities;
using ShineMusic.Service;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class SongRequestPublicationConflictTests
{
    [Fact]
    public async Task Reusing_an_existing_asset_returns_conflict_and_rolls_back_when_the_linked_request_closes()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(f);
        f.Db.CodeFirst.InitTables<SongRequestRecord, SongRequestEventRecord, UserNotification>();
        var item = await ImportPublicationRetryTests.SeedAsync(f);
        var request = new SongRequestRecord
        {
            Title = item.Title!, NormalizedTitle = item.Title!.Trim().ToUpperInvariant(),
            ArtistName = "Artist", NormalizedArtistName = "ARTIST",
            CreatedByUserId = Guid.NewGuid(), Status = SongRequestStatuses.InProgress
        };
        await f.Db.Insertable(request).ExecuteCommandAsync();
        item.Isrc = "USABC2600001";
        item.Status = LibraryImportItemStatuses.ReadyToPublish;
        item.IsMetadataReviewed = true;
        item.SongRequestId = request.Id;
        await f.Db.Updateable(item).ExecuteCommandAsync();
        var track = new Track
        {
            Title = item.Title!, Isrc = item.Isrc, DurationMs = item.DurationMs,
            PublishedAt = DateTimeOffset.UtcNow
        };
        var artist = new Artist { Name = "Artist" };
        await f.Db.Insertable(track).ExecuteCommandAsync();
        await f.Db.Insertable(artist).ExecuteCommandAsync();
        await f.Db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommandAsync();
        var asset = new MediaAsset
        {
            TrackId = track.Id, StorageKey = "existing.mp3", ContentHash = "existing",
            Codec = "mp3", Container = "mp3", BitrateKbps = Math.Max(320, item.BitrateKbps ?? 0),
            IsPublished = true, IsPrimary = true, IsOriginal = true
        };
        Assert.False(AssetReplacementPolicy.IsUpgrade(asset, item));
        await f.Db.Insertable(asset).ExecuteCommandAsync();
        await File.WriteAllBytesAsync(Path.Combine(f.Root, asset.StorageKey), new byte[4096]);
        using var concurrent = new SqlSugarClient(f.Db.CurrentConnectionConfig);
        var requestClosedDuringPublication = false;
        f.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            // The initial request check has completed. This is the first fenced mutation in
            // AssetReplacementService's reuse transaction, before fulfillment is committed.
            if (requestClosedDuringPublication || f.Db.Ado.Transaction is null
                || !sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("library_import_items", StringComparison.OrdinalIgnoreCase)) return;
            requestClosedDuringPublication = true;
            Assert.Equal(1, concurrent.Updateable<SongRequestRecord>()
                .SetColumns(row => row.Status == SongRequestStatuses.Declined)
                .SetColumns(row => row.AdminNote == "Closed by another administrator")
                .SetColumns(row => row.UpdatedAtUtc == DateTime.UtcNow)
                .Where(row => row.Id == request.Id && row.Status == SongRequestStatuses.InProgress)
                .ExecuteCommand());
        };

        ImportPublishResult result;
        try
        {
            result = await ImportPublicationRetryTests.Publisher(f).PublishAsync(item,
                new ImportPublishContext(Guid.NewGuid(), "request-closed-during-reuse", false), false, null, default);
        }
        finally { f.Db.Aop.OnLogExecuting = null; }

        Assert.True(requestClosedDuringPublication, "The test must close the request inside the asset reuse transaction.");
        Assert.False(result.Succeeded);
        Assert.Equal(ImportPublishErrorKind.Conflict, result.Error!.Kind);
        var savedItem = f.Db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Equal(LibraryImportItemStatuses.ReadyToPublish, savedItem.Status);
        Assert.Null(savedItem.PublishedTrackId);
        Assert.Equal(LibraryImportItemStatuses.ReadyToPublish, item.Status);
        Assert.Null(item.PublishedTrackId);
        var savedRequest = f.Db.Queryable<SongRequestRecord>().Single(row => row.Id == request.Id);
        Assert.Equal(SongRequestStatuses.Declined, savedRequest.Status);
        Assert.Equal("Closed by another administrator", savedRequest.AdminNote);
        Assert.Null(savedRequest.MatchedTrackId);
        Assert.Empty(f.Db.Queryable<CatalogMapping>().ToList());
        Assert.Empty(f.Db.Queryable<SongRequestEventRecord>().ToList());
        Assert.Empty(f.Db.Queryable<UserNotification>().ToList());
        Assert.Empty(f.Db.Queryable<AdminAuditEntry>().ToList());
        Assert.Equal(track.Id, Assert.Single(f.Db.Queryable<Track>().ToList()).Id);
        Assert.Equal(asset.Id, Assert.Single(f.Db.Queryable<MediaAsset>().ToList()).Id);
    }
}
