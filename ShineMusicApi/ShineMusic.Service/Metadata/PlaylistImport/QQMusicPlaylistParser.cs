// 职责：QQ 音乐歌单解析器。
// 端点：c.y.qq.com/v8/fcg-bin/fcg_v8_playlist_cp.fcg?id={disstid}&format=json&newsong=1&platform=h5
// （Referer 必须为 y.qq.com，公开歌单免登录）；响应 cdlist[0].songlist 含
// songname / singer[].name / albumname / interval(秒) / songmid。
// 支持桌面/移动端歌单长链、c6.y.qq.com 分享短链及包含链接的分享文案。

using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>QQ 音乐歌单解析器（命名 HttpClient "qqmusic"）。</summary>
public sealed class QQMusicPlaylistParser(IHttpClientFactory httpClientFactory) : IPlaylistParser
{
    /// <summary>注册到 IHttpClientFactory 的命名客户端名称。</summary>
    public const string HttpClientName = "qqmusic";

    private const string ApiBase = "https://c.y.qq.com/v8/fcg-bin/fcg_v8_playlist_cp.fcg";

    /// <inheritdoc />
    public string Platform => "qqmusic";

    /// <inheritdoc />
    public bool CanHandle(string url) => ExtractShareUri(url) is not null;

    /// <inheritdoc />
    public async Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken)
    {
        var uri = ExtractShareUri(url)
            ?? throw new PlaylistParseException("无法从分享内容中识别 QQ 音乐歌单链接。");
        if (IsShortUri(uri))
            uri = await PlaylistShareLink.ResolveAsync(httpClientFactory, uri, IsAllowedUri,
                candidate => ExtractPlaylistId(candidate) is not null, "QQ 音乐", cancellationToken);
        var id = ExtractPlaylistId(uri)
            ?? throw new PlaylistParseException("无法从链接中识别 QQ 音乐歌单 ID。");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var raw = await PlaylistHttpText.GetStringAsync(
            client, $"{ApiBase}?id={id}&format=json&newsong=1&platform=h5", cancellationToken);

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var payload = root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
                ? data
                : root;
        if (!payload.TryGetProperty("cdlist", out var cdlist)
            || cdlist.ValueKind != JsonValueKind.Array
            || cdlist.GetArrayLength() == 0)
            throw new PlaylistParseException("歌单解析失败，请确认链接为公开歌单后重试。");

        var first = cdlist[0];
        var name = GetString(first, "dissname") ?? $"QQ 音乐歌单 {id}";
        var cover = GetString(first, "logo");
        var description = GetString(first, "desc");

        var items = new List<ParsedPlaylistTrack>();
        if (first.TryGetProperty("songlist", out var songlist) && songlist.ValueKind == JsonValueKind.Array)
        {
            foreach (var song in songlist.EnumerateArray())
            {
                var title = GetString(song, "songname")
                    ?? GetString(song, "title")
                    ?? GetString(song, "name");
                if (string.IsNullOrWhiteSpace(title))
                    throw new PlaylistParseException("QQ 音乐歌单包含缺少标题的曲目，未能完整解析。");
                var artists = new List<string>();
                if (song.TryGetProperty("singer", out var singerArray) && singerArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var singer in singerArray.EnumerateArray())
                    {
                        var singerName = GetString(singer, "name");
                        if (!string.IsNullOrWhiteSpace(singerName))
                            artists.Add(singerName.Trim());
                    }
                }
                int? durationMs = GetInt(song, "interval") is { } seconds ? seconds * 1000 : null;
                var mid = GetString(song, "songmid") ?? GetString(song, "mid");
                if (artists.Count == 0 || string.IsNullOrWhiteSpace(mid))
                    throw new PlaylistParseException("QQ 音乐曲目缺少艺人或来源编号，未能完整解析。");
                var album = GetString(song, "albumname");
                if (album is null
                    && song.TryGetProperty("album", out var albumElement)
                    && albumElement.ValueKind == JsonValueKind.Object)
                    album = GetString(albumElement, "name");
                items.Add(new ParsedPlaylistTrack(
                    System.Net.WebUtility.HtmlDecode(title).Trim(),
                    artists,
                    album,
                    durationMs,
                    mid,
                    mid is null ? null : $"https://y.qq.com/n/ryqq/songDetail/{mid}"));
            }
        }
        var expectedTrackCount = GetInt(first, "total_song_num") ?? GetInt(first, "songnum") ?? GetInt(first, "cur_song_num");
        if (expectedTrackCount is null or <= 0 or > 10000 || items.Count != expectedTrackCount.Value
            || (GetInt(first, "cur_song_num") is { } current && current != items.Count))
            throw new PlaylistParseException("QQ 音乐歌单数量不完整或仅返回一页，未能完整解析。");
        if (items.Select(t => t.SourceTrackId).Distinct().Count() != items.Count)
            throw new PlaylistParseException("QQ 音乐歌单包含重复曲目编号，未能完整解析。");
        return new ParsedPlaylist(name.Trim(), cover, description, items) { ExpectedTrackCount = expectedTrackCount };
    }

    private static bool IsAllowedUri(Uri uri) => PlaylistShareLink.IsWebUri(uri)
        && PlaylistShareLink.IsHost(uri, "y.qq.com", "i.y.qq.com", "i2.y.qq.com", "c.y.qq.com", "c6.y.qq.com");

    private static bool IsShortUri(Uri uri) => IsAllowedUri(uri)
        && uri.AbsolutePath.Equals("/base/fcgi-bin/u", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(PlaylistShareLink.Query(uri, "__"));

    private static Uri? ExtractShareUri(string text) => PlaylistShareLink.Extract(text,
        uri => IsAllowedUri(uri) && (IsShortUri(uri) || ExtractPlaylistId(uri) is not null));

    /// <summary>仅在歌单页面读取 ID，避免误把单曲、专辑或用户编号当作歌单。</summary>
    private static string? ExtractPlaylistId(Uri uri)
    {
        if (!IsAllowedUri(uri)) return null;
        var path = uri.AbsolutePath;
        var pathMatch = Regex.Match(path, @"(?:^|/)playlist(?:/detail)?/(\d+)(?:\.html)?/?$",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        string? id = pathMatch.Success ? pathMatch.Groups[1].Value : null;
        if (id is null && (path.EndsWith("/playsquare.html", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/taoge.html", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/playlist.html", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/taoge/index.html", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/playlist", StringComparison.OrdinalIgnoreCase)))
            id = PlaylistShareLink.Query(uri, "playlistid", "disstid", "id");
        return id is not null && id.All(char.IsAsciiDigit) && long.TryParse(id, out var number) && number > 0
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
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
}
