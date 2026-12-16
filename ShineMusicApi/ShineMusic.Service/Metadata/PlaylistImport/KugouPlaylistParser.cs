// 职责：酷狗音乐歌单解析器。
// 元数据（名称/封面/简介）：m.kugou.com/plist/list/{specialid}/?json=true（需移动端 UA，命名 HttpClient "kugou" 已配置；
//   尾斜杠必须保留——无斜杠会先 301 到 http 再跳编码 ID，.NET 不跟随 https→http 降级重定向，2026-10-28 实测）。
// 曲目全量：mobiles.kugou.com/api/v3/special/song?specialid={id}&page=N&pagesize=100&version=9150，
//   该端点分页有效（plist/list 的 page/pagesize 参数均被平台忽略、每页恒返回前 10 条，2026-10-28 实测 417 首歌单 5 页拉全且无重复）。
// 曲目归一化：filename 形态「艺人 - 歌名」按首个分隔符拆艺人，remark 作歌名（兜底取分隔符之后），
// duration 为整数秒；SourceTrackId 存 hash（128k 档），与酷狗音源 provider 的 ProviderTrackId 形态一致。
// 支持分享文案、旧版 special/plist 长链接、songlist/gcid_ 长链接、t1.kugou.com 短链接。

using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>酷狗音乐歌单解析器（复用命名 HttpClient "kugou"）。</summary>
public sealed partial class KugouPlaylistParser(IHttpClientFactory httpClientFactory) : IPlaylistParser
{
    /// <summary>独立歌单元数据客户端，与下载 provider 无关。</summary>
    public const string HttpClientName = "kugou";

    private const string ListBase = "https://m.kugou.com/plist/list";
    private const string SongsBase = "https://mobiles.kugou.com/api/v3/special/song";

    /// <summary>每页 100 条（special/song 支持 pagesize）；页数上限防止 total 异常导致失控翻页。</summary>
    private const int PageSize = 100;
    private const int MaxPages = 50;

    /// <inheritdoc />
    public string Platform => "kugou";

    /// <inheritdoc />
    public bool CanHandle(string url) => ExtractShareUri(url) is not null;

