using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;

namespace ShineMusic.Api.Controllers;

/// <summary>ShineMusic 管理员的网易平台账号连接；响应永不包含平台 Cookie。</summary>
[ApiController]
[Route("api/v1/admin/source-providers/netease")]
[Authorize(Roles = "admin")]
[FeatureGate(nameof(FeatureOptions.SourceDownload))]
[Tags("Admin Source Providers")]
public sealed class NeteaseAccountController : ControllerBase
{
    [HttpGet("account")]
    public Task<IResult> GetAccount(NeteaseEnhancedAccountService accounts, CancellationToken cancellationToken) =>
        ExecuteAsync(async () => Results.Ok(await accounts.GetStatusAsync(cancellationToken)), cancellationToken);

    [HttpPost("login/qr")]
    public Task<IResult> CreateQr(NeteaseEnhancedAccountService accounts, CancellationToken cancellationToken) =>
        ExecuteAsync(async () => ActorId() is { } actor
            ? Results.Ok(await accounts.CreateQrAsync(actor, cancellationToken))
            : Results.Unauthorized(), cancellationToken);

    [HttpGet("login/qr/{key}")]
    public Task<IResult> CheckQr(string key, NeteaseEnhancedAccountService accounts, CancellationToken cancellationToken) =>
        ExecuteAsync(async () => ActorId() is { } actor
            ? Results.Ok(await accounts.CheckQrAsync(actor, key, cancellationToken))
            : Results.Unauthorized(), cancellationToken);

    [HttpDelete("account")]
    public Task<IResult> Disconnect(NeteaseEnhancedAccountService accounts, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await accounts.DisconnectAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);

    private string? ActorId() => User.TryGetUserId(out var userId) ? userId.ToString() : null;

    private async Task<IResult> ExecuteAsync(Func<Task<IResult>> action, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        try { return await action(); }
        catch (SourceUnavailableException exception)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status409Conflict, ErrorCodes.SourceUnavailable, exception.Message);
        }
        catch (AudioUrlResolutionException exception)
        {
            var (status, message) = exception.ReasonCode switch
            {
                "resolver_timeout" => (StatusCodes.Status504GatewayTimeout, "网易服务请求超时，请稍后重试。"),
                "resolver_access_denied" => (StatusCodes.Status403Forbidden, "网易授权已失效，请重新连接账号。"),
                "resolver_rate_limited" => (StatusCodes.Status429TooManyRequests, "网易服务暂时限流，请稍后重试。"),
                _ => (StatusCodes.Status502BadGateway, "网易服务暂时不可用，请检查服务状态后重试。"),
            };
            return ApiResults.Error(HttpContext, status, ErrorCodes.SourceUnavailable, message);
        }
        catch (IOException)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status503ServiceUnavailable, ErrorCodes.SourceUnavailable,
                "网易登录态无法读写，请检查服务存储权限。");
        }
        catch (UnauthorizedAccessException)
        {
            return ApiResults.Error(HttpContext, StatusCodes.Status503ServiceUnavailable, ErrorCodes.SourceUnavailable,
                "网易登录态无法读写，请检查服务存储权限。");
        }
    }
}
