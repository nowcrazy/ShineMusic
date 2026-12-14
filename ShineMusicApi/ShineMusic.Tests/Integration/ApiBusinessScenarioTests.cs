using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ApiBusinessScenarioTests : IClassFixture<ApiTestHost>
{
    private readonly ApiTestHost _host;

    public ApiBusinessScenarioTests(ApiTestHost host) => _host = host;

    [Fact]
    public async Task Invitation_registration_login_refresh_logout_and_session_revocation_form_one_http_journey()
    {
        var admin = await _host.CreateUserAsync($"invite-admin-{Guid.NewGuid():N}@example.test", "Admin-Scenario-Password-123!", RoleNames.Admin);
        var code = "API-SCENARIO-INVITE-123";
        _host.Db.Insertable(new Invitation
        {
            Email = null,
            NormalizedEmail = null,
            TokenHash = TokenService.HashToken(code),
            Status = InvitationStatuses.Issued,
            CreatedByUserId = admin.User.Id,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        }).ExecuteCommand();

        using var validate = await _host.Client.PostAsJsonAsync("/api/v1/auth/invitations/validate", new { invitationToken = code });
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);
        using (var body = ApiResponseTestExtensions.ParseApiData(await validate.Content.ReadAsStringAsync()))
            Assert.Equal("code", body.RootElement.GetProperty("channel").GetString());

        var email = $"registered-{Guid.NewGuid():N}@example.test";
        const string password = "Registered-Account-Password-123!";
        using var registration = await _host.Client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            invitationToken = code,
            email,
            password,
            displayName = "Registered User"
        });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);

        using var login = await _host.Client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginBody = ApiResponseTestExtensions.ParseApiData(await login.Content.ReadAsStringAsync());
        var access = loginBody.RootElement.GetProperty("accessToken").GetString()!;
        var refresh = loginBody.RootElement.GetProperty("refreshToken").GetString()!;
        Assert.Equal("Bearer", loginBody.RootElement.GetProperty("tokenType").GetString());

        using var meRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me");
        meRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        using var me = await _host.Client.SendAsync(meRequest);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        using (var body = ApiResponseTestExtensions.ParseApiData(await me.Content.ReadAsStringAsync()))
            Assert.Equal(email, body.RootElement.GetProperty("email").GetString());

        using var refreshed = await _host.Client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = refresh });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        using var refreshedBody = ApiResponseTestExtensions.ParseApiData(await refreshed.Content.ReadAsStringAsync());
        var rotatedAccess = refreshedBody.RootElement.GetProperty("accessToken").GetString()!;
        var rotatedRefresh = refreshedBody.RootElement.GetProperty("refreshToken").GetString()!;

        using var replay = await _host.Client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = refresh });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var logout = await _host.Client.PostAsJsonAsync("/api/v1/auth/logout", new { refreshToken = rotatedRefresh });
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var revokedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me");
        revokedRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", rotatedAccess);
        using var revoked = await _host.Client.SendAsync(revokedRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Playlist_and_favorites_http_workflow_is_idempotent_and_owner_scoped()
    {
        var owner = await _host.CreateUserAsync($"playlist-owner-{Guid.NewGuid():N}@example.test", "Playlist-Owner-Password-123!");
        var other = await _host.CreateUserAsync($"playlist-other-{Guid.NewGuid():N}@example.test", "Playlist-Other-Password-123!");
        var track = new Track { Title = "API Scenario Track", PublishedAt = DateTimeOffset.UtcNow };
        _host.Db.Insertable(track).ExecuteCommand();

        using var createdResponse = await SendJsonAsync(HttpMethod.Post, "/api/v1/me/playlists",
            new { name = "Scenario playlist", description = "created over HTTP" }, owner.Session);
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        using var createdBody = ApiResponseTestExtensions.ParseApiData(await createdResponse.Content.ReadAsStringAsync());
        var playlistId = createdBody.RootElement.GetProperty("id").GetGuid();

        using var listed = await SendAsync(HttpMethod.Get, "/api/v1/me/playlists?page=1&pageSize=20", owner.Session);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.Contains("Scenario playlist", await listed.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var updated = await SendJsonAsync(HttpMethod.Patch, $"/api/v1/me/playlists/{playlistId}",
            new { name = "Renamed playlist", description = "updated" }, owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);

        var addPath = $"/api/v1/me/playlists/{playlistId}/tracks/{track.Id}";
        using var added = await SendAsync(HttpMethod.Put, addPath, owner.Session);
        using var duplicate = await SendAsync(HttpMethod.Put, addPath, owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, added.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, duplicate.StatusCode);

        using var detail = await SendAsync(HttpMethod.Get, $"/api/v1/me/playlists/{playlistId}", owner.Session);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var detailBody = ApiResponseTestExtensions.ParseApiData(await detail.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Renamed playlist", detailBody.RootElement.GetProperty("name").GetString());
            Assert.Single(detailBody.RootElement.GetProperty("tracks").EnumerateArray());
        }

        using var leaked = await SendAsync(HttpMethod.Get, $"/api/v1/me/playlists/{playlistId}", other.Session);
        Assert.Equal(HttpStatusCode.NotFound, leaked.StatusCode);

        using var favorite = await SendAsync(HttpMethod.Put, $"/api/v1/me/favorites/{track.Id}", owner.Session);
        using var duplicateFavorite = await SendAsync(HttpMethod.Put, $"/api/v1/me/favorites/{track.Id}", owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, favorite.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, duplicateFavorite.StatusCode);
        using var favorites = await SendAsync(HttpMethod.Get, "/api/v1/me/favorites?page=1&pageSize=20", owner.Session);
        Assert.Equal(HttpStatusCode.OK, favorites.StatusCode);
        Assert.Contains(track.Id.ToString(), await favorites.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        using var otherFavorites = await SendAsync(HttpMethod.Get, "/api/v1/me/favorites?page=1&pageSize=20", other.Session);
        Assert.DoesNotContain(track.Id.ToString(), await otherFavorites.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        using var removeTrack = await SendAsync(HttpMethod.Delete, addPath, owner.Session);
        using var deletePlaylist = await SendAsync(HttpMethod.Delete, $"/api/v1/me/playlists/{playlistId}", owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, removeTrack.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deletePlaylist.StatusCode);
        using var deletedDetail = await SendAsync(HttpMethod.Get, $"/api/v1/me/playlists/{playlistId}", owner.Session);
        Assert.Equal(HttpStatusCode.NotFound, deletedDetail.StatusCode);
    }

    [Fact]
    public async Task Song_request_submission_vote_timeline_and_withdrawal_preserve_state_rules()
    {
        var owner = await _host.CreateUserAsync($"request-owner-{Guid.NewGuid():N}@example.test", "Request-Owner-Password-123!");
        var voter = await _host.CreateUserAsync($"request-voter-{Guid.NewGuid():N}@example.test", "Request-Voter-Password-123!");
        var title = "Request " + Guid.NewGuid().ToString("N");
        using var submitted = await SendJsonAsync(HttpMethod.Post, "/api/v1/song-requests",
            new { title, artistName = "Scenario Artist", albumTitle = (string?)null, note = "scenario" }, owner.Session);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        using var submittedBody = ApiResponseTestExtensions.ParseApiData(await submitted.Content.ReadAsStringAsync());
        var requestId = submittedBody.RootElement.GetProperty("id").GetGuid();

        using var duplicate = await SendJsonAsync(HttpMethod.Post, "/api/v1/song-requests",
            new { title = title.ToUpperInvariant(), artistName = "scenario artist", albumTitle = (string?)null, note = (string?)null }, voter.Session);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var votePath = $"/api/v1/song-requests/{requestId}/votes/me";
        using var firstVote = await SendAsync(HttpMethod.Put, votePath, voter.Session);
        using var repeatedVote = await SendAsync(HttpMethod.Put, votePath, voter.Session);
        Assert.Equal(HttpStatusCode.NoContent, firstVote.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, repeatedVote.StatusCode);

        using var detail = await SendAsync(HttpMethod.Get, $"/api/v1/song-requests/{requestId}", voter.Session);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var detailBody = ApiResponseTestExtensions.ParseApiData(await detail.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, detailBody.RootElement.GetProperty("voteCount").GetInt32());
            Assert.True(detailBody.RootElement.GetProperty("myVote").GetBoolean());
        }

        using var timeline = await SendAsync(HttpMethod.Get, $"/api/v1/song-requests/{requestId}/timeline", owner.Session);
        Assert.Equal(HttpStatusCode.OK, timeline.StatusCode);
        Assert.Contains("submitted", await timeline.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        using var withdrawn = await SendAsync(HttpMethod.Delete, $"/api/v1/song-requests/{requestId}", owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, withdrawn.StatusCode);
        using var closedVote = await SendAsync(HttpMethod.Put, votePath, voter.Session);
        Assert.Equal(HttpStatusCode.Conflict, closedVote.StatusCode);
    }

    [Fact]
    public async Task Playlist_parser_fake_drives_parse_import_progress_and_queue_without_external_network()
    {
        var user = await _host.CreateUserAsync($"playlist-import-{Guid.NewGuid():N}@example.test", "Playlist-Import-Password-123!");
        var artist = new Artist { Name = "API Test Artist" };
        var track = new Track { Title = "API Test Track", DurationMs = 180_000, PublishedAt = DateTimeOffset.UtcNow };
        _host.Db.Insertable(artist).ExecuteCommand();
        _host.Db.Insertable(track).ExecuteCommand();
        _host.Db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        var audioKey = $"{track.Id:N}.flac";
        await File.WriteAllBytesAsync(Path.Combine(_host.TemporaryRoot, "library", audioKey), "fLaC"u8.ToArray());
        _host.Db.Insertable(new MediaAsset
        {
            TrackId = track.Id, StorageKey = audioKey, ContentHash = track.Id.ToString("N"),
            Codec = "flac", Container = "flac", IsPublished = true, IsPrimary = true, IsOriginal = true
        }).ExecuteCommand();
        _host.PlaylistParser.Result = new ParsedPlaylist("Deterministic API playlist", null, null,
            [new ParsedPlaylistTrack(track.Title, [artist.Name], null, 180_000, "known-track", "https://playlist.test/track/known")]);
        const string url = "https://playlist.test/fixture";

        using var parsed = await SendJsonAsync(HttpMethod.Post, "/api/v1/me/playlist-imports/parse", new { url }, user.Session);
        Assert.Equal(HttpStatusCode.OK, parsed.StatusCode);
        using (var parseBody = ApiResponseTestExtensions.ParseApiData(await parsed.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, parseBody.RootElement.GetProperty("total").GetInt32());
            Assert.Equal("Deterministic API playlist", parseBody.RootElement.GetProperty("name").GetString());
        }

        using var imported = await SendJsonAsync(HttpMethod.Post, "/api/v1/me/playlist-imports/import",
            new { url, name = "Imported API playlist", downloadMissing = false }, user.Session);
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        using var importBody = ApiResponseTestExtensions.ParseApiData(await imported.Content.ReadAsStringAsync());
        var playlistId = importBody.RootElement.GetProperty("playlistId").GetGuid();
        Assert.Equal(1, importBody.RootElement.GetProperty("matched").GetInt32());
        Assert.Equal(0, importBody.RootElement.GetProperty("pending").GetInt32());

        using var playlist = await SendAsync(HttpMethod.Get, $"/api/v1/me/playlists/{playlistId}", user.Session);
        Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        using (var playlistBody = ApiResponseTestExtensions.ParseApiData(await playlist.Content.ReadAsStringAsync()))
            Assert.Equal(track.Id, playlistBody.RootElement.GetProperty("tracks")[0].GetProperty("id").GetGuid());

        using var progress = await SendAsync(HttpMethod.Get, $"/api/v1/me/playlist-imports/playlists/{playlistId}/progress", user.Session);
        Assert.Equal(HttpStatusCode.OK, progress.StatusCode);

        _host.PlaylistParser.Result = new ParsedPlaylist("Queue API playlist", null, null,
            [new ParsedPlaylistTrack("Unmatched API Queue Track", ["Unmatched API Artist"], null, 210_000, "unmatched-track", "https://playlist.test/track/unmatched")]);
        using var queued = await SendJsonAsync(HttpMethod.Post, "/api/v1/me/playlist-imports/queue", new { url = "https://playlist.test/queue-fixture" }, user.Session);
        using var queueBody = ApiResponseTestExtensions.ParseApiData(await queued.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        Assert.Equal(1, queueBody.RootElement.GetProperty("queued").GetInt32());
        Assert.Equal(1, _host.Db.Queryable<PlaylistDownloadQueueItem>()
            .Count(item => item.UserId == user.User.Id && item.Status == PlaylistImportService.PendingStatuses.Pending));
    }

    [Fact]
    public async Task Notification_read_delete_and_unread_count_are_isolated_by_owner()
    {
        var owner = await _host.CreateUserAsync($"notice-owner-{Guid.NewGuid():N}@example.test", "Notice-Owner-Password-123!");
        var other = await _host.CreateUserAsync($"notice-other-{Guid.NewGuid():N}@example.test", "Notice-Other-Password-123!");
        var notice = new UserNotification
        {
            UserId = owner.User.Id,
            NotificationKind = NotificationKinds.System,
            Title = "API scenario notification",
            Body = "fixture"
        };
        _host.Db.Insertable(notice).ExecuteCommand();

        using var count = await SendAsync(HttpMethod.Get, "/api/v1/me/notifications/unread-count", owner.Session);
        Assert.Equal(HttpStatusCode.OK, count.StatusCode);
        using (var countBody = ApiResponseTestExtensions.ParseApiData(await count.Content.ReadAsStringAsync()))
            Assert.Equal(1, countBody.RootElement.GetProperty("count").GetInt32());

        using var list = await SendAsync(HttpMethod.Get, "/api/v1/me/notifications?page=1&pageSize=10", owner.Session);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains(notice.Id.ToString(), await list.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        using var otherRead = await SendAsync(HttpMethod.Post, $"/api/v1/me/notifications/{notice.Id}/read", other.Session);
        Assert.Equal(HttpStatusCode.NotFound, otherRead.StatusCode);
        using var markRead = await SendAsync(HttpMethod.Post, $"/api/v1/me/notifications/{notice.Id}/read", owner.Session);
        using var repeatRead = await SendAsync(HttpMethod.Post, $"/api/v1/me/notifications/{notice.Id}/read", owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, markRead.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, repeatRead.StatusCode);
        using var afterRead = await SendAsync(HttpMethod.Get, "/api/v1/me/notifications/unread-count", owner.Session);
        using (var countBody = ApiResponseTestExtensions.ParseApiData(await afterRead.Content.ReadAsStringAsync()))
            Assert.Equal(0, countBody.RootElement.GetProperty("count").GetInt32());

        using var otherDelete = await SendAsync(HttpMethod.Delete, $"/api/v1/me/notifications/{notice.Id}", other.Session);
        Assert.Equal(HttpStatusCode.NotFound, otherDelete.StatusCode);
        using var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/me/notifications/{notice.Id}", owner.Session);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, ApiSession session)
    {
        var request = new HttpRequestMessage(method, path);
        request.As(session);
        return _host.Client.SendAsync(request);
    }

    private Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, object body, ApiSession session)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.As(session);
        return _host.Client.SendAsync(request);
    }
}
