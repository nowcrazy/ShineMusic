namespace ShineMusic.Service;

/// <summary>业务层客户端画像入口，与请求日志共用 Common 层的识别结果。</summary>
public static class ClientInfo
{
    /// <summary>保留现有二元调用方式，客户端入口和设备描述来自同一请求快照。</summary>
    public static (string ClientType, string DeviceInfo) Resolve(HttpContext context)
    {
        var info = ResolveDetails(context);
        return (info.ClientType, info.DeviceInfo);
    }

    /// <summary>读取入口、Web/Android/iOS 平台和设备详情。</summary>
    public static ShineMusic.Common.RequestClientInfo ResolveDetails(HttpContext context) =>
        ShineMusic.Common.ClientMetadata.Resolve(context);

    /// <summary>取本次请求实际使用的源 IP，不信任客户端自行上报的 IP。</summary>
    public static string ResolveIp(HttpContext context) => ShineMusic.Common.ClientIp.Resolve(context);
}
