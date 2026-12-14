// 职责：后台任务分组开关（P5）。
// 单独部署媒体任务时，Web 进程切到 NonMediaOnly，Worker 进程固定 MediaOnly。

namespace ShineMusic.Api.Extensions;

/// <summary>当前进程要承载的后台任务集合。</summary>
public enum HostedServiceMode
{
    /// <summary>全部后台任务（默认，保持单体部署行为不变）。</summary>
    All,

    /// <summary>仅媒体组，包含出站投递、下载、导入、重试、恢复和音源健康监控。</summary>
    MediaOnly,

    /// <summary>仅非媒体组，包含歌词、点歌、歌单、临时播放清理和私有库工作流。</summary>
    NonMediaOnly,

    /// <summary>不承载任何后台任务（便于只跑 HTTP 面的诊断/迁移场景）。</summary>
    None
}

/// <summary>缺省时使用单体模式，显式无效值阻止启动，避免错误启用媒体任务。</summary>
public static class HostedServiceModeParser
{
    /// <summary>解析 API 进程的 Worker:Mode，允许大小写差异和两侧空白。</summary>
    public static HostedServiceMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "all" => HostedServiceMode.All,
        "media" => HostedServiceMode.MediaOnly,
        "web" => HostedServiceMode.NonMediaOnly,
        "none" => HostedServiceMode.None,
        _ => throw new InvalidOperationException("Worker:Mode must be all, web, media or none.")
    };
}
