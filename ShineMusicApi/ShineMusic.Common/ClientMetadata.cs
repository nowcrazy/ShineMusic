using System.Text;

namespace ShineMusic.Common;

/// <summary>本次请求的客户端入口、平台和设备描述；这些信息仅供审计，不作为身份凭证。</summary>
public sealed record RequestClientInfo(string ClientType, string ClientPlatform, string DeviceInfo);

/// <summary>登录、操作和文件日志共用的客户端识别规则。</summary>
public static class ClientMetadata
{
    private static readonly object CacheKey = new();
    private static readonly (string Marker, string Name)[] BrowserMarkers =
    [
        ("EdgiOS/", "Edge"), ("EdgA/", "Edge"), ("Edg/", "Edge"),
        ("OPR/", "Opera"), ("SamsungBrowser/", "Samsung Internet"),
        ("FxiOS/", "Firefox"), ("Firefox/", "Firefox"),
        ("CriOS/", "Chrome"), ("Chrome/", "Chrome")
    ];

    /// <summary>自动识别客户端；同一请求只解析一次，手机浏览器仍归类为 Web。</summary>
    public static RequestClientInfo Resolve(HttpContext context)
    {
        if (context.Items.TryGetValue(CacheKey, out var cached) && cached is RequestClientInfo existing)
            return existing;

        var headers = context.Request.Headers;
        var ua = Clean(headers.UserAgent.ToString(), 1024);
        var declared = Clean(headers["X-Client-Type"].ToString(), 32).ToLowerInvariant();
        var platformHeader = Clean(headers["X-Client-Platform"].ToString(), 32).ToLowerInvariant();
        var reported = Clean(headers["X-Device-Info"].ToString(), 220);
        var clientType = declared is "web-admin" or "web-app" or "app"
            ? declared
            : InferClientType(ua, platformHeader);
        var platform = clientType is "web-admin" or "web-app" ? "web"
            : clientType == "app" ? InferAppPlatform(platformHeader, ua, reported)
            : "unknown";

        var parts = new List<string>();
        if (clientType == "app" && reported.Length > 0 && !reported.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(reported);
            if (platform == "android" && !reported.Contains("Android", StringComparison.OrdinalIgnoreCase))
                parts.Add("Android");
            else if (platform == "ios" && !reported.Contains("iOS", StringComparison.OrdinalIgnoreCase)
                     && !reported.Contains("iPadOS", StringComparison.OrdinalIgnoreCase))
                parts.Add("iOS");
        }
        else
        {
            Add(parts, DeviceDescription(ua));
            Add(parts, OperatingSystem(ua));
            if (clientType != "app") Add(parts, Browser(ua));
            if (parts.Count == 0 && platform is "android" or "ios")
                parts.Add(platform == "android" ? "Android" : "iOS");
        }

        if (clientType == "app")
        {
            var appVersion = Clean(headers["X-App-Version"].ToString(), 32);
            if (appVersion.Length > 0) parts.Add($"App {appVersion}");
        }

        // 存量审计表的设备列为 varchar(255)，保持边界兼容，避免较长上报信息导致登录审计写入失败。
        var device = parts.Count == 0 ? "unknown" : Clean(string.Join(" · ", parts.Distinct(StringComparer.OrdinalIgnoreCase)), 255);
        var resolved = new RequestClientInfo(clientType, platform, device);
        context.Items[CacheKey] = resolved;
        return resolved;
    }

    private static string InferClientType(string ua, string platform)
    {
        if (ua.Contains("Html5Plus", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("uni-app", StringComparison.OrdinalIgnoreCase)) return "app";
        if (Browser(ua) is not null || platform == "web") return "web-app";
        return platform is "android" or "ios" ? "app" : "unknown";
    }

    private static string InferAppPlatform(string declared, string ua, string reported)
    {
        if (declared is "android" or "ios") return declared;
        if (IsIos(ua) || IsIos(reported)) return "ios";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)
            || reported.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "android";
        return "unknown";
    }

