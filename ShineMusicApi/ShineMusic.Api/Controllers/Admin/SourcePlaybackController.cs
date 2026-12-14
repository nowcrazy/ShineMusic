using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Extensions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;

namespace ShineMusic.Api.Controllers;

/// <summary>管理员直接播放外部完整音频，不创建下载任务或曲库条目。</summary>
[ApiController]
[Route("api/v1/admin/source-providers/{provider}/tracks/{trackId}/stream")]
[Authorize(Roles = "admin")]
[FeatureGate(nameof(FeatureOptions.SourceDownload))]
[Tags("Admin Source Providers")]
public sealed class SourcePlaybackController : ControllerBase
{
    [HttpGet(Name = "StreamSourceTrack")]
    public async Task<IResult> Stream(
        string provider, string trackId, ProviderAccessService access,
        IHttpClientFactory clients, IOptions<SourceDownloadOptions> options,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(trackId) || trackId.Length > 128)
            return ApiResults.ValidationError(HttpContext, "trackId", "A valid source track ID is required.");
        if (!access.IsDownloadConfigured(provider))
            return Failure(StatusCodes.Status409Conflict, "该音源未启用音频播放能力。");

        RangeHeaderValue? range = null;
        if (Request.Headers.TryGetValue("Range", out var rangeValue)
            && (!RangeHeaderValue.TryParse(rangeValue.ToString(), out range)
                || range.Unit != "bytes" || range.Ranges.Count != 1))
            return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        RangeConditionHeaderValue? ifRange = null;
        if (range is not null && Request.Headers.TryGetValue("If-Range", out var ifRangeValue)
            && !RangeConditionHeaderValue.TryParse(ifRangeValue.ToString(), out ifRange))
            return ApiResults.ValidationError(HttpContext, "If-Range", "A valid range validator is required.");

