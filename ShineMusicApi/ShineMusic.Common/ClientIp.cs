// 记录本次访问本站/API 实际使用的请求源地址，供操作日志、登录审计和限流共用。
// ForwardedHeaders 中间件先验证可信代理，再回填 Connection.RemoteIpAddress；
// 不直接读取客户端可伪造的转发头，也不查询服务器自身的公网出口。
// 请求经过翻墙代理时记录该请求的代理出口；分流直连或 Tailscale 内网访问时，
// 只能记录该连接的地址，不能据此推断设备的其他公网出口或是否开启 VPN。

using System.Net;
using System.Net.Sockets;

namespace ShineMusic.Common;

/// <summary>本次请求源 IP：兼容可信反向代理及 IPv4/IPv6，不根据地址猜测是否翻墙。</summary>
public static class ClientIp
{
    /// <summary>读取已由可信代理中间件处理的地址，并归一化 IPv4-mapped IPv6。</summary>
    public static string Resolve(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null) return "-";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return "本机";
        if (IsPrivateNetwork(ip)) return $"内网 {ip}";
        if (ip.AddressFamily == AddressFamily.InterNetwork && IsCgnat(ip))
            return $"共享地址 {ip}";
        return ip.ToString();
    }

    /// <summary>
    /// 展示用公网 IPv4：可信请求来源为公网 IPv4 时直接采用，否则接受客户端探测的单值上报。
    /// 上报值仅作辅助信息，不替换连接地址，也不用于限流或身份验证。
    /// </summary>
    public static string? ResolvePublicIpv4(HttpContext context)
    {
        var source = context.Connection.RemoteIpAddress;
        if (source?.IsIPv4MappedToIPv6 == true) source = source.MapToIPv4();
        if (source is not null && IsPublicIpv4(source)) return source.ToString();

        var reported = context.Request.Headers["X-Client-Public-IPv4"];
        if (reported.Count != 1 || reported[0] is not { Length: >= 7 and <= 15 } value)
            return null;
        // IPAddress.TryParse also accepts abbreviated/octal forms. Comparing the normalized
        // address rejects those, whitespace, ports and comma-separated header values.
        return IPAddress.TryParse(value, out var address) && IsPublicIpv4(address)
            && string.Equals(value, address.ToString(), StringComparison.Ordinal)
                ? value : null;
    }

    /// <summary>
    /// 展示用局域网 IPv4：只接受客户端规范 RFC 1918 单值上报，不从 RemoteIp 推断设备地址。
    /// 上报值仅为辅助信息，不替换可信来源或参与限流。
    /// </summary>
    public static string? ResolveLocalIpv4(HttpContext context)
    {
        var reported = context.Request.Headers["X-Client-Local-IPv4"];
        if (reported.Count != 1 || reported[0] is not { Length: >= 7 and <= 15 } value)
            return null;
        return IPAddress.TryParse(value, out var address) && IsLocalIpv4(address)
            && string.Equals(value, address.ToString(), StringComparison.Ordinal)
                ? value : null;
    }

    /// <summary>局域网地址只接受 RFC 1918 IPv4，不包含 IPv6 ULA、链路本地或 CGNAT。</summary>
    private static bool IsLocalIpv4(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateNetwork(ip);

    /// <summary>只接受可路由的普通公网 IPv4；排除私网、共享、文档、基准测试和其他保留地址。</summary>
    private static bool IsPublicIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = ip.GetAddressBytes();
        return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224
            && !IsPrivateNetwork(ip) && !IsCgnat(ip)
            && !(bytes[0] == 169 && bytes[1] == 254)
            && !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2)
            && !(bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99)
            && !(bytes[0] == 198 && bytes[1] is 18 or 19)
            && !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
            && !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
    }

    /// <summary>探测端点只签发公网 IPv4 或普通全局单播 IPv6；不读取客户端地址头。</summary>
    public static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork) return IsPublicIpv4(ip);
        if (ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.ScopeId != 0) return false;
        var bytes = ip.GetAddressBytes();
        // 普通全局单播 2000::/3，排除文档、协议分配、6to4 和基准测试前缀。
        return (bytes[0] & 0xe0) == 0x20
            && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] < 0x02)
            && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
            && !(bytes[0] == 0x20 && bytes[1] == 0x02)
            && !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }

    /// <summary>100.64.0.0/10 为运营商 CGNAT / Tailscale 等使用的共享地址，不能据此判断 VPN。</summary>
    private static bool IsCgnat(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
    }

    /// <summary>RFC 1918 私网以及 IPv6 本地地址。</summary>
    private static bool IsPrivateNetwork(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (bytes[0] & 0xfe) == 0xfc;
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            || bytes[0] == 192 && bytes[1] == 168;
    }
}
