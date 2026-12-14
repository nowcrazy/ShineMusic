using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceDownload;

/// <summary>通过本地 api-enhanced 源码服务获取网易元数据与官方音频资源。</summary>
public sealed class NeteaseEnhancedSourceProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<SourceDownloadOptions> options,
    INeteaseCredentialStore? credentials = null,
    PlaybackFallbackService? playbackFallback = null) : IMusicSourceProvider, ILazySourceDownloadProvider, ISourcePlaybackProvider
{
    public const string HttpClientName = "netease-enhanced-api";
    private const string Resolver = "netease-enhanced";
    private readonly NeteaseEnhancedOptions _options = options.Value.NeteaseEnhanced;
    private readonly NeteaseEnhancedApiClient _client = new(httpClientFactory, options, credentials);

    public string Provider => "netease";
    public bool IsEnabled => _options.Enabled && _options.HasValidBaseUrl;
    public string? DisabledReason => !_options.Enabled ? "api-enhanced 源码接入未启用。"
        : !_options.HasValidBaseUrl ? "api-enhanced 服务地址无效。" : null;

    public async Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        using var response = await RequestAsync("cloudsearch", new()
        {
            ["keywords"] = query,
            ["type"] = 1,
            ["limit"] = Math.Clamp(limit, 1, 50),
            ["offset"] = 0,
        }, cancellationToken).ConfigureAwait(false);
        var result = Property(response.RootElement, "result");
        var songs = Property(result, "songs");
        if (songs.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null && Number(result, "songCount") == 0)
            return [];
        if (songs.ValueKind != JsonValueKind.Array)
            throw ProtocolFailure();
        return songs.EnumerateArray().Select(MapTrack).Where(track => track is not null)
            .Cast<SourceSearchResult>().Take(Math.Clamp(limit, 1, 50)).ToArray();
    }

    public async Task<SourceSearchResult?> GetTrackAsync(string providerTrackId, CancellationToken cancellationToken)
    {
        var id = ValidateId(providerTrackId);
        using var response = await RequestAsync("song/detail", new() { ["ids"] = id }, cancellationToken).ConfigureAwait(false);
        var songs = Property(response.RootElement, "songs");
        if (songs.ValueKind != JsonValueKind.Array)
            throw ProtocolFailure();
        return songs.EnumerateArray().Select(MapTrack)
            .FirstOrDefault(track => track?.ProviderTrackId == id);
    }

    public async Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken)
        => await ResolveLevelAsync(ValidateId(providerTrackId), "exhigh", cancellationToken).ConfigureAwait(false)
            ?? throw new SourceUnavailableException("网易未提供该歌曲的完整可下载资源，请核对账号权限。");

    public async Task<SourceDownloadInfo> ResolvePlaybackAsync(string providerTrackId, CancellationToken cancellationToken)
    {
        var id = ValidateId(providerTrackId);
        foreach (var level in new[] { "exhigh", "higher", "standard" })
        {
            try
            {
                var audio = await ResolveLevelAsync(id, level, cancellationToken, playback: true).ConfigureAwait(false);
                if (audio is not null)
                    return audio;
            }
            catch (Exception exception) when (playbackFallback is { IsEnabled: true }
                && exception is AudioUrlResolutionException or SourceUnavailableException)
            {
                // 官方暂时故障或权限不足时仍允许匿名替代；取消不属于可回退错误。
                cancellationToken.ThrowIfCancellationRequested();
                break;
            }
        }
        if (playbackFallback is { IsEnabled: true })
        {
            // 替代来源只接收公开元数据，不读取或转发网易登录态。
            using var detail = await _client.RequestAsync("song/detail", new() { ["ids"] = id },
                cancellationToken, includeStoredCookie: false).ConfigureAwait(false);
            var songs = Property(detail.RootElement, "songs");
            var track = songs.ValueKind == JsonValueKind.Array
                ? songs.EnumerateArray().Select(MapTrack).FirstOrDefault(value => value?.ProviderTrackId == id) : null;
            if (track is not null)
                return await playbackFallback.ResolveAsync(track, cancellationToken).ConfigureAwait(false);
        }
        throw new SourceUnavailableException("网易未提供该歌曲的完整可播放资源，请连接有相应权限的网易账号。");
    }

    public async IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(
        string providerTrackId, IReadOnlyList<AudioQualityLevel> qualityChain,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(qualityChain);
        var id = ValidateId(providerTrackId);
        var levels = qualityChain.Select(quality => quality switch
        {
            AudioQualityLevel.Lossless => "lossless",
            AudioQualityLevel.High320K => "exhigh",
            AudioQualityLevel.Below320K => "higher",
            _ => null,
        }).Where(level => level is not null).Distinct(StringComparer.Ordinal);
        var found = false;
        foreach (var level in levels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = await ResolveLevelAsync(id, level!, cancellationToken).ConfigureAwait(false);
            if (candidate is null)
                continue;
            found = true;
            yield return candidate;
        }
        if (!found)
            throw new SourceUnavailableException("网易未提供符合请求音质的完整音频资源。");
    }

    public async Task<SourceDownloadInfo?> RefreshDownloadAsync(
        string providerTrackId, SourceDownloadInfo previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var id = ValidateId(providerTrackId);
        var prefix = "netease:" + id + ":";
        if (previous.ResolverId != Resolver || previous.ResourceId is null
            || !previous.ResourceId.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var level = previous.ResourceId[prefix.Length..];
        if (level is not ("exhigh" or "higher" or "lossless"))
            return null;
        return await ResolveLevelAsync(id, level, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SourceDownloadInfo?> ResolveLevelAsync(string id, string level,
        CancellationToken cancellationToken, bool playback = false)
    {
        var parameters = new Dictionary<string, object> { ["id"] = id, ["level"] = level };
        if (playback)
            parameters["unblock"] = "false";
        using var response = await RequestAsync(playback ? "song/url/v1" : "song/download/url/v1",
            parameters, cancellationToken).ConfigureAwait(false);
        var data = Property(response.RootElement, "data");
        if (!playback)
        {
            if (data.ValueKind != JsonValueKind.Object)
                throw ProtocolFailure();
            return MapAudio(data, id, level, playback: false);
        }
        if (data.ValueKind != JsonValueKind.Array)
            throw ProtocolFailure();
        foreach (var item in data.EnumerateArray())
        {
            var audio = MapAudio(item, id, level, playback: true);
            if (audio is not null)
                return audio;
        }
        return null;
    }

    private static SourceDownloadInfo? MapAudio(JsonElement item, string id, string level, bool playback)
    {
        if (Id(item) != id || Number(item, "code") != 200)
            return null;
        var trial = Property(item, "freeTrialInfo");
        if (trial.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && !(trial.ValueKind == JsonValueKind.String && trial.GetString() == "null"))
            return null;
        if (Number(item, "freeTrialPrivilege", "resConsumable") is > 0)
            return null;
        var url = Text(item, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        var container = Text(item, "type")?.ToLowerInvariant() ?? string.Empty;
        var bitrate = Number(item, "br") is > 0 and <= int.MaxValue
            ? (int?)(Number(item, "br")!.Value / 1000) : null;
        var isLossless = container is "flac" or "wav" or "alac";
        var expiry = Number(item, "expi");
        return new SourceDownloadInfo(url!, container, isLossless, bitrate,
            isLossless ? SourceQualities.Lossless : bitrate is >= 256 ? SourceQualities.High : SourceQualities.Standard)
        {
            ResolverId = Resolver,
            ResourceId = playback ? $"netease:playback:{id}:{level}" : $"netease:{id}:{level}",
            ExpiresAtUtc = expiry is > 0 and <= 86400 ? DateTimeOffset.UtcNow.AddSeconds(expiry.Value) : null,
            UseIsolatedDownloadClient = true,
        };
    }

    private Task<JsonDocument> RequestAsync(string path, Dictionary<string, object> parameters, CancellationToken cancellationToken) =>
        _client.RequestAsync(path, parameters, cancellationToken);

    private static SourceSearchResult? MapTrack(JsonElement song)
    {
        var id = Id(song);
        var title = Text(song, "name");
        if (id is null || string.IsNullOrWhiteSpace(title))
            return null;
        var artistsElement = Property(song, "ar");
        var artists = artistsElement.ValueKind == JsonValueKind.Array
            ? artistsElement.EnumerateArray().Select(artist => Text(artist, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>().ToArray() : [];
        var lossless = Property(song, "sq").ValueKind == JsonValueKind.Object;
        var bitrate = Number(song, "h", "br");
        var timestamp = Number(song, "publishTime");
        var year = timestamp is > 0 and <= 253402300799999
            ? (int?)DateTimeOffset.FromUnixTimeMilliseconds(timestamp.Value).Year : null;
        return new SourceSearchResult("netease", id, title, artists, Text(song, "al", "name"),
            Number(song, "dt"), [], Text(song, "al", "picUrl"),
            "https://music.163.com/song?id=" + id, null,
            lossless ? SourceQualities.Lossless : bitrate is >= 256000 ? SourceQualities.High : SourceQualities.Standard,
            lossless, year);
    }

    private static string ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new ArgumentException("网易歌曲 ID 必须是正整数。", nameof(id));
        return number.ToString(CultureInfo.InvariantCulture);
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name, string? child = null)
    {
        var value = Property(element, name);
        if (child is not null) value = Property(value, child);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long? Number(JsonElement element, string name, string? child = null)
    {
        var value = Property(element, name);
        if (child is not null) value = Property(value, child);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
    }

    private static string? Id(JsonElement element)
    {
        var value = Property(element, "id");
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number > 0)
            return number.ToString(CultureInfo.InvariantCulture);
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None,
            CultureInfo.InvariantCulture, out number) && number > 0)
            return number.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static AudioUrlResolutionException ProtocolFailure() => new("resolver_invalid_response", Resolver, false);
}
