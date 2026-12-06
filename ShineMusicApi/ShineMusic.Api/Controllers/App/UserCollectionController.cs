using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Application;

namespace ShineMusic.Api.Controllers;

/// <summary>Manages the authenticated user's favorites and playlists.</summary>
[ApiController]
[Route("api/v1/me")]
[Authorize]
[FeatureGate(nameof(FeatureOptions.UserCollections))]
[Tags("My Library")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
public sealed class UserCollectionController(UserCollectionService service) : ControllerBase
{
    [HttpGet("favorites", Name = "GetMyFavorites")]
    public async Task<IResult> GetFavorites(int? page, int? pageSize, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        if (!TryGetPaging(page, pageSize, out var error, out var number, out var size)) return error!;
        return Results.Ok(await service.GetFavoritesAsync(userId, number, size, cancellationToken));
    }

    [HttpPut("favorites/{trackId:guid}", Name = "AddFavorite")]
    public async Task<IResult> AddFavorite(Guid trackId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        return await service.AddFavoriteAsync(userId, trackId, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    [HttpDelete("favorites/{trackId:guid}", Name = "RemoveFavorite")]
    public async Task<IResult> RemoveFavorite(Guid trackId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        await service.RemoveFavoriteAsync(userId, trackId, cancellationToken);
        return Results.NoContent();
    }

    [HttpGet("playlists", Name = "GetMyPlaylists")]
    public async Task<IResult> GetPlaylists(int? page, int? pageSize, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        if (!TryGetPaging(page, pageSize, out var error, out var number, out var size)) return error!;
        return Results.Ok(await service.GetPlaylistsAsync(userId, number, size, cancellationToken));
    }

    [HttpPost("playlists", Name = "CreatePlaylist")]
    public async Task<IResult> CreatePlaylist(CreatePlaylistRequest request, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        var result = await service.CreatePlaylistAsync(userId, request, cancellationToken);
        if (result.Error is { } error) return ApiResults.ValidationError(HttpContext, error.Field, error.Message);
        return result.Found ? Results.Created($"/api/v1/me/playlists/{result.Value!.Id}", result.Value)
            : ApiResults.NotFound(HttpContext);
    }

    [HttpGet("playlists/{playlistId:guid}", Name = "GetPlaylist")]
    public async Task<IResult> GetPlaylist(Guid playlistId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        var result = await service.GetPlaylistAsync(userId, playlistId, cancellationToken);
        return result is null ? ApiResults.NotFound(HttpContext) : Results.Ok(result);
    }

    /// <summary>为本人歌单生成稳定的系统内分享链接；重复请求返回同一个标识。</summary>
    [HttpPost("playlists/{playlistId:guid}/share", Name = "SharePlaylist")]
    [ProducesResponseType(typeof(PlaylistShareDto), StatusCodes.Status200OK)]
    public async Task<IResult> SharePlaylist(Guid playlistId, PlaylistShareService shareService, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        var result = await shareService.EnsureShareAsync(userId, playlistId, cancellationToken);
        return result is null ? ApiResults.NotFound(HttpContext) : Results.Ok(result);
    }

    /// <summary>删除歌单中的一条待补齐（pending）曲目。</summary>
    [HttpDelete("playlists/{playlistId:guid}/pending/{pendingId:guid}", Name = "RemovePlaylistPendingTrack")]
    public async Task<IResult> RemovePendingTrack(Guid playlistId, Guid pendingId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        return await service.RemovePendingTrackAsync(userId, playlistId, pendingId, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    [HttpPatch("playlists/{playlistId:guid}", Name = "UpdatePlaylist")]
    public async Task<IResult> UpdatePlaylist(UpdatePlaylistRequest request, Guid playlistId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        var result = await service.UpdatePlaylistAsync(userId, playlistId, request, cancellationToken);
        if (result.Error is { } error) return ApiResults.ValidationError(HttpContext, error.Field, error.Message);
        return result.Found ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    [HttpDelete("playlists/{playlistId:guid}", Name = "DeletePlaylist")]
    public async Task<IResult> DeletePlaylist(Guid playlistId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        return await service.DeletePlaylistAsync(userId, playlistId, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    [HttpPut("playlists/{playlistId:guid}/tracks/{trackId:guid}", Name = "AddPlaylistTrack")]
    public async Task<IResult> AddTrack(Guid playlistId, Guid trackId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        return await service.AddTrackAsync(userId, playlistId, trackId, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    [HttpDelete("playlists/{playlistId:guid}/tracks/{trackId:guid}", Name = "RemovePlaylistTrack")]
    public async Task<IResult> RemoveTrack(Guid playlistId, Guid trackId, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out var userId)) return Results.Unauthorized();
        return await service.RemoveTrackAsync(userId, playlistId, trackId, cancellationToken)
            ? Results.NoContent() : ApiResults.NotFound(HttpContext);
    }

    private bool TryGetPaging(int? page, int? pageSize, out IResult? error, out int pageNumber, out int size)
    {
        pageNumber = page ?? 1;
        size = pageSize ?? 20;
        error = null;
        if (pageNumber < 1)
            error = ApiResults.ValidationError(HttpContext, "page", "page must be at least 1.");
        else if (size < 1 || size > 1000)
            error = ApiResults.ValidationError(HttpContext, "pageSize", "pageSize must be between 1 and 1000.");
        return error is null;
    }
}