        IMusicDownloadProvider source;
        try { source = access.RequireDownloadProvider(provider); }
        catch (SourceUnavailableException)
        {
            return Failure(StatusCodes.Status503ServiceUnavailable, "该音源暂时不可用，请稍后重试。");
        }

        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.Download.TimeoutSeconds, 1, 600)));
        HttpClient? client = null;
        HttpResponseMessage? upstream = null;
        var transferred = false;
        try
        {
            var audio = await ResolveAudioAsync(source, trackId, timeout.Token);
            if (audio is null)
                return Failure(StatusCodes.Status404NotFound, "该歌曲暂无可播放的完整音频。");
            var contentType = AudioContentType(audio.Container);
            if (audio.VerifiedPlaybackFilePath is not null && contentType is not null)
            {
                var stream = new FileStream(audio.VerifiedPlaybackFilePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                Response.Headers["X-Audio-Source"] = audio.ResolverId;
                Response.Headers["X-Audio-Quality"] = audio.Quality;
                if (audio.BitrateKbps is > 0)
                    Response.Headers["X-Audio-Bitrate-Kbps"] = audio.BitrateKbps.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Stream(stream, contentType, enableRangeProcessing: true);
            }
            if (contentType is null || !PublicAudioHttpTransport.IsAllowedUri(audio.DownloadUrl))
                return Failure(StatusCodes.Status502BadGateway, "音源未返回可播放的音频，请稍后重试。");

            client = clients.CreateClient(PublicAudioHttpTransport.DownloadHttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, audio.DownloadUrl);
            request.Headers.Accept.ParseAdd("audio/*");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Range = range;
            request.Headers.IfRange = ifRange;
            upstream = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (upstream.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                var rejectedRange = upstream.Content.Headers.ContentRange;
                if (rejectedRange is { Unit: "bytes", HasRange: false, HasLength: true })
                    Response.Headers.ContentRange = rejectedRange.ToString();
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }
            if (upstream.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                return Failure(StatusCodes.Status502BadGateway, "获取音频失败，请稍后重试。");

            var mediaType = upstream.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && !mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("binary/octet-stream", StringComparison.OrdinalIgnoreCase))
                return Failure(StatusCodes.Status502BadGateway, "音源未返回可播放的音频，请稍后重试。");

            var maximumBytes = Math.Max(1, options.Value.Download.MaxFileSizeBytes);
            var contentLength = upstream.Content.Headers.ContentLength;
            var contentRange = upstream.Content.Headers.ContentRange;
            if (upstream.StatusCode == HttpStatusCode.PartialContent
                && (range is null || !MatchesRequestedRange(range, contentRange)
                    || contentLength.HasValue && contentLength != contentRange!.To - contentRange.From + 1))
                return Failure(StatusCodes.Status502BadGateway, "音源返回的音频范围无效，请重试播放。");
            if (contentLength > maximumBytes || contentRange?.Length > maximumBytes)
                return Failure(StatusCodes.Status502BadGateway, "音频超过当前播放大小限制。");

            var result = new AudioStreamResult(upstream, client, timeout, contentType, maximumBytes);
            transferred = true;
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Failure(StatusCodes.Status504GatewayTimeout, "加载音频超时，请重试播放。");
        }
        catch (SourceUnavailableException)
        {
            return Failure(StatusCodes.Status404NotFound, "该歌曲暂无可播放的完整音频。");
        }
        catch (ArgumentException)
        {
            return ApiResults.ValidationError(HttpContext, "trackId", "A valid source track ID is required.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return Failure(StatusCodes.Status502BadGateway, "获取音频失败，请稍后重试。");
        }
        finally
        {
            if (!transferred)
            {
                upstream?.Dispose();
                client?.Dispose();
                timeout.Dispose();
            }
        }
    }

    private IResult Failure(int status, string message) =>
        ApiResults.Error(HttpContext, status, ErrorCodes.SourceUnavailable, message);

    private static async Task<SourceDownloadInfo?> ResolveAudioAsync(
        IMusicDownloadProvider source, string trackId, CancellationToken cancellationToken)
    {
        if (source is ISourcePlaybackProvider playback)
            return await playback.ResolvePlaybackAsync(trackId, cancellationToken);
        if (source is ILazySourceDownloadProvider lazy)
        {
            await foreach (var audio in lazy.ResolveDownloadCandidatesLazilyAsync(trackId,
                [AudioQualityLevel.High320K, AudioQualityLevel.Below320K], cancellationToken))
                return audio;
            return null;
        }
        var resolved = await source.DownloadAsync(new DownloadRequest(trackId,
            AudioQualityLevel.High320K, string.Empty, string.Empty), cancellationToken);
        return resolved.Candidate;
    }

    private static bool MatchesRequestedRange(RangeHeaderValue requested, ContentRangeHeaderValue? actual)
    {
        if (actual is not { Unit: "bytes", HasRange: true, Length: { } length, From: { } first, To: { } last }
            || first > last || last >= length)
            return false;
        var part = requested.Ranges.Single();
        if (part.From is { } start)
            return first == start && last == Math.Min(part.To ?? length - 1, length - 1);
        return part.To is > 0 && first == Math.Max(0, length - part.To.Value)
            && last == length - 1;
    }

    private static string? AudioContentType(string container) => container.ToLowerInvariant() switch
    {
        "mp3" => "audio/mpeg",
        "aac" => "audio/aac",
        "m4a" or "alac" or "mp4" => "audio/mp4",
        "flac" => "audio/flac",
        "wav" => "audio/wav",
        "ogg" or "opus" => "audio/ogg",
        _ => null,
    };

    private sealed class AudioStreamResult(
        HttpResponseMessage upstream, HttpClient client, CancellationTokenSource timeout,
        string contentType, long maximumBytes) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => (int)upstream.StatusCode;

        public async Task ExecuteAsync(HttpContext context)
        {
            using (upstream)
            using (client)
            using (timeout)
            {
                var response = context.Response;
                response.StatusCode = (int)upstream.StatusCode;
                response.ContentType = contentType;
                response.ContentLength = upstream.Content.Headers.ContentLength;
                response.Headers.CacheControl = "private, no-store";
                response.Headers.XContentTypeOptions = "nosniff";
                if (upstream.Content.Headers.ContentRange is { } range)
                    response.Headers.ContentRange = range.ToString();
                if (upstream.Headers.AcceptRanges.Contains("bytes"))
                    response.Headers.AcceptRanges = "bytes";
                if (upstream.Headers.ETag is { } etag)
                    response.Headers.ETag = etag.ToString();
                if (upstream.Content.Headers.LastModified is { } modified)
                    response.Headers.LastModified = modified.ToString("R");

                await using var stream = await upstream.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long copied = 0;
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(), timeout.Token)) != 0)
                    {
                        copied += read;
                        if (copied > maximumBytes)
                        {
                            context.Abort();
                            return;
                        }
                        await response.Body.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    context.Abort();
                }
                catch (IOException)
                {
                    context.Abort();
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
        }
    }
}
