using ShineMusic.Model.Contracts;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Ports;

namespace ShineMusic.Service.Application;

/// <summary>管理歌单用例；查询不触发用户导入结算，写操作与审计原子提交。</summary>
public sealed class AdminPlaylistManagementService(IPlaylistStore store)
{
    public Task<PageResult<AdminPlaylistSummaryDto>> GetPlaylistsAsync(string? q, Guid? userId,
        int pageNumber, int size, CancellationToken cancellationToken) =>
        store.SearchAdminAsync(q, userId, pageNumber, size, cancellationToken);

    public Task<AdminPlaylistReadResult?> GetPlaylistAsync(Guid playlistId, AdminAuditContext context,
        CancellationToken cancellationToken) => store.ReadAdminAsync(playlistId, context, cancellationToken);

    public async Task<CollectionResult<bool>> UpdatePlaylistAsync(Guid playlistId, UpdateAdminPlaylistRequest request,
        AdminAuditContext context, CancellationToken cancellationToken)
    {
        if (!PlaylistValidation.IsValidName(request.Name, false))
            return new CollectionResult<bool>(false, false,
                new CollectionValidationError("name", "Playlist name must be between 1 and 100 characters."));
        if (!PlaylistValidation.IsValidDescription(request.Description))
            return new CollectionResult<bool>(false, false,
                new CollectionValidationError("description", "Description must be at most 500 characters."));
        var found = await store.UpdateAsync(playlistId, null, request.Name, request.Description, null, false, false, context, cancellationToken);
        return new CollectionResult<bool>(found, found, null);
    }

    public Task<bool> DeletePlaylistAsync(Guid playlistId, AdminAuditContext context, CancellationToken cancellationToken) =>
        store.DeleteAsync(playlistId, null, context, cancellationToken);

    public Task<bool> RemoveTrackAsync(Guid playlistId, Guid trackId, AdminAuditContext context, CancellationToken cancellationToken) =>
        store.RemoveEntryAsync(playlistId, null, trackId, false, context, cancellationToken);

    public Task<bool> RemovePendingTrackAsync(Guid playlistId, Guid pendingId, AdminAuditContext context, CancellationToken cancellationToken) =>
        store.RemoveEntryAsync(playlistId, null, pendingId, true, context, cancellationToken);
}
