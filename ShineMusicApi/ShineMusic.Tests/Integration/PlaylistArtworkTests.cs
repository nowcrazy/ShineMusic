using System.Net;
using System.Net.Http.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class PlaylistArtworkTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task List_and_detail_use_the_first_published_tracks_cover_with_custom_artwork_taking_priority()
    {
        var owner = await OwnerAsync();
        var album = new Album { Title = "Album artwork", ArtworkId = Artwork().Id };
        host.Db.Insertable(album).ExecuteCommand();
        var first = Track(artworkId: Artwork().Id);
        var later = Track(artworkId: Artwork().Id);
        var unpublished = Track(artworkId: Artwork().Id, published: false);
        var albumTrack = Track(albumId: album.Id);
        var directAndAlbum = Track(artworkId: Artwork().Id, albumId: album.Id);
        var withoutCover = Track();

        var automatic = Playlist(owner.User.Id, "Automatic cover");
        Link(automatic, later, 8);
        Link(automatic, unpublished, 0);
        Link(automatic, first, 3);
        var fromAlbum = Playlist(owner.User.Id, "Album fallback");
        Link(fromAlbum, albumTrack, 0);
        var directBeforeAlbum = Playlist(owner.User.Id, "Track before album");
        Link(directBeforeAlbum, directAndAlbum, 0);
        var custom = Playlist(owner.User.Id, "Custom cover", Artwork().Id);
        Link(custom, first, 0);
        var missingCover = Playlist(owner.User.Id, "First song has no cover");
        Link(missingCover, withoutCover, 0);
        Link(missingCover, later, 1);
        var empty = Playlist(owner.User.Id, "Empty playlist");
        var hiddenOnly = Playlist(owner.User.Id, "No published tracks");
        Link(hiddenOnly, unpublished, 0);
        var otherOwner = Playlist(Guid.NewGuid(), "Another user's playlist", Artwork().Id);
        Link(otherOwner, first, 0);

        var expected = new[]
        {
            (Playlist: automatic, ArtworkId: first.ArtworkId, Count: 2),
            (Playlist: fromAlbum, ArtworkId: album.ArtworkId, Count: 1),
            (Playlist: directBeforeAlbum, ArtworkId: directAndAlbum.ArtworkId, Count: 1),
            (Playlist: custom, ArtworkId: custom.ArtworkId, Count: 1),
            (Playlist: missingCover, ArtworkId: (Guid?)null, Count: 2),
            (Playlist: empty, ArtworkId: (Guid?)null, Count: 0),
            (Playlist: hiddenOnly, ArtworkId: (Guid?)null, Count: 0)
        };
        var listed = await ListAsync(owner.Session);
        Assert.Equal(expected.Length, listed.Total);
        Assert.DoesNotContain(listed.Items, item => item.Id == otherOwner.Id);
        foreach (var item in expected)
        {
            var summary = Assert.Single(listed.Items, candidate => candidate.Id == item.Playlist.Id);
            Assert.Equal(Url(item.ArtworkId), summary.ArtworkUrl);
            Assert.Equal(item.Count, summary.TrackCount);
            var detail = await DetailAsync(owner.Session, item.Playlist.Id);
            Assert.Equal(summary.ArtworkUrl, detail.ArtworkUrl);
            Assert.Equal(item.Count, detail.Tracks.Count);
        }
        var automaticDetail = await DetailAsync(owner.Session, automatic.Id);
        Assert.Equal(new[] { first.Id, later.Id }, automaticDetail.Tracks.Select(track => track.Id));
        Assert.Null(host.Db.Queryable<UserPlaylist>().Single(item => item.Id == automatic.Id).ArtworkId);
    }

    [Fact]
    public async Task Equal_sort_positions_use_added_time_then_track_id_for_both_cover_and_track_order()
    {
        var owner = await OwnerAsync();
        var playlist = Playlist(owner.User.Id, "Tied positions");
        var tracks = new[] { Track(Artwork().Id), Track(Artwork().Id), Track(Artwork().Id) }
            .OrderBy(track => track.Id).ToArray();
        var added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Insert in reverse order so neither database/insertion order nor GUID alone can select the cover.
        Link(playlist, tracks[2], 2, added);
        Link(playlist, tracks[1], 2, added);
        Link(playlist, tracks[0], 2, added.AddMinutes(1));

        var summary = Assert.Single((await ListAsync(owner.Session)).Items);
        var detail = await DetailAsync(owner.Session, playlist.Id);
        Assert.Equal(Url(tracks[1].ArtworkId), summary.ArtworkUrl);
        Assert.Equal(summary.ArtworkUrl, detail.ArtworkUrl);
        Assert.Equal(new[] { tracks[1].Id, tracks[2].Id, tracks[0].Id }, detail.Tracks.Select(track => track.Id));
    }

    [Fact]
    public async Task Removing_the_first_song_updates_the_default_cover_and_removing_the_last_song_clears_it()
    {
        var owner = await OwnerAsync();
        var playlist = Playlist(owner.User.Id, "Changing first song");
        var first = Track(Artwork().Id);
        var second = Track(Artwork().Id);
        Link(playlist, first, 0);
        Link(playlist, second, 1);
        Assert.Equal(Url(first.ArtworkId), (await DetailAsync(owner.Session, playlist.Id)).ArtworkUrl);

        foreach (var (removed, expected) in new[] { (first, second.ArtworkId), (second, (Guid?)null) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete,
                $"/api/v1/me/playlists/{playlist.Id}/tracks/{removed.Id}");
            request.As(owner.Session);
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(Url(expected), Assert.Single((await ListAsync(owner.Session)).Items).ArtworkUrl);
            Assert.Equal(Url(expected), (await DetailAsync(owner.Session, playlist.Id)).ArtworkUrl);
        }
        Assert.Null(host.Db.Queryable<UserPlaylist>().Single(item => item.Id == playlist.Id).ArtworkId);
    }

    private Task<(ApplicationUser User, ApiSession Session)> OwnerAsync() =>
        host.CreateUserAsync($"playlist-artwork-{Guid.NewGuid():N}@example.test", "Playlist-Artwork-Password-123!");

    private UserPlaylist Playlist(Guid userId, string name, Guid? artworkId = null)
    {
        var playlist = new UserPlaylist { UserId = userId, Name = name, ArtworkId = artworkId };
        host.Db.Insertable(playlist).ExecuteCommand();
        return playlist;
    }

    private Track Track(Guid? artworkId = null, Guid? albumId = null, bool published = true)
    {
        var track = new Track
        {
            Title = "Playlist artwork song", ArtworkId = artworkId, AlbumId = albumId,
            PublishedAt = published ? DateTimeOffset.UtcNow : null
        };
        host.Db.Insertable(track).ExecuteCommand();
        return track;
    }

    private Artwork Artwork()
    {
        var artwork = new Artwork { StorageKey = $"artwork/{Guid.NewGuid():N}.jpg", ContentType = "image/jpeg" };
        host.Db.Insertable(artwork).ExecuteCommand();
        return artwork;
    }

    private void Link(UserPlaylist playlist, Track track, int sortOrder, DateTime? added = null) =>
        host.Db.Insertable(new UserPlaylistTrack
        {
            PlaylistId = playlist.Id, TrackId = track.Id, SortOrder = sortOrder,
            AddedAtUtc = added ?? DateTime.UtcNow
        }).ExecuteCommand();

    private Task<PageResult<PlaylistSummaryDto>> ListAsync(ApiSession session) =>
        GetAsync<PageResult<PlaylistSummaryDto>>(session, "/api/v1/me/playlists?pageSize=100");

    private Task<PlaylistDetailDto> DetailAsync(ApiSession session, Guid playlistId) =>
        GetAsync<PlaylistDetailDto>(session, $"/api/v1/me/playlists/{playlistId}");

    private async Task<T> GetAsync<T>(ApiSession session, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.As(session);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>());
    }

    private static string? Url(Guid? artworkId) => artworkId.HasValue ? $"/api/v1/artwork/{artworkId.Value}" : null;
}
