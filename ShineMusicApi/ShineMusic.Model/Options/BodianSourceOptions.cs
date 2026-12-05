namespace ShineMusic.Model.Options;

/// <summary>Bodian 独立音源；不接受自定义端点、账号或 Cookie。</summary>
public sealed class BodianSourceOptions
{
    public const string SectionName = "SourceDownload:Bodian";

    /// <summary>默认关闭；独立绑定本配置节，不修改 SourceDownloadOptions。</summary>
    public bool Enabled { get; set; }

    /// <summary>一次操作（包括排队、限速与两步取链）的预算；运行时限制为 1–30 秒。</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>单次协议响应上限；运行时限制为 4 KiB–2 MiB，不用于下载音频。</summary>
    public int MaxResponseBytes { get; set; } = 524288;

    /// <summary>相邻协议请求的最小间隔；运行时限制为 100–5000 毫秒。</summary>
    public int MinRequestIntervalMilliseconds { get; set; } = 1000;
}
