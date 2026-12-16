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

public sealed class UserLibraryPaginationTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;

    public UserLibraryPaginationTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(UserLibraryItem), typeof(TrackArtist),
            typeof(TrackGenre), typeof(MediaAsset));
    }

    [Fact]
    public async Task Equal_added_timestamps_have_stable_pages_beyond_two_hundred_tracks()
    {
        var owner = Guid.NewGuid();
        var added = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(1, 201).Reverse().Select(index => new UserLibraryItem
        {
            Id = Guid.Parse($"10000000-0000-0000-0000-{index:D12}"),
            TrackId = Guid.Parse($"20000000-0000-0000-0000-{index:D12}"),
            UserId = owner,
            AddedAtUtc = added
        }).ToList();
        db.Insertable(rows.Select(row => new Track { Id = row.TrackId, Title = row.TrackId.ToString(), OwnerUserId = owner }).ToList()).ExecuteCommand();
        db.Insertable(rows).ExecuteCommand();
        var controller = new UserUploadController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", owner.ToString())], "test"))
                }
            }
        };

        var first = await Page(1);
        var last = await Page(2);
        Assert.Equal(201, first.Total);
        Assert.Equal(200, first.Items.Count);
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000001"), first.Items[0].TrackId);
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000200"), first.Items[^1].TrackId);
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000201"), Assert.Single(last.Items).TrackId);
        Assert.Equal(201, first.Items.Concat(last.Items).Select(row => row.TrackId).Distinct().Count());

        // PostgreSQL may change physical row order after an update; that must not change the page boundary.
        var updatedId = rows[^1].Id;
        db.Ado.ExecuteCommand("UPDATE user_library_items SET added_at_utc = added_at_utc WHERE id = @updatedId",
            new { updatedId });
        Assert.Equal(first.Items.Select(row => row.TrackId), (await Page(1)).Items.Select(row => row.TrackId));

        async Task<PageResult<UserLibraryItemDto>> Page(int number) =>
            Assert.IsType<PageResult<UserLibraryItemDto>>(Assert.IsAssignableFrom<IValueHttpResult>(
                await controller.GetLibrary(db, number, 200, default)).Value);
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
