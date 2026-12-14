using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

public sealed class CatalogMappingTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;

    public CatalogMappingTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(Artist), typeof(TrackArtist),
            typeof(Album), typeof(MediaAsset), typeof(CatalogMapping));
        SqlSugarSchemaBootstrap.EnsureCatalogMappingIndexes(db);
    }

    [Fact]
    public async Task Batched_mappings_are_idempotent_conflicts_are_fenced_and_revocation_is_durable()
    {
        var first = SeedTrack("First", "Singer");
        var second = SeedTrack("Second", "Other singer");
        var keys = Enumerable.Range(0, 401)
            .Select(index => new CatalogKey("provider-a", $"id-{index}", "track_id")).ToArray();

        var initial = await CatalogMappings.ConfirmBatchAsync(db,
            keys.Select(key => (key, first.Id)), "verified-playlist", default);
        Assert.Equal(401, initial.Count);
        Assert.All(initial, outcome => Assert.Equal("confirmed", outcome));

        var repeated = await CatalogMappings.ConfirmBatchAsync(db,
            keys.Select(key => (key, first.Id)), "verified-playlist", default);
        Assert.All(repeated, outcome => Assert.Equal("confirmed", outcome));
        var firstMapping = Assert.Single(await db.Queryable<CatalogMapping>()
            .Where(row => row.ExternalTrackId == "id-0").ToListAsync());
        Assert.True(CatalogMappings.IsCurrent(firstMapping, first, ["Singer"], []));

        var conflict = await CatalogMappings.ConfirmAsync(db, keys[0], second.Id, "verified-playlist", default);
        Assert.Equal("conflict", conflict);
        var conflicted = await db.Queryable<CatalogMapping>().FirstAsync(row => row.Id == firstMapping.Id);
        Assert.Equal(second.Id, conflicted.ConflictTrackId);
        Assert.False(CatalogMappings.IsCurrent(conflicted, first, ["Singer"], []));
        Assert.Empty(await CatalogMappings.LookupAsync(db, [keys[0]], null, default));

        Assert.True(await CatalogMappings.RevokeAsync(db, firstMapping.Id, "operator correction", default));
        Assert.False(await CatalogMappings.RevokeAsync(db, firstMapping.Id, "repeat revoke", default));
        var revoked = await db.Queryable<CatalogMapping>().FirstAsync(row => row.Id == firstMapping.Id);
        Assert.False(revoked.IsActive);
        Assert.Equal("operator correction", revoked.RevokeReason);
    }

    [Fact]
    public async Task Provider_namespace_id_kind_and_private_owner_scope_are_preserved()
    {
        Assert.Equal("qq", CatalogKey.Create("qqmusic", "12345678901234")!.Namespace);
        Assert.Equal("mid", CatalogKey.Create("qq", "12345678901234")!.IdentifierType);
        Assert.Equal("track_id", CatalogKey.Create("qq", "1234567890")!.IdentifierType);
        Assert.NotEqual(CatalogKey.Create("qq", "1234567890"),
            CatalogKey.Create("netease", "1234567890"));
        Assert.NotEqual(CatalogKey.Create("qq", "12345678901234"),
            CatalogKey.Create("qq", "12345678901234", "track_id"));

        var owner = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();
        var privateTrack = SeedTrack("Private", "Owner", published: false, owner);
        var key = CatalogKey.Create("netease", "778899")!;
        Assert.Equal("confirmed", await CatalogMappings.ConfirmAsync(db, key, privateTrack.Id,
            "owner-verified", default, owner));

        var ownerMappings = await CatalogMappings.LookupAsync(db, [key], owner, default);
        Assert.True(ownerMappings.ContainsKey(key));
        Assert.Empty(await CatalogMappings.LookupAsync(db, [key], otherOwner, default));
        Assert.Empty(await CatalogMappings.LookupAsync(db, [key], null, default));
    }

    private Track SeedTrack(string title, string artistName, bool published = true, Guid? owner = null)
    {
        var artist = new Artist { Name = artistName };
        var track = new Track { Title = title, DurationMs = 180_000,
            PublishedAt = published ? DateTimeOffset.UtcNow : null, OwnerUserId = owner };
        db.Insertable(artist).ExecuteCommand();
        db.Insertable(track).ExecuteCommand();
        db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        return track;
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
