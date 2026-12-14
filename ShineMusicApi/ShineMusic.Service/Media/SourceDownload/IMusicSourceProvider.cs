// 职责：外部音源平台的统一抽象。
// 实现方提供搜索、元数据与下载能力，下载编排层不感知平台差异。
// 本接口不附带默认平台实现。

using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceDownload;

/// <summary>音质等级：lossless（有无损原文件）/ high（≥256k）/ standard。</summary>
public static class SourceQualities
{
    public const string Lossless = "lossless";
    public const string High = "high";
    public const string Standard = "standard";

    /// <summary>音质等级排序权重（值越小越好）；未知音质默认最低。</summary>
    public static int Rank(string? quality) => quality switch
    {
        Lossless => 0,
        High => 1,
        Standard => 2,
        _ => 3
    };
}

/// <summary>音源搜索结果条目（跨平台统一模型）。</summary>
/// <param name="Provider">稳定的平台标识。</param>
/// <param name="ProviderTrackId">曲目在平台上的 Id。</param>
/// <param name="Title">曲目标题。</param>
/// <param name="Artists">艺人列表。</param>
/// <param name="AlbumTitle">专辑标题。</param>
/// <param name="DurationMs">时长（毫秒）。</param>
/// <param name="Genres">流派列表。</param>
/// <param name="CoverUrl">封面图 URL（平台 CDN）。</param>
/// <param name="SourcePageUrl">曲目在平台的页面链接（溯源/试听）。</param>
/// <param name="License">许可信息（如 CC-BY）。</param>
/// <param name="Quality">音质等级（见 <see cref="SourceQualities"/>）。</param>
/// <param name="IsLosslessAvailable">平台侧是否有无损原文件可下载。</param>
/// <param name="ReleaseYear">曲目发行年份；平台未提供时为 null。</param>
public sealed record SourceSearchResult(
    string Provider,
    string ProviderTrackId,
    string Title,
    IReadOnlyList<string> Artists,
    string? AlbumTitle,
    long? DurationMs,
    IReadOnlyList<string> Genres,
    string? CoverUrl,
    string? SourcePageUrl,
    string? License,
    string Quality,
    bool IsLosslessAvailable,
    int? ReleaseYear = null);

/// <summary>解析后的下载信息。</summary>
/// <param name="DownloadUrl">音频文件下载地址（可能含重定向）。</param>
/// <param name="Container">声明的容器格式（flac/wav/mp3/ogg 等）；空串表示需按响应头/URL 探测。</param>
/// <param name="IsLossless">是否为无损原文件。</param>
/// <param name="BitrateKbps">声明码率（kbps），未知为 null。</param>
/// <param name="Quality">音质等级（见 <see cref="SourceQualities"/>）。</param>
public sealed record SourceDownloadInfo(
    string DownloadUrl,
    string Container,
    bool IsLossless,
    int? BitrateKbps,
    string Quality)
{
    /// <summary>产生该候选的稳定解析来源标识；不包含 URL 或凭据。</summary>
    public string? ResolverId { get; init; }

    /// <summary>平台、曲目及具体音质档位的稳定资源标识，用于防止刷新时切换资源。</summary>
    public string? ResourceId { get; init; }

    /// <summary>上游声明的直链过期时间；未知时为空。</summary>
    public DateTimeOffset? ExpiresAtUtc { get; init; }

    /// <summary>下载所需的非敏感请求头；传输层只接受明确允许的头。</summary>
    public IReadOnlyDictionary<string, string>? RequestHeaders { get; init; }

    /// <summary>外部解析候选使用无平台 Cookie 的独立下载客户端。</summary>
    public bool UseIsolatedDownloadClient { get; init; }

    /// <summary>经过身份与实测时长校验的临时播放缓存，仅供服务端流输出。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? VerifiedPlaybackFilePath { get; init; }
}

/// <summary>外部音源平台提供者。</summary>
public interface IMusicSourceProvider
{
    /// <summary>稳定的平台标识，与配置节、任务行的 Provider 字段一致。</summary>
    string Provider { get; }

    /// <summary>该音源当前是否可用（已启用且凭据齐全）。</summary>
    bool IsEnabled { get; }

    /// <summary>不可用的原因说明（如缺少 client_id），可用时为 null。</summary>
    string? DisabledReason { get; }

