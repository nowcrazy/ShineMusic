using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class CatalogMetadataPatchIntegrityTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly Track track;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public CatalogMetadataPatchIntegrityTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(TrackArtist), typeof(Artist), typeof(TrackGenre),
            typeof(Genre), typeof(Album), typeof(Artwork), typeof(MediaAsset), typeof(AdminAuditEntry));
        track = new Track
        {
            Title = "Metadata patch", TrackNumber = 4, DiscNumber = 2, ReleaseYear = 2001,
            RegionCategory = "欧美", PublishedAt = DateTimeOffset.UtcNow
        };
        db.Insertable(track).ExecuteCommand();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"trackNumber\":null,\"discNumber\":null,\"releaseYear\":null,\"regionCategory\":null}")]
    [InlineData("{\"clearTrackNumber\":false,\"clearDiscNumber\":false,\"clearReleaseYear\":false}")]
    public async Task Omitted_or_legacy_null_fields_preserve_existing_metadata(string json)
    {
        Assert.Equal(200, Status(await Patch(json)));
        var saved = await Get();
        Assert.Equal(4, saved.TrackNumber);
        Assert.Equal(2, saved.DiscNumber);
        Assert.Equal(2001, saved.ReleaseYear);
        Assert.Equal("欧美", saved.RegionCategory);
    }

    [Fact]
    public async Task Explicit_clears_are_observable_in_a_fresh_get_and_are_idempotent()
    {
        const string json = """
            {"clearTrackNumber":true,"clearDiscNumber":true,"clearReleaseYear":true,"regionCategory":""}
            """;
        Assert.Equal(200, Status(await Patch(json)));
        var saved = await Get();
        Assert.Null(saved.TrackNumber);
        Assert.Null(saved.DiscNumber);
        Assert.Null(saved.ReleaseYear);
        Assert.Null(saved.RegionCategory);
        Assert.Equal(200, Status(await Patch(json)));
        var repeated = await Get();
        Assert.Null(repeated.TrackNumber);
        Assert.Null(repeated.DiscNumber);
        Assert.Null(repeated.ReleaseYear);
    }

    [Theory]
    [InlineData(1, 1, 1800)]
    [InlineData(int.MaxValue, int.MaxValue, 2200)]
    public async Task Inclusive_numeric_boundaries_persist_in_a_fresh_get(int trackNumber, int discNumber, int year)
    {
        var json = JsonSerializer.Serialize(new { trackNumber, discNumber, releaseYear = year }, Json);
        Assert.Equal(200, Status(await Patch(json)));
        var saved = await Get();
        Assert.Equal(trackNumber, saved.TrackNumber);
        Assert.Equal(discNumber, saved.DiscNumber);
        Assert.Equal(year, saved.ReleaseYear);
        Assert.Equal("欧美", saved.RegionCategory);
    }

    [Theory]
    [InlineData("{\"trackNumber\":0}")]
    [InlineData("{\"discNumber\":-5}")]
    [InlineData("{\"releaseYear\":1799}")]
    [InlineData("{\"releaseYear\":2201}")]
    [InlineData("{\"trackNumber\":3,\"clearTrackNumber\":true}")]
    [InlineData("{\"discNumber\":3,\"clearDiscNumber\":true}")]
    [InlineData("{\"releaseYear\":2000,\"clearReleaseYear\":true}")]
    public async Task Invalid_or_contradictory_edits_are_rejected_without_writing(string json)
    {
        Assert.Equal(400, Status(await Patch(json)));
        var saved = await Get();
        Assert.Equal(4, saved.TrackNumber);
        Assert.Equal(2, saved.DiscNumber);
        Assert.Equal(2001, saved.ReleaseYear);
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    private Task<IResult> Patch(string json) => Controller().UpdateTrack(track.Id,
        JsonSerializer.Deserialize<UpdateAdminTrackRequest>(json, Json)!, db, default);

    private async Task<TrackDto> Get()
    {
        var response = await Controller().GetTracks(db, null, null, null, false, false, 1, 20, default);
        return Assert.Single(Assert.IsType<PageResult<TrackDto>>(
            Assert.IsAssignableFrom<IValueHttpResult>(response).Value).Items);
    }

    private static int? Status(IResult response) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode;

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
