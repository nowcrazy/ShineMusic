// 操作日志中间件：对所有进入的 HTTP 请求做“操作级”记录——方法、路径、用户、客户端 IP、
// 状态码、耗时，统一写入 "Operations" category，由文件日志提供器路由到
// logs/operations/operations-YYYY-MM-DD.log。放在认证之前注册，以便鉴权失败的请求也被记录；
// 用户信息在 _next 执行后（认证已完成）再读取。
// 同时以 Debug.Request 打点“请求进入”，供 logs/debug 排查请求是否到达、来自哪个 IP/UA。
// 即便下游抛异常（被异常处理中间件兜底），这里的 finally 仍会记录一次操作结果。

using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ShineMusic.Common.Logging;

namespace ShineMusic.Common.Middleware;

public sealed class OperationLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger _logger;
    private readonly ILogger _debugLogger;

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _slowRequestThreshold;

    public OperationLoggingMiddleware(RequestDelegate next, ILoggerFactory loggerFactory,
        IOptions<RequestLoggingOptions>? options = null, TimeProvider? timeProvider = null)
    {
        _next = next;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _slowRequestThreshold = TimeSpan.FromMilliseconds(
            (options?.Value ?? new RequestLoggingOptions()).SlowRequestThresholdMs);
        // category 以 "Operations" 开头 → 文件日志提供器落入 operations 目录。
        _logger = loggerFactory.CreateLogger("Operations");
        // category 以 "Debug" 开头 → 落入 debug 目录，仅在显式开启 Debug 级别时输出。
        _debugLogger = loggerFactory.CreateLogger("Debug.Request");
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 生产管道由外层上下文中间件覆盖异常处理；这里的嵌套作用域也兼容独立使用。
        using var requestContext = CorrelationContext.BeginRequest(context);
        var startedAt = _timeProvider.GetTimestamp();
        var method = context.Request.Method;
        var path = BuildLogPath(context.Request);
        var clientIp = ShineMusic.Common.ClientIp.Resolve(context);
        var client = ClientMetadata.Resolve(context);
        var userAgent = CorrelationContext.SanitizeValue(context.Request.Headers.UserAgent.ToString(), 512);

        // 请求进入时的调试快照：排查“请求到底有没有到后端/到了哪个地址”时先看这一行。
        _debugLogger.LogDebug(
            "Request start | {Method} {Path} | Ip={Ip} | ClientType={ClientType} | ClientPlatform={ClientPlatform} | DeviceInfo={DeviceInfo} | Ua={Ua}",
            method, path, clientIp, client.ClientType, client.ClientPlatform, client.DeviceInfo, userAgent);
        // 异常可能穿透本中间件、直到更外层的全局异常处理中间件才被写成 500；
        // 那时 finally 里的 Response.StatusCode 仍是默认 200，需按「有异常冒泡」记为 5xx。
        Exception? unhandled = null;
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            unhandled = ex;
            throw;
        }
        finally
        {
            var elapsed = _timeProvider.GetElapsedTime(startedAt);
            var status = unhandled is not null && context.Response.StatusCode < 400
                ? 500
                : context.Response.StatusCode;
            // 关键：本中间件注册在认证之前，必须在 _next 执行完之后再取 User，
            // 否则永远拿不到 JWT 解析出的用户（历史日志里 User=anonymous 即此原因）。
            var userId = ResolveUserId(context.User);
            // 失败保持原有级别；普通慢请求复用这一条摘要，传输类请求不按总耗时告警。
            var slow = elapsed > _slowRequestThreshold && !IsTransfer(context);
            var level = status >= 500 ? LogLevel.Error
                      : status >= 400 || slow ? LogLevel.Warning
                      : LogLevel.Information;
            _logger.Log(level,
                "Operation | {Method} {Path} | User={User} | Ip={Ip} | ClientType={ClientType} | ClientPlatform={ClientPlatform} | DeviceInfo={DeviceInfo} | Status={Status} | {ElapsedMs}ms | TraceId={TraceId} | Slow={Slow}",
                method, path, userId, clientIp, client.ClientType, client.ClientPlatform, client.DeviceInfo,
                status, (long)elapsed.TotalMilliseconds, context.TraceIdentifier, slow);
        }
    }

    private static bool IsTransfer(HttpContext context)
    {
        var contentType = context.Response.ContentType;
        return context.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) == true
            || contentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
            || contentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
            || contentType?.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase) == true
            || context.Response.Headers.ContainsKey("Content-Disposition")
            || context.Response.Headers.ContainsKey("Content-Range");
    }

    /// <summary>只记录路径和有效的数字分页值，其余查询参数不进入操作或调试日志。</summary>
    private static string BuildLogPath(HttpRequest request)
    {
        var safeQuery = new List<KeyValuePair<string, string?>>();
        foreach (var name in new[] { "page", "pageSize" })
        {
            var values = request.Query[name];
            // 白名单参数也不直接信任：重复、非数字或越界值可能携带凭据/个人信息。
            if (values.Count == 1 &&
                int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                value > 0)
            {
                safeQuery.Add(new(name, value.ToString(CultureInfo.InvariantCulture)));
            }
        }
        return request.Path + QueryString.Create(safeQuery);
    }

    /// <summary>取 JWT 用户 Id：兼容未映射的 sub 与映射后的 NameIdentifier，均缺失时记为 anonymous。</summary>
    private static string ResolveUserId(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return "anonymous";
        return principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
               ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
               ?? "unknown";
    }
}
