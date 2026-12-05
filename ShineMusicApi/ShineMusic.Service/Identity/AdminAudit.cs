using ShineMusic.Model.Ports;
using ShineMusic.Repository.Persistence;

namespace ShineMusic.Service;

/// <summary>兼容 HTTP 审计入口；应用用例应接收捕获后的不可变上下文。</summary>
public static class AdminAudit
{
    /// <summary>API 调用时捕获请求信息；身份解析失败时拒绝产生无主审计。</summary>
    public static AdminAuditContext Capture(HttpContext context)
    {
        // 操作人取自 JWT 的 sub 声明；解析失败说明未认证或令牌异常，审计不能写入，直接报错（fail-closed）。
        if (!Guid.TryParse(context.User.FindFirst("sub")?.Value, out var actorUserId))
            throw new InvalidOperationException("An authenticated administrator is required to create an audit entry.");

        var client = ClientInfo.ResolveDetails(context);
        var network = ShineMusic.Common.ClientNetworkAudit.Resolve(context);
        return new AdminAuditContext(
            actorUserId,
            context.TraceIdentifier,
            ClientInfo.ResolveIp(context),
            ShineMusic.Common.ClientIp.ResolvePublicIpv4(context),
            network.LocalIpv4,
            network.DirectIp,
            network.DirectIpStatus,
            network.DirectIpCheckedAtUtc,
            network.DirectIpReason,
            network.LocalIpv4Status,
            network.LocalIpv4CheckedAtUtc,
            network.LocalIpv4Reason,
            network.LocalIpv4Source,
            client.ClientType,
            client.ClientPlatform,
            client.DeviceInfo,
            network.LocalIpv4s);
    }

    public static void Add(HttpContext context, SqlSugar.ISqlSugarClient db, string action, string resourceType, Guid resourceId, object? details = null) =>
        AdminAuditWriter.Add(Capture(context), db, action, resourceType, resourceId, details);
}
