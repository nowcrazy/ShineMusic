using System.Text.Json.Serialization;

namespace ShineMusic.Model.Contracts;

/// <summary>所有业务 JSON 响应的统一信封。</summary>
/// <typeparam name="T">业务数据类型。</typeparam>
/// <param name="Data">成功时的原始业务数据；失败时为 null。</param>
/// <param name="Error">成功时为 null；失败时的错误详情。</param>
public sealed record ApiResponse<T>(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] T? Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ApiErrorDetail? Error);

/// <summary>健康探针状态。</summary>
/// <param name="Status">服务存活状态。</param>
public sealed record HealthStatusDto(string Status);
