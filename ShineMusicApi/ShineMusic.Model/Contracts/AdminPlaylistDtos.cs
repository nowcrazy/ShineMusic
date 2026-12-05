namespace ShineMusic.Model.Contracts;

/// <summary>管理员歌单列表条目；用户个人歌单仍保持仅本人可见，管理员通过独立管理权限访问。</summary>
public sealed record AdminPlaylistSummaryDto(
    Guid Id,
    string Name,
    string? Description,
    Guid UserId,
    string OwnerDisplayName,
    string? OwnerUserName,
    string? OwnerEmail,
    int TrackCount,
    int PendingTrackCount,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    string? ArtworkUrl);

/// <summary>管理员查看用户歌单的基本信息、已入库曲目及待补齐条目。</summary>
public sealed record AdminPlaylistDetailDto(
    AdminPlaylistSummaryDto Playlist,
    IReadOnlyList<TrackDto> Tracks,
    IReadOnlyList<PlaylistPendingTrackDto> PendingTracks);

/// <summary>管理员修改用户歌单名称和描述；null 保留原值，空描述清除已有描述。</summary>
public sealed record UpdateAdminPlaylistRequest(string? Name, string? Description);
