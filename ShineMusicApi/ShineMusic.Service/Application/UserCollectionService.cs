using ShineMusic.Model.Contracts;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Service.PlaylistImport;

namespace ShineMusic.Service.Application;

/// <summary>本人收藏与歌单用例；身份由入口提供，资源查询始终按该用户约束。</summary>
public sealed class UserCollectionService(
    IUserCollectionStore collections,
    IPlaylistStore playlists,
    IArtworkVisibilityStore artwork,
    PlaylistImportService importService)
{
    public async Task<PageResult<TrackDto>> GetFavoritesAsync(Guid userId, int page, int pageSize, CancellationToken cancellationToken)
    {
        var result = await collections.GetFavoritesAsync(userId, page, pageSize, cancellationToken);
        return new PageResult<TrackDto>(result.Items.Select(TrackDtoMapper.ToDto).ToArray(), result.Page, result.PageSize, result.Total);
    }

    public Task<bool> AddFavoriteAsync(Guid userId, Guid trackId, CancellationToken cancellationToken) =>
        collections.AddFavoriteAsync(userId, trackId, cancellationToken);

    public Task RemoveFavoriteAsync(Guid userId, Guid trackId, CancellationToken cancellationToken) =>
        collections.RemoveFavoriteAsync(userId, trackId, cancellationToken);

    public async Task<PageResult<PlaylistSummaryDto>> GetPlaylistsAsync(Guid userId, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        var result = await collections.GetPlaylistsAsync(userId, page, pageSize, cancellationToken);
        return new PageResult<PlaylistSummaryDto>(result.Items.Select(item => Summary(item.Playlist, item.TrackCount,
            item.FirstTrackArtworkId)).ToArray(), result.Page, result.PageSize, result.Total);
    }

    public async Task<CollectionResult<PlaylistSummaryDto>> CreatePlaylistAsync(Guid userId, CreatePlaylistRequest request,
        CancellationToken cancellationToken)
    {
        var error = Validate(request.Name, request.Description, true);
        if (error is not null) return new CollectionResult<PlaylistSummaryDto>(default, false, error);
        if (request.ArtworkId.HasValue && await artwork.GetPublicAsync(request.ArtworkId.Value, cancellationToken) is null)
            return new CollectionResult<PlaylistSummaryDto>(default, false, null);
        var now = DateTime.UtcNow;
        var playlist = new UserPlaylist
        {
            UserId = userId,
            Name = request.Name!.Trim(),
            Description = PlaylistValidation.NormalizeOptional(request.Description),
            ArtworkId = request.ArtworkId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        await collections.CreatePlaylistAsync(playlist, cancellationToken);
        return new CollectionResult<PlaylistSummaryDto>(Summary(playlist, 0, null), true, null);
    }

    public async Task<PlaylistDetailDto?> GetPlaylistAsync(Guid userId, Guid playlistId, CancellationToken cancellationToken)
    {
        var playlist = await playlists.GetAsync(playlistId, userId, cancellationToken);
        if (playlist is null) return null;
        // This side effect belongs only to the user's detail use case; shared reads and admin reads never settle.
        await importService.ResolvePendingAsync(playlistId, cancellationToken);
        var content = await playlists.ReadContentAsync(playlistId, false, cancellationToken);
        var tracks = content.Tracks.Select(TrackDtoMapper.ToDto).ToArray();
        return new PlaylistDetailDto(playlist.Id, playlist.Name, playlist.Description, tracks, AsUtc(playlist.UpdatedAtUtc),
            playlist.ArtworkId.HasValue ? ArtworkUrl(playlist.ArtworkId) : tracks.FirstOrDefault()?.ArtworkUrl,
            content.PendingTracks.Count == 0 ? null : content.PendingTracks);
    }

    public async Task<CollectionResult<bool>> UpdatePlaylistAsync(Guid userId, Guid playlistId, UpdatePlaylistRequest request,
        CancellationToken cancellationToken)
    {
        var error = Validate(request.Name, request.Description, false);
        if (error is not null) return new CollectionResult<bool>(false, false, error);
        if (request.ArtworkId.HasValue && request.ClearArtwork)
            return new CollectionResult<bool>(false, false, new CollectionValidationError("artworkId", "Specify either artworkId or clearArtwork, not both."));
        if (request.ArtworkId.HasValue && await artwork.GetPublicAsync(request.ArtworkId.Value, cancellationToken) is null)
            return new CollectionResult<bool>(false, false, null);
        return await playlists.UpdateAsync(playlistId, userId, request.Name, request.Description, request.ArtworkId,
            request.ClearArtwork, true, null, cancellationToken)
            ? new CollectionResult<bool>(true, true, null) : new CollectionResult<bool>(false, false, null);
    }

    public Task<bool> DeletePlaylistAsync(Guid userId, Guid playlistId, CancellationToken cancellationToken) =>
        playlists.DeleteAsync(playlistId, userId, null, cancellationToken);

    public Task<bool> AddTrackAsync(Guid userId, Guid playlistId, Guid trackId, CancellationToken cancellationToken) =>
        collections.AddTrackAsync(userId, playlistId, trackId, cancellationToken);

    public Task<bool> RemoveTrackAsync(Guid userId, Guid playlistId, Guid trackId, CancellationToken cancellationToken) =>
        playlists.RemoveEntryAsync(playlistId, userId, trackId, false, null, cancellationToken);

    public Task<bool> RemovePendingTrackAsync(Guid userId, Guid playlistId, Guid pendingId, CancellationToken cancellationToken) =>
        playlists.RemoveEntryAsync(playlistId, userId, pendingId, true, null, cancellationToken);

    private static CollectionValidationError? Validate(string? name, string? description, bool required)
    {
        if (!PlaylistValidation.IsValidName(name, required))
            return new CollectionValidationError("name", required
                ? "Playlist name is required and must be at most 100 characters."
                : "Playlist name must be between 1 and 100 characters.");
        return PlaylistValidation.IsValidDescription(description) ? null
            : new CollectionValidationError("description", "Description must be at most 500 characters.");
    }

    private static PlaylistSummaryDto Summary(UserPlaylist playlist, int count, Guid? fallbackArtwork) =>
        new(playlist.Id, playlist.Name, playlist.Description, count, AsUtc(playlist.UpdatedAtUtc),
            ArtworkUrl(playlist.ArtworkId ?? fallbackArtwork));

    private static string? ArtworkUrl(Guid? id) => id.HasValue ? $"/api/v1/artwork/{id.Value}" : null;
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>内部用例校验失败，接口层保持既有字段错误格式。</summary>
public sealed record CollectionValidationError(string Field, string Message);

/// <summary>内部业务结果，与 HTTP 状态码和传输无关。</summary>
public sealed record CollectionResult<T>(T? Value, bool Found, CollectionValidationError? Error);

