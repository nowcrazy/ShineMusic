// 职责：汽水音乐公开歌单/专辑分享页解析器。只接受 SSR 内嵌曲目数与声明曲目数一致的结果。

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>汽水音乐公开歌单/专辑分享页解析器（命名 HttpClient "qishui"）。</summary>
public sealed partial class QishuiPlaylistParser(IHttpClientFactory httpClientFactory) : IPlaylistParser
{
    public const string HttpClientName = "qishui";
    private const string MusicHost = "music.douyin.com";

    /// <inheritdoc />
    public string Platform => "qishui";

    /// <inheritdoc />
    public bool CanHandle(string url) => ExtractShareUri(url) is not null;

    /// <inheritdoc />
    public async Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken)
    {
        var uri = ExtractShareUri(url)
            ?? throw new PlaylistParseException("无法识别汽水音乐歌单分享链接。");
        if (IsShortLink(uri))
            uri = await PlaylistShareLink.ResolveAsync(httpClientFactory, uri, IsAllowedShareUri,
                IsDirectSharePage, "汽水音乐", cancellationToken);

        var client = httpClientFactory.CreateClient(HttpClientName);
        var isPlaylist = IsPlaylist(uri);
        var id = GetShareId(uri)!;
        var pageUrl = isPlaylist
            ? $"https://{MusicHost}/qishui/share/playlist?playlist_id={Uri.EscapeDataString(id)}"
            : $"https://{MusicHost}/qishui/share/album?album_id={Uri.EscapeDataString(id)}";
        var html = await PlaylistHttpText.GetStringAsync(client, pageUrl, cancellationToken);
        var routerJson = ExtractRouterData(html)
            ?? throw new PlaylistParseException("汽水音乐未返回可解析的公开分享数据。");

        using var doc = JsonDocument.Parse(routerJson);
        if (!doc.RootElement.TryGetProperty("loaderData", out var loaderData)
            || !loaderData.TryGetProperty(isPlaylist ? "playlist_page" : "album_page", out var sharePage))
            throw new PlaylistParseException("汽水音乐分享页数据格式无效。");

        var infoProperty = isPlaylist ? "playlistInfo" : "albumInfo";
        var info = sharePage.TryGetProperty(infoProperty, out var shareInfo)
            ? shareInfo
            : throw new PlaylistParseException("汽水音乐未返回分享信息。");
        var expectedCount = GetInt(info, "count_tracks");
        if (!expectedCount.HasValue || expectedCount.Value < 0)
            throw new PlaylistParseException("汽水音乐未返回有效的曲目总数。");

        var name = GetString(info, isPlaylist ? "title" : "name")
            ?? $"汽水音乐{(isPlaylist ? "歌单" : "专辑")} {id}";
        var fallbackArtists = ReadArtists(info);
        if (isPlaylist && fallbackArtists.Count == 0
            && info.TryGetProperty("owner", out var owner)
            && GetString(owner, "nickname") is { Length: > 0 } ownerName)
            fallbackArtists.Add(ownerName);

        if (!sharePage.TryGetProperty(isPlaylist ? "medias" : "trackList", out var trackList)
            || trackList.ValueKind != JsonValueKind.Array
            || trackList.GetArrayLength() != expectedCount.Value)
            throw new PlaylistParseException("汽水音乐分享曲目未能完整解析，请稍后重试。");

        var expectedSongCount = isPlaylist
            ? trackList.EnumerateArray().Count(entry => GetString(entry, "type") == "track")
            : expectedCount.Value;
        var tracks = new List<ParsedPlaylistTrack>(expectedSongCount);
        foreach (var entry in trackList.EnumerateArray())
        {
            var track = entry;
            if (isPlaylist)
            {
                var mediaType = GetString(entry, "type");
                if (mediaType == "video")
                    continue;
                if (mediaType != "track")
                    throw new PlaylistParseException("汽水音乐歌单包含无法识别的内容类型，无法保证曲目完整。");
                if (!entry.TryGetProperty("entity", out var entity)
                    || !entity.TryGetProperty("track", out track))
                    throw new PlaylistParseException("汽水音乐歌单曲目数据格式无效。");
            }

            var title = GetString(track, "name");
            var trackId = GetValueAsString(track, "id");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(trackId))
                throw new PlaylistParseException("汽水音乐分享曲目数据不完整。");

            int? durationMs = GetInt(track, "duration");
            var artists = ReadArtists(track);
            tracks.Add(new ParsedPlaylistTrack(
                WebUtility.HtmlDecode(title).Trim(),
                artists.Count == 0 ? fallbackArtists : artists,
                GetAlbumTitle(track) ?? (isPlaylist ? null : name),
                durationMs,
                trackId,
                null));
        }

        if (tracks.Count != expectedSongCount)
            throw new PlaylistParseException("汽水音乐分享曲目未能完整解析，请稍后重试。");

        return new ParsedPlaylist(
            name.Trim(),
            GetCoverUrl(info),
            GetString(info, "intro"),
            tracks);
    }

    private static Uri? ExtractShareUri(string text) =>
        PlaylistShareLink.Extract(text, uri => IsAllowedShareUri(uri) && (IsShortLink(uri) || IsDirectSharePage(uri)));

    private static bool IsAllowedShareUri(Uri uri) => PlaylistShareLink.IsWebUri(uri)
        && PlaylistShareLink.IsHost(uri, MusicHost, "qishui.douyin.com");

    private static bool IsShortLink(Uri uri) => PlaylistShareLink.IsHost(uri, "qishui.douyin.com")
        && uri.AbsolutePath.StartsWith("/s/", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.TrimEnd('/').Length > 3;

    private static bool IsPlaylist(Uri uri) =>
        uri.AbsolutePath.TrimEnd('/').Equals("/qishui/share/playlist", StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectSharePage(Uri uri) => PlaylistShareLink.IsHost(uri, MusicHost)
        && (IsPlaylist(uri) || uri.AbsolutePath.TrimEnd('/').Equals("/qishui/share/album", StringComparison.OrdinalIgnoreCase))
        && GetShareId(uri) is not null;

    private static string? GetShareId(Uri uri)
    {
        var value = PlaylistShareLink.Query(uri, IsPlaylist(uri) ? "playlist_id" : "album_id");
        return !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit)
            && long.TryParse(value, out var id) && id > 0
            ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static string? ExtractRouterData(string html)
    {
        var marker = RouterDataMarkerRegex().Match(html);
        if (!marker.Success)
            return null;

        var start = marker.Index + marker.Length;
        while (start < html.Length && char.IsWhiteSpace(html[start]))
            start++;
        if (start >= html.Length || html[start] != '{')
            return null;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var index = start; index < html.Length; index++)
        {
            var character = html[index];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (character == '\\')
                    escaped = true;
                else if (character == '"')
                    inString = false;
                continue;
            }

            if (character == '"')
                inString = true;
            else if (character == '{')
                depth++;
            else if (character == '}' && --depth == 0)
                return html[start..(index + 1)];
        }

        return null;
    }

    private static List<string> ReadArtists(JsonElement element)
    {
        var artists = new List<string>();
        if (!element.TryGetProperty("artists", out var values) || values.ValueKind != JsonValueKind.Array)
            return artists;

        foreach (var value in values.EnumerateArray())
        {
            var name = GetString(value, "name");
            if (!string.IsNullOrWhiteSpace(name))
                artists.Add(name.Trim());
        }

        return artists;
    }

    private static string? GetCoverUrl(JsonElement albumInfo)
    {
        if (!albumInfo.TryGetProperty("url_cover", out var cover)
            || !cover.TryGetProperty("urls", out var urls)
            || urls.ValueKind != JsonValueKind.Array
            || urls.GetArrayLength() == 0)
            return null;

        var baseUrl = urls[0].ValueKind == JsonValueKind.String ? urls[0].GetString() : null;
        var uri = GetString(cover, "uri");
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(uri))
            return null;

        var template = GetString(cover, "template_prefix");
        var suffix = string.IsNullOrWhiteSpace(template)
            ? string.Empty
            : $"~{template}-crop-center:720:720.jpg";
        return $"{baseUrl.TrimEnd('/')}/{uri}{suffix}";
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? GetAlbumTitle(JsonElement track)
    {
        if (!track.TryGetProperty("album", out var album))
            return null;
        if (album.ValueKind == JsonValueKind.String)
            return album.GetString();
        return album.ValueKind == JsonValueKind.Object ? GetString(album, "name") : null;
    }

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

    [GeneratedRegex(@"_ROUTER_DATA\s*=\s*", RegexOptions.CultureInvariant)]
    private static partial Regex RouterDataMarkerRegex();

}
