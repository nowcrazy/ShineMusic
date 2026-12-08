using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>Enhanced 的 JSON 协议客户端；平台凭据仅放在发送给受信服务的请求体中。</summary>
public sealed class NeteaseEnhancedApiClient(
    IHttpClientFactory httpClientFactory,
    IOptions<SourceDownloadOptions> options,
    INeteaseCredentialStore? credentials = null)
{
    private const string Resolver = "netease-enhanced";
    private readonly NeteaseEnhancedOptions _options = options.Value.NeteaseEnhanced;

    public async Task<JsonDocument> RequestAsync(string path, Dictionary<string, object> parameters,
        CancellationToken cancellationToken, bool includeStoredCookie = true,
        IReadOnlySet<int>? acceptedCodes = null)
    {
        if (!_options.Enabled || !_options.HasValidBaseUrl)
            throw new SourceUnavailableException("网易 Enhanced 服务未启用或地址配置无效。");
        cancellationToken.ThrowIfCancellationRequested();
        if (includeStoredCookie)
        {
            var cookie = credentials is null ? _options.Cookie
                : await credentials.GetCookieAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cookie))
                parameters["cookie"] = cookie;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 120)));
        parameters["timeout"] = Math.Clamp(_options.TimeoutSeconds, 1, 120) * 1000;
        using var client = httpClientFactory.CreateClient(NeteaseEnhancedSourceProvider.HttpClientName);
        // 上游缓存按 URL 区分，不按 POST body；每次请求使用独立 nonce。
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(new Uri(_options.BaseUrl.TrimEnd('/') + "/"), $"{path}?_requestNonce={Guid.NewGuid():N}"))
        {
            Content = JsonContent.Create(parameters),
        };
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw AudioUrlResolutionException.FromStatus(response.StatusCode, Resolver,
                    AudioUrlResolutionException.ReadRetryAfter(response, DateTimeOffset.UtcNow));
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            var code = Number(document.RootElement, "code");
            // login/status 的官方成功响应只有 data.code，没有根 code。
            if (code is null && path == "login/status")
                code = Number(Property(document.RootElement, "data"), "code");
            if (code is not null && (acceptedCodes?.Contains(code.Value) ?? code == 200))
                return document;
            document.Dispose();
            if (code is 401 or 403 or 301)
                throw AudioUrlResolutionException.FromStatus(HttpStatusCode.Forbidden, Resolver);
            if (code is 429 or 500 or 502 or 503 or 504)
                throw AudioUrlResolutionException.FromStatus((HttpStatusCode)code.Value, Resolver);
            if (code == 404)
                throw new SourceUnavailableException("网易未找到该资源。");
            throw ProtocolFailure();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AudioUrlResolutionException("resolver_timeout", Resolver, true);
        }
        catch (HttpRequestException exception) when (exception is not AudioUrlResolutionException)
        {
            throw new AudioUrlResolutionException("resolver_transport_failed", Resolver, true);
        }
        catch (IOException)
        {
            throw new AudioUrlResolutionException("resolver_transport_failed", Resolver, true);
        }
        catch (JsonException)
        {
            throw ProtocolFailure();
        }
    }

    internal static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static int? Number(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    private static AudioUrlResolutionException ProtocolFailure() =>
        new("resolver_invalid_response", Resolver, false);
}
