using System.Net;
using System.Net.Http.Headers;
using ShineMusic.Api.Application;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class PlaybackTicketTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task Private_stream_allows_the_owner_to_seek_and_rechecks_visibility_on_every_request()
    {
        var (owner, session) = await host.CreateUserAsync($"owner-{Guid.NewGuid():N}@example.test", "Ticket-123!");
        await host.EnsureDefaultActorsAsync();
        var track = await CreateTrackAsync(owner.Id);
        using var anonymous = await IssueAsync(track.Id, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var other = await IssueAsync(track.Id, host.AdminSession);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);

        var url = await StreamUrlAsync(track.Id, session);
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, url);
        using var head = await host.Client.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(4096L, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Contains("bytes", head.Headers.AcceptRanges);

        foreach (var offset in new[] { 0, 2048, 512 })
        {
            using var range = new HttpRequestMessage(HttpMethod.Get, url);
            range.Headers.Range = new RangeHeaderValue(offset, offset + 15);
            using var response = await host.Client.SendAsync(range);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal($"bytes {offset}-{offset + 15}/4096", response.Content.Headers.ContentRange?.ToString());
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(16, (await response.Content.ReadAsByteArrayAsync()).Length);
        }

        host.Db.Updateable<Track>().SetColumns(row => row.IsRecycled == true)
            .Where(row => row.Id == track.Id).ExecuteCommand();
        using var hidden = await host.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var renewal = await IssueAsync(track.Id, session);
        Assert.Equal(HttpStatusCode.NotFound, renewal.StatusCode);
    }

    [Fact]
    public async Task Invalid_mixed_cross_track_or_revoked_tickets_never_downgrade_to_anonymous_playback()
    {
        var (user, session) = await host.CreateUserAsync($"user-{Guid.NewGuid():N}@example.test", "Ticket-123!");
        var track = await CreateTrackAsync(null);
        var other = await CreateTrackAsync(null);
        var url = await StreamUrlAsync(track.Id, session);
        foreach (var invalid in new[]
        {
            url.Replace(track.Id.ToString(), other.Id.ToString(), StringComparison.Ordinal),
            url + "&ticket=second",
            url + "&access_token=invalid",
            $"/api/v1/tracks/{track.Id}/stream?ticket=",
            $"/api/v1/tracks/{track.Id}/stream?ticket=invalid"
        })
        {
            using var response = await host.Client.GetAsync(invalid);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }

        using var mixed = new HttpRequestMessage(HttpMethod.Get, url);
        mixed.As(session);
        using var conflict = await host.Client.SendAsync(mixed);
        Assert.Equal(HttpStatusCode.Unauthorized, conflict.StatusCode);
        using var authorized = await host.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        Assert.True(authorized.Headers.CacheControl?.Private);
        Assert.True(authorized.Headers.CacheControl?.NoStore);

        await new UserService(host.Db).RevokeAllSessionsAsync(user.Id, DateTime.UtcNow);
        using var revoked = await host.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        using var renewal = await IssueAsync(track.Id, session);
        Assert.Equal(HttpStatusCode.Unauthorized, renewal.StatusCode);
    }

    private async Task<Track> CreateTrackAsync(Guid? owner)
    {
        var track = new Track { Title = "Range", OwnerUserId = owner, PublishedAt = owner is null ? DateTimeOffset.UtcNow : null };
        host.Db.Insertable(track).ExecuteCommand();
        var asset = new MediaAsset
        {
            TrackId = track.Id, StorageKey = $"{track.Id:N}.mp3", Container = "mp3", Codec = "mp3",
            ContentHash = Guid.NewGuid().ToString("N"), IsPrimary = true, IsPublished = true
        };
        host.Db.Insertable(asset).ExecuteCommand();
        await File.WriteAllBytesAsync(Path.Combine(host.TemporaryRoot, "library", asset.StorageKey), new byte[4096]);
        return track;
    }

    private async Task<HttpResponseMessage> IssueAsync(Guid trackId, ApiSession? session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/tracks/{trackId}/playback-ticket");
        if (session is not null) request.As(session);
        return await host.Client.SendAsync(request);
    }

    private async Task<string> StreamUrlAsync(Guid trackId, ApiSession session)
    {
        using var response = await IssueAsync(trackId, session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var grant = await response.Content.ReadApiDataAsync<PlaybackTickets.Grant>();
        Assert.NotNull(grant);
        Assert.InRange(grant.ExpiresInSeconds, 1, 300);
        Assert.False(string.IsNullOrEmpty(grant.Ticket));
        Assert.DoesNotContain(session.AccessToken, grant.Ticket, StringComparison.Ordinal);
        return $"/api/v1/tracks/{trackId}/stream?ticket={Uri.EscapeDataString(grant.Ticket)}";
    }
}
