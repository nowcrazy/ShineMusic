// 职责：网易云音乐歌单解析器。
// 主路径：GET 歌单页 HTML，提取 <textarea id="song-list-pre-data"> 内嵌的歌单 JSON
// （tracks 全量含 name/artists[].name/album.name/duration(ms)/id）；
// 兜底路径：/api/v6/playlist/detail（公开歌单免登录，tracks 字段名为 ar/al/dt）。
// 支持长链接、163cn.tv 短链接及包含链接的分享文案。

using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>网易云音乐歌单解析器（命名 HttpClient "netease"）。</summary>
public sealed partial class NeteasePlaylistParser(IHttpClientFactory httpClientFactory) : IPlaylistParser
{
    /// <summary>注册到 IHttpClientFactory 的命名客户端名称。</summary>
    public const string HttpClientName = "netease";

    /// <summary>短链接使用独立、无平台凭据且禁止自动跳转的客户端。</summary>
    public const string ShareHttpClientName = "netease-playlist-share";

    private const string PlaylistPageBase = "https://music.163.com/playlist";
    private const string PlaylistApiBase = "https://music.163.com/api/v6/playlist/detail";
    private const string SongDetailApiBase = "https://music.163.com/api/v3/song/detail";

    /// <summary>单批 song/detail 请求的最大曲目数（避免 URL 过长/触发风控）。</summary>
    private const int SongDetailBatchSize = 50;

    /// <inheritdoc />
    public string Platform => "netease";

    /// <inheritdoc />
    public bool CanHandle(string url) => ExtractShareUri(url) is not null;

