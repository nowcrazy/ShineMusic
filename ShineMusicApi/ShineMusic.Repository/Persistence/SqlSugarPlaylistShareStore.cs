using System.Data;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using SqlSugar;

namespace ShineMusic.Repository.Persistence;

/// <summary>系统内歌单分享；读取只执行查询，复制与独立下载沿用现有待补齐表。</summary>
public sealed class SqlSugarPlaylistShareStore(ISqlSugarClient db) : IPlaylistShareStore
{
    public async Task<UserPlaylist?> EnsureShareAsync(Guid playlistId, Guid ownerId, string candidateToken,
        CancellationToken cancellationToken)
    {
        // Compare-and-set keeps concurrent requests idempotent. Never update ownership or timestamps.
        await db.Updateable<UserPlaylist>().SetColumns(item => item.ShareToken == candidateToken)
            .Where(item => item.Id == playlistId && item.UserId == ownerId && item.ShareToken == null)
            .ExecuteCommandAsync(cancellationToken);
        return await db.Queryable<UserPlaylist>()
            .FirstAsync(item => item.Id == playlistId && item.UserId == ownerId, cancellationToken);
    }

    public async Task<PlaylistShareContent?> ReadAsync(string token, CancellationToken cancellationToken)
    {
        // A coherent live snapshot without locking/updating the parent or settling pending rows.
        await db.Ado.BeginTranAsync(IsolationLevel.RepeatableRead);
        try
        {
            var playlist = await db.Queryable<UserPlaylist>().FirstAsync(item => item.ShareToken == token, cancellationToken);
            if (playlist is null)
            {
                await db.Ado.CommitTranAsync();
                return null;
            }
            var links = await db.Queryable<UserPlaylistTrack>().Where(link => link.PlaylistId == playlist.Id)
                .OrderBy(link => link.SortOrder).OrderBy(link => link.AddedAtUtc).OrderBy(link => link.TrackId)
                .ToListAsync(cancellationToken);
            var tracks = new List<Track>();
            foreach (var ids in links.Select(link => link.TrackId).Distinct().Chunk(400))
            {
                tracks.AddRange(await CatalogQueries.PublishedTracks(db)
                    .Where(track => ids.Contains(track.Id) && !track.IsRecycled)
                    .Where(track => SqlFunc.Subqueryable<MediaAsset>()
                        .Where(asset => asset.TrackId == track.Id && asset.IsPublished).Any())
                    .ToListAsync(cancellationToken));
            }
            await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
            var trackMap = tracks.ToDictionary(track => track.Id);
            var pending = await db.Queryable<UserPlaylistPendingTrack>().Where(item => item.PlaylistId == playlist.Id)
                .OrderBy(item => item.SortOrder).OrderBy(item => item.Id).ToListAsync(cancellationToken);
            await db.Ado.CommitTranAsync();
            return new PlaylistShareContent(playlist,
                links.Where(link => trackMap.ContainsKey(link.TrackId))
                    .Select(link => new PlaylistShareTrack(trackMap[link.TrackId], link.SortOrder)).ToArray(), pending);
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public async Task CreateCopyAsync(UserPlaylist playlist, IReadOnlyList<UserPlaylistTrack> tracks,
        IReadOnlyList<UserPlaylistPendingTrack> pending, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            await db.Insertable(playlist).ExecuteCommandAsync(cancellationToken);
            await InsertRowsAsync(tracks, cancellationToken);
            await InsertRowsAsync(pending, cancellationToken);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public async Task EnqueueAsync(IReadOnlyList<PlaylistDownloadQueueItem> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return;
        await db.Ado.BeginTranAsync();
        try
        {
            await InsertRowsAsync(items, cancellationToken);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    private async Task InsertRowsAsync<T>(IEnumerable<T> rows, CancellationToken cancellationToken) where T : class, new()
    {
        foreach (var batch in rows.Chunk(50))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await db.Insertable(batch).ExecuteCommandAsync(cancellationToken);
        }
    }
}
