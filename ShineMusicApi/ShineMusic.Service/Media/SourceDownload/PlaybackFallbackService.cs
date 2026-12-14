using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Domain;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>网易即时播放的显式跨源替代；身份匹配和本地媒体探测通过后才提供缓存文件。</summary>
public sealed class PlaybackFallbackService(
    IHttpClientFactory clients, IOptions<SourceDownloadOptions> options, VerifiedPlaybackCache cache)
{
    public const string HttpClientName = "playback-fallback-api";
    private readonly PlaybackFallbackOptions _options = options.Value.PlaybackFallback;
    public bool IsEnabled => _options.Enabled && _options.HasValidBaseUrl;

    public async Task<SourceDownloadInfo> ResolveAsync(SourceSearchResult track, CancellationToken cancellationToken)
    {
        if (!IsEnabled || track.DurationMs is null or <= 0 || track.Artists.Count == 0)
            throw Unavailable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 120)));
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            client.DefaultRequestHeaders.Clear();
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(new Uri(_options.BaseUrl.TrimEnd('/') + "/"), "resolve"))
            {
                Content = JsonContent.Create(new { id = track.ProviderTrackId, title = track.Title,
                    artists = track.Artists, durationMs = track.DurationMs, albumTitle = track.AlbumTitle }),
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 256 * 1024)
                throw Unavailable();
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await body.ReadAsync(buffer, timeout.Token)) != 0)
            {
                if (bytes.Length + count > 256 * 1024) throw Unavailable();
                bytes.Write(buffer, 0, count);
            }
            var result = JsonSerializer.Deserialize<ResolveResponse>(bytes.ToArray(), JsonOptions);
            if (result is not { Code: 200, Candidates: not null }) throw Unavailable();
            var expected = new TrackIdentity(track.Title, track.Artists, track.DurationMs, track.AlbumTitle);
            foreach (var candidate in result.Candidates.Take(5))
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (candidate is null || candidate.Source is not ("kugou" or "migu") || string.IsNullOrWhiteSpace(candidate.Id)
                    || string.IsNullOrWhiteSpace(candidate.Title) || candidate.Artists is not { Length: > 0 }
                    || candidate.Artists.Any(string.IsNullOrWhiteSpace)
                    || candidate.DurationMs is null or <= 0 || !PublicAudioHttpTransport.IsAllowedUri(candidate.Url))
                    continue;
                var actual = new TrackIdentity(candidate.Title, candidate.Artists, candidate.DurationMs, candidate.AlbumTitle);
                if (TrackIdentityMatcher.Evaluate(expected, actual).Verdict != IdentityVerdict.Matched)
                    continue;
                // 不采信解析器声明的容器和音质。全部值来自完整文件的实际探测。
                var audio = new SourceDownloadInfo(candidate.Url!, "", false, null, SourceQualities.Standard)
                { UseIsolatedDownloadClient = true };
                try
                {
                    var key = $"{track.Provider}:{track.ProviderTrackId}:{candidate.Source}:{candidate.Id}:{track.DurationMs}";
                    var file = await cache.GetAsync(key, audio, track.DurationMs.Value, timeout.Token);
                    var lossless = AudioAdmissionPolicy.IsLosslessCodec(file.Codec);
                    return new SourceDownloadInfo(candidate.Url!, file.Container, lossless, file.BitrateKbps,
                        lossless ? SourceQualities.Lossless : file.BitrateKbps >= 256 ? SourceQualities.High : SourceQualities.Standard)
                    {
                        ResolverId = "unm-" + candidate.Source, ResourceId = $"{candidate.Source}:{candidate.Id}",
                        VerifiedPlaybackFilePath = file.Path, UseIsolatedDownloadClient = true,
                    };
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException or MediaProcessingException
                    or SourceUnavailableException)
                {
                    // 当前候选无效时继续下一个；不把上游链接或错误正文带给调用者。
                }
            }
            throw Unavailable();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AudioUrlResolutionException("resolver_timeout", "playback-fallback", true);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            throw Unavailable();
        }
    }

    private static SourceUnavailableException Unavailable() => new("暂无身份和完整时长均通过校验的替代音频。");
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private sealed record ResolveResponse(int Code, Candidate?[]? Candidates);
    private sealed record Candidate(string? Source, string? Id, string? Title, string[]? Artists,
        long? DurationMs, string? AlbumTitle, string? Url);
}
