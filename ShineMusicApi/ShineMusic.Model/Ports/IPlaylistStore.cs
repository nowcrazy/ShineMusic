using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;

namespace ShineMusic.Model.Ports;

/// <summary>歌单持久化能力。ownerId 非空时必须限制资源所有者；仅已授权管理用例可传空。</summary>
public interface IPlaylistStore
{
    Task<PageResult<AdminPlaylistSummaryDto>> SearchAdminAsync(string? q, Guid? userId, int pageNumber, int size, CancellationToken cancellationToken);
    Task<AdminPlaylistReadResult?> ReadAdminAsync(Guid playlistId, AdminAuditContext audit, CancellationToken cancellationToken);
    Task<UserPlaylist?> GetAsync(Guid playlistId, Guid? ownerId, CancellationToken cancellationToken);
    Task<PlaylistContent> ReadContentAsync(Guid playlistId, bool stablePendingOrder, CancellationToken cancellationToken);
    Task<bool> UpdateAsync(Guid playlistId, Guid? ownerId, string? name, string? description, Guid? artworkId,
        bool clearArtwork, bool updateArtwork, AdminAuditContext? audit, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(Guid playlistId, Guid? ownerId, AdminAuditContext? audit, CancellationToken cancellationToken);
    Task<bool> RemoveEntryAsync(Guid playlistId, Guid? ownerId, Guid entryId, bool pending, AdminAuditContext? audit, CancellationToken cancellationToken);
}

/// <summary>已按关联顺序水合的曲目及待补齐记录，不触发导入结算。</summary>
public sealed record PlaylistContent(IReadOnlyList<Track> Tracks, IReadOnlyList<PlaylistPendingTrackDto> PendingTracks);

/// <summary>管理详情读取结果；接口层使用公共映射器输出曲目契约。</summary>
public sealed record AdminPlaylistReadResult(AdminPlaylistSummaryDto Playlist, IReadOnlyList<Track> Tracks, IReadOnlyList<PlaylistPendingTrackDto> PendingTracks);
