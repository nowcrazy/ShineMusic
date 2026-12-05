using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using SqlSugar;

namespace ShineMusic.Repository.Persistence;

/// <summary>用户收藏与歌单持久化；并发加曲与删除均先锁父歌单。</summary>
public sealed class SqlSugarUserCollectionStore(ISqlSugarClient db) : IUserCollectionStore
{
    public async Task<PageResult<Track>> GetFavoritesAsync(Guid userId, int page, int pageSize, CancellationToken cancellationToken)
    {
        var query = db.Queryable<Favorite, Track>((favorite, track) => favorite.TrackId == track.Id)
            .Where((favorite, track) => favorite.UserId == userId && track.PublishedAt.HasValue);
        var total = await query.CountAsync(cancellationToken);
        var tracks = await query.OrderByDescending((favorite, track) => favorite.CreatedAtUtc)
            .Select((favorite, track) => track).ToOffsetPageAsync(page, pageSize);
        await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
        return new PageResult<Track>(tracks, page, pageSize, total);
    }

    public async Task<bool> AddFavoriteAsync(Guid userId, Guid trackId, CancellationToken cancellationToken)
    {
        if (!await CatalogQueries.PublishedTracks(db).AnyAsync(track => track.Id == trackId, cancellationToken))
            return false;
        // Target only the existing composite primary key. Other constraint/storage errors must propagate.
        await db.Ado.ExecuteCommandAsync("""
            INSERT INTO user_favorites (user_id, track_id, created_at_utc)
            VALUES (@userId, @trackId, @createdAtUtc)
            ON CONFLICT (user_id, track_id) DO NOTHING
            """, new { userId, trackId, createdAtUtc = DateTime.UtcNow }, cancellationToken);
        return true;
    }

    public async Task RemoveFavoriteAsync(Guid userId, Guid trackId, CancellationToken cancellationToken) =>
        await db.Deleteable<Favorite>().Where(favorite => favorite.UserId == userId && favorite.TrackId == trackId)
            .ExecuteCommandAsync(cancellationToken);

    public async Task<PageResult<UserPlaylistSummary>> GetPlaylistsAsync(Guid userId, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        var query = db.Queryable<UserPlaylist>().Where(playlist => playlist.UserId == userId);
        var total = await query.CountAsync(cancellationToken);
        var playlists = await query.OrderByDescending(playlist => playlist.UpdatedAtUtc).ToOffsetPageAsync(page, pageSize);
        var ids = playlists.Select(playlist => playlist.Id).ToList();
        var tracks = ids.Count == 0 ? [] : await db.Queryable<UserPlaylistTrack, Track, Album>((link, track, album) =>
                new JoinQueryInfos(JoinType.Inner, link.TrackId == track.Id, JoinType.Left, track.AlbumId == album.Id))
            .Where((link, track, album) => ids.Contains(link.PlaylistId) && track.PublishedAt.HasValue)
            .OrderBy((link, track, album) => link.SortOrder)
            .OrderBy((link, track, album) => link.AddedAtUtc)
            .OrderBy((link, track, album) => link.TrackId)
            .Select((link, track, album) => new { link.PlaylistId, ArtworkId = track.ArtworkId ?? album.ArtworkId })
            .ToListAsync(cancellationToken);
        var map = tracks.GroupBy(track => track.PlaylistId)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), ArtworkId: group.First().ArtworkId));
        var items = playlists.Select(playlist =>
        {
            var content = map.GetValueOrDefault(playlist.Id);
            return new UserPlaylistSummary(playlist, content.Count, content.ArtworkId);
        }).ToArray();
        return new PageResult<UserPlaylistSummary>(items, page, pageSize, total);
    }

    public async Task CreatePlaylistAsync(UserPlaylist playlist, CancellationToken cancellationToken) =>
        await db.Insertable(playlist).ExecuteCommandAsync(cancellationToken);

    public async Task<bool> AddTrackAsync(Guid userId, Guid playlistId, Guid trackId, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            // Serialize additions and use the same parent-before-child lock order as deletion/settlement.
            var locked = await db.Updateable<UserPlaylist>().SetColumns(item => item.UpdatedAtUtc == item.UpdatedAtUtc)
                .Where(item => item.Id == playlistId && item.UserId == userId).ExecuteCommandAsync(cancellationToken);
            if (locked == 0 || !await CatalogQueries.PublishedTracks(db).AnyAsync(track => track.Id == trackId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            if (!await db.Queryable<UserPlaylistTrack>().AnyAsync(link => link.PlaylistId == playlistId && link.TrackId == trackId, cancellationToken))
            {
                var last = await db.Queryable<UserPlaylistTrack>().Where(link => link.PlaylistId == playlistId)
                    .OrderByDescending(link => link.SortOrder).FirstAsync(cancellationToken);
                await db.Insertable(new UserPlaylistTrack
                {
                    PlaylistId = playlistId,
                    TrackId = trackId,
                    SortOrder = (last?.SortOrder ?? -1) + 1
                }).ExecuteCommandAsync(cancellationToken);
            }
            var now = DateTime.UtcNow;
            await db.Updateable<UserPlaylist>().SetColumns(item => item.UpdatedAtUtc == now)
                .Where(item => item.Id == playlistId && item.UserId == userId).ExecuteCommandAsync(cancellationToken);
            await db.Ado.CommitTranAsync();
            return true;
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }
}
