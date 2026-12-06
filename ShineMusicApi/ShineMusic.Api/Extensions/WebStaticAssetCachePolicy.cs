using Microsoft.AspNetCore.StaticFiles;

namespace ShineMusic.Api.Extensions;

/// <summary>入口 HTML 每次从服务端读取，避免浏览器继续使用引用旧版本 chunk 的入口。</summary>
internal static class WebStaticAssetCachePolicy
{
    internal static void Apply(StaticFileResponseContext context)
    {
        // Check the actual served file so direct, default-file and SPA fallback requests agree.
        // Leave all other static assets and API responses on their existing cache policy.
        if (!context.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase)) return;

        context.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Context.Response.Headers.Pragma = "no-cache";
        context.Context.Response.Headers.Expires = "0";
    }
}
