using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;

namespace ShineMusic.Api.Controllers;

/// <summary>管理员即时试听的替代来源配置状态与临时缓存管理。</summary>
[ApiController]
[Route("api/v1/admin/source-playback")]
[Authorize(Roles = "admin")]
[FeatureGate(nameof(FeatureOptions.SourceDownload))]
public sealed class SourcePlaybackManagementController : ControllerBase
{
    [HttpGet("status")]
    public object Status(PlaybackFallbackService fallback, VerifiedPlaybackCache cache)
    {
        Response.Headers.CacheControl = "private, no-store";
        return new { enabled = fallback.IsEnabled, sources = new[] { "migu", "kugou" },
            cache = cache.GetStatus(), verification = "identity-duration-codec-full-decode" };
    }

    [HttpDelete("cache")]
    public async Task<object> Clear(PlaybackFallbackService fallback, VerifiedPlaybackCache cache,
        CancellationToken cancellationToken)
    {
        await cache.ClearAsync(cancellationToken);
        return Status(fallback, cache);
    }
}
