using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>Exercises the catalog filter against PostgreSQL, including its translated subqueries.</summary>
public sealed class CatalogMissingMetadataTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;

    public CatalogMissingMetadataTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(TrackArtist), typeof(Artist), typeof(TrackGenre),
            typeof(Genre), typeof(Album), typeof(Artwork), typeof(MediaAsset), typeof(AdminAuditEntry));
    }

    [Fact]
    public async Task CompleteDisplayMetadataDoesNotRequireTrackDiscOrMappedGenres()
    {
        var track = SeedTrack("Complete song");
        track.OriginalGenresJson = "[\"World Music\"]";
        db.Updateable(track).UpdateColumns(item => item.OriginalGenresJson).ExecuteCommand();

        var all = await GetTracks(missingMetadata: false);
        var dto = Assert.Single(all.Items);
        Assert.Equal(track.Id, dto.Id);
        Assert.Null(dto.TrackNumber);
        Assert.Null(dto.DiscNumber);
        Assert.Empty(dto.Genres);
        Assert.Empty(dto.MissingCoreMetadata!);
        Assert.Equal("World Music", Assert.Single(dto.OriginalGenres!));

        var filtered = await GetTracks();
        Assert.Equal(0, filtered.Total);
        Assert.Empty(filtered.Items);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("blank-title")]
    [InlineData("artists")]
    [InlineData("blank-artist")]
    [InlineData("album")]
    [InlineData("blank-album")]
    [InlineData("year")]
    [InlineData("invalid-year")]
    [InlineData("artwork")]
    public async Task MissingCoreDisplayFieldIsIncludedEvenWhenOptionalMetadataIsPresent(string missingField)
    {
        var track = SeedTrack("Incomplete song");
        track.TrackNumber = 1;
        track.DiscNumber = 1;
        var genre = new Genre { Name = "Pop" };
        db.Insertable(genre).ExecuteCommand();
        db.Insertable(new TrackGenre { TrackId = track.Id, GenreId = genre.Id }).ExecuteCommand();

        switch (missingField)
        {
            case "title": track.Title = ""; break;
            case "blank-title": track.Title = "   "; break;
            case "artists":
                db.Deleteable<TrackArtist>().Where(link => link.TrackId == track.Id).ExecuteCommand();
                break;
            case "blank-artist":
                var artistId = db.Queryable<TrackArtist>().Single(link => link.TrackId == track.Id).ArtistId;
                db.Updateable<Artist>().SetColumns(artist => artist.Name == "   ")
                    .Where(artist => artist.Id == artistId).ExecuteCommand();
                break;
            case "album": track.AlbumId = null; break;
            case "blank-album":
                db.Updateable<Album>().SetColumns(album => album.Title == "   ")
                    .Where(album => album.Id == track.AlbumId).ExecuteCommand();
                break;
            case "year": track.ReleaseYear = null; break;
            case "invalid-year": track.ReleaseYear = 0; break;
            case "artwork": track.ArtworkId = null; break;
        }
        db.Updateable(track).UpdateColumns(item => new
        {
            item.Title, item.AlbumId, item.ReleaseYear, item.ArtworkId, item.TrackNumber, item.DiscNumber
        }).ExecuteCommand();

        var filtered = await GetTracks();

        Assert.Equal(1, filtered.Total);
        var dto = Assert.Single(filtered.Items);
        Assert.Equal(track.Id, dto.Id);
        var expectedField = missingField switch
        {
            "blank-title" => "title",
            "blank-artist" => "artists",
            "blank-album" => "album",
            "year" or "invalid-year" => "releaseYear",
            _ => missingField
        };
        Assert.Equal(expectedField, Assert.Single(dto.MissingCoreMetadata!));
    }

    [Fact]
    public async Task AlbumArtworkFillsMissingTrackArtworkAndTrackArtworkTakesPrecedence()
    {
        var inherited = SeedTrack("Album artwork", directArtwork: false, albumArtwork: true);
        var own = SeedTrack("Own artwork", albumArtwork: true);

        var all = await GetTracks(missingMetadata: false);
        var inheritedDto = Assert.Single(all.Items, item => item.Id == inherited.Id);
        var ownDto = Assert.Single(all.Items, item => item.Id == own.Id);
        var album = db.Queryable<Album>().Single(item => item.Id == inherited.AlbumId);
        Assert.Equal($"/api/v1/artwork/{album.ArtworkId}", inheritedDto.ArtworkUrl);
        Assert.Equal($"/api/v1/artwork/{own.ArtworkId}", ownDto.ArtworkUrl);
        Assert.Empty(inheritedDto.MissingCoreMetadata!);
        Assert.Empty(ownDto.MissingCoreMetadata!);
        Assert.Equal(0, (await GetTracks()).Total);
    }

    [Fact]
    public async Task UnpublishedTracksAreExcludedFromFilteredAndUnfilteredCatalog()
    {
        var track = SeedTrack("Private incomplete song", directArtwork: false);
        track.PublishedAt = null;
        db.Updateable(track).UpdateColumns(item => item.PublishedAt).ExecuteCommand();

        Assert.Empty((await GetTracks()).Items);
        Assert.Empty((await GetTracks(missingMetadata: false)).Items);
    }

    [Fact]
    public async Task SearchAndPaginationApplyToMissingMetadataBeforeCounting()
    {
        var first = SeedTrack("Wanted A", directArtwork: false);
        var second = SeedTrack("Wanted B", directArtwork: false);
        SeedTrack("Wanted complete");
        SeedTrack("Unrelated", directArtwork: false);

        var pageOne = await GetTracks(q: "Wanted", page: 1, pageSize: 1);
        var pageTwo = await GetTracks(q: "Wanted", page: 2, pageSize: 1);

        Assert.Equal(2, pageOne.Total);
        Assert.Equal(2, pageTwo.Total);
        Assert.Equal(first.Id, Assert.Single(pageOne.Items).Id);
        Assert.Equal(second.Id, Assert.Single(pageTwo.Items).Id);
        Assert.Equal(1, pageOne.Page);
        Assert.Equal(2, pageTwo.Page);
        Assert.Equal(1, pageOne.PageSize);
    }

    [Fact]
    public async Task SavingMissingCoreMetadataRemovesTrackFromFilterWithoutFillingOptionalFields()
    {
        var track = SeedTrack("Needs artwork", directArtwork: false);
        Assert.Equal(track.Id, Assert.Single((await GetTracks()).Items).Id);
        var artwork = NewArtwork();

        var response = await Controller().UpdateTrack(track.Id,
            new(null, null, null, null, null, null, null, artwork.Id), db, default);

        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        Assert.Equal(0, (await GetTracks()).Total);
        var saved = Assert.Single((await GetTracks(missingMetadata: false)).Items);
        Assert.Null(saved.TrackNumber);
        Assert.Null(saved.DiscNumber);
        Assert.Empty(saved.Genres);
    }

    private Track SeedTrack(string title, bool directArtwork = true, bool albumArtwork = false)
    {
        var album = new Album { Title = "Album", ArtworkId = albumArtwork ? NewArtwork().Id : null };
        var artist = new Artist { Name = "Singer" };
        db.Insertable(album).ExecuteCommand();
        db.Insertable(artist).ExecuteCommand();
        var track = new Track
        {
            Title = title, AlbumId = album.Id, ReleaseYear = 2026,
            ArtworkId = directArtwork ? NewArtwork().Id : null, PublishedAt = DateTimeOffset.UtcNow
        };
        db.Insertable(track).ExecuteCommand();
        db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        return track;
    }

    private Artwork NewArtwork()
    {
        var artwork = new Artwork { StorageKey = $"artwork/{Guid.NewGuid():N}.jpg", ContentType = "image/jpeg" };
        db.Insertable(artwork).ExecuteCommand();
        return artwork;
    }

    private async Task<PageResult<TrackDto>> GetTracks(bool missingMetadata = true, string? q = null,
        int page = 1, int pageSize = 20)
    {
        var response = await Controller().GetTracks(db, q, null, null, missingMetadata, false, page, pageSize, default);
        return Assert.IsType<PageResult<TrackDto>>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
    }

    private static CatalogManagementController Controller() => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], "test"))
            }
        }
    };

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
