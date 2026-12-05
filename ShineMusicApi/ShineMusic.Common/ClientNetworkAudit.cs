using System.Net;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ShineMusic.Common;

/// <summary>网络探测辅助信息；请求来源仍只使用 ClientIp.Resolve，不参与鉴权或限流。</summary>
public sealed record ClientNetworkDetails(
    string? DirectIp, string? DirectIpStatus, DateTime? DirectIpCheckedAtUtc, string? DirectIpReason,
    string? LocalIpv4, string? LocalIpv4Status, DateTime? LocalIpv4CheckedAtUtc,
    string? LocalIpv4Reason, string? LocalIpv4Source, string[]? LocalIpv4s = null);

public static class ClientNetworkAudit
{
    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    { "success", "not_configured", "not_detected", "unsupported", "unavailable", "timeout", "failed" };
    // 只保存稳定的原因代码，不保存任意异常消息、URL 或客户端自由文本。
    private static readonly HashSet<string> Reasons = new(StringComparer.Ordinal)
    {
        "not_configured", "not_detected", "unsupported", "unavailable", "timeout", "failed",
        "invalid_token", "invalid_ip", "invalid_status", "invalid_timestamp", "invalid_source", "invalid_configuration",
        "network_error", "network_changed", "http_error", "invalid_response",
        "probe_failed", "probe_unavailable", "probe_error", "api_unavailable", "probe_not_configured", "probe_timeout",
        "permission_denied", "no_private_ipv4", "no_local_ipv4", "no_candidate", "no_candidates", "no_ipv4", "address_not_exposed",
        "webrtc_unsupported", "webrtc_unavailable", "webrtc_failed", "webrtc_timeout", "mdns_obfuscated",
        "interface_unavailable", "no_interface", "insecure_context", "disabled", "cancelled", "unknown"
    };

    public static ClientNetworkDetails Resolve(HttpContext context)
    {
        var services = context.RequestServices;
        var clock = services?.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var directStatus = Status(context, "X-Client-Direct-IP-Status");
        var directReason = Reason(context, "X-Client-Direct-IP-Reason");
        string? directIp = null;
        DateTime? directAt = CheckedAt(context, "X-Client-Direct-IP-Checked-At", directStatus, now);
        if (directStatus == "success")
        {
            var token = Header(context, "X-Client-Direct-IP-Token", 2048);
            if (token is not null)
            {
                var tokens = services?.GetService<ClientNetworkProbeTokens>();
                if (tokens is null || !tokens.TryRead(token, out directIp, out directAt))
                {
                    directStatus = "failed";
                    directReason = "invalid_token";
                    directAt = null;
                }
                else directReason = null;
            }
            else if (TryResolveReportedDirectIp(context, out directIp)) directReason = null;
            else
            {
                directStatus = "failed";
                directReason = context.Request.Headers.ContainsKey("X-Client-Direct-IP") ? "invalid_ip" : "invalid_token";
                directAt = null;
            }
        }
        else if (directStatus is null && context.Request.Headers.ContainsKey("X-Client-Direct-IP-Status"))
        {
            directStatus = "failed";
            directReason = "invalid_status";
        }
        if (directStatus is null) { directAt = null; directReason = null; }

        var locals = ResolveLocalIpv4s(context);
        var local = locals.FirstOrDefault();
        var localStatus = Status(context, "X-Client-Local-IP-Status");
        var localReason = Reason(context, "X-Client-Local-IP-Reason");
        var source = Header(context, "X-Client-Local-IP-Source", 32);
        var hasStatus = context.Request.Headers.ContainsKey("X-Client-Local-IP-Status");
        if (!hasStatus && local is not null) { localStatus = "success"; source = "client_reported"; }
        else if (hasStatus && localStatus is null) { localStatus = "failed"; localReason = "invalid_status"; }
        if (localStatus == "success" && local is null) { localStatus = "failed"; localReason = "invalid_ip"; }
        if (hasStatus && context.Request.Headers.ContainsKey("X-Client-Local-IP-Source")
            && source is not ("webrtc" or "android_interface"))
        { source = null; if (localStatus == "success") { localStatus = "failed"; localReason = "invalid_source"; } }
        if (hasStatus && source is null && localStatus == "success") source = "client_reported";
        var localAt = CheckedAt(context, "X-Client-Local-IP-Checked-At", localStatus, now);
        if (localStatus != "success") { local = null; locals = []; }
        if (localStatus is null) { localAt = null; localReason = null; source = null; }
        else if (localStatus == "success") localReason = null;
        return new(directIp, directStatus, directAt, directReason, local, localStatus, localAt, localReason, source, locals);
    }

    private static string[] ResolveLocalIpv4s(HttpContext context)
    {
        var value = Header(context, "X-Client-Local-IPv4s", 255);
        if (value is not null)
        {
            var candidates = value.Split(',');
            if (candidates.Length <= 16 && candidates.All(IsCanonicalPrivateIpv4))
                return candidates.Distinct(StringComparer.Ordinal).ToArray();
        }
        // 列表整体无效时，仍独立接受旧版单值头。
        return ClientIp.ResolveLocalIpv4(context) is { } single ? [single] : [];
    }

    private static bool IsCanonicalPrivateIpv4(string value)
    {
        if (value.Length is < 7 or > 15 || !IPAddress.TryParse(value, out var address)
            || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !string.Equals(value, address.ToString(), StringComparison.Ordinal)) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static bool TryResolveReportedDirectIp(HttpContext context, out string? directIp)
    {
        directIp = null;
        var value = Header(context, "X-Client-Direct-IP", 45);
        if (value is null || !IPAddress.TryParse(value, out var address) || !ClientIp.IsPublicAddress(address)) return false;

        var canonical = address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
        if (!string.Equals(value, canonical, StringComparison.Ordinal)) return false;

        directIp = canonical;
        return true;
    }

    private static string? Header(HttpContext context, string name, int maxLength)
    {
        var values = context.Request.Headers[name];
        return values.Count == 1 && values[0] is { Length: > 0 } value && value.Length <= maxLength ? value : null;
    }

    private static string? Status(HttpContext context, string name) =>
        Header(context, name, 32) is { } value && Statuses.Contains(value) ? value : null;

    private static string? Reason(HttpContext context, string name) =>
        Header(context, name, 64) is { } value && Reasons.Contains(value) ? value : null;

    private static DateTime? CheckedAt(HttpContext context, string name, string? status, DateTimeOffset now)
    {
        if (status is null or "not_configured" or "not_detected") return null;
        var value = Header(context, name, 40);
        if (value is null || !Regex.IsMatch(value, @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|\+00:00)\z", RegexOptions.CultureInvariant)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            || timestamp.Offset != TimeSpan.Zero || timestamp > now.AddSeconds(30) || timestamp < now.AddMinutes(-5)) return null;
        return timestamp.UtcDateTime;
    }
}
