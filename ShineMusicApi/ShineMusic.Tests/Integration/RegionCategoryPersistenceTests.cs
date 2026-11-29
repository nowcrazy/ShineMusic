using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using SqlSugar;
using ShineMusic.Tests.Infrastructure;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class RegionCategoryPersistenceTests : IDisposable
{
    private readonly Guid actor = Guid.NewGuid();
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;

    public RegionCategoryPersistenceTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(TrackArtist), typeof(Artist), typeof(TrackGenre), typeof(Genre),
            typeof(Album), typeof(Artwork), typeof(MediaAsset), typeof(AdminAuditEntry),
            typeof(LibraryImportBatch), typeof(LibraryImportItem));
    }

    [Fact]
    public async Task ImportReviewStoresRegionCategoryAndReturnsIt()
    {
        var item = ImportItem();
        var response = await ImportController().UpdateItem(item.Id,
            new(null, null, null, null, null, null, null, null, null, RegionCategory: " 日韩 "),
            db, Options.Create(new SongRequestFulfillmentOptions()), default);

        Assert.Equal(200, Status(response));
        var dto = Value<LibraryImportItemDto>(response);
        Assert.Equal("日韩", dto.Metadata.RegionCategory);
        Assert.Equal(50d, dto.AutoScore);
        Assert.Equal(5d, dto.ScoreBreakdown?.Region.Score);
        Assert.Equal("日韩", db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id).RegionCategory);

        response = await ImportController().UpdateItem(item.Id,
            new(null, null, null, null, null, null, null, null, null, RegionCategory: ""),
            db, Options.Create(new SongRequestFulfillmentOptions()), default);
        Assert.Equal(200, Status(response));
        dto = Value<LibraryImportItemDto>(response);
        Assert.Null(dto.Metadata.RegionCategory);
        Assert.Equal(45d, dto.AutoScore);
        Assert.Equal(0d, dto.ScoreBreakdown?.Region.Score);
        var saved = db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Null(saved.RegionCategory);
        Assert.Equal(45, saved.AutoScore);

        response = await ImportController().UpdateItem(item.Id,
            new(null, null, null, null, null, null, null, "Manual lyrics", null),
            db, Options.Create(new SongRequestFulfillmentOptions()), default);
        Assert.Equal(200, Status(response));
        dto = Value<LibraryImportItemDto>(response);
        Assert.Equal(65d, dto.AutoScore);
        Assert.Equal(20d, dto.ScoreBreakdown?.Lyrics.Score);
    }

    [Fact]
    public async Task PublishedTrackRegionCategoryCanBeEditedAndIsReturnedByCatalogApiDto()
    {
        var track = new Track { Title = "Song", PublishedAt = DateTimeOffset.UtcNow };
        db.Insertable(track).ExecuteCommand();

        var response = await CatalogController().UpdateTrack(track.Id,
            new(null, null, null, null, null, null, null, null, RegionCategory: " 华语 "), db, default);

        Assert.Equal(200, Status(response));
        Assert.Equal("华语", Value<TrackDto>(response).RegionCategory);
        Assert.Equal("华语", db.Queryable<Track>().Single(row => row.Id == track.Id).RegionCategory);
    }

    private LibraryImportItem ImportItem()
    {
        var batch = new LibraryImportBatch { CreatedByUserId = actor };
        db.Insertable(batch).ExecuteCommand();
        var item = new LibraryImportItem
        {
            BatchId = batch.Id, DisplayName = "song.mp3", SourceStorageKey = "song.mp3",
            ContentHash = Guid.NewGuid().ToString("N"), Title = "Song", ArtistsJson = "[\"Singer\"]",
            Status = LibraryImportItemStatuses.PendingReview, TranscodeStatus = "succeeded"
        };
        db.Insertable(item).ExecuteCommand();
        return item;
    }

    private CatalogManagementController CatalogController() => new()
    {
        ControllerContext = new ControllerContext { HttpContext = Context() }
    };

    private LibraryImportController ImportController() => new()
    {
        ControllerContext = new ControllerContext { HttpContext = Context() }
    };

    private DefaultHttpContext Context() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", actor.ToString())], "test"))
    };

    private static T Value<T>(IResult response) => Assert.IsType<T>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
    private static int? Status(IResult response) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode;

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
