using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class AdminPlaylistManagementTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task All_management_routes_require_administrator_authorization_in_the_http_pipeline()
    {
        await host.EnsureDefaultActorsAsync();
        var id = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        (HttpMethod Method, string Path, object? Body)[] routes =
        [
            (HttpMethod.Get, "/api/v1/admin/playlists", null),
            (HttpMethod.Get, $"/api/v1/admin/playlists/{id}", null),
            (HttpMethod.Patch, $"/api/v1/admin/playlists/{id}", new { name = "Changed", description = "" }),
            (HttpMethod.Delete, $"/api/v1/admin/playlists/{id}", null),
            (HttpMethod.Delete, $"/api/v1/admin/playlists/{id}/tracks/{entryId}", null),
            (HttpMethod.Delete, $"/api/v1/admin/playlists/{id}/pending/{entryId}", null),
            (HttpMethod.Get, "/api/v1/admin/collections", null),
            (HttpMethod.Get, $"/api/v1/admin/collections/{id}", null),
            (HttpMethod.Get, $"/api/v1/admin/collections/{id}/artwork", null)
        ];
        foreach (var (method, path, body) in routes)
        {
            using var anonymous = await SendAsync(method, path, null, body);
            using var ordinary = await SendAsync(method, path, host.UserSession, body);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, ordinary.StatusCode);
        }
    }

    [Fact]
    public async Task Administrators_can_search_another_owners_playlists_without_opening_the_personal_api()
    {
        await host.EnsureDefaultActorsAsync();
        var needle = "playlist-" + Guid.NewGuid().ToString("N");
        var owner = await host.CreateUserAsync($"{needle}@example.test", "Playlist-Owner-Password-123!");
        var other = await host.CreateUserAsync($"other-{Guid.NewGuid():N}@example.test", "Playlist-Other-Password-123!");
        var older = Playlist(owner.User.Id, "Earlier private playlist", DateTime.UtcNow.AddDays(-1));
        var newer = Playlist(owner.User.Id, "Recent private playlist");
        var titleMatch = Playlist(other.User.Id, needle);
        var published = Track("Published playlist song", true);
        var unpublished = Track("Private song excluded from playlists", false);
        Link(newer.Id, published.Id, 2);
        Link(newer.Id, unpublished.Id, 0);
        var secondPending = Pending(newer.Id, 5, "failed");
        var firstPending = Pending(newer.Id, 1, "downloading");
        // A normal import settlement resets this missing-task row to pending; an administrative read must preserve it.
        firstPending.DownloadTaskId = Guid.NewGuid();
        host.Db.Updateable(firstPending).UpdateColumns(item => item.DownloadTaskId).ExecuteCommand();

        using var firstPage = await SendAsync(HttpMethod.Get,
            $"/api/v1/admin/playlists?q={needle}&userId={owner.User.Id}&page=1&pageSize=1", host.AdminSession);
        Assert.Equal(HttpStatusCode.OK, firstPage.StatusCode);
        using (var body = await JsonAsync(firstPage))
        {
            Assert.Equal(2, body.RootElement.GetProperty("total").GetInt32());
            var item = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(newer.Id, item.GetProperty("id").GetGuid());
            Assert.Equal(owner.User.Id, item.GetProperty("userId").GetGuid());
            Assert.Equal(owner.User.DisplayName, item.GetProperty("ownerDisplayName").GetString());
            Assert.Equal(1, item.GetProperty("trackCount").GetInt32());
            Assert.Equal(2, item.GetProperty("pendingTrackCount").GetInt32());
        }
        using var secondPage = await SendAsync(HttpMethod.Get,
            $"/api/v1/admin/playlists?q={needle}&userId={owner.User.Id}&page=2&pageSize=1", host.AdminSession);
        using (var body = await JsonAsync(secondPage))
            Assert.Equal(older.Id, Assert.Single(body.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        using var byTitle = await SendAsync(HttpMethod.Get,
            $"/api/v1/admin/playlists?q={needle}&userId={other.User.Id}", host.AdminSession);
        using (var body = await JsonAsync(byTitle))
            Assert.Equal(titleMatch.Id, Assert.Single(body.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        using var detail = await SendAsync(HttpMethod.Get, $"/api/v1/admin/playlists/{newer.Id}", host.AdminSession);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var body = await JsonAsync(detail))
        {
            Assert.Equal(owner.User.Id, body.RootElement.GetProperty("playlist").GetProperty("userId").GetGuid());
            Assert.Equal(published.Id, Assert.Single(body.RootElement.GetProperty("tracks").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(new[] { firstPending.Id, secondPending.Id },
                body.RootElement.GetProperty("pendingTracks").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        }
        Assert.Equal("downloading", host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == firstPending.Id).Status);
        Assert.Equal(2, host.Db.Queryable<UserPlaylistTrack>().Count(item => item.PlaylistId == newer.Id));
        Assert.True(host.Db.Queryable<AdminAuditEntry>().Any(item =>
            item.ResourceId == newer.Id.ToString() && item.Action == "playlist.viewed"));

        foreach (var session in new[] { other.Session, host.AdminSession! })
        {
            using var privateDetail = await SendAsync(HttpMethod.Get, $"/api/v1/me/playlists/{newer.Id}", session);
            Assert.Equal(HttpStatusCode.NotFound, privateDetail.StatusCode);
        }
        using var ownLists = await SendAsync(HttpMethod.Get, "/api/v1/me/playlists?pageSize=100", owner.Session);
        using (var body = await JsonAsync(ownLists))
            Assert.DoesNotContain(body.RootElement.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == titleMatch.Id);
        using var invalidPage = await SendAsync(HttpMethod.Get, "/api/v1/admin/playlists?page=2147483647&pageSize=1000", host.AdminSession);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPage.StatusCode);
    }

    [Fact]
    public async Task Deleting_a_playlist_removes_pending_and_links_but_retains_shared_tracks_and_other_playlists()
    {
        await host.EnsureDefaultActorsAsync();
        var owner = Guid.NewGuid();
        var removed = Playlist(owner, "Delete entire playlist");
        var retained = Playlist(owner, "Retain another playlist");
        var track = Track("Track shared between playlists", true);
        Link(removed.Id, track.Id);
        Link(retained.Id, track.Id);
        Pending(removed.Id, 0);
        var retainedPending = Pending(retained.Id, 0);

        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/admin/playlists/{removed.Id}", host.AdminSession);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(host.Db.Queryable<UserPlaylist>().Any(item => item.Id == removed.Id));
        Assert.False(host.Db.Queryable<UserPlaylistTrack>().Any(item => item.PlaylistId == removed.Id));
        Assert.False(host.Db.Queryable<UserPlaylistPendingTrack>().Any(item => item.PlaylistId == removed.Id));
        Assert.True(host.Db.Queryable<Track>().Any(item => item.Id == track.Id));
        Assert.True(host.Db.Queryable<UserPlaylist>().Any(item => item.Id == retained.Id));
        Assert.True(host.Db.Queryable<UserPlaylistTrack>().Any(item => item.PlaylistId == retained.Id && item.TrackId == track.Id));
        Assert.True(host.Db.Queryable<UserPlaylistPendingTrack>().Any(item => item.Id == retainedPending.Id));
        Assert.True(host.Db.Queryable<AdminAuditEntry>().Any(item =>
            item.ResourceId == removed.Id.ToString() && item.Action == "playlist.deleted"));
    }

    [Fact]
    public async Task Metadata_edits_preserve_ownership_and_entry_removal_is_scoped_to_the_selected_playlist()
    {
        await host.EnsureDefaultActorsAsync();
        var ownerId = Guid.NewGuid();
        var playlist = Playlist(ownerId, "Original name");
        playlist.Description = "Original description";
        host.Db.Updateable(playlist).ExecuteCommand();
        var other = Playlist(Guid.NewGuid(), "Another owner's playlist");
        var track = Track("Retained audio", true);
        Link(playlist.Id, track.Id);
        Link(other.Id, track.Id);
        var pending = Pending(playlist.Id, 0);
        var otherPending = Pending(other.Id, 0);

        using var invalid = await SendAsync(HttpMethod.Patch, $"/api/v1/admin/playlists/{playlist.Id}",
            host.AdminSession, new { name = "   ", description = "Invalid change" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("Original name", host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id).Name);
        using var edited = await SendAsync(HttpMethod.Patch, $"/api/v1/admin/playlists/{playlist.Id}",
            host.AdminSession, new { name = "  Renamed  ", description = "", userId = other.UserId, isPublic = true });
        Assert.Equal(HttpStatusCode.NoContent, edited.StatusCode);
        var updated = host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id);
        Assert.Equal("Renamed", updated.Name);
        Assert.Null(updated.Description);
        Assert.Equal(ownerId, updated.UserId);

        using var wrongPending = await SendAsync(HttpMethod.Delete,
            $"/api/v1/admin/playlists/{playlist.Id}/pending/{otherPending.Id}", host.AdminSession);
        Assert.True(wrongPending.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound);
        Assert.True(host.Db.Queryable<UserPlaylistPendingTrack>().Any(item => item.Id == otherPending.Id));
        using var removePending = await SendAsync(HttpMethod.Delete,
            $"/api/v1/admin/playlists/{playlist.Id}/pending/{pending.Id}", host.AdminSession);
        using var removeTrack = await SendAsync(HttpMethod.Delete,
            $"/api/v1/admin/playlists/{playlist.Id}/tracks/{track.Id}", host.AdminSession);
        Assert.Equal(HttpStatusCode.NoContent, removePending.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, removeTrack.StatusCode);
        Assert.False(host.Db.Queryable<UserPlaylistPendingTrack>().Any(item => item.Id == pending.Id));
        Assert.False(host.Db.Queryable<UserPlaylistTrack>().Any(item => item.PlaylistId == playlist.Id && item.TrackId == track.Id));
        Assert.True(host.Db.Queryable<UserPlaylistTrack>().Any(item => item.PlaylistId == other.Id && item.TrackId == track.Id));
        Assert.True(host.Db.Queryable<Track>().Any(item => item.Id == track.Id));
    }

    [Fact]
    public async Task Editorial_management_includes_drafts_and_empty_collections_without_publicly_exposing_drafts()
    {
        await host.EnsureDefaultActorsAsync();
        var draft = new EditorialCollection { Title = "Management draft", IsPublished = false };
        var empty = new EditorialCollection { Title = "Management empty collection", IsPublished = true };
        host.Db.Insertable(new[] { draft, empty }).ExecuteCommand();
        var published = Track("Count only published tracks", true);
        var hidden = Track("Exclude unpublished tracks", false);
        host.Db.Insertable(new[]
        {
            new CollectionTrack { CollectionId = draft.Id, TrackId = published.Id, SortOrder = 0 },
            new CollectionTrack { CollectionId = draft.Id, TrackId = hidden.Id, SortOrder = 1 }
        }).ExecuteCommand();

        using var listed = await SendAsync(HttpMethod.Get, "/api/v1/admin/collections?pageSize=1000", host.AdminSession);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        using (var body = await JsonAsync(listed))
        {
            var items = body.RootElement.GetProperty("items").EnumerateArray().ToArray();
            var draftItem = Assert.Single(items, item => item.GetProperty("id").GetGuid() == draft.Id);
            Assert.False(draftItem.GetProperty("isPublished").GetBoolean());
            Assert.Equal(1, draftItem.GetProperty("trackCount").GetInt32());
            var emptyItem = Assert.Single(items, item => item.GetProperty("id").GetGuid() == empty.Id);
            Assert.True(emptyItem.GetProperty("isPublished").GetBoolean());
            Assert.Equal(0, emptyItem.GetProperty("trackCount").GetInt32());
        }
        using var detail = await SendAsync(HttpMethod.Get, $"/api/v1/admin/collections/{draft.Id}", host.AdminSession);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var body = await JsonAsync(detail))
        {
            Assert.False(body.RootElement.GetProperty("isPublished").GetBoolean());
            Assert.Equal(published.Id, Assert.Single(body.RootElement.GetProperty("tracks").EnumerateArray()).GetProperty("id").GetGuid());
        }
        using var publicList = await SendAsync(HttpMethod.Get, "/api/v1/collections?pageSize=1000", null);
        using (var body = await JsonAsync(publicList))
            Assert.DoesNotContain(body.RootElement.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == draft.Id);
        using var publicDraft = await SendAsync(HttpMethod.Get, $"/api/v1/collections/{draft.Id}", null);
        Assert.Equal(HttpStatusCode.NotFound, publicDraft.StatusCode);
    }

    [Fact]
    public async Task Draft_artwork_can_be_previewed_by_administrators_without_exposing_private_or_unsafe_files()
    {
        await host.EnsureDefaultActorsAsync();
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6kykAAAAASUVORK5CYII=");
        var relativePath = $"management/{Guid.NewGuid():N}.png";
        var fullPath = Path.Combine(host.TemporaryRoot, "library", relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, image);
        var artwork = new Artwork { StorageKey = relativePath, ContentType = "image/png" };
        host.Db.Insertable(artwork).ExecuteCommand();
        var draft = new EditorialCollection { Title = "Draft with an exclusive cover", IsPublished = false, ArtworkId = artwork.Id };
        host.Db.Insertable(draft).ExecuteCommand();
        var previewPath = $"/api/v1/admin/collections/{draft.Id}/artwork";

        using var detail = await SendAsync(HttpMethod.Get, $"/api/v1/admin/collections/{draft.Id}", host.AdminSession);
        using (var body = await JsonAsync(detail))
            Assert.Equal(previewPath, body.RootElement.GetProperty("artworkUrl").GetString());
        using var preview = await SendAsync(HttpMethod.Get, previewPath, host.AdminSession);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/png", preview.Content.Headers.ContentType?.MediaType);
        Assert.Equal(image, await preview.Content.ReadAsByteArrayAsync());
        Assert.True(preview.Headers.CacheControl?.NoStore);
        using var publicArtwork = await SendAsync(HttpMethod.Get, $"/api/v1/artwork/{artwork.Id}", null);
        Assert.Equal(HttpStatusCode.NotFound, publicArtwork.StatusCode);

        var outsideFile = $"outside-{Guid.NewGuid():N}.png";
        await File.WriteAllBytesAsync(Path.Combine(host.TemporaryRoot, outsideFile), image);
        (string Key, string ContentType)[] unavailable =
        [
            (relativePath, "text/html"),
            ($"../{outsideFile}", "image/png"),
            ($"management/missing-{Guid.NewGuid():N}.png", "image/png")
        ];
        foreach (var (key, contentType) in unavailable)
        {
            var unsafeArtwork = new Artwork { StorageKey = key, ContentType = contentType };
            host.Db.Insertable(unsafeArtwork).ExecuteCommand();
            var unsafeDraft = new EditorialCollection { Title = "Unavailable draft cover", IsPublished = false, ArtworkId = unsafeArtwork.Id };
            host.Db.Insertable(unsafeDraft).ExecuteCommand();
            using var rejected = await SendAsync(HttpMethod.Get,
                $"/api/v1/admin/collections/{unsafeDraft.Id}/artwork", host.AdminSession);
            Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        }
    }

    private UserPlaylist Playlist(Guid ownerId, string name, DateTime? updatedAt = null)
    {
        var playlist = new UserPlaylist { UserId = ownerId, Name = name, UpdatedAtUtc = updatedAt ?? DateTime.UtcNow };
        host.Db.Insertable(playlist).ExecuteCommand();
        return playlist;
    }

    private Track Track(string title, bool published)
    {
        var track = new Track { Title = title, PublishedAt = published ? DateTimeOffset.UtcNow : null };
        host.Db.Insertable(track).ExecuteCommand();
        return track;
    }

    private void Link(Guid playlistId, Guid trackId, int sortOrder = 0) =>
        host.Db.Insertable(new UserPlaylistTrack { PlaylistId = playlistId, TrackId = trackId, SortOrder = sortOrder }).ExecuteCommand();

    private UserPlaylistPendingTrack Pending(Guid playlistId, int sortOrder, string status = "pending")
    {
        var pending = new UserPlaylistPendingTrack
        {
            PlaylistId = playlistId, Title = "Pending song", ArtistsJson = "[\"Pending artist\"]",
            SourcePlatform = "test", SortOrder = sortOrder, Status = status
        };
        host.Db.Insertable(pending).ExecuteCommand();
        return pending;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, ApiSession? session, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (session is not null) request.As(session);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await host.Client.SendAsync(request);
    }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        ApiResponseTestExtensions.ParseApiData(await response.Content.ReadAsStringAsync());
}
