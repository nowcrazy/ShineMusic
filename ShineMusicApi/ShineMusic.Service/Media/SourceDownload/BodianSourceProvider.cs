using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>
/// 独立 Bodian provider。仅参考 UNM 0.29.0 的 comprehensive 查询、广告确认及签名协议；
/// 不使用其 select、缓存身份、insure 或第三方代理。身份确认与音频实测交给现有 job。
/// 注册为单例以共享串行请求限速；命名客户端须使用 PublicAudioHttpTransport.CreateHandler() 禁止重定向/Cookie。
/// </summary>
public sealed partial class BodianSourceProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<BodianSourceOptions> options) : IMusicSourceProvider, IDisposable
{
    public const string HttpClientName = "bodian";
    private const string UnavailableMessage = "Bodian 音源暂不可用。";
    private const string SearchEndpoint = "http://search.kuwo.cn/r.s";
    private const string DetailEndpoint = "http://wapi.kuwo.cn/api/www/music/musicInfo";
    private const string ApiEndpoint = "http://bd-api.kuwo.cn";
    // UNM 0.29.0 使用的匿名广告协议常量（非账号凭据）。播放请求另用当前时间签名。
    private const string AdvertPath = "/api/service/advert/watch?uid=-1&token=&timestamp=1724306124436&sign=15a676d66285117ad714e8c8371691da";
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly string _deviceId = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString(CultureInfo.InvariantCulture);
    private readonly string _qimei = Guid.NewGuid().ToString("N");
    private long _lastRequestStarted;

    public string Provider => "bodian";
    public bool IsEnabled => options.Value.Enabled;
    public string? DisabledReason => IsEnabled ? null : "Bodian 音源未启用（SourceDownload:Bodian:Enabled=false）。";

