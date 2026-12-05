using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;

namespace ShineMusic.Model.Ports;

/// <summary>用户收藏与歌单创建、列表、加曲的持久化能力；共享歌单操作由 IPlaylistStore 提供。</summary>
public interface IUserCollectionStore
{
    Task<PageResult<Track>> GetFavoritesAsync(Guid userId, int page, int pageSize, CancellationToken cancellationToken);
    Task<bool> AddFavoriteAsync(Guid userId, Guid trackId, CancellationToken cancellationToken);
    Task RemoveFavoriteAsync(Guid userId, Guid trackId, CancellationToken cancellationToken);
    Task<PageResult<UserPlaylistSummary>> GetPlaylistsAsync(Guid userId, int page, int pageSize, CancellationToken cancellationToken);
    Task CreatePlaylistAsync(UserPlaylist playlist, CancellationToken cancellationToken);
    Task<bool> AddTrackAsync(Guid userId, Guid playlistId, Guid trackId, CancellationToken cancellationToken);
}

/// <summary>批量查询得到的用户歌单摘要，封面为首首已发布曲目的封面（可为空）。</summary>
public sealed record UserPlaylistSummary(UserPlaylist Playlist, int TrackCount, Guid? FirstTrackArtworkId);
