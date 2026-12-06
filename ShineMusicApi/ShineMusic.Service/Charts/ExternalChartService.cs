using System.Collections.Concurrent;
using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Service.PlaylistImport;

namespace ShineMusic.Service.Charts;

/// <summary>Read-only public chart snapshots. Never downloads audio or stores personal playlists.</summary>
public sealed class ExternalChartService(IHttpClientFactory clients, ILogger<ExternalChartService> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, CacheEntry> cache = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();
    private sealed record CacheEntry(ExternalChartDto Value, DateTimeOffset RetryAt);
    private sealed record Definition(string Id, string Title, string Source, string RemoteId);
    private static readonly Definition[] Definitions = [
        new("netease-hot", "网易云热歌榜", "netease", "3778678"),
        new("netease-rising", "网易云飙升榜", "netease", "19723756"),
        new("netease-new", "网易云新歌榜", "netease", "3779629"),
        new("qq-hot", "QQ音乐热歌榜", "qq", "26"),
        new("qq-rising", "QQ音乐飙升榜", "qq", "62"),
        new("qq-new", "QQ音乐新歌榜", "qq", "27")];

    public async Task<ExternalChartsDto> GetAsync(string source, CancellationToken cancellationToken)
    {
        if (source is not ("netease" or "qq")) throw new ArgumentException("Unknown chart source.", nameof(source));
        var items = await Task.WhenAll(Definitions.Where(d => d.Source == source).Select(d => GetChartAsync(d, cancellationToken)));
        return new(source, items);
    }

    private async Task<ExternalChartDto> GetChartAsync(Definition definition, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(definition.Id, out var fresh) && fresh.RetryAt > clock.GetUtcNow()) return fresh.Value;
        var gate = gates.GetOrAdd(definition.Id, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(definition.Id, out fresh) && fresh.RetryAt > clock.GetUtcNow()) return fresh.Value;
            var sourceUrl = definition.Source == "netease"
                ? $"https://music.163.com/#/discover/toplist?id={definition.RemoteId}"
                : $"https://y.qq.com/n/ryqq/toplist/{definition.RemoteId}";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                var client = clients.CreateClient(definition.Source == "netease" ? NeteasePlaylistParser.HttpClientName : QQMusicPlaylistParser.HttpClientName);
                string url;
                if (definition.Source == "netease") url = $"https://music.163.com/api/playlist/detail?id={definition.RemoteId}";
                else
                {
                    var data = JsonSerializer.Serialize(new { comm = new { ct = 24, cv = 0 }, req_0 = new { module = "musicToplist.ToplistInfoServer", method = "GetDetail",
                        param = new { topid = int.Parse(definition.RemoteId), num = 300, offset = 0 } } });
                    url = "https://u.y.qq.com/cgi-bin/musicu.fcg?format=json&data=" + Uri.EscapeDataString(data);
                }
                var raw = await client.GetStringAsync(url, timeout.Token);
                var parsed = definition.Source == "netease" ? ParseNetease(raw) : ParseQq(raw);
                var value = new ExternalChartDto(definition.Id, definition.Title, definition.Source, sourceUrl,
                    parsed.UpdatedAt, clock.GetUtcNow(), false, "ready", parsed.Tracks);
                cache[definition.Id] = new(value, clock.GetUtcNow().AddMinutes(30));
                return value;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException or FormatException or KeyNotFoundException or ArgumentException)
            {
                logger.LogWarning("External chart {Chart} unavailable ({Reason}); preserving its last successful snapshot.", definition.Id, error.GetType().Name);
                var value = fresh is null || fresh.Value.Status != "ready"
                    ? new ExternalChartDto(definition.Id, definition.Title, definition.Source, sourceUrl, null, null, false, "unavailable", [])
                    : fresh.Value with { Stale = true };
                cache[definition.Id] = new(value, clock.GetUtcNow().AddMinutes(1));
                return value;
            }
        }
        finally { gate.Release(); }
    }

    public sealed record ParsedChart(string? UpdatedAt, IReadOnlyList<ExternalChartEntryDto> Tracks);
    public static ParsedChart ParseNetease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Number(root, "code") != 200) throw new InvalidOperationException("External chart rejected.");
        var result = root.TryGetProperty("result", out var r) ? r : root.GetProperty("playlist");
        var tracks = result.GetProperty("tracks");
        var rows = tracks.EnumerateArray().Select((song, index) =>
        {
            var id = Text(song, "id") ?? throw new InvalidOperationException("Missing source ID.");
            var album = song.TryGetProperty("album", out var a) ? a : song.GetProperty("al");
            var artists = song.TryGetProperty("artists", out var names) ? names : song.GetProperty("ar");
            return new ExternalChartEntryDto(index + 1, id, Text(song, "name") ?? "", Artists(artists), Text(album, "name"),
                Number(song, "duration") ?? Number(song, "dt"), Text(album, "picUrl"), $"https://music.163.com/song?id={id}");
        }).ToArray();
        Validate(rows, Number(result, "trackCount"));
        var stamp = Long(result, "updateTime");
        return new(stamp is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(stamp.Value).ToString("O") : null, rows);
    }

    public static ParsedChart ParseQq(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Number(root, "code") != 0) throw new InvalidOperationException("External chart rejected.");
        var request = root.GetProperty("req_0");
        if (Number(request, "code") != 0) throw new InvalidOperationException("External chart rejected.");
        var data = request.GetProperty("data");
        var info = data.GetProperty("data");
        var detail = data.GetProperty("songInfoList").EnumerateArray().ToDictionary(song => Text(song, "id") ?? "");
        var rows = info.GetProperty("song").EnumerateArray().Select((ranking, index) =>
        {
            var id = Text(ranking, "songId") ?? throw new InvalidOperationException("Missing source ID.");
            if (!detail.TryGetValue(id, out var song)) throw new InvalidOperationException("Incomplete chart metadata.");
            var mid = Text(song, "mid") ?? id;
            var album = song.GetProperty("album");
            var albumMid = Text(album, "pmid") ?? Text(album, "mid");
            return new ExternalChartEntryDto(Number(ranking, "rank") ?? index + 1, mid, Text(song, "title") ?? Text(song, "name") ?? "",
                Artists(song.GetProperty("singer")), Text(album, "name"), Number(song, "interval") is { } seconds ? seconds * 1000 : null,
                string.IsNullOrEmpty(albumMid) ? null : $"https://y.gtimg.cn/music/photo_new/T002R800x800M000{albumMid}.jpg",
                $"https://y.qq.com/n/ryqq/songDetail/{mid}");
        }).ToArray();
        Validate(rows, Number(info, "totalNum"));
        return new(Text(info, "updateTime") ?? Text(info, "period"), rows);
    }

    private static void Validate(ExternalChartEntryDto[] rows, int? expected)
    {
        if (rows.Length == 0 || expected is > 0 && rows.Length != expected || rows.Any(row => string.IsNullOrWhiteSpace(row.Title) || row.Artists.Count == 0)
            || rows.Select(row => row.SourceTrackId).Distinct().Count() != rows.Length)
            throw new InvalidOperationException("Incomplete external chart.");
    }
    private static string[] Artists(JsonElement array) => array.EnumerateArray().Select(a => Text(a, "name") ?? "").Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
    private static string? Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v.ToString() : null;
    private static int? Number(JsonElement e, string key) => int.TryParse(Text(e, key), out var number) ? number : null;
    private static long? Long(JsonElement e, string key) => long.TryParse(Text(e, key), out var number) ? number : null;
}