    public Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            if (string.IsNullOrWhiteSpace(query) || limit <= 0) return [];
            if (query.Length > 512) throw Unavailable();
            var url = SearchEndpoint + "?&correct=1&vipver=1&stype=comprehensive&encoding=utf8"
                + "&rformat=json&mobi=1&show_copyright_off=1&searchapi=6&all="
                + Uri.EscapeDataString(query.Replace(" - ", " ", StringComparison.Ordinal));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var document = await SendJsonAsync(request, token);
            if (!document.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return [];
            var results = new List<SourceSearchResult>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var section in content.EnumerateArray())
            {
                if (section.ValueKind != JsonValueKind.Object
                    || !section.TryGetProperty("musicpage", out var page) || page.ValueKind != JsonValueKind.Object
                    || !page.TryGetProperty("abslist", out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in list.EnumerateArray())
                {
                    var rawId = Text(entry, "MUSICRID");
                    if (!rawId.StartsWith("MUSIC_", StringComparison.Ordinal) || !TryId(rawId, out var id)) continue;
                    var result = MapTrack(entry, id, search: true);
                    if (result is null || !seen.Add(id)) continue;
                    results.Add(result);
                    if (results.Count >= Math.Clamp(limit, 1, 50)) return results.ToArray();
                }
            }
            return results.ToArray();
        }, cancellationToken);

    public Task<SourceSearchResult?> GetTrackAsync(string providerTrackId, CancellationToken cancellationToken) =>
        ExecuteAsync<SourceSearchResult?>(async token =>
        {
            var id = RequireId(providerTrackId);
            using var request = new HttpRequestMessage(HttpMethod.Get, DetailEndpoint + "?mid=" + id);
            using var document = await SendJsonAsync(request, token);
            var root = document.RootElement;
            if (root.TryGetProperty("code", out _) && Text(root, "code") != "200") return null;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            // 独立详情若提供原生 ID，必须与请求相同，避免把别的曲目当作当前快照。
            foreach (var name in new[] { "rid", "musicrid", "musicId", "id" })
            {
                if (!data.TryGetProperty(name, out _)) continue;
                if (!TryId(Text(data, name), out var returnedId) || returnedId != id) return null;
            }
            return MapTrack(data, id, search: false);
        }, cancellationToken);

    public Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var id = RequireId(providerTrackId);
            // 顺序与 UNM 0.29.0 一致：先签好播放请求，再广告确认，最后取链；不请求 FLAC。
            var audioUrl = Sign(ApiEndpoint + "/api/play/music/v2/audioUrl?&br=320kmp3&musicId=" + id);
            using (var advert = ApiRequest(HttpMethod.Post, ApiEndpoint + AdvertPath))
            {
                advert.Headers.TryAddWithoutValidation("qimei36", _qimei);
                advert.Content = new StringContent("{\"type\":5,\"subType\":5,\"musicId\":0,\"adToken\":\"\"}", Encoding.UTF8, "application/json");
                using var confirmation = await SendJsonAsync(advert, token);
                RequireSuccess(confirmation.RootElement);
            }
            using var request = ApiRequest(HttpMethod.Get, audioUrl);
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "1.0.1.114");
            using var document = await SendJsonAsync(request, token);
            RequireSuccess(document.RootElement);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw Unavailable();
            var downloadUrl = Text(data, "audioUrl");
            if (!IsAudioUri(downloadUrl)) throw Unavailable();
            var bitrate = DeclaredBitrate(data);
            var tier = bitrate is { } rate ? rate.ToString(CultureInfo.InvariantCulture) + "kbps" : "unknown";
            // 标识仅含原生数字 ID 与上游实际声明档位，绝不含签名直链；未知不冒充请求的 320k。
            var resource = $"bodian:{id}:mp3:{tier}";
            return new SourceDownloadInfo(downloadUrl, "mp3", false, bitrate,
                bitrate is >= 256 ? SourceQualities.High : bitrate is > 0 ? SourceQualities.Standard : "unknown")
            {
                ResolverId = resource,
                ResourceId = resource,
                UseIsolatedDownloadClient = true
            };
        }, cancellationToken);

    public Task<bool> CanDownloadAsync(string providerTrackId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 不为搜索结果逐首重复广告/取链。关闭时拒绝，启用时只检查 ID。
        return Task.FromResult(IsEnabled && TryId(providerTrackId, out _));
    }

    private async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsEnabled) throw Unavailable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 1, 30)));
        var entered = false;
        try
        {
            await _requestGate.WaitAsync(timeout.Token);
            entered = true;
            if (!IsEnabled) throw Unavailable();
            return await action(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Unavailable(); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            // 不附带 inner exception：HttpClient 异常可能包含签名 URL/响应/凭据。
            throw Unavailable();
        }
        finally
        {
            if (entered) _requestGate.Release();
        }
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var interval = Math.Clamp(options.Value.MinRequestIntervalMilliseconds, 100, 5000);
        if (_lastRequestStarted != 0)
        {
            var remaining = interval - Stopwatch.GetElapsedTime(_lastRequestStarted).TotalMilliseconds;
            if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        _lastRequestStarted = Stopwatch.GetTimestamp();
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) throw Unavailable();
        // 重定向必须由命名客户端禁用；同时拒绝已被错误配置的客户端自动跟随到其他 URI。
        if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != request.RequestUri) throw Unavailable();
        var maxBytes = Math.Clamp(options.Value.MaxResponseBytes, 4096, 2097152);
        if (response.Content.Headers.ContentLength is { } length && length > maxBytes) throw Unavailable();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxBytes + 1 - (int)buffer.Length)), cancellationToken);
            if (count == 0) break;
            if (buffer.Length + count > maxBytes) throw Unavailable();
            buffer.Write(chunk, 0, count);
        }
        if (buffer.Length == 0) throw Unavailable();
        var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw Unavailable();
    }

    private HttpRequestMessage ApiRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "Dart/2.19 (dart:io)");
        request.Headers.TryAddWithoutValidation("plat", "ar");
        request.Headers.TryAddWithoutValidation("channel", "aliopen");
        request.Headers.TryAddWithoutValidation("devid", _deviceId);
        request.Headers.TryAddWithoutValidation("ver", "3.9.0");
        return request;
    }

    private static string Sign(string url)
    {
        var signed = url + "&timestamp=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var sorted = signed[(signed.IndexOf('?') + 1)..].Where(char.IsAsciiLetterOrDigit).Order().ToArray();
        var input = "kuwotest" + new string(sorted) + new Uri(url).AbsolutePath;
        // MD5 是上游协议校验，非安全哈希或凭据存储。
#pragma warning disable CA5351
        var sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
#pragma warning restore CA5351
        return signed + "&sign=" + sign;
    }

    private SourceSearchResult? MapTrack(JsonElement entry, string id, bool search)
    {
        var title = Clean(Text(entry, search ? "SONGNAME" : "name"));
        if (string.IsNullOrWhiteSpace(title)) return null;
        var artists = Clean(Text(entry, search ? "ARTIST" : "artist"))
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var album = Clean(Text(entry, search ? "ALBUM" : "album"));
        var durationText = Text(entry, search ? "DURATION" : "duration");
        long? duration = long.TryParse(durationText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is > 0 and <= 86400 ? seconds * 1000 : null;
        return new SourceSearchResult(Provider, id, title, artists, string.IsNullOrWhiteSpace(album) ? null : album,
            duration, [], null, "https://www.kuwo.cn/play_detail/" + id, null, "unknown", false,
            SourceReleaseYearParser.FromJson(entry, "releaseYear", "releaseDate", "publishTime", "year"));
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : string.Empty;

    private static string Clean(string value) => WebUtility.HtmlDecode(HighlightRegex().Replace(value, string.Empty)).Trim();

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex HighlightRegex();

    private static bool TryId(string? value, out string id)
    {
        id = string.Empty;
        if (value is null) return false;
        var digits = value.StartsWith("MUSIC_", StringComparison.Ordinal) ? value[6..] : value;
        if (digits.Length is < 1 or > 20 || !digits.All(char.IsAsciiDigit)
            || !ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric == 0) return false;
        id = numeric.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static string RequireId(string? value) => TryId(value, out var id) ? id : throw Unavailable();

    private static void RequireSuccess(JsonElement root)
    {
        if (Text(root, "code") != "200") throw Unavailable();
    }

    private static int? DeclaredBitrate(JsonElement data)
    {
        if (int.TryParse(Text(data, "bitrateKbps"), NumberStyles.None, CultureInfo.InvariantCulture, out var kbps))
            return kbps is >= 8 and <= 320 ? kbps : null;
        if (!int.TryParse(Text(data, "bitrate"), NumberStyles.None, CultureInfo.InvariantCulture, out var rate)) return null;
        if (rate >= 8000 && rate % 1000 == 0) rate /= 1000;
        return rate is >= 8 and <= 320 ? rate : null;
    }

    private static bool IsAudioUri(string value) => value.Length is > 0 and <= 8192
        && !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character == '\\')
        && PublicAudioHttpTransport.IsAllowedUri(value)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsDefaultPort && string.IsNullOrEmpty(uri.Fragment)
        && !uri.AbsolutePath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)
        && !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    private static SourceUnavailableException Unavailable() => new(UnavailableMessage);

    public void Dispose() => _requestGate.Dispose();
}
