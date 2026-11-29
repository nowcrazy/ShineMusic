using ShineMusic.Common.Logging;

namespace ShineMusic.Common.Middleware;

/// <summary>在可信代理处理后、异常处理前建立日志上下文，使错误及业务日志保留请求平台和设备。</summary>
public sealed class RequestClientContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        using var requestContext = CorrelationContext.BeginRequest(context);
        await next(context);
    }
}
