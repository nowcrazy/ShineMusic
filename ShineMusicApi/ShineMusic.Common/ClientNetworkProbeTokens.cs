using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace ShineMusic.Common;

/// <summary>仅证明探测请求的出口地址及服务端时间，不证明客户端已配置 DIRECT 分流规则。</summary>
public sealed class ClientNetworkProbeTokens(IDataProtectionProvider provider, TimeProvider clock)
{
    private readonly IDataProtector _protector = provider.CreateProtector("ShineMusic.ClientNetworkProbe.v1");
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    public string? Issue(IPAddress? address)
    {
        if (address is null || !ClientIp.IsPublicAddress(address)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return _protector.Protect(address + "|" + clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
    }

    public bool TryRead(string? token, out string? address, out DateTime? checkedAtUtc)
    {
        address = null;
        checkedAtUtc = null;
        if (token is not { Length: > 0 and <= 2048 }) return false;
        try
        {
            var parts = _protector.Unprotect(token).Split('|');
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || !ClientIp.IsPublicAddress(ip)
                || !DateTimeOffset.TryParseExact(parts[1], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
                return false;
            var now = clock.GetUtcNow();
            if (timestamp.Offset != TimeSpan.Zero || timestamp > now || now - timestamp > Lifetime) return false;
            address = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
            checkedAtUtc = timestamp.UtcDateTime;
            return true;
        }
        catch (CryptographicException) { return false; }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
    }
}