    /// <inheritdoc />
    public async Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken)
    {
        var uri = ExtractShareUri(url)
            ?? throw new PlaylistParseException("无法从分享内容中识别酷狗歌单链接。");
        if (PlaylistShareLink.IsHost(uri, "t1.kugou.com"))
            uri = await PlaylistShareLink.ResolveAsync(httpClientFactory, uri, IsAllowedShareUri,
                candidate => ExtractPlaylistId(candidate) is not null, "酷狗音乐", cancellationToken);
        var id = ExtractPlaylistId(uri)
            ?? throw new PlaylistParseException("无法从链接中识别酷狗歌单 ID。");
        var client = httpClientFactory.CreateClient(HttpClientName);
        if (id.StartsWith("gcid_", StringComparison.OrdinalIgnoreCase))
            id = await ResolveCollectionIdAsync(client, id, cancellationToken);
        else if (id.StartsWith("collection_", StringComparison.OrdinalIgnoreCase))
            throw new PlaylistParseException("该酷狗 collection_ 分享链接尚未提供可核验的公开歌单编号，请重新分享 songlist/gcid_ 或精选集链接。");

        var items = new List<ParsedPlaylistTrack>();
        string? name = null;
        string? cover = null;
        string? description = null;
        string? canonicalId = null;
        int? metadataTotal = null;

        // 歌单元数据（名称/封面/简介）：plist/list 首页
        using (var metaDoc = await GetJsonAsync(client, $"{ListBase}/{id}/?json=true",
            "无法读取酷狗公开歌单页面，请稍后重试。", cancellationToken))
        {
            // 失效链接 / 新版 collection_ 精选集会返回 info:false；对非 Object 元素调用
            // TryGetProperty 会抛 InvalidOperationException 并冒泡成 500（2026-11-10 实测修复）。
            // 统一降级为可读的 400 提示，不让外部数据形态变成服务端内部错误。
            if (metaDoc.RootElement.ValueKind == JsonValueKind.Object
                && metaDoc.RootElement.TryGetProperty("info", out var metaInfo)
                && metaInfo.ValueKind == JsonValueKind.Object
                && metaInfo.TryGetProperty("list", out var listInfo)
                && listInfo.ValueKind == JsonValueKind.Object)
            {
                name = GetString(listInfo, "specialname");
                cover = GetString(listInfo, "imgurl")?.Replace("{size}", "150", StringComparison.Ordinal);
                description = GetString(listInfo, "intro");
                canonicalId = GetValueAsString(listInfo, "specialid");
                metadataTotal = GetInt(listInfo, "songcount");
            }
        }
        canonicalId ??= id.All(char.IsDigit) ? id : null;
        if (!long.TryParse(canonicalId, out var canonicalNumber) || canonicalNumber <= 0)
            canonicalId = null;
        if (canonicalId is null)
            throw new PlaylistParseException(
                "无法读取该酷狗歌单，未能取得有效的公开精选集编号，请确认歌单公开且链接有效。");

        // 全量曲目：special/song 分页（plist/list 的 page/pagesize 参数被平台忽略，不可用）
        int? total = null;
        for (var page = 1; page <= MaxPages && (!total.HasValue || items.Count < total.Value); page++)
        {
            using var doc = await GetJsonAsync(client,
                $"{SongsBase}?specialid={Uri.EscapeDataString(canonicalId)}&page={page}&pagesize={PageSize}&version=9150",
                "酷狗歌单曲目数据格式无效，请稍后重试。", cancellationToken);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("total", out var totalElement)
                || totalElement.ValueKind != JsonValueKind.Number
                || !totalElement.TryGetInt32(out var pageTotal)
                || pageTotal < 0)
                throw new PlaylistParseException("酷狗未返回有效的歌单曲目总数。");
            if (total.HasValue && total.Value != pageTotal)
                throw new PlaylistParseException("酷狗歌单曲目总数在分页期间发生变化，请稍后重试。");
            total = pageTotal;
            if (!data.TryGetProperty("info", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
                throw new PlaylistParseException("酷狗歌单曲目列表格式无效。");
            var pageCount = tracks.GetArrayLength();
            if (pageCount == 0)
                break;
            foreach (var song in tracks.EnumerateArray())
            {
                var hash = GetString(song, "hash");
                var (artist, fallbackTitle) = SplitFileName(GetString(song, "filename"));
                var title = GetString(song, "remark");
                if (string.IsNullOrWhiteSpace(title))
                    title = fallbackTitle;
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(hash))
                    continue;
                int? durationMs = song.TryGetProperty("duration", out var durationElement)
                    && durationElement.ValueKind == JsonValueKind.Number
                        ? durationElement.GetInt32() * 1000
                        : null;
                items.Add(new ParsedPlaylistTrack(
                    title.Trim(),
                    string.IsNullOrWhiteSpace(artist) ? [] : [artist.Trim()],
                    AlbumTitle: null,
                    durationMs,
                    hash,
                    $"https://www.kugou.com/song/#hash={hash}"));
            }
            if (pageCount < PageSize)
                break;
        }

        if (!total.HasValue || items.Count != total.Value
            || (metadataTotal.HasValue && metadataTotal.Value != total.Value))
            throw new PlaylistParseException("酷狗歌单曲目未能完整解析，请稍后重试。");
        if (items.Count == 0)
            throw new PlaylistParseException("歌单解析失败，请确认链接为公开歌单后重试。");
        return new ParsedPlaylist(
            string.IsNullOrWhiteSpace(name) ? $"酷狗歌单 {id}" : name.Trim(),
            cover, description, items);
    }

    /// <summary>从 URL 中提取歌单 Id（支持当前字母数字短 ID 与旧版数字 ID）。</summary>
    private static string? ExtractPlaylistId(Uri uri)
    {
        if (!IsAllowedShareUri(uri) || PlaylistShareLink.IsHost(uri, "t1.kugou.com")) return null;
        var match = PlaylistIdRegex().Match(uri.AbsolutePath);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static bool IsAllowedShareUri(Uri uri) => PlaylistShareLink.IsWebUri(uri)
        && PlaylistShareLink.IsHost(uri, "www.kugou.com", "m.kugou.com", "t1.kugou.com");

    private static Uri? ExtractShareUri(string text) => PlaylistShareLink.Extract(text,
        uri => IsAllowedShareUri(uri) && (PlaylistShareLink.IsHost(uri, "t1.kugou.com")
            || ExtractPlaylistId(uri) is not null));

    /// <summary>新版 gcid 是编码收藏夹编号，必须读取官方公开页声明的 specialid，不能直接当 specialid 请求。</summary>
    private static async Task<string> ResolveCollectionIdAsync(HttpClient client, string id, CancellationToken cancellationToken)
    {
        var html = await PlaylistHttpText.GetStringAsync(client,
            $"https://m.kugou.com/songlist/{Uri.EscapeDataString(id)}/", cancellationToken);
        var marker = CollectionDataRegex().Match(html);
        if (!marker.Success)
            throw new PlaylistParseException("酷狗未返回公开歌单映射信息，请确认该分享链接有效且歌单公开。");
        try
        {
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(html[(marker.Index + marker.Length)..]));
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("listinfo", out var list) && list.ValueKind == JsonValueKind.Object
                && long.TryParse(GetValueAsString(list, "specialid"), out var specialId) && specialId > 0)
                return specialId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (JsonException)
        {
            throw new PlaylistParseException("酷狗公开歌单映射数据格式无效，请稍后重试。");
        }
        throw new PlaylistParseException("该酷狗收藏夹未提供有效的公开精选集编号，暂无法完整解析。");
    }

    /// <summary>filename 形态为「艺人 - 歌名」，按首个分隔符拆分；无分隔符时整体作歌名。</summary>
    private static (string? Artist, string? Title) SplitFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return (null, null);
        var index = fileName.IndexOf(" - ", StringComparison.Ordinal);
        if (index <= 0)
            return (null, fileName.Trim());
        return (fileName[..index].Trim(), fileName[(index + 3)..].Trim());
    }

    /// <summary>平台返回非 JSON（风控页 / HTML / 空体）时统一降级为 400，避免 JsonException 冒泡成 500。</summary>
    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, string errorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PlaylistHttpText.GetJsonAsync(client, url, cancellationToken);
        }
        catch (JsonException)
        {
            throw new PlaylistParseException(errorMessage);
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"^/(?:yy/special/single|special/single|plist/list|songlist)/([A-Za-z0-9_-]+)(?:\.html)?/?$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex PlaylistIdRegex();

    [GeneratedRegex(@"window\.\$output\s*=\s*", RegexOptions.None, 1000)]
    private static partial Regex CollectionDataRegex();

    private static int? GetInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    private static string? GetValueAsString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
    }
}
