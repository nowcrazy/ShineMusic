using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using SqlSugar;

namespace ShineMusic.Repository.Persistence;

/// <summary>共享歌单查询与原子写入；管理审计和业务变更使用同一个数据库事务。</summary>
public sealed class SqlSugarPlaylistStore(ISqlSugarClient db) : IPlaylistStore
{
    public Task<UserPlaylist?> GetAsync(Guid playlistId, Guid? ownerId, CancellationToken cancellationToken)
    {
        var query = db.Queryable<UserPlaylist>().Where(item => item.Id == playlistId);
        if (ownerId.HasValue)
            query = query.Where(item => item.UserId == ownerId.Value);
        return FindAsync(query, cancellationToken);
    }

    private static async Task<UserPlaylist?> FindAsync(ISugarQueryable<UserPlaylist> query, CancellationToken cancellationToken) =>
        await query.FirstAsync(cancellationToken);

    public async Task<PlaylistContent> ReadContentAsync(Guid playlistId, bool stablePendingOrder, CancellationToken cancellationToken)
    {
        var links = await db.Queryable<UserPlaylistTrack>().Where(link => link.PlaylistId == playlistId)
            .OrderBy(link => link.SortOrder).OrderBy(link => link.AddedAtUtc).OrderBy(link => link.TrackId)
            .ToListAsync(cancellationToken);
        var ids = links.Select(link => link.TrackId).ToList();
        var tracks = ids.Count == 0 ? [] : await CatalogQueries.PublishedTracks(db)
            .Where(track => ids.Contains(track.Id)).ToListAsync(cancellationToken);
        await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
        var trackMap = tracks.ToDictionary(track => track.Id);
        var pendingQuery = db.Queryable<UserPlaylistPendingTrack>().Where(item => item.PlaylistId == playlistId)
            .OrderBy(item => item.SortOrder);
        if (stablePendingOrder)
            pendingQuery = pendingQuery.OrderBy(item => item.Id);
        var pending = await pendingQuery.ToListAsync(cancellationToken);
        return new PlaylistContent(links.Where(link => trackMap.ContainsKey(link.TrackId)).Select(link => trackMap[link.TrackId]).ToArray(),
            pending.Select(item => new PlaylistPendingTrackDto(item.Id, item.Title, DeserializeArtists(item.ArtistsJson),
                item.AlbumTitle, item.DurationMs, item.CoverUrl, item.SortOrder, item.Status)).ToArray());
    }

    public async Task<AdminPlaylistReadResult?> ReadAdminAsync(Guid playlistId, AdminAuditContext audit, CancellationToken cancellationToken)
    {
        var playlist = await GetAsync(playlistId, null, cancellationToken);
        if (playlist is null)
            return null;
        var content = await ReadContentAsync(playlistId, true, cancellationToken);
        var summary = (await LoadSummariesAsync(db, [playlist], cancellationToken))[0];
        AdminAuditWriter.Add(audit, db, "playlist.viewed", "playlist", playlistId, new { playlist.UserId });
        return new AdminPlaylistReadResult(summary, content.Tracks, content.PendingTracks);
    }

