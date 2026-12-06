using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace ShineMusic.Service.SourceDownload;

/// <summary>A safe resolver failure that survives candidate enumeration and task scheduling.</summary>
public sealed class AudioUrlResolutionException : HttpRequestException
{
    public string ReasonCode { get; }
    public string ResolverId { get; }
    public bool IsTransient { get; }
    public DateTimeOffset? RetryAtUtc { get; }

    internal AudioUrlResolutionException(string reasonCode, string resolverId, bool isTransient,
        HttpStatusCode? statusCode = null, DateTimeOffset? retryAtUtc = null)
        : base(MessageFor(reasonCode, statusCode), null, statusCode)
    {
        ReasonCode = reasonCode;
        ResolverId = SafeResolverId(resolverId);
        IsTransient = isTransient;
        RetryAtUtc = retryAtUtc?.ToUniversalTime();
    }

    internal static AudioUrlResolutionException FromStatus(HttpStatusCode status, string resolverId,
        DateTimeOffset? retryAtUtc = null) => new(status switch
        {
            HttpStatusCode.TooManyRequests => "resolver_rate_limited",
            HttpStatusCode.ServiceUnavailable => "resolver_service_unavailable",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "resolver_access_denied",
            HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout => "resolver_http_transient",
            _ => "resolver_http_error"
        }, resolverId, IsTransientStatus(status), status, retryAtUtc);

    internal static bool IsTransientStatus(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    internal static DateTimeOffset? ReadRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Date is { } date)
            return date > now ? date.ToUniversalTime() : null;
        if (header?.Delta is not { } delay || delay < TimeSpan.Zero)
            return null;
        // A malformed or unrepresentable server value never wraps into an earlier deadline.
        return DateTimeOffset.MaxValue - now < delay ? DateTimeOffset.MaxValue : now + delay;
    }

    internal static string SafeResolverId(string resolverId) => resolverId.Length is > 0 and <= 128
        && resolverId.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_' or '.')
        ? resolverId
        : "resolver:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resolverId)));

    private static string MessageFor(string reasonCode, HttpStatusCode? status) => reasonCode switch
    {
        "resolver_rate_limited" => "解析服务暂时限流。",
        "resolver_service_unavailable" => "解析服务暂时不可用（HTTP 503）。",
        "resolver_circuit_open" => "解析端点正在冷却，等待受控恢复探测。",
        "resolver_timeout" => "解析服务请求超时。",
        "resolver_transport_failed" => "解析服务连接或响应读取失败。",
        "resolver_access_denied" => "解析服务拒绝访问，请核对端点权限或配置。",
        _ => status is { } code ? $"解析服务返回 HTTP {(int)code}。" : "解析服务请求失败。"
    };
}
