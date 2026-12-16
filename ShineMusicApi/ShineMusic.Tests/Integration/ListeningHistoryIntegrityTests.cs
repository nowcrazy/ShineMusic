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

public sealed class ListeningHistoryIntegrityTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly Guid userId = Guid.NewGuid();
    private readonly DateTime playedAt = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    public ListeningHistoryIntegrityTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(ListeningEvent), typeof(TrackArtist),
            typeof(TrackGenre), typeof(MediaAsset));
    }

    [Fact]
    public async Task History_counts_only_starts_and_uses_the_latest_start_time_for_the_current_user()
    {
        var track = SeedTrack();
        SeedEvent(track.Id, ListeningEventTypes.Play, playedAt);
        SeedEvent(track.Id, ListeningEventTypes.Play, playedAt.AddMinutes(1));
        SeedEvent(track.Id, ListeningEventTypes.Complete, playedAt.AddMinutes(2));
        SeedEvent(track.Id, ListeningEventTypes.Skip, playedAt.AddMinutes(3));
        SeedEvent(track.Id, ListeningEventTypes.Play, playedAt.AddMinutes(4), Guid.NewGuid());

        var page = await Page();

        Assert.Equal(1, page.Total);
        var item = Assert.Single(page.Items);
        Assert.Equal(track.Id, item.Track.Id);
        Assert.Equal(2, item.PlayCount);
        Assert.Equal(playedAt.AddMinutes(1), item.LastPlayedAtUtc);
        Assert.Equal(DateTimeKind.Utc, item.LastPlayedAtUtc.Kind);
    }

    [Theory]
    [InlineData(ListeningEventTypes.Skip)]
    [InlineData(ListeningEventTypes.Complete)]
    public async Task Events_without_a_start_do_not_create_a_history_entry(string eventType)
    {
        var track = SeedTrack();
        SeedEvent(track.Id, eventType, playedAt);

        var page = await Page();

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Deleted_and_inaccessible_tracks_are_removed_before_counting_and_paging()
    {
        var deleted = SeedTrack();
        var revoked = SeedTrack(owner: Guid.NewGuid());
        var foreignPrivate = SeedTrack(published: false, owner: Guid.NewGuid());
        var publicTrack = SeedTrack();
        var ownedPrivate = SeedTrack(published: false, owner: userId);
        SeedEvent(deleted.Id, ListeningEventTypes.Play, playedAt.AddMinutes(5));
        SeedEvent(revoked.Id, ListeningEventTypes.Play, playedAt.AddMinutes(4));
        SeedEvent(foreignPrivate.Id, ListeningEventTypes.Play, playedAt.AddMinutes(3));
        SeedEvent(publicTrack.Id, ListeningEventTypes.Play, playedAt.AddMinutes(2));
        SeedEvent(ownedPrivate.Id, ListeningEventTypes.Play, playedAt.AddMinutes(1));
        db.Deleteable<Track>().Where(track => track.Id == deleted.Id).ExecuteCommand();
        revoked.PublishedAt = null;
        db.Updateable(revoked).UpdateColumns(track => track.PublishedAt).ExecuteCommand();

        var first = await Page(1, 1);
        var last = await Page(2, 1);
        var afterLast = await Page(3, 1);

        Assert.Equal(2, first.Total);
        Assert.Equal(publicTrack.Id, Assert.Single(first.Items).Track.Id);
        Assert.Equal(2, last.Total);
        Assert.Equal(ownedPrivate.Id, Assert.Single(last.Items).Track.Id);
        Assert.Equal(2, afterLast.Total);
        Assert.Empty(afterLast.Items);
    }

    [Fact]
    public async Task Losing_access_to_the_only_history_track_returns_an_empty_page_and_zero_total()
    {
        var track = SeedTrack(owner: Guid.NewGuid());
        SeedEvent(track.Id, ListeningEventTypes.Play, playedAt);
        Assert.Single((await Page()).Items);
        track.PublishedAt = null;
        db.Updateable(track).UpdateColumns(row => row.PublishedAt).ExecuteCommand();

        var page = await Page();

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Equal_start_timestamps_have_stable_unique_track_order_across_pages_and_row_moves()
    {
        var expected = Enumerable.Range(1, 5)
            .Select(index => Guid.Parse($"10000000-0000-0000-0000-{index:D12}")).ToArray();
        foreach (var id in expected.Reverse())
        {
            var track = SeedTrack(id: id);
            SeedEvent(track.Id, ListeningEventTypes.Play, playedAt);
        }

        var first = await Page(1, 2);
        var second = await Page(2, 2);
        var last = await Page(3, 2);
        var all = first.Items.Concat(second.Items).Concat(last.Items).Select(item => item.Track.Id).ToArray();
        Assert.Equal(expected, all);
        Assert.Equal(5, first.Total);
        Assert.Equal(5, last.Total);
        Assert.Single(last.Items);
        Assert.Empty((await Page(4, 2)).Items);

        // Updating the first event row must not alter the page boundary.
        db.Ado.ExecuteCommand("UPDATE listening_events SET position_ms = COALESCE(position_ms, 0) + 1 WHERE track_id = @id",
            new { id = expected[0] });
        Assert.Equal(first.Items.Select(item => item.Track.Id), (await Page(1, 2)).Items.Select(item => item.Track.Id));
        Assert.Equal(second.Items.Select(item => item.Track.Id), (await Page(2, 2)).Items.Select(item => item.Track.Id));
    }

    private Track SeedTrack(bool published = true, Guid? owner = null, Guid? id = null)
    {
        var track = new Track
        {
            Id = id ?? Guid.NewGuid(), Title = "History fixture", OwnerUserId = owner,
            PublishedAt = published ? new DateTimeOffset(playedAt.AddDays(-1)) : null
        };
        db.Insertable(track).ExecuteCommand();
        return track;
    }

    private void SeedEvent(Guid trackId, string eventType, DateTime occurredAt, Guid? actor = null) =>
        db.Insertable(new ListeningEvent
        {
            UserId = actor ?? userId, TrackId = trackId, ListeningEventType = eventType, OccurredAtUtc = occurredAt
        }).ExecuteCommand();

    private async Task<PageResult<ListeningHistoryItemDto>> Page(int page = 1, int size = 20)
    {
        var controller = new ListeningController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString())], "test"))
                }
            }
        };
        return Assert.IsType<PageResult<ListeningHistoryItemDto>>(Assert.IsAssignableFrom<IValueHttpResult>(
            await controller.GetHistory(db, page, size, default)).Value);
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