    public async Task<bool> UpdateAsync(Guid playlistId, Guid? ownerId, string? name, string? description,
        Guid? artworkId, bool clearArtwork, bool updateArtwork, AdminAuditContext? audit, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await LockAsync(playlistId, ownerId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            var playlist = await GetAsync(playlistId, ownerId, cancellationToken);
            if (playlist is null)
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            if (name is not null)
                playlist.Name = name.Trim();
            if (description is not null)
                playlist.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (updateArtwork)
            {
                if (artworkId.HasValue)
                    playlist.ArtworkId = artworkId;
                else if (clearArtwork)
                    playlist.ArtworkId = null;
            }
            playlist.UpdatedAtUtc = DateTime.UtcNow;
            var update = db.Updateable(playlist);
            var changed = updateArtwork
                ? await update.UpdateColumns(item => new { item.Name, item.Description, item.ArtworkId, item.UpdatedAtUtc }).ExecuteCommandAsync(cancellationToken)
                : await update.UpdateColumns(item => new { item.Name, item.Description, item.UpdatedAtUtc }).ExecuteCommandAsync(cancellationToken);
            if (changed == 0)
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            if (audit is not null)
                AdminAuditWriter.Add(audit, db, "playlist.updated", "playlist", playlistId, new { playlist.UserId, playlist.Name });
            await db.Ado.CommitTranAsync();
            return true;
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public async Task<bool> DeleteAsync(Guid playlistId, Guid? ownerId, AdminAuditContext? audit, CancellationToken cancellationToken)
    {
        // Keep unauthorized attempts read-only; the lock and final delete still constrain ownership against races.
        if (ownerId.HasValue && await GetAsync(playlistId, ownerId, cancellationToken) is null)
            return false;
        await db.Ado.BeginTranAsync();
        try
        {
            // Parent before children: pending settlement uses the same ordering.
            if (!await LockAsync(playlistId, ownerId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            // Preserve existing user deletion semantics; admin deletion additionally removes pending rows.
            if (!ownerId.HasValue)
                await db.Deleteable<UserPlaylistPendingTrack>().Where(item => item.PlaylistId == playlistId).ExecuteCommandAsync(cancellationToken);
            await db.Deleteable<UserPlaylistTrack>().Where(item => item.PlaylistId == playlistId).ExecuteCommandAsync(cancellationToken);
            var deletion = db.Deleteable<UserPlaylist>().Where(item => item.Id == playlistId);
            if (ownerId.HasValue)
                deletion = deletion.Where(item => item.UserId == ownerId.Value);
            await deletion.ExecuteCommandAsync(cancellationToken);
            if (audit is not null)
                AdminAuditWriter.Add(audit, db, "playlist.deleted", "playlist", playlistId);
            await db.Ado.CommitTranAsync();
            return true;
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public async Task<bool> RemoveEntryAsync(Guid playlistId, Guid? ownerId, Guid entryId, bool pending,
        AdminAuditContext? audit, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await LockAsync(playlistId, ownerId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            if (pending)
                await db.Deleteable<UserPlaylistPendingTrack>().Where(item => item.PlaylistId == playlistId && item.Id == entryId).ExecuteCommandAsync(cancellationToken);
            else
                await db.Deleteable<UserPlaylistTrack>().Where(item => item.PlaylistId == playlistId && item.TrackId == entryId).ExecuteCommandAsync(cancellationToken);
            // User pending removal historically does not move the playlist in the recent list.
            if (!pending || audit is not null)
            {
                var now = DateTime.UtcNow;
                await db.Updateable<UserPlaylist>().SetColumns(item => item.UpdatedAtUtc == now)
                    .Where(item => item.Id == playlistId).ExecuteCommandAsync(cancellationToken);
            }
            if (audit is not null)
                AdminAuditWriter.Add(audit, db, pending ? "playlist.pending_removed" : "playlist.track_removed", "playlist", playlistId, new { entryId });
            await db.Ado.CommitTranAsync();
            return true;
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    private async Task<bool> LockAsync(Guid playlistId, Guid? ownerId, CancellationToken cancellationToken)
    {
        var update = db.Updateable<UserPlaylist>().SetColumns(item => item.UpdatedAtUtc == item.UpdatedAtUtc)
            .Where(item => item.Id == playlistId);
        if (ownerId.HasValue)
            update = update.Where(item => item.UserId == ownerId.Value);
        return await update.ExecuteCommandAsync(cancellationToken) > 0;
    }

    public async Task<PageResult<AdminPlaylistSummaryDto>> SearchAdminAsync(
        string? q,
        Guid? userId,
        int pageNumber,
        int size,
        CancellationToken cancellationToken)
    {
        var query = db.Queryable<UserPlaylist>();
        if (userId.HasValue)
            query = query.Where(playlist => playlist.UserId == userId.Value);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(playlist => playlist.Name.Contains(term)
                || SqlFunc.Subqueryable<ApplicationUser>()
                    .Where(owner => owner.Id == playlist.UserId)
                    .Where(owner => owner.DisplayName.Contains(term)
                        || owner.UserName!.Contains(term) || owner.Email!.Contains(term))
                    .Any());
        }

        var total = await query.CountAsync(cancellationToken);
        var playlists = await query.OrderByDescending(playlist => playlist.UpdatedAtUtc)
            .OrderBy(playlist => playlist.Id)
            .Skip((pageNumber - 1) * size).Take(size).ToListAsync(cancellationToken);
        var summaries = await LoadSummariesAsync(db, playlists, cancellationToken);
        return new PageResult<AdminPlaylistSummaryDto>(summaries, pageNumber, size, total);
    }


    private static async Task<AdminPlaylistSummaryDto[]> LoadSummariesAsync(ISqlSugarClient db,
        IReadOnlyList<UserPlaylist> playlists, CancellationToken cancellationToken)
    {
        if (playlists.Count == 0)
            return [];
        var ids = playlists.Select(item => item.Id).ToList();
        var userIds = playlists.Select(item => item.UserId).Distinct().ToList();
        var owners = await db.Queryable<ApplicationUser>().Where(owner => userIds.Contains(owner.Id))
            .Select(owner => new { owner.Id, owner.DisplayName, owner.UserName, owner.Email })
            .ToListAsync(cancellationToken);
        var ownerMap = owners.ToDictionary(owner => owner.Id);
        var counts = await db.Queryable<UserPlaylistTrack>().Where(link => ids.Contains(link.PlaylistId))
            .Where(link => SqlFunc.Subqueryable<Track>()
                .Where(track => track.Id == link.TrackId && track.PublishedAt.HasValue).Any())
            .GroupBy(link => link.PlaylistId)
            .Select(link => new { link.PlaylistId, Count = SqlFunc.AggregateCount(link.PlaylistId) })
            .ToListAsync(cancellationToken);
        var countMap = counts.ToDictionary(item => item.PlaylistId, item => item.Count);
        var pendingCounts = await db.Queryable<UserPlaylistPendingTrack>().Where(item => ids.Contains(item.PlaylistId))
            .GroupBy(item => item.PlaylistId)
            .Select(item => new { item.PlaylistId, Count = SqlFunc.AggregateCount(item.PlaylistId) })
            .ToListAsync(cancellationToken);
        var pendingCountMap = pendingCounts.ToDictionary(item => item.PlaylistId, item => item.Count);
        return playlists.Select(playlist =>
        {
            var owner = ownerMap.GetValueOrDefault(playlist.UserId);
            return new AdminPlaylistSummaryDto(playlist.Id, playlist.Name, playlist.Description, playlist.UserId,
                owner?.DisplayName ?? "已删除用户", owner?.UserName, owner?.Email, countMap.GetValueOrDefault(playlist.Id),
                pendingCountMap.GetValueOrDefault(playlist.Id), AsUtc(playlist.CreatedAtUtc), AsUtc(playlist.UpdatedAtUtc),
                playlist.ArtworkId.HasValue ? $"/api/v1/artwork/{playlist.ArtworkId.Value}" : null);
        }).ToArray();
    }

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static IReadOnlyList<string> DeserializeArtists(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
