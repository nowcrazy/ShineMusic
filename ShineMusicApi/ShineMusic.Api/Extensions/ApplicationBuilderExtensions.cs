// Program.cs 的中间件管道扩展：把异常处理、兜底错误体、响应压缩、路由、CORS、
// 操作日志、认证、授权、限流、端点映射等管道配置收敛为 WebApplication 扩展方法。
// 管道顺序敏感，务必保持：ForwardedHeaders → RequestClientContext → DualStackApiFaces → ExceptionHandler →
// ResponseCompression → JSON 信封 → Routing → CORS → OperationLogging → Authentication →
// Authorization → RateLimiter → MapControllers。

using Microsoft.AspNetCore.Diagnostics;
using ShineMusic.Model.Contracts;

namespace ShineMusic.Api.Extensions;

/// <summary>WebApplication 中间件管道扩展。</summary>
public static class ApplicationBuilderExtensions
{
    /// <summary>配置 ShineMusic 完整中间件管道（顺序敏感）。</summary>
    public static WebApplication UseShineMusicPipeline(this WebApplication app)
    {
        // 反向代理头必须放在管道最前面：先把 X-Forwarded-For/Proto 回填到 HttpContext。
        app.UseForwardedHeaders();
        // 请求画像覆盖整个异常处理生命周期，使登录、业务、SQL 和异常日志携带同一份来源信息。
        app.UseMiddleware<ShineMusic.Common.Middleware.RequestClientContextMiddleware>();

        // 双栈 API 面：/admin/v1、/app/v1 在进入路由前重写回历史 /api/v1 路径。
        // 位置必须在 UseRouting 之前，否则端点匹配不到；旧 /api/v1 不受影响。
        app.UseDualStackApiFaces();

        // 未处理异常统一收敛为 500 JSON。
        app.UseExceptionHandler(exceptionHandler => exceptionHandler.Run(async context =>
        {
            var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            // 客户端主动断连：不是服务端故障，返回 499（Nginx 约定）。
            if (exception is OperationCanceledException)
            {
                context.Response.StatusCode = 499;
                return;
            }
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Errors.UnhandledException")
                .LogError(exception, "Unhandled exception on {Method} {Path} (TraceId={TraceId}).",
                    context.Request.Method, context.Request.Path, context.TraceIdentifier);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            if (HttpMethods.IsHead(context.Request.Method)) return;
            await Results.Json(new ApiErrorResponse(
                new ApiErrorDetail(ErrorCodes.InternalError, "An unexpected error occurred.", context.TraceIdentifier)))
                .ExecuteAsync(context);
        }));


        app.UseResponseCompression();
        // 在压缩之前规范 JSON；只缓冲 JSON，音频/文件直接透传。
        app.UseMiddleware<ApiResponseEnvelopeMiddleware>();
        app.UseRouting();
        app.UseCors("Client");
        // 操作日志中间件注册在认证之前，使 401/403 也被记录。
        app.UseMiddleware<ShineMusic.Common.Middleware.OperationLoggingMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();
        return app;
    }

}
