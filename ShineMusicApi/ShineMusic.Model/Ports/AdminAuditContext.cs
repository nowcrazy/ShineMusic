namespace ShineMusic.Model.Ports;

/// <summary>由可信请求上下文捕获的审计快照；辅助网络字段仅用于展示。</summary>
public sealed record AdminAuditContext(
    Guid ActorUserId,
    string TraceId,
    string? ClientIp,
    string? PublicIpv4,
    string? LocalIpv4,
    string? DirectIp,
    string? DirectIpStatus,
    DateTime? DirectIpCheckedAtUtc,
    string? DirectIpReason,
    string? LocalIpv4Status,
    DateTime? LocalIpv4CheckedAtUtc,
    string? LocalIpv4Reason,
    string? LocalIpv4Source,
    string? ClientType,
    string? ClientPlatform,
    string? DeviceInfo,
    string[]? LocalIpv4s = null);