    private static bool IsIos(string value) =>
        value.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
        || value.Contains("iPad", StringComparison.OrdinalIgnoreCase)
        || value.Contains("iPod", StringComparison.OrdinalIgnoreCase)
        || value.Contains("iOS", StringComparison.OrdinalIgnoreCase);

    private static string? DeviceDescription(string ua)
    {
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad（平板）";
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone（手机）";
        if (ua.Contains("iPod", StringComparison.OrdinalIgnoreCase)) return "iPod";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase))
        {
            var model = AndroidModel(ua);
            var category = ua.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ? "手机" : "Android 设备";
            return model is null ? category : $"{category} {model}";
        }
        if (ua.Contains("Windows NT", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("X11", StringComparison.OrdinalIgnoreCase)) return "电脑";
        return ua.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ? "手机" : null;
    }

    private static string? AndroidModel(string ua)
    {
        var android = ua.IndexOf("Android", StringComparison.OrdinalIgnoreCase);
        if (android < 0) return null;
        var separator = ua.IndexOf(';', android);
        var close = ua.IndexOf(')', android);
        if (separator < 0 || (close >= 0 && separator > close)) return null;
        if (close < 0) return null;
        foreach (var candidate in ua[(separator + 1)..close].Split(';'))
        {
            var model = candidate.Trim();
            var build = model.IndexOf(" Build/", StringComparison.OrdinalIgnoreCase);
            if (build >= 0) model = model[..build].Trim();
            // 缩减后的 Android UA 会统一使用 K；语言代码和 WebView 标记也不是手机型号。
            if (model.Length < 2 || model.Equals("wv", StringComparison.OrdinalIgnoreCase)
                || IsLanguageCode(model) || model.StartsWith("Build/", StringComparison.OrdinalIgnoreCase)
                || model.Contains("Android", StringComparison.OrdinalIgnoreCase)) continue;
            return Clean(model, 80);
        }
        return null;
    }

    private static bool IsLanguageCode(string value) =>
        value.Length == 5 && value[2] is '-' or '_'
        && char.IsAsciiLetterLower(value[0]) && char.IsAsciiLetterLower(value[1])
        && char.IsAsciiLetter(value[3]) && char.IsAsciiLetter(value[4]);

    private static string? OperatingSystem(string ua)
    {
        if (IsIos(ua))
        {
            var version = VersionAfter(ua, " OS ");
            var name = ua.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPadOS" : "iOS";
            return WithVersion(name, version);
        }
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase))
            return WithVersion("Android", VersionAfter(ua, "Android "));
        if (ua.Contains("Windows NT", StringComparison.OrdinalIgnoreCase))
        {
            var version = VersionAfter(ua, "Windows NT ");
            return version == "10.0" ? "Windows 10/11" : WithVersion("Windows NT", version);
        }
        if (ua.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase))
            return WithVersion("macOS", VersionAfter(ua, "Mac OS X "));
        return ua.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? "Linux" : null;
    }

    private static string? Browser(string ua)
    {
        foreach (var (marker, name) in BrowserMarkers)
        {
            var version = VersionAfter(ua, marker);
            if (version is not null) return WithVersion(name, version);
        }
        return ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase)
            ? WithVersion("Safari", VersionAfter(ua, "Version/")) : null;
    }

    private static string? VersionAfter(string text, string marker)
    {
        var markerIndex = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0) return null;
        var start = markerIndex + marker.Length;
        var end = start;
        while (end < text.Length && end - start < 32
               && (char.IsAsciiDigit(text[end]) || text[end] is '.' or '_')) end++;
        return end == start ? null : text[start..end].Replace('_', '.').TrimEnd('.');
    }

    private static string WithVersion(string name, string? version) =>
        string.IsNullOrEmpty(version) ? name : $"{name} {version}";

    private static void Add(List<string> parts, string? value)
    {
        if (!string.IsNullOrEmpty(value)) parts.Add(value);
    }

    private static string Clean(string value, int maxLength)
    {
        var result = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var character in value)
        {
            if (result.Length >= maxLength) break;
            result.Append(char.IsControl(character) || character is '\u2028' or '\u2029' or '[' or ']' or '|' ? ' ' : character);
        }
        return result.ToString().Trim();
    }
}
