using ShineMusic.Model.Entities;

namespace ShineMusic.Model.Ports;

/// <summary>分享入口与复制持久化；分享读取按随机标识授权，不放宽原歌单的所有者约束。</summary>
public interface IPlaylistShareStore
{
    Task<UserPlaylist?> EnsureShareAsync(Guid playlistId, Guid ownerId, string candidateToken, CancellationToken cancellationToken);
    Task<PlaylistShareContent?> ReadAsync(string token, CancellationToken cancellationToken);
    Task CreateCopyAsync(UserPlaylist playlist, IReadOnlyList<UserPlaylistTrack> tracks,
        IReadOnlyList<UserPlaylistPendingTrack> pending, CancellationToken cancellationToken);
    Task EnqueueAsync(IReadOnlyList<PlaylistDownloadQueueItem> items, CancellationToken cancellationToken);
}

/// <summary>仅含已发布且可播放的关联曲目，保留原始排序位置。</summary>
public sealed record PlaylistShareTrack(Track Track, int SortOrder);

/// <summary>分享当前内容及原始待补齐来源；读取不得触发结算或下载。</summary>
public sealed record PlaylistShareContent(UserPlaylist Playlist, IReadOnlyList<PlaylistShareTrack> Tracks,
    IReadOnlyList<UserPlaylistPendingTrack> PendingTracks);
