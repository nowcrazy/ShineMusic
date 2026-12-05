using System.Net;
using System.Net.Http.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>HTTP and PostgreSQL regressions for the shared collection and playlist use cases.</summary>
[Collection(ApiIntegrationCollection.Name)]
public sealed class CollectionReuseRegressionTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task Concurrent_favorite_requests_are_idempotent_across_both_route_prefixes()
    {
        var owner = await UserAsync();
        var track = PublishedTrack();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 24).Select(async index =>
        {
            await start.Task;
            var prefix = index % 2 == 0 ? "/api/v1" : "/app/v1";
            using var response = await SendAsync(HttpMethod.Put, $"{prefix}/me/favorites/{track.Id}", owner.Session);
            return response.StatusCode;
        }).ToArray();

        start.SetResult();
        var statuses = await Task.WhenAll(requests);

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.NoContent, status));
        Assert.Equal(1, host.Db.Queryable<Favorite>()
            .Count(item => item.UserId == owner.User.Id && item.TrackId == track.Id));
        using var remove = await SendAsync(HttpMethod.Delete, $"/app/v1/me/favorites/{track.Id}", owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        Assert.False(host.Db.Queryable<Favorite>()
            .Any(item => item.UserId == owner.User.Id && item.TrackId == track.Id));
    }

    [Fact]
    public async Task Favorite_writes_do_not_hide_database_failures_unrelated_to_the_duplicate_key()
    {
        var owner = await UserAsync();
        var track = PublishedTrack();
        var constraint = "test_favorite_rejection_" + Guid.NewGuid().ToString("N");
        host.Db.Ado.ExecuteCommand($"ALTER TABLE user_favorites ADD CONSTRAINT {constraint} CHECK (track_id <> '{track.Id}')");
        try
        {
            using var response = await SendAsync(HttpMethod.Put, $"/app/v1/me/favorites/{track.Id}", owner.Session);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.False(host.Db.Queryable<Favorite>().Any(item => item.UserId == owner.User.Id && item.TrackId == track.Id));
        }
        finally
        {
            host.Db.Ado.ExecuteCommand($"ALTER TABLE user_favorites DROP CONSTRAINT {constraint}");
        }
    }

    [Fact]
    public async Task Legacy_and_alias_reads_agree_and_aliases_do_not_bypass_ownership_or_admin_roles()
    {
        var owner = await UserAsync();
        var other = await UserAsync();
        await host.EnsureDefaultActorsAsync();
        var playlist = Playlist(owner.User.Id);
        var track = PublishedTrack();
        host.Db.Insertable(new UserPlaylistTrack { PlaylistId = playlist.Id, TrackId = track.Id }).ExecuteCommand();

        foreach (var suffix in new[] { "/me/playlists", $"/me/playlists/{playlist.Id}", "/me/favorites" })
        {
            using var legacy = await SendAsync(HttpMethod.Get, "/api/v1" + suffix, owner.Session);
            using var alias = await SendAsync(HttpMethod.Get, "/app/v1" + suffix, owner.Session);
            Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
            Assert.Equal(legacy.StatusCode, alias.StatusCode);
            Assert.Equal(await legacy.Content.ReadAsStringAsync(), await alias.Content.ReadAsStringAsync());
        }

        foreach (var prefix in new[] { "/api/v1/admin", "/admin/v1" })
        {
            using var anonymous = await SendAsync(HttpMethod.Get, $"{prefix}/playlists/{playlist.Id}", null);
            using var forbidden = await SendAsync(HttpMethod.Get, $"{prefix}/playlists/{playlist.Id}", owner.Session);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }
        using var adminLegacy = await SendAsync(HttpMethod.Get, $"/api/v1/admin/playlists/{playlist.Id}", host.AdminSession);
        using var adminAlias = await SendAsync(HttpMethod.Get, $"/admin/v1/playlists/{playlist.Id}", host.AdminSession);
        Assert.Equal(HttpStatusCode.OK, adminLegacy.StatusCode);
        Assert.Equal(await adminLegacy.Content.ReadAsStringAsync(), await adminAlias.Content.ReadAsStringAsync());

        foreach (var prefix in new[] { "/api/v1", "/app/v1" })
        {
            using var anonymous = await SendAsync(HttpMethod.Get, $"{prefix}/me/playlists/{playlist.Id}", null);
            using var read = await SendAsync(HttpMethod.Get, $"{prefix}/me/playlists/{playlist.Id}", other.Session);
            using var edit = await SendAsync(HttpMethod.Patch, $"{prefix}/me/playlists/{playlist.Id}", other.Session,
                new { name = "Forbidden rename" });
            using var remove = await SendAsync(HttpMethod.Delete, $"{prefix}/me/playlists/{playlist.Id}", other.Session);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, remove.StatusCode);
        }
        Assert.Equal(playlist.Name, host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id).Name);
    }

    [Theory]
    [InlineData("update", "playlist.updated")]
    [InlineData("delete", "playlist.deleted")]
    [InlineData("track", "playlist.track_removed")]
    [InlineData("pending", "playlist.pending_removed")]
    public async Task Admin_mutations_roll_back_when_their_audit_insert_fails(string operation, string action)
    {
        await host.EnsureDefaultActorsAsync();
        var playlist = Playlist(Guid.NewGuid());
        var track = PublishedTrack();
        var link = new UserPlaylistTrack { PlaylistId = playlist.Id, TrackId = track.Id };
        var pending = new UserPlaylistPendingTrack
        {
            PlaylistId = playlist.Id, Title = "Pending retained on rollback", ArtistsJson = "[]", SourcePlatform = "test"
        };
        host.Db.Insertable(link).ExecuteCommand();
        host.Db.Insertable(pending).ExecuteCommand();
        var constraint = "test_audit_rejection_" + Guid.NewGuid().ToString("N");
        // The constraint is isolated to this resource/action and is removed even if the assertion fails.
        host.Db.Ado.ExecuteCommand($"ALTER TABLE admin_audit_entries ADD CONSTRAINT {constraint} CHECK (resource_id <> '{playlist.Id}' OR action <> '{action}')");
        try
        {
            var path = $"/admin/v1/playlists/{playlist.Id}";
            if (operation == "track") path += $"/tracks/{track.Id}";
            if (operation == "pending") path += $"/pending/{pending.Id}";
            using var response = await SendAsync(operation == "update" ? HttpMethod.Patch : HttpMethod.Delete,
                path, host.AdminSession, operation == "update" ? new { name = "Must roll back", description = "Changed" } : null);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var saved = host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id);
            Assert.Equal(playlist.Name, saved.Name);
            Assert.Equal(playlist.Description, saved.Description);
            Assert.Equal(playlist.UpdatedAtUtc, saved.UpdatedAtUtc);
            Assert.True(host.Db.Queryable<UserPlaylistTrack>().Any(item => item.PlaylistId == playlist.Id && item.TrackId == track.Id));
            Assert.True(host.Db.Queryable<UserPlaylistPendingTrack>().Any(item => item.Id == pending.Id));
            Assert.True(host.Db.Queryable<Track>().Any(item => item.Id == track.Id));
            Assert.False(host.Db.Queryable<AdminAuditEntry>().Any(item => item.ResourceId == playlist.Id.ToString() && item.Action == action));
        }
        finally
        {
            host.Db.Ado.ExecuteCommand($"ALTER TABLE admin_audit_entries DROP CONSTRAINT {constraint}");
        }
    }

    [Fact]
    public async Task Playlist_audit_uses_authenticated_actor_and_keeps_client_and_trace_metadata()
    {
        var admin = await host.CreateUserAsync($"reuse-admin-{Guid.NewGuid():N}@example.test", "Reuse-Admin-Password-123!", RoleNames.Admin);
        var playlist = Playlist(Guid.NewGuid());
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/admin/v1/playlists/{playlist.Id}")
        {
            Content = JsonContent.Create(new { name = "Audit snapshot", actorUserId = Guid.NewGuid(), traceId = "untrusted-body-trace" })
        };
        request.As(admin.Session);
        request.Headers.Add("X-Client-Type", "app");
        request.Headers.Add("X-Client-Platform", "android");
        request.Headers.Add("X-Device-Info", "Reuse regression device - Android 15");

        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var audit = host.Db.Queryable<AdminAuditEntry>()
            .Single(item => item.ResourceId == playlist.Id.ToString() && item.Action == "playlist.updated");
        Assert.Equal(admin.User.Id, audit.ActorUserId);
        Assert.False(string.IsNullOrWhiteSpace(audit.TraceId));
        Assert.NotEqual("untrusted-body-trace", audit.TraceId);
        Assert.Equal("app", audit.ClientType);
        Assert.Equal("android", audit.ClientPlatform);
        Assert.Contains("Reuse regression device", audit.DeviceInfo ?? "", StringComparison.Ordinal);
    }

    private Task<(ApplicationUser User, ApiSession Session)> UserAsync() =>
        host.CreateUserAsync($"reuse-user-{Guid.NewGuid():N}@example.test", "Reuse-User-Password-123!");

    private UserPlaylist Playlist(Guid ownerId)
    {
        // PostgreSQL stores microseconds, so use whole seconds for exact rollback timestamp comparison.
        var now = DateTime.UtcNow;
        var timestamp = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var playlist = new UserPlaylist
        {
            UserId = ownerId, Name = "Shared use case regression", Description = "Original description",
            CreatedAtUtc = timestamp, UpdatedAtUtc = timestamp
        };
        host.Db.Insertable(playlist).ExecuteCommand();
        return playlist;
    }

    private Track PublishedTrack()
    {
        var track = new Track { Title = "Shared collection regression song", PublishedAt = DateTimeOffset.UtcNow };
        host.Db.Insertable(track).ExecuteCommand();
        return track;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, ApiSession? session, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (session is not null) request.As(session);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await host.Client.SendAsync(request);
    }
}
