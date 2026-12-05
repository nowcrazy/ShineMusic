using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using SqlSugar;

namespace ShineMusic.Repository.Persistence;

/// <summary>立即写入审计，自动参加调用方数据库事务。</summary>
public static class AdminAuditWriter
{
    public static void Add(AdminAuditContext context, ISqlSugarClient db, string action, string resourceType, Guid resourceId, object? details = null)
    {
        if (context.ActorUserId == Guid.Empty)
            throw new InvalidOperationException("An authenticated administrator is required to create an audit entry.");
        db.Insertable(new AdminAuditEntry
        {
            ActorUserId = context.ActorUserId,
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId.ToString(),
            // 详情为可选快照：序列化成 JSON 存储，null 时留空。
            DetailsJson = details is null ? null : JsonSerializer.Serialize(details),
            // 记录请求追踪 Id，便于把审计条目与链路日志关联排查。
            TraceId = context.TraceId,
            ClientIp = context.ClientIp,
            PublicIpv4 = context.PublicIpv4,
            LocalIpv4 = context.LocalIpv4,
            LocalIpv4sJson = JsonSerializer.Serialize(context.LocalIpv4s ?? (context.LocalIpv4 is { } single ? new[] { single } : Array.Empty<string>())),
            DirectIp = context.DirectIp,
            DirectIpStatus = context.DirectIpStatus,
            DirectIpCheckedAtUtc = context.DirectIpCheckedAtUtc,
            DirectIpReason = context.DirectIpReason,
            LocalIpv4Status = context.LocalIpv4Status,
            LocalIpv4CheckedAtUtc = context.LocalIpv4CheckedAtUtc,
            LocalIpv4Reason = context.LocalIpv4Reason,
            LocalIpv4Source = context.LocalIpv4Source,
            ClientType = context.ClientType,
            ClientPlatform = context.ClientPlatform,
            DeviceInfo = context.DeviceInfo,
        }).ExecuteCommand();
    }
}
