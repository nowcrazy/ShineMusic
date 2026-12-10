using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Service.Application;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class PlaylistSharingTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    private const string Imports = "/api/v1/me/playlist-imports/";
    private static readonly byte[] AudioBytes = [0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x01, 0x02];

    [Fact]
    public async Task Ordinary_user_can_view_play_and_copy_another_users_live_share_but_cannot_edit_the_original()
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        // Identical metadata deliberately makes fuzzy matching ambiguous; direct IDs must survive.
        var title = "Same recording " + Guid.NewGuid().ToString("N");
        var first = Track(title);
        var last = Track(title);
        Link(playlist, last, 2);
        Link(playlist, first, 0);
        var missing = Pending(playlist, 1, "failed");
        var privateTrack = Track(published: false);
        var noAudio = Track(playable: false);
        var recycled = Track(recycled: true);
        Link(playlist, privateTrack, 3);
        Link(playlist, noAudio, 4);
        Link(playlist, recycled, 5);

        using (var anonymous = await SendAsync(HttpMethod.Post, $"/api/v1/me/playlists/{playlist.Id}/share", null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var forbidden = await SendAsync(HttpMethod.Post, $"/api/v1/me/playlists/{playlist.Id}/share", recipient.Session))
            Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        Assert.Null(host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id).ShareToken);

        var timestamp = host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id).UpdatedAtUtc;
        var repeated = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ShareAsync(playlist, owner.Session)));
        var shared = repeated[0];
        Assert.Matches("^[A-Za-z0-9_-]{43}$", shared.ShareToken);
        Assert.Equal($"/share/playlist/{shared.ShareToken}", shared.SharePath);
        Assert.All(repeated, item => Assert.Equal(shared, item));
        Assert.Equal(shared, await ShareAsync(playlist, owner.Session));
        Assert.Equal(timestamp, host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id).UpdatedAtUtc);
        var shareApi = "/api/v1/playlist-shares/" + shared.ShareToken;
        using (var anonymous = await SendAsync(HttpMethod.Get, shareApi, null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var detail = await GetAsync<PlaylistDetailDto>(shareApi, recipient.Session);
        Assert.Equal(playlist.Id, detail.Id);
        Assert.Equal(new[] { first.Id, last.Id }, detail.Tracks.Select(track => track.Id));
        Assert.All(detail.Tracks, track => Assert.NotNull(track.Audio));
        Assert.Equal("failed", Assert.Single(detail.PendingTracks!).Status);
        using (var stream = await SendAsync(HttpMethod.Get, $"/api/v1/tracks/{first.Id}/stream", recipient.Session))
        {
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            Assert.Equal(AudioBytes, await stream.Content.ReadAsByteArrayAsync());
        }

        var url = new Uri(host.Client.BaseAddress!, shared.SharePath).ToString();
        var preview = await PostAsync<PlaylistImportParseResponse>("parse", new { url }, recipient.Session);
        Assert.Equal("shinemusic", preview.Platform);
        Assert.Equal(3, preview.Total);
        Assert.Equal(new Guid?[] { first.Id, null, last.Id }, preview.Tracks.Select(track => track.MatchedTrackId));
        Assert.False(string.IsNullOrWhiteSpace(preview.SnapshotId));
        var taskCount = host.Db.Queryable<ExternalDownloadTask>().Count();
        var copy = await PostAsync<PlaylistImportResponse>("import", new
        {
            url, name = "My independent copy", selectedIndices = new[] { 1 }, snapshotId = preview.SnapshotId
        }, recipient.Session);
        Assert.Equal((3, 2, 1), (copy.Total, copy.Matched, copy.Pending));
        Assert.NotEqual(playlist.Id, copy.PlaylistId);
        var saved = host.Db.Queryable<UserPlaylist>().Single(item => item.Id == copy.PlaylistId);
        Assert.Equal(recipient.User.Id, saved.UserId);
        Assert.Null(saved.ShareToken);
        Assert.Equal(playlist.Description, saved.Description);
        Assert.Equal(new[] { first.Id, last.Id }, host.Db.Queryable<UserPlaylistTrack>()
            .Where(item => item.PlaylistId == copy.PlaylistId).OrderBy(item => item.SortOrder).ToList().Select(item => item.TrackId));
        var copiedPending = host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.PlaylistId == copy.PlaylistId);
        Assert.NotEqual(missing.Id, copiedPending.Id);
        Assert.Equal((missing.SourcePlatform, missing.SourceTrackId, missing.SourceUrl, missing.SortOrder, missing.CoverUrl),
            (copiedPending.SourcePlatform, copiedPending.SourceTrackId, copiedPending.SourceUrl, copiedPending.SortOrder, copiedPending.CoverUrl));
        Assert.Equal("pending", copiedPending.Status);
        Assert.Null(copiedPending.DownloadTaskId);
        Assert.Equal(taskCount, host.Db.Queryable<ExternalDownloadTask>().Count());

        foreach (var method in new[] { HttpMethod.Patch, HttpMethod.Delete })
        {
            using var denied = await SendAsync(method, $"/api/v1/me/playlists/{playlist.Id}", recipient.Session,
                method == HttpMethod.Patch ? new { name = "Must not change" } : null);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        using (var denied = await SendAsync(HttpMethod.Post, $"{Imports}playlists/{playlist.Id}/rematch", recipient.Session))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using (var renamed = await SendAsync(HttpMethod.Patch, $"/api/v1/me/playlists/{playlist.Id}", owner.Session,
            new { name = "Live source renamed" })) Assert.Equal(HttpStatusCode.NoContent, renamed.StatusCode);
        var added = Track();
        using (var linked = await SendAsync(HttpMethod.Put, $"/api/v1/me/playlists/{playlist.Id}/tracks/{added.Id}", owner.Session))
            Assert.Equal(HttpStatusCode.NoContent, linked.StatusCode);
        var updated = await GetAsync<PlaylistDetailDto>(shareApi, recipient.Session);
        Assert.Equal("Live source renamed", updated.Name);
        Assert.Equal(new[] { first.Id, last.Id, added.Id }, updated.Tracks.Select(track => track.Id));
        Assert.Equal("My independent copy", host.Db.Queryable<UserPlaylist>().Single(item => item.Id == copy.PlaylistId).Name);
        Assert.Equal(2, host.Db.Queryable<UserPlaylistTrack>().Count(item => item.PlaylistId == copy.PlaylistId));

        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/me/playlists/{playlist.Id}", owner.Session))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using (var missingShare = await SendAsync(HttpMethod.Get, shareApi, recipient.Session))
            Assert.Equal(HttpStatusCode.NotFound, missingShare.StatusCode);
        foreach (var operation in new[] { "parse", "import" })
        {
            using var deleted = await SendAsync(HttpMethod.Post, Imports + operation, recipient.Session, new { url });
            Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        }
        using (var deleted = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
            new { url, selectedIndices = new[] { 1 }, snapshotId = preview.SnapshotId }))
            Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        using (var missingShare = await SendAsync(HttpMethod.Get, "/api/v1/playlist-shares/" + new string('a', 43), recipient.Session))
            Assert.Equal(HttpStatusCode.NotFound, missingShare.StatusCode);
        using (var missingOwner = await SendAsync(HttpMethod.Post, $"/api/v1/me/playlists/{Guid.NewGuid()}/share", owner.Session))
            Assert.Equal(HttpStatusCode.NotFound, missingOwner.StatusCode);
        Assert.Equal(copy.PlaylistId, (await GetAsync<PlaylistDetailDto>($"/api/v1/me/playlists/{copy.PlaylistId}", recipient.Session)).Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Copy_always_imports_the_full_playlist_and_only_missing_rows_need_backfill(int matchedCount)
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        var missing = Enumerable.Range(0, 3).Select(index => Pending(playlist, index)).ToArray();
        var existing = missing.Take(matchedCount).Select(row => Track(row.Title)).ToArray();
        var shared = await ShareAsync(playlist, owner.Session);
        var preview = await PostAsync<PlaylistImportParseResponse>("parse", new { url = shared.SharePath }, recipient.Session);
        var tasks = host.Db.Queryable<ExternalDownloadTask>().Count();
        var result = await PostAsync<PlaylistImportResponse>("import", new
        {
            url = shared.SharePath, selectedIndices = new[] { 2 }, snapshotId = preview.SnapshotId, downloadMissing = true
        }, recipient.Session);
        Assert.Equal((3, matchedCount, 3 - matchedCount), (result.Total, result.Matched, result.Pending));
        Assert.Equal(existing.Select(track => track.Id), host.Db.Queryable<UserPlaylistTrack>()
            .Where(item => item.PlaylistId == result.PlaylistId).OrderBy(item => item.SortOrder).ToList().Select(item => item.TrackId));
        var pending = host.Db.Queryable<UserPlaylistPendingTrack>().Where(item => item.PlaylistId == result.PlaylistId)
            .OrderBy(item => item.SortOrder).ToList();
        Assert.Equal(3 - matchedCount, pending.Count);
        Assert.All(pending, item => Assert.Equal("pending", item.Status));
        Assert.Empty(host.Db.Queryable<PlaylistDownloadQueueItem>().Where(item => item.UserId == recipient.User.Id).ToList());
        Assert.Equal(tasks, host.Db.Queryable<ExternalDownloadTask>().Count());
        Assert.Equal(3, host.Db.Queryable<UserPlaylistPendingTrack>().Count(item => item.PlaylistId == playlist.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selected_queue_rematches_new_library_tracks_and_never_creates_a_user_playlist(bool allNowMatched)
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        Link(playlist, Track(), 0);
        var first = Pending(playlist, 1);
        var second = Pending(playlist, 2);
        Pending(playlist, 3); // Unselected rows must stay out of the queue.
        var shared = await ShareAsync(playlist, owner.Session);
        var preview = await PostAsync<PlaylistImportParseResponse>("parse", new { url = shared.SharePath }, recipient.Session);
        Assert.Equal(new[] { true, false, false, false }, preview.Tracks.Select(track => track.Matched));
        Track(first.Title);
        if (allNowMatched) Track(second.Title);
        var playlistCount = host.Db.Queryable<UserPlaylist>().Count();
        var tasks = host.Db.Queryable<ExternalDownloadTask>().Count();
        var result = await PostAsync<PlaylistDownloadQueueResponse>("queue", new
        {
            url = shared.SharePath, selectedIndices = new[] { 2, 1 }, snapshotId = preview.SnapshotId
        }, recipient.Session, HttpStatusCode.Accepted);
        Assert.Equal((2, allNowMatched ? 2 : 1, allNowMatched ? 0 : 1), (result.Total, result.Matched, result.Queued));
        Assert.Equal(playlistCount, host.Db.Queryable<UserPlaylist>().Count());
        Assert.Equal(tasks, host.Db.Queryable<ExternalDownloadTask>().Count());
        var queued = host.Db.Queryable<PlaylistDownloadQueueItem>().Where(item => item.UserId == recipient.User.Id).ToList();
        if (allNowMatched) Assert.Empty(queued);
        else
        {
            var item = Assert.Single(queued);
            Assert.Equal((second.SourcePlatform, second.SourceTrackId, second.SourceUrl, second.Title),
                (item.SourcePlatform, item.SourceTrackId, item.SourceUrl, item.Title));
            Assert.Equal("pending", item.Status);
        }
        Assert.Equal(3, host.Db.Queryable<UserPlaylistPendingTrack>().Count(item => item.PlaylistId == playlist.Id));
    }

    [Fact]
    public async Task Queue_rejects_missing_forged_cross_user_cross_url_expired_and_changed_preview_selections()
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var stranger = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        Link(playlist, Track(), 0);
        var missing = Pending(playlist, 1);
        var shared = await ShareAsync(playlist, owner.Session);
        var url = shared.SharePath;
        using (var noPreview = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
            new { url, selectedIndices = new[] { 1 }, snapshotId = "not-a-preview" }))
            Assert.Equal(HttpStatusCode.BadRequest, noPreview.StatusCode);
        var preview = await PostAsync<PlaylistImportParseResponse>("parse", new { url }, recipient.Session);
        foreach (var selection in new int[]?[] { null, [], [1, 1], [-1], [2], [0] })
        {
            using var invalid = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
                new { url, selectedIndices = selection, snapshotId = preview.SnapshotId });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using (var forged = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
            new { url, selectedIndices = new[] { 1 }, snapshotId = "forged" }))
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var crossUser = await SendAsync(HttpMethod.Post, Imports + "queue", stranger.Session,
            new { url, selectedIndices = new[] { 1 }, snapshotId = preview.SnapshotId }))
            Assert.Equal(HttpStatusCode.BadRequest, crossUser.StatusCode);
        using (var crossUrl = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
            new { url = new Uri(host.Client.BaseAddress!, url).ToString(), selectedIndices = new[] { 1 }, snapshotId = preview.SnapshotId }))
            Assert.Equal(HttpStatusCode.BadRequest, crossUrl.StatusCode);

        // Use the real PostgreSQL store/cache with an advanced clock, without sleeping or changing host registration.
        using (var scope = host.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            var expired = new PlaylistShareService(services.GetRequiredService<IPlaylistShareStore>(),
                services.GetRequiredService<PlaylistImportService>(), services.GetRequiredService<IDistributedCache>(),
                services.GetRequiredService<IConfiguration>(), new FixedClock(DateTimeOffset.UtcNow.AddMinutes(16)));
            await Assert.ThrowsAsync<PlaylistParseException>(() => expired.EnqueueDownloadsAsync(shared.ShareToken, url,
                recipient.User.Id, [1], preview.SnapshotId, default));
        }
        host.Db.Updateable<UserPlaylistPendingTrack>().SetColumns(item => item.SourceTrackId == "changed-source-identity")
            .Where(item => item.Id == missing.Id).ExecuteCommand();
        using (var changed = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
            new { url, selectedIndices = new[] { 1 }, snapshotId = preview.SnapshotId }))
            Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        var reparsed = await PostAsync<PlaylistImportParseResponse>("parse", new { url }, recipient.Session);
        Assert.NotEqual(preview.SnapshotId, reparsed.SnapshotId);
        using (var stale = await SendAsync(HttpMethod.Post, Imports + "queue", recipient.Session,
            new { url, selectedIndices = new[] { 1 }, snapshotId = preview.SnapshotId }))
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.False(host.Db.Queryable<UserPlaylist>().Any(item => item.UserId == recipient.User.Id));
        Assert.False(host.Db.Queryable<PlaylistDownloadQueueItem>().Any(item => item.UserId == recipient.User.Id));
        var valid = await PostAsync<PlaylistDownloadQueueResponse>("queue", new
        {
            url, selectedIndices = new[] { 1 }, snapshotId = reparsed.SnapshotId
        }, recipient.Session, HttpStatusCode.Accepted);
        Assert.Equal(1, valid.Queued);
    }

    [Fact]
    public async Task Share_read_does_not_settle_even_a_completed_download_and_compacts_gapped_visible_positions()
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        var linked = Track();
        Link(playlist, linked, 7);
        var missing = Pending(playlist, 5, "downloading");
        var published = Track(missing.Title);
        var import = new LibraryImportItem
        {
            DisplayName = "shared.mp3", SourceStorageKey = "shared.mp3", ContentHash = Guid.NewGuid().ToString("N"),
            Status = LibraryImportItemStatuses.Published, PublishedTrackId = published.Id
        };
        var task = new ExternalDownloadTask
        {
            SourceProvider = "netease", ProviderTrackId = missing.SourceTrackId!, CreatedByUserId = owner.User.Id,
            Status = ExternalDownloadTaskStatuses.Completed, ImportItemId = import.Id
        };
        host.Db.Insertable(import).ExecuteCommand();
        host.Db.Insertable(task).ExecuteCommand();
        host.Db.Updateable<UserPlaylistPendingTrack>().SetColumns(item => item.DownloadTaskId == task.Id)
            .Where(item => item.Id == missing.Id).ExecuteCommand();
        var shared = await ShareAsync(playlist, owner.Session);
        var before = JsonSerializer.Serialize(host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == missing.Id));
        var detail = await GetAsync<PlaylistDetailDto>("/api/v1/playlist-shares/" + shared.ShareToken, recipient.Session);
        Assert.Equal(linked.Id, Assert.Single(detail.Tracks).Id);
        var pending = Assert.Single(detail.PendingTracks!);
        Assert.Equal(0, pending.SortOrder);
        Assert.Equal("downloading", pending.Status);
        Assert.Equal(before, JsonSerializer.Serialize(host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == missing.Id)));
        Assert.Equal(1, host.Db.Queryable<UserPlaylistTrack>().Count(item => item.PlaylistId == playlist.Id));
        var preview = await PostAsync<PlaylistImportParseResponse>("parse", new { url = shared.SharePath }, recipient.Session);
        Assert.Equal(new[] { published.Id, linked.Id }, preview.Tracks.Select(track => track.MatchedTrackId!.Value));
        var copy = await PostAsync<PlaylistImportResponse>("import", new { url = shared.SharePath }, recipient.Session);
        Assert.Equal((2, 2, 0), (copy.Total, copy.Matched, copy.Pending));
        var links = host.Db.Queryable<UserPlaylistTrack>().Where(item => item.PlaylistId == copy.PlaylistId)
            .OrderBy(item => item.SortOrder).ToList();
        Assert.Equal(new[] { published.Id, linked.Id }, links.Select(item => item.TrackId));
        Assert.Equal(new[] { 0, 1 }, links.Select(item => item.SortOrder));
        Assert.Equal(before, JsonSerializer.Serialize(host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == missing.Id)));
    }

    [Fact]
    public async Task Gapped_missing_copy_keeps_relative_order_and_downloadMissing_false_remains_compatible()
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        var missing = Pending(playlist, 5);
        var track = Track();
        Link(playlist, track, 7);
        var shared = await ShareAsync(playlist, owner.Session);
        var result = await PostAsync<PlaylistImportResponse>("import", new { url = shared.SharePath, downloadMissing = false }, recipient.Session);
        Assert.Equal((2, 1, 1), (result.Total, result.Matched, result.Pending));
        var copied = host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.PlaylistId == result.PlaylistId);
        Assert.Equal(("skipped", 0, missing.SourcePlatform, missing.SourceTrackId, missing.SourceUrl),
            (copied.Status, copied.SortOrder, copied.SourcePlatform, copied.SourceTrackId, copied.SourceUrl));
        Assert.Equal(1, host.Db.Queryable<UserPlaylistTrack>().Single(item => item.PlaylistId == result.PlaylistId).SortOrder);
        Assert.Equal(5, host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.Id == missing.Id).SortOrder);
        Assert.Equal(7, host.Db.Queryable<UserPlaylistTrack>().Single(item => item.PlaylistId == playlist.Id).SortOrder);
    }

    [Fact]
    public async Task Copy_deduplicates_a_pending_match_to_an_existing_identity_without_leaving_sort_gaps()
    {
        var owner = await UserAsync();
        var recipient = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        var matching = Pending(playlist, 1);
        var existing = Track(matching.Title);
        Link(playlist, existing, 0);
        Pending(playlist, 2);
        var shared = await ShareAsync(playlist, owner.Session);
        var result = await PostAsync<PlaylistImportResponse>("import", new { url = shared.SharePath }, recipient.Session);
        Assert.Equal((3, 2, 1), (result.Total, result.Matched, result.Pending));
        var track = host.Db.Queryable<UserPlaylistTrack>().Single(item => item.PlaylistId == result.PlaylistId);
        Assert.Equal(existing.Id, track.TrackId);
        Assert.Equal(0, track.SortOrder);
        Assert.Equal(1, host.Db.Queryable<UserPlaylistPendingTrack>().Single(item => item.PlaylistId == result.PlaylistId).SortOrder);
    }

    [Fact]
    public async Task Internal_url_dispatch_accepts_current_and_configured_origins_and_rejects_foreign_shares()
    {
        var owner = await UserAsync();
        var playlist = Playlist(owner.User.Id);
        Pending(playlist, 0);
        var shared = await ShareAsync(playlist, owner.Session);
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        var configured = configuration["server:origin"] ?? configuration["server:webOrigin"];
        var currentUrl = new Uri(host.Client.BaseAddress!, shared.SharePath).ToString();
        var accepted = new List<string>
        {
            shared.SharePath, currentUrl, $"朋友分享了歌单：{currentUrl}，来听听吧",
            $"分享歌单: ({currentUrl})"
        };
        if (Uri.TryCreate(configured, UriKind.Absolute, out var origin))
        {
            var configuredUrl = new Uri(origin, shared.SharePath).ToString();
            accepted.Add(configuredUrl);
            accepted.Add($"朋友分享了歌单：{configuredUrl}。欢迎收听");
        }
        foreach (var url in accepted)
        {
            var preview = await PostAsync<PlaylistImportParseResponse>("parse", new { url }, owner.Session);
            Assert.Equal("shinemusic", preview.Platform);
        }
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PlaylistShareService>();
        Assert.True(service.TryResolveShareToken($"朋友分享了歌单：http://localhost:5180{shared.SharePath}，来听听吧",
            "http://localhost:5180", out var extractedToken));
        Assert.Equal(shared.ShareToken, extractedToken);

        foreach (var url in new[]
        {
            "https://foreign.invalid" + shared.SharePath,
            "https://localhost.foreign.invalid" + shared.SharePath,
            "http://localhost:49321" + shared.SharePath,
            "http://someone@localhost" + shared.SharePath,
            new Uri(host.Client.BaseAddress!, shared.SharePath).ToString() + "?other=1"
        })
        foreach (var operation in new[] { "parse", "import", "queue" })
        {
            using var rejected = await SendAsync(HttpMethod.Post, Imports + operation, owner.Session,
                new { url, selectedIndices = new[] { 0 }, snapshotId = "unused" });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        Assert.Equal(1, host.Db.Queryable<UserPlaylist>().Count(item => item.UserId == owner.User.Id));
        Assert.False(host.Db.Queryable<PlaylistDownloadQueueItem>().Any(item => item.UserId == owner.User.Id));
    }

    private Task<(ApplicationUser User, ApiSession Session)> UserAsync() => host.CreateUserAsync(
        $"share-{Guid.NewGuid():N}@example.test", "Playlist-Share-Password-123!");

    private UserPlaylist Playlist(Guid ownerId)
    {
        var playlist = new UserPlaylist { UserId = ownerId, Name = "Shared " + Guid.NewGuid().ToString("N"), Description = "Live shared content" };
        host.Db.Insertable(playlist).ExecuteCommand();
        return playlist;
    }

    private Track Track(string? title = null, bool published = true, bool playable = true, bool recycled = false)
    {
        var artist = new Artist { Name = "Share Artist" };
        var track = new Track
        {
            Title = title ?? "Share Track " + Guid.NewGuid().ToString("N"), DurationMs = 180_000,
            PublishedAt = published ? DateTimeOffset.UtcNow : null, IsRecycled = recycled
        };
        host.Db.Insertable(artist).ExecuteCommand();
        host.Db.Insertable(track).ExecuteCommand();
        host.Db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommand();
        if (playable)
        {
            var storageKey = $"share-{track.Id:N}.mp3";
            File.WriteAllBytes(Path.Combine(host.TemporaryRoot, "library", storageKey), AudioBytes);
            host.Db.Insertable(new MediaAsset
            {
                TrackId = track.Id, StorageKey = storageKey, Container = "mp3", Codec = "mp3",
                ContentHash = Guid.NewGuid().ToString("N"), IsPublished = true, IsPrimary = true
            }).ExecuteCommand();
        }
        return track;
    }

    private void Link(UserPlaylist playlist, Track track, int sortOrder) => host.Db.Insertable(new UserPlaylistTrack
    {
        PlaylistId = playlist.Id, TrackId = track.Id, SortOrder = sortOrder
    }).ExecuteCommand();

    private UserPlaylistPendingTrack Pending(UserPlaylist playlist, int sortOrder, string status = "no_source")
    {
        var row = new UserPlaylistPendingTrack
        {
            PlaylistId = playlist.Id, Title = "Missing " + Guid.NewGuid().ToString("N"), ArtistsJson = "[\"Share Artist\"]",
            DurationMs = 180_000, SortOrder = sortOrder, SourcePlatform = "netease", SourceTrackId = Guid.NewGuid().ToString("N"),
            SourceUrl = "https://music.163.com/song?id=" + Guid.NewGuid().ToString("N"), CoverUrl = "https://cover.test/cover.jpg", Status = status
        };
        host.Db.Insertable(row).ExecuteCommand();
        return row;
    }

    private async Task<PlaylistShareDto> ShareAsync(UserPlaylist playlist, ApiSession session)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/api/v1/me/playlists/{playlist.Id}/share", session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = ApiResponseTestExtensions.ParseApiData(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "playlistId", "sharePath", "shareToken" }, json.RootElement.EnumerateObject().Select(item => item.Name).Order());
        return Assert.IsType<PlaylistShareDto>(await response.Content.ReadApiDataAsync<PlaylistShareDto>());
    }

    private async Task<T> PostAsync<T>(string operation, object body, ApiSession session, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var response = await SendAsync(HttpMethod.Post, Imports + operation, session, body);
        Assert.True(response.StatusCode == status, $"{operation}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return Assert.IsType<T>(await response.Content.ReadApiDataAsync<T>());
    }

    private async Task<T> GetAsync<T>(string path, ApiSession session)
    {
        using var response = await SendAsync(HttpMethod.Get, path, session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadApiDataAsync<T>());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, ApiSession? session, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (session is not null) request.As(session);
        return await host.Client.SendAsync(request);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