    /// <inheritdoc />
    public async Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken)
    {
        var uri = ExtractShareUri(url)
            ?? throw new PlaylistParseException("无法从分享内容中识别网易云歌单链接。");
        if (IsShortUri(uri))
            uri = await ExpandShareUriAsync(uri, cancellationToken);
        var id = ExtractPlaylistId(uri)
            ?? throw new PlaylistParseException("无法从链接中识别网易云歌单 ID。");
        var client = httpClientFactory.CreateClient(HttpClientName);

        string? html = null;
        try
        {
            html = await PlaylistHttpText.GetStringAsync(client, $"{PlaylistPageBase}?id={id}", cancellationToken);
        }
        catch (PlaylistParseException) when (!cancellationToken.IsCancellationRequested)
        {
            // The public HTML endpoint can fail independently of the playlist API.
        }
        if (html is not null)
        {
            var embedded = ExtractEmbeddedJson(html);
            if (embedded is not null)
            {
                var parsed = TryParseEmbedded(id, embedded);
                if (parsed is not null)
                    return parsed;
            }
        }
        return await ParseViaApiAsync(client, id, cancellationToken);
    }

    private static bool IsShortUri(Uri uri) =>
        string.Equals(uri.IdnHost, "163cn.tv", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedShareUri(Uri uri, bool allowHttpPlaylist = false) =>
        (uri.Scheme == Uri.UriSchemeHttps
            || allowHttpPlaylist && uri.Scheme == Uri.UriSchemeHttp && !IsShortUri(uri))
        && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
        && (IsShortUri(uri) || string.Equals(uri.IdnHost, "music.163.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>只从实际 URL 中识别域名，避免把文案或伪造域名当作平台链接。</summary>
    private static Uri? ExtractShareUri(string text)
    {
        foreach (Match match in ShareUrlRegex().Matches(System.Net.WebUtility.HtmlDecode(text)))
        {
            var value = match.Value.TrimEnd(')', ']', '}', ',', ';', '!', '。', '，', '；', '！', '、');
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsAllowedShareUri(uri, allowHttpPlaylist: true)
                && (IsShortUri(uri) || ExtractPlaylistId(uri) is not null))
                return uri;
        }
        return null;
    }

    /// <summary>逐跳检查网易云分享地址；拿到歌单 ID 后仅由现有平台客户端读取歌单。</summary>
    private async Task<Uri> ExpandShareUriAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = httpClientFactory.CreateClient(ShareHttpClientName);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var hop = 0; hop < 5; hop++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (!visited.Add(uri.AbsoluteUri))
                    throw new PlaylistParseException("网易云分享链接跳转循环，请重新复制歌单链接。");
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                    || response.Headers.Location is not { } location)
                    throw new PlaylistParseException("网易云分享链接未返回有效跳转，请重新复制歌单链接。");
                if (!Uri.TryCreate(uri, location, out var next) || !IsAllowedShareUri(next))
                    throw new PlaylistParseException("网易云分享链接跳转目标无效，请使用网易云歌单链接。");
                if (!IsShortUri(next))
                {
                    if (ExtractPlaylistId(next) is null)
                        throw new PlaylistParseException("网易云分享链接未指向有效歌单，请确认分享的是歌单。");
                    return next;
                }
                uri = next;
            }
            throw new PlaylistParseException("网易云分享链接跳转次数过多，请使用歌单长链接。");
        }
        catch (HttpRequestException)
        {
            throw new PlaylistParseException("无法展开网易云分享链接，请稍后重试或使用歌单长链接。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlaylistParseException("网易云分享链接响应超时，请稍后重试或使用歌单长链接。");
        }
    }

    /// <summary>从受支持的歌单路径提取正整数 ID，兼容移动端、哈希路由和路径 ID。</summary>
    private static string? ExtractPlaylistId(Uri uri)
    {
        var path = uri.Fragment.StartsWith("#/", StringComparison.Ordinal) ? uri.Fragment[1..] : uri.PathAndQuery;
        var match = PlaylistPathRegex().Match(path);
        if (!match.Success) return null;
        var id = match.Groups[1].Success ? match.Groups[1].Value : PlaylistIdRegex().Match(path).Groups[1].Value;
        return long.TryParse(id, out var number) && number > 0
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    [GeneratedRegex(@"https?://[^\s<>""'（）【】]+", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ShareUrlRegex();

    [GeneratedRegex(@"^/(?:m/)?playlist(?:/(\d+)(?:[/?#]|$)|(?:\?|$))", RegexOptions.None, 1000)]
    private static partial Regex PlaylistPathRegex();

    [GeneratedRegex(@"[?&]id=(\d+)(?:[&#]|$)", RegexOptions.None, 1000)]
    private static partial Regex PlaylistIdRegex();

    /// <summary>提取歌单页中 song-list-pre-data 文本域的内容（HTML 实体解码）。</summary>
    private static string? ExtractEmbeddedJson(string html)
    {
        var match = TextareaRegex().Match(html);
        if (!match.Success)
            return null;
        var content = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
        return content.Length > 0 ? content : null;
    }

    /// <summary>解析内嵌 JSON（页面内嵌格式：tracks[].artists/album/duration）。</summary>
    private static ParsedPlaylist? TryParseEmbedded(string id, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 部分版本外层再包一层 { playlist: {...} }。
            if (!root.TryGetProperty("tracks", out var tracks)
                && root.TryGetProperty("playlist", out var inner))
                inner.TryGetProperty("tracks", out tracks);
            if (tracks.ValueKind != JsonValueKind.Array)
                return null;

            var container = root.TryGetProperty("playlist", out var pl) ? pl : root;
            var name = GetString(container, "name") ?? $"网易云歌单 {id}";
            var cover = GetString(container, "coverImgUrl");
            var description = GetString(container, "description");
            var trackIds = ExtractTrackIds(container);
            var expectedTrackCount = GetInt(container, "trackCount")
                ?? (trackIds.Count > 0 ? trackIds.Count : null);

            var items = new List<ParsedPlaylistTrack>();
            foreach (var track in tracks.EnumerateArray())
            {
                var title = GetString(track, "name");
                if (string.IsNullOrWhiteSpace(title))
                    return null;
                var artists = new List<string>();
                if (track.TryGetProperty("artists", out var artistArray) && artistArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var artist in artistArray.EnumerateArray())
                    {
                        var artistName = GetString(artist, "name");
                        if (!string.IsNullOrWhiteSpace(artistName))
                            artists.Add(artistName.Trim());
                    }
                }
                string? album = null;
                if (track.TryGetProperty("album", out var albumElement) && albumElement.ValueKind == JsonValueKind.Object)
                    album = GetString(albumElement, "name");
                int? durationMs = GetInt(track, "duration");
                var trackId = GetNumberAsString(track, "id");
                if (artists.Count == 0 || string.IsNullOrWhiteSpace(trackId)) return null;
                items.Add(new ParsedPlaylistTrack(
                    title.Trim(),
                    artists,
                    album,
                    durationMs,
                    trackId,
                    trackId is null ? null : $"https://music.163.com/song?id={trackId}"));
            }
            return items.Count == 0
                || !expectedTrackCount.HasValue
                || items.Count != expectedTrackCount.Value
                || items.Select(t => t.SourceTrackId).Distinct().Count() != items.Count
                || (trackIds.Count > 0 && !trackIds.SequenceEqual(items.Select(t => t.SourceTrackId)))
                ? null
                : new ParsedPlaylist(name.Trim(), cover, description, items) { ExpectedTrackCount = expectedTrackCount };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>兜底：官方 API 解析（tracks[].ar/al/dt 缩写字段）。</summary>
    private static async Task<ParsedPlaylist> ParseViaApiAsync(HttpClient client, string id, CancellationToken cancellationToken)
    {
        var raw = await PlaylistHttpText.GetStringAsync(client, $"{PlaylistApiBase}?id={id}&n=100000&s=8", cancellationToken);
        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("playlist", out var playlist)
            || !playlist.TryGetProperty("tracks", out var tracks)
            || tracks.ValueKind != JsonValueKind.Array)
            throw new PlaylistParseException("歌单解析失败，请确认链接为公开歌单后重试。");

        var name = GetString(playlist, "name") ?? $"网易云歌单 {id}";
        var cover = GetString(playlist, "coverImgUrl");
        var description = GetString(playlist, "description");

        // 网易云 /api/v6/playlist/detail 的 tracks 仅返回前若干首的完整信息，
        // 全量曲目 Id 在 trackIds 中。当 trackIds 多于 tracks 时，需分批调用
        // /api/v3/song/detail 补全曲目详情，否则歌单会被截断。
        var trackIds = ExtractTrackIds(playlist);
        var expectedTrackCount = GetInt(playlist, "trackCount")
            ?? (trackIds.Count > 0 ? trackIds.Count : null);
        if (expectedTrackCount.HasValue && trackIds.Count > 0 && trackIds.Count != expectedTrackCount.Value)
            throw new PlaylistParseException("网易云歌单曲目编号不完整，请稍后重试。");

        if (trackIds.Count > 0 && trackIds.Distinct(StringComparer.Ordinal).Count() != trackIds.Count)
            throw new PlaylistParseException("网易云歌单曲目编号重复，无法保证导入顺序。");

        if (expectedTrackCount is null or <= 0 or > 10000)
            throw new PlaylistParseException("网易云未返回有效的歌单总数，无法保证全部解析。");
        var songsById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var track in tracks.EnumerateArray())
        {
            var trackId = GetNumberAsString(track, "id");
            if (string.IsNullOrWhiteSpace(trackId) || !songsById.TryAdd(trackId, track))
                throw new PlaylistParseException("网易云曲目编号缺失或重复，未能完整解析。");
        }
        var items = new List<ParsedPlaylistTrack>();
        if (trackIds.Count > 0)
        {
            var missing = trackIds.Where(key => !songsById.ContainsKey(key)).ToList();
            foreach (var pair in await FetchSongsByIdAsync(client, missing, cancellationToken))
                songsById.Add(pair.Key, pair.Value);
            foreach (var key in trackIds)
            {
                if (!songsById.TryGetValue(key, out var track))
                    throw new PlaylistParseException("网易云部分歌单曲目详情不可用，未能完整解析。");
                AddTrackFromApi(items, track);
            }
        }
        else
            foreach (var track in tracks.EnumerateArray()) AddTrackFromApi(items, track);

        if (items.Count == 0)
            throw new PlaylistParseException("歌单解析失败，请确认链接为公开歌单后重试。");
        if (expectedTrackCount.HasValue && items.Count != expectedTrackCount.Value)
            throw new PlaylistParseException("网易云歌单曲目未能完整解析，请稍后重试。");
        return new ParsedPlaylist(name.Trim(), cover, description, items) { ExpectedTrackCount = expectedTrackCount };
    }

    /// <summary>从 playlist 节点提取全量曲目 Id（trackIds[].id）。</summary>
    private static List<string> ExtractTrackIds(JsonElement playlist)
    {
        var ids = new List<string>();
        if (!playlist.TryGetProperty("trackIds", out var trackIds) || trackIds.ValueKind != JsonValueKind.Array)
            return ids;
        foreach (var item in trackIds.EnumerateArray())
        {
            var id = GetNumberAsString(item, "id");
            if (!long.TryParse(id, out var number) || number <= 0)
                throw new PlaylistParseException("网易云歌单曲目编号无效，未能完整解析。");
            ids.Add(id!);
        }
        return ids;
    }

    /// <summary>分批调用 /api/v3/song/detail 获取曲目详情（字段 ar/al/dt）。</summary>
    private static async Task<Dictionary<string, JsonElement>> FetchSongsByIdAsync(
        HttpClient client,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken)
    {
        var songs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        for (var offset = 0; offset < trackIds.Count; offset += SongDetailBatchSize)
        {
            var batch = trackIds.Skip(offset).Take(SongDetailBatchSize).ToList();
            var c = JsonSerializer.Serialize(batch.Select(id => new { id = long.Parse(id) }));
            var url = $"{SongDetailApiBase}?c={Uri.EscapeDataString(c)}";
            var raw = await PlaylistHttpText.GetStringAsync(client, url, cancellationToken);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("songs", out var songsArray) && songsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var song in songsArray.EnumerateArray())
                {
                    var id = GetNumberAsString(song, "id");
                    if (id is null || !batch.Contains(id) || !songs.TryAdd(id, song.Clone()))
                        throw new PlaylistParseException("网易云曲目详情编号异常，未能完整解析。");
                }
            }
        }
        return songs;
    }

    /// <summary>从 API 曲目节点（ar/al/dt 缩写字段）构造 ParsedPlaylistTrack。</summary>
    private static void AddTrackFromApi(List<ParsedPlaylistTrack> items, JsonElement track)
    {
        var title = GetString(track, "name");
        if (string.IsNullOrWhiteSpace(title))
            throw new PlaylistParseException("网易云部分曲目缺少标题，未能完整解析。");
        var artists = new List<string>();
        if (track.TryGetProperty("ar", out var artistArray) && artistArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var artist in artistArray.EnumerateArray())
            {
                var artistName = GetString(artist, "name");
                if (!string.IsNullOrWhiteSpace(artistName))
                    artists.Add(artistName.Trim());
            }
        }
        string? album = null;
        if (track.TryGetProperty("al", out var albumElement) && albumElement.ValueKind == JsonValueKind.Object)
            album = GetString(albumElement, "name");
        int? durationMs = GetInt(track, "dt");
        var trackId = GetNumberAsString(track, "id");
        if (artists.Count == 0 || string.IsNullOrWhiteSpace(trackId))
            throw new PlaylistParseException("网易云曲目缺少艺人或来源编号，未能完整解析。");
        items.Add(new ParsedPlaylistTrack(
            title.Trim(),
            artists,
            album,
            durationMs,
            trackId,
            trackId is null ? null : $"https://music.163.com/song?id={trackId}"));
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    /// <summary>数字或字符串形态的 Id 统一转字符串。</summary>
    private static string? GetNumberAsString(JsonElement element, string property)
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

    [GeneratedRegex(@"<textarea[^>]*id=""song-list-pre-data""[^>]*>(.*?)</textarea>", RegexOptions.Singleline)]
    private static partial Regex TextareaRegex();
}

/// <summary>歌单解析失败（链接无效/平台风控/格式变更）；消息对用户可见。</summary>
public sealed class PlaylistParseException(string message) : Exception(message);