    /// <summary>按关键词搜索曲目。</summary>
    Task<SourceSearchResult[]> SearchAsync(string query, int limit, CancellationToken cancellationToken);

    /// <summary>按平台曲目 Id 获取单曲详情（创建下载任务时取元数据快照）。未找到返回 null。</summary>
    Task<SourceSearchResult?> GetTrackAsync(string providerTrackId, CancellationToken cancellationToken);

    /// <summary>解析下载地址：优先无损原文件，无则兜底平台最高码率流。</summary>
    /// <exception cref="SourceUnavailableException">平台不可用或曲目不可下载时抛出。</exception>
    Task<SourceDownloadInfo> ResolveDownloadAsync(string providerTrackId, CancellationToken cancellationToken);

    /// <summary>
    /// 轻量预判：该曲目是否可下载（不实际下载音频文件）。
    /// 各 provider 按自身能力执行轻量探测，无法预判时默认返回 true。
    /// 搜索接口用此方法过滤搜索结果，只展示可下载的曲目。
    /// 超时/异常时返回 true（不误伤，宁可见不可下载也不误删可下载的）。
    /// </summary>
    /// <param name="providerTrackId">平台曲目 Id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>true 表示可下载（或无法预判，保守放行）；false 表示不可下载。</returns>
    Task<bool> CanDownloadAsync(string providerTrackId, CancellationToken cancellationToken) =>
        Task.FromResult(true);
}

/// <summary>平台不可用或曲目不可下载时抛出。</summary>
public sealed class SourceUnavailableException(string message) : Exception(message);

/// <summary>
/// 支持「按音质从高到低」逐档尝试的音源。
/// 下载编排层会依次尝试候选，直到某档下载落地的文件通过有效性校验（时长匹配）为止。
/// </summary>
public interface IQualityLadderProvider
{
    /// <summary>按音质从高到低返回候选下载信息；全部不可用时抛出 <see cref="SourceUnavailableException"/>。</summary>
    Task<IReadOnlyList<SourceDownloadInfo>> ResolveDownloadCandidatesAsync(string providerTrackId, CancellationToken cancellationToken);
}

/// <summary>
/// 按实际下载需要逐个解析候选；成功后停止枚举，不再请求后续来源。
/// 候选顺序由提供者决定，下载器不得为全量排序而提前物化。
/// </summary>
public interface ILazySourceDownloadProvider
{
    /// <summary>在消费者请求下一项时才解析对应来源与音质。</summary>
    IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(
        string providerTrackId,
        IReadOnlyList<AudioQualityLevel> qualityChain,
        CancellationToken cancellationToken);

    /// <summary>按需解析并报告安全诊断；未提供诊断的实现沿用普通延迟枚举。</summary>
    IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyWithDiagnosticsAsync(
        string providerTrackId,
        IReadOnlyList<AudioQualityLevel> qualityChain,
        Action<AudioUrlResolveDiagnostic> diagnostic,
        CancellationToken cancellationToken) =>
        ResolveDownloadCandidatesLazilyAsync(providerTrackId, qualityChain, cancellationToken);

    /// <summary>重新解析同一来源、曲目与音质；无法确认资源一致时返回空，不自动换档。</summary>
    Task<SourceDownloadInfo?> RefreshDownloadAsync(
        string providerTrackId, SourceDownloadInfo previous, CancellationToken cancellationToken);
}

/// <summary>provider 自下载结果：最终落地的音频文件与容器格式。</summary>
/// <param name="FilePath">音频文件绝对路径（由调用方负责归属到隔离区存储键）。</param>
/// <param name="Container">实际容器格式（如 wav/mp3），用于生成存储键扩展名。</param>
/// <param name="Quality">音质等级（见 <see cref="SourceQualities"/>）。</param>
public sealed record SourceFileDownload(string FilePath, string Container, string Quality);

/// <summary>
/// 自带下载能力的音源 provider：下载队列优先调用该接口而非 HttpClient 直链下载，
/// 实现方需把最终音频文件落到指定目录。
/// </summary>
public interface ISourceFileDownloader
{
    /// <summary>下载曲目音频到指定目录（文件名主干由调用方给定），返回最终文件与容器格式。</summary>
    /// <exception cref="SourceUnavailableException">平台不可用或曲目不可下载时抛出。</exception>
    Task<SourceFileDownload> DownloadToFileAsync(
        string providerTrackId, string outputDirectory, string fileBaseName, CancellationToken cancellationToken);
}
