// 管理端用户与审计日志契约：用户列表/操作入参 + 登录审计、操作审计的查询返回。

namespace ShineMusic.Model.Contracts;

/// <summary>
/// 管理端用户列表条目（含角色与锁定状态；IsLockedOut 表示当前处于锁定/禁用状态）。
/// Roles 为有效角色：临时管理员未过期时含 admin；TempAdminUntilUtc 仅临时管理员有值，到期自动降级。
/// </summary>
public sealed record AdminUserItem(
    Guid Id,
    string? Email,
    string? UserName,
    string DisplayName,
    IReadOnlyList<string> Roles,
    DateTime? TempAdminUntilUtc,
    DateTime CreatedAtUtc,
    bool LockoutEnabled,
    DateTimeOffset? LockoutEnd,
    int AccessFailedCount,
    bool IsLockedOut);

/// <summary>管理员重置用户密码入参。</summary>
public sealed record AdminResetPasswordRequest(string NewPassword);

/// <summary>管理员修改用户角色入参：user 普通用户 / tempadmin 临时管理员（3 天）/ admin 管理员。</summary>
public sealed record AdminSetRoleRequest(string Role);

/// <summary>
/// 管理员新建用户入参：邮箱/用户名/昵称/密码 + 初始角色（user / tempadmin / admin）。
/// 等价于命令行 --create-admin 的在线版——可在不停止服务的情况下直接创建任意角色账号，
/// 尤其用于在线新增管理员，免去停服跑命令的麻烦。
/// </summary>
public sealed record AdminCreateUserRequest(
    string Email,
    string UserName,
    string DisplayName,
    string Password,
    string Role);

/// <summary>登录审计条目（管理端日志页展示）。</summary>
public sealed record LoginAuditItem(
    Guid Id,
    string Login,
    Guid? UserId,
    string Result,
    string Reason,
    string Ip,
    string? ClientType,
    string? DeviceInfo,
    DateTime CreatedAtUtc,
    string? ClientPlatform = null,
    string? PublicIpv4 = null,
    string? LocalIpv4 = null,
    string? DirectIp = null,
    string? DirectIpStatus = null,
    DateTime? DirectIpCheckedAtUtc = null,
    string? DirectIpReason = null,
    string? LocalIpv4Status = null,
    DateTime? LocalIpv4CheckedAtUtc = null,
    string? LocalIpv4Reason = null,
    string? LocalIpv4Source = null,
    string[] LocalIpv4s = null!)
{
    /// <summary>有序局域网 IPv4 列表；历史记录回退到单值或空数组。</summary>
    public string[] LocalIpv4s { get; init; } = LocalIpv4s ?? (LocalIpv4 is null ? [] : [LocalIpv4]);
}

/// <summary>操作审计条目（管理端日志页展示）。</summary>
public sealed record OperationAuditItem(
    Guid Id,
    Guid ActorUserId,
    string? ActorName,
    string Action,
    string ResourceType,
    string ResourceId,
    string? ResourceName,
    string? DetailsJson,
    string? Ip,
    string? ClientType,
    string? DeviceInfo,
    DateTime CreatedAtUtc,
    string? ClientPlatform = null,
    string? PublicIpv4 = null,
    string? LocalIpv4 = null,
    string? DirectIp = null,
    string? DirectIpStatus = null,
    DateTime? DirectIpCheckedAtUtc = null,
    string? DirectIpReason = null,
    string? LocalIpv4Status = null,
    DateTime? LocalIpv4CheckedAtUtc = null,
    string? LocalIpv4Reason = null,
    string? LocalIpv4Source = null,
    string[] LocalIpv4s = null!)
{
    /// <summary>有序局域网 IPv4 列表；历史记录回退到单值或空数组。</summary>
    public string[] LocalIpv4s { get; init; } = LocalIpv4s ?? (LocalIpv4 is null ? [] : [LocalIpv4]);
}
