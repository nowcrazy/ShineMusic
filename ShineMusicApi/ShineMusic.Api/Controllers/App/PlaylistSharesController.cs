using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Application;

namespace ShineMusic.Api.Controllers;

/// <summary>普通登录用户可读取分享歌单的最新公开内容；不授予原歌单的编辑权限。</summary>
[ApiController]
[Route("api/v1/playlist-shares")]
[Authorize]
[FeatureGate(nameof(FeatureOptions.UserCollections))]
[Tags("My Library")]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
public sealed class PlaylistSharesController(PlaylistShareService service) : ControllerBase
{
    [HttpGet("{token}", Name = "GetPlaylistShare")]
    [ProducesResponseType(typeof(PlaylistDetailDto), StatusCodes.Status200OK)]
    public async Task<IResult> Get(string token, CancellationToken cancellationToken)
    {
        if (!HttpContext.User.TryGetUserId(out _)) return Results.Unauthorized();
        var result = await service.GetAsync(token, cancellationToken);
        return result is null ? ApiResults.NotFound(HttpContext) : Results.Ok(result);
    }
}
