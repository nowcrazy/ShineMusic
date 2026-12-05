using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using SqlSugar;

namespace ShineMusic.Service.Application;

/// <summary>用户个人歌单的管理员查询与管理用例；所有改动与操作审计使用同一事务。</summary>
public sealed class AdminPlaylistManagementService(ISqlSugarClient db)
{
    /// <summary>分页检索用户歌单；支持歌单名称、用户昵称、用户名、邮箱，以及指定所属用户。</summary>
    public async Task<PageResult<AdminPlaylistSummaryDto>> GetPlaylistsAsync(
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

    /// <summary>查看任意用户的个人歌单，保留曲目原始顺序；读取不会触发导入结算或下载。</summary>
    public async Task<AdminPlaylistReadResult?> GetPlaylistAsync(Guid playlistId, HttpContext context, CancellationToken cancellationToken)
    {
        var playlist = await db.Queryable<UserPlaylist>()
            .FirstAsync(item => item.Id == playlistId, cancellationToken);
        if (playlist is null)
            return null;

        var links = await db.Queryable<UserPlaylistTrack>().Where(link => link.PlaylistId == playlistId)
            .OrderBy(link => link.SortOrder).OrderBy(link => link.AddedAtUtc).OrderBy(link => link.TrackId)
            .ToListAsync(cancellationToken);
        var trackIds = links.Select(link => link.TrackId).ToList();
        var tracks = trackIds.Count == 0 ? [] : await CatalogQueries.PublishedTracks(db)
            .Where(track => trackIds.Contains(track.Id)).ToListAsync(cancellationToken);
        await CatalogQueries.HydrateTracksAsync(db, tracks, cancellationToken);
        var trackMap = tracks.ToDictionary(track => track.Id);
        var orderedTracks = links.Where(link => trackMap.ContainsKey(link.TrackId))
            .Select(link => trackMap[link.TrackId]).ToArray();
        var pending = await db.Queryable<UserPlaylistPendingTrack>()
            .Where(item => item.PlaylistId == playlistId).OrderBy(item => item.SortOrder).OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var summary = (await LoadSummariesAsync(db, [playlist], cancellationToken))[0];
        AdminAudit.Add(context, db, "playlist.viewed", "playlist", playlistId, new { playlist.UserId });
        return new AdminPlaylistReadResult(summary, orderedTracks,
            pending.Select(item => new PlaylistPendingTrackDto(item.Id, item.Title,
                DeserializeArtists(item.ArtistsJson), item.AlbumTitle, item.DurationMs,
                item.CoverUrl, item.SortOrder, item.Status)).ToArray());
    }

    /// <summary>修改歌单名称和描述，不改变归属用户与可见范围。</summary>
    public async Task<bool> UpdatePlaylistAsync(Guid playlistId, UpdateAdminPlaylistRequest request,
        HttpContext context, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            // Serialize partial metadata edits before reading omitted fields, preserving concurrent changes.
            if (!await LockPlaylistAsync(db, playlistId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            var playlist = await db.Queryable<UserPlaylist>()
                .FirstAsync(item => item.Id == playlistId, cancellationToken);
            if (playlist is null)
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            if (request.Name is not null)
                playlist.Name = request.Name.Trim();
            if (request.Description is not null)
                playlist.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            playlist.UpdatedAtUtc = DateTime.UtcNow;
            var changed = await db.Updateable(playlist)
                .UpdateColumns(item => new { item.Name, item.Description, item.UpdatedAtUtc })
                .ExecuteCommandAsync(cancellationToken);
            if (changed == 0)
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            AdminAudit.Add(context, db, "playlist.updated", "playlist", playlistId, new { playlist.UserId, playlist.Name });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return true;
    }

    /// <summary>删除歌单及其已入库、待补齐关联，不删除曲目本身或共享下载任务。</summary>
    public async Task<bool> DeletePlaylistAsync(Guid playlistId, HttpContext context, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            // Match settlement's parent-before-child lock order so a late promotion cannot recreate links.
            if (!await LockPlaylistAsync(db, playlistId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            await db.Deleteable<UserPlaylistPendingTrack>().Where(item => item.PlaylistId == playlistId)
                .ExecuteCommandAsync(cancellationToken);
            await db.Deleteable<UserPlaylistTrack>().Where(item => item.PlaylistId == playlistId)
                .ExecuteCommandAsync(cancellationToken);
            await db.Deleteable<UserPlaylist>().Where(item => item.Id == playlistId).ExecuteCommandAsync(cancellationToken);
            AdminAudit.Add(context, db, "playlist.deleted", "playlist", playlistId);
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return true;
    }

    /// <summary>将已入库曲目移出歌单，不删除曲目本身。</summary>
    public Task<bool> RemoveTrackAsync(Guid playlistId, Guid trackId, HttpContext context, CancellationToken cancellationToken) =>
        RemoveEntryAsync(playlistId, trackId, false, context, cancellationToken);

    /// <summary>将待补齐条目移出歌单，不取消可能被其他歌单引用的共享下载任务。</summary>
    public Task<bool> RemovePendingTrackAsync(Guid playlistId, Guid pendingId, HttpContext context, CancellationToken cancellationToken) =>
        RemoveEntryAsync(playlistId, pendingId, true, context, cancellationToken);

    private async Task<bool> RemoveEntryAsync(Guid playlistId, Guid entryId, bool pending,
        HttpContext context, CancellationToken cancellationToken)
    {
        await db.Ado.BeginTranAsync();
        try
        {
            if (!await LockPlaylistAsync(db, playlistId, cancellationToken))
            {
                await db.Ado.CommitTranAsync();
                return false;
            }
            if (pending)
                await db.Deleteable<UserPlaylistPendingTrack>()
                    .Where(item => item.PlaylistId == playlistId && item.Id == entryId).ExecuteCommandAsync(cancellationToken);
            else
                await db.Deleteable<UserPlaylistTrack>()
                    .Where(item => item.PlaylistId == playlistId && item.TrackId == entryId).ExecuteCommandAsync(cancellationToken);
            var now = DateTime.UtcNow;
            await db.Updateable<UserPlaylist>().SetColumns(item => item.UpdatedAtUtc == now)
                .Where(item => item.Id == playlistId).ExecuteCommandAsync(cancellationToken);
            AdminAudit.Add(context, db, pending ? "playlist.pending_removed" : "playlist.track_removed",
                "playlist", playlistId, new { entryId });
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
        return true;
    }

    private static async Task<bool> LockPlaylistAsync(ISqlSugarClient db, Guid playlistId, CancellationToken cancellationToken) =>
        await db.Updateable<UserPlaylist>().SetColumns(item => item.UpdatedAtUtc == item.UpdatedAtUtc)
            .Where(item => item.Id == playlistId).ExecuteCommandAsync(cancellationToken) > 0;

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

/// <summary>管理员歌单读取结果；接口层负责将已水合曲目转换为公共曲目契约。</summary>
public sealed record AdminPlaylistReadResult(
    AdminPlaylistSummaryDto Playlist,
    IReadOnlyList<Track> Tracks,
    IReadOnlyList<PlaylistPendingTrackDto> PendingTracks);
