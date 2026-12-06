namespace ShineMusic.Common.Logging;

/// <summary>请求摘要日志选项；传输类请求不按完整传输耗时判断慢请求。</summary>
public sealed class RequestLoggingOptions
{
    public const string SectionName = "Logging:Requests";

    /// <summary>普通请求超过此耗时（毫秒）时将摘要提升为 Warning，必须大于零。</summary>
    public int SlowRequestThresholdMs { get; set; } = 2000;
}
