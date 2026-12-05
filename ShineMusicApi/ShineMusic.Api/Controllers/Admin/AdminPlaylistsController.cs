using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Model.Contracts;
using ShineMusic.Service.Application;

namespace ShineMusic.Api.Controllers;

/// <summary>管理员管理用户个人歌单；独立于仅限本人的 /me/playlists 接口，访问详情与写操作均记录审计。</summary>
[ApiController]
[Route("api/v1/admin/playlists")]
[Authorize(Roles = "admin")]
[Tags("Admin Playlists")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
public sealed class AdminPlaylistsController : ControllerBase
{
    /// <summary>分页检索用户歌单；支持歌单名称、用户昵称、用户名、邮箱，以及指定所属用户。</summary>
    [HttpGet(Name = "GetAdminPlaylists")]
    [ProducesResponseType(typeof(PageResult<AdminPlaylistSummaryDto>), StatusCodes.Status200OK)]
    public async Task<IResult> GetPlaylists(string? q, Guid? userId, int? page, int? pageSize,
        AdminPlaylistManagementService service, CancellationToken cancellationToken)
    {
        var pageNumber = page ?? 1;
        var size = pageSize ?? 20;
        if (pageNumber < 1)
            return ApiResults.ValidationError(HttpContext, "page", "page must be at least 1.");
        if (size is < 1 or > 1000)
            return ApiResults.ValidationError(HttpContext, "pageSize", "pageSize must be between 1 and 1000.");
        if ((long)(pageNumber - 1) * size > int.MaxValue)
            return ApiResults.ValidationError(HttpContext, "page", "page exceeds the supported range.");
        return Results.Ok(await service.GetPlaylistsAsync(q, userId, pageNumber, size, cancellationToken));
    }

    /// <summary>查看任意用户的个人歌单；读取不会触发导入结算或下载。</summary>
    [HttpGet("{playlistId:guid}", Name = "GetAdminPlaylist")]
    [ProducesResponseType(typeof(AdminPlaylistDetailDto), StatusCodes.Status200OK)]
    public async Task<IResult> GetPlaylist(Guid playlistId, AdminPlaylistManagementService service,
        CancellationToken cancellationToken)
    {
        var result = await service.GetPlaylistAsync(playlistId, HttpContext, cancellationToken);
        return result is null ? ApiResults.NotFound(HttpContext)
            : Results.Ok(new AdminPlaylistDetailDto(result.Playlist,
                result.Tracks.Select(CatalogController.ToDto).ToArray(), result.PendingTracks));
    }

    /// <summary>修改歌单名称和描述，不改变归属用户与可见范围。</summary>
    [HttpPatch("{playlistId:guid}", Name = "UpdateAdminPlaylist")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IResult> UpdatePlaylist(Guid playlistId, UpdateAdminPlaylistRequest request,
        AdminPlaylistManagementService service, CancellationToken cancellationToken)
    {
        if (request.Name is not null && (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100))
            return ApiResults.ValidationError(HttpContext, "name", "Playlist name must be between 1 and 100 characters.");
        if (request.Description?.Length > 500)
            return ApiResults.ValidationError(HttpContext, "description", "Description must be at most 500 characters.");
        return await service.UpdatePlaylistAsync(playlistId, request, HttpContext, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    /// <summary>删除歌单及已入库、待补齐关联，不删除曲目本身或共享下载任务。</summary>
    [HttpDelete("{playlistId:guid}", Name = "DeleteAdminPlaylist")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IResult> DeletePlaylist(Guid playlistId, AdminPlaylistManagementService service,
        CancellationToken cancellationToken) =>
        await service.DeletePlaylistAsync(playlistId, HttpContext, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);

    /// <summary>将已入库曲目移出歌单，不删除曲目本身。</summary>
    [HttpDelete("{playlistId:guid}/tracks/{trackId:guid}", Name = "RemoveAdminPlaylistTrack")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IResult> RemoveTrack(Guid playlistId, Guid trackId,
        AdminPlaylistManagementService service, CancellationToken cancellationToken) =>
        await service.RemoveTrackAsync(playlistId, trackId, HttpContext, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);

    /// <summary>将待补齐条目移出歌单，不取消共享下载任务。</summary>
    [HttpDelete("{playlistId:guid}/pending/{pendingId:guid}", Name = "RemoveAdminPlaylistPendingTrack")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IResult> RemovePendingTrack(Guid playlistId, Guid pendingId,
        AdminPlaylistManagementService service, CancellationToken cancellationToken) =>
        await service.RemovePendingTrackAsync(playlistId, pendingId, HttpContext, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
}
