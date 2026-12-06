using System.Net;
using System.Text.RegularExpressions;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>平台分享文案的 URL 提取与受限跳转；不携带平台登录态。</summary>
public static partial class PlaylistShareLink
{
    public const string HttpClientName = "playlist-share";

    internal static bool IsWebUri(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);

    internal static bool IsHost(Uri uri, params string[] hosts) =>
        hosts.Any(host => string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase));

    internal static Uri? Extract(string text, Func<Uri, bool> predicate)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16384) return null;
        foreach (Match match in UrlRegex().Matches(WebUtility.HtmlDecode(text)))
        {
            var candidate = match.Value.TrimEnd(')', ']', '}', ',', ';', '!', '.', '。', '，', '；', '！', '、');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && IsWebUri(uri) && predicate(uri))
                return uri;
        }
        return null;
    }

    /// <summary>读取精确的查询参数名，不把 userid、嵌套 URL 或重复参数误当歌单编号。</summary>
    internal static string? Query(Uri uri, params string[] names)
    {
        string? result = null;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !names.Contains(Uri.UnescapeDataString(pair[0]), StringComparer.OrdinalIgnoreCase)) continue;
            if (result is not null) return null;
            result = Uri.UnescapeDataString(pair[1]);
        }
        return result;
    }

    internal static async Task<Uri> ResolveAsync(IHttpClientFactory factory, Uri start,
        Func<Uri, bool> allowed, Func<Uri, bool> terminal, string platform, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = factory.CreateClient(HttpClientName);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var uri = start;
        try
        {
            for (var hop = 0; hop <= 5; hop++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (!IsWebUri(uri) || !allowed(uri))
                    throw new PlaylistParseException($"{platform}分享链接跳转目标无效，请重新复制歌单链接。");
                if (terminal(uri)) return uri;
                if (!visited.Add(uri.AbsoluteUri))
                    throw new PlaylistParseException($"{platform}分享链接跳转循环，请使用歌单长链接。");
                if (hop == 5) break;
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                    || response.Headers.Location is not { } location
                    || !Uri.TryCreate(uri, location, out var next))
                    throw new PlaylistParseException($"{platform}分享链接未返回有效的歌单跳转，请使用歌单长链接。");
                uri = next;
            }
            throw new PlaylistParseException($"{platform}分享链接跳转次数过多，请使用歌单长链接。");
        }
        catch (HttpRequestException)
        {
            throw new PlaylistParseException($"无法展开{platform}分享链接，请稍后重试或使用歌单长链接。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new PlaylistParseException($"{platform}分享链接响应超时，请稍后重试或使用歌单长链接。");
        }
    }

    [GeneratedRegex(@"https?://[^\s<>""'（）【】《》「」『』，。；！？、]+", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex UrlRegex();
}
