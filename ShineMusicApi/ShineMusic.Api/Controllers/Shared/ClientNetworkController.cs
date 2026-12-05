using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ShineMusic.Common;
using ShineMusic.Model.Contracts;

namespace ShineMusic.Api.Controllers;

/// <summary>匿名出口探测。专用域名和 DIRECT 规则由部署方配置；同域探测只证明该请求出口。</summary>
[ApiController]
[Route("api/client-network")]
[AllowAnonymous]
[EnableRateLimiting("client-network-probe")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ClientNetworkController : ControllerBase
{
    [HttpGet("probe")]
    public IResult Probe([FromServices] IConfiguration configuration, [FromServices] ClientNetworkProbeTokens tokens)
    {
        Response.Headers.CacheControl = "no-store, no-cache";
        Response.Headers.Pragma = "no-cache";
        if (!configuration.GetValue<bool>("ClientNetworkProbe:Enabled")) return Results.NotFound();
        var token = tokens.Issue(HttpContext.Connection.RemoteIpAddress);
        if (token is null)
            return ApiResults.ValidationError(HttpContext, "ip", "A public request source address is required.");
        return Results.Ok(new { token });
    }
}
