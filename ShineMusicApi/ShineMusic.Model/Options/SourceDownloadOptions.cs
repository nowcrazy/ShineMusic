// 职责：下载框架、搜索预算、评分、独立歌单工具与显式新增来源的配置。
// 旧平台配置与旧外部解析端点不再恢复退役实现。

namespace ShineMusic.Model.Options;

/// <summary>外部音源抓歌功能配置。</summary>
public sealed class SourceDownloadOptions
{
    /// <summary>该选项在 appsettings 中对应的配置节名称。</summary>
    public const string SectionName = "SourceDownload";

    /// <summary>仓库内 api-enhanced 源码服务的显式接入配置。</summary>
    public NeteaseEnhancedOptions NeteaseEnhanced { get; set; } = new();

    /// <summary>独立歌单元数据读取使用的 yt-dlp 桥接配置。</summary>
    public YtDlpSourceOptions YtDlp { get; set; } = new();

    /// <summary>下载行为限制（超时/体积/并发）。</summary>
    public SourceDownloadLimits Download { get; set; } = new();

    /// <summary>通用 provider 调度、健康与音质策略。</summary>
    public SourceProviderFrameworkOptions ProviderFramework { get; set; } = new();

    /// <summary>
    /// 聚合搜索的单源预算（秒）：任一源超过该时长即放弃该源（标注 providerErrors 超时），
    /// 其余源的结果照常返回；防止个别源（如不可达的 YouTube）挂起拖垮整体响应。默认 25 秒。
    /// </summary>
    public int SearchBudgetSeconds { get; set; } = 25;

    /// <summary>
    /// 歌单批量补齐（后台 worker）的单源预算（秒）。默认 8 秒。
    /// 批量补齐是「几百首排队」场景，追求吞吐而非单曲最优：预算收紧后慢源（如 yt-dlp 30s 超时）
    /// 会被快速放弃，改由下载阶段的换源机制兜底，避免一首歌把整轮补齐拖住。
    /// </summary>
    public int BackfillSearchBudgetSeconds { get; set; } = 8;

    /// <summary>评分自动入库总开关：false 时音源条目一律转人工审核。</summary>
    public bool AutoPublishEnabled { get; set; } = true;

    /// <summary>
    /// 自动入库评分阈值（0-100）：评分达到该值的音源条目跳过人工审核直接发布。
    /// 默认 90；自动入库同时要求身份、音频质量和发布前完整性校验通过。
    /// </summary>
    public int AutoPublishThreshold { get; set; } = 90;

    /// <summary>
    /// 自动评分权重：八个元数据/身份维度逐项配置，
    /// 合计必须为 100，由 <c>ValidateOnStart</c> 拦截。
    /// 文件质量和目标身份确认由独立发布规则校验，不折入此信息评分。
    /// </summary>
    public ScoreWeightsOptions ScoreWeights { get; set; } = new();
}

/// <summary>
/// 自动评分的八维权重。旧六维配置须显式迁移，避免在旧 100 分上叠加新维度。
/// 每一项都是独立的配置键（<c>SourceDownload:ScoreWeights:Title</c> 等），
/// 便于在不改代码的前提下单独调分值；<see cref="Total"/> 必须恒为 100。
/// </summary>
public sealed class ScoreWeightsOptions
{
    /// <summary>歌曲名维度满分；目标歌曲已知时按与目标标题的匹配结果计分。</summary>
    public int Title { get; set; } = 20;

    /// <summary>歌手维度满分；目标歌曲已知时按艺人匹配结果计分。</summary>
    public int Artists { get; set; } = 20;

    /// <summary>专辑维度满分；目标歌曲已知时按专辑匹配结果计分。</summary>
    public int Album { get; set; } = 10;

    /// <summary>时长维度满分；目标歌曲已知时按时长偏差计分。</summary>
    public int Duration { get; set; } = 15;

    /// <summary>地区/市场维度满分（可识别地区分类得满分）。</summary>
    public int Region { get; set; } = 5;

    /// <summary>发行年份维度满分；合法且有可追溯证据才获得满分。</summary>
    public int ReleaseYear { get; set; } = 10;

    /// <summary>封面维度满分；具有可追溯来源或明确核验才获得满分。</summary>
    public int Artwork { get; set; } = 10;

    /// <summary>歌词维度满分；文本存在与匹配核验区分，旧排序分不解释为正确率。</summary>
    public int Lyrics { get; set; } = 10;

    /// <summary>八项合计；启动校验要求恒等于 100。</summary>
    public int Total => Title + Artists + Album + Duration + ReleaseYear + Artwork + Region + Lyrics;

    /// <summary>每项都必须非负。</summary>
    public bool AllNonNegative => Title >= 0 && Lyrics >= 0 && Artists >= 0 && Album >= 0 && Duration >= 0 && Region >= 0 && ReleaseYear >= 0 && Artwork >= 0;
}

/// <summary>通用音频解析端点协议。</summary>
public static class AudioUrlEndpointTypes
{
    /// <summary>显式配置的单步 GET/POST JSON 解析端点。</summary>
    public const string HttpJson = "http-json";
}

/// <summary>有限 HTTP/JSON 协议的音频地址解析配置；默认关闭，不增加外部请求。</summary>
public class HttpAudioUrlEndpointOptions
{
    /// <summary>该端点是否启用。通用端点需显式开启。</summary>
    public bool Enabled { get; set; }

    /// <summary>稳定的解析来源标识；不得放入 URL、凭据或签名参数。</summary>
    public string? Id { get; set; }

    /// <summary>端点类型（见 <see cref="AudioUrlEndpointTypes"/>）。</summary>
    public string Type { get; set; } = AudioUrlEndpointTypes.HttpJson;

    /// <summary>完整 URL 模板，支持 {id}/{level}/{provider} 占位符；须显式配置。</summary>
    public string? Url { get; set; }

    /// <summary>通用端点方法，仅允许 GET 或 POST。POST 只支持 JSON 对象。</summary>
    public string Method { get; set; } = "GET";

    /// <summary>POST JSON 字符串字段；值支持 {id}/{level}/{provider}，序列化时统一转义。</summary>
    public Dictionary<string, string> Body { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>解析请求头；可配置普通 HTTP 请求头，禁止 Host/长度/连接等传输控制头。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>后续音频 GET 所需请求头；不从解析响应自动复制敏感头。</summary>
    public Dictionary<string, string> DownloadHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>音频 URL 的 JSON 路径，支持点分字段与数组下标，如 data[0].url。</summary>
    public string ResponseUrlPath { get; set; } = "url";

    /// <summary>可选容器字段的 JSON 路径。</summary>
    public string? ResponseContainerPath { get; set; }

    /// <summary>可选声明码率字段的 JSON 路径，单位 kbps。</summary>
    public string? ResponseBitrateKbpsPath { get; set; }

    /// <summary>可选过期时间字段的 JSON 路径，Unix 秒或 ISO 8601 UTC。</summary>
    public string? ResponseExpiresAtPath { get; set; }

    /// <summary>端点支持的音质参数；按允许音质档位调度，同档内保留配置顺序。</summary>
    public string[] Levels { get; set; } = ["320", "192"];
}

/// <summary>独立歌单元数据读取使用的 yt-dlp 子进程桥接配置。</summary>
public sealed class YtDlpSourceOptions
{
    /// <summary>
    /// yt-dlp 可执行文件路径：相对路径按应用内容根目录解析。
    /// 缺省 ../tools/yt-dlp.exe —— dev（内容根=ShineMusicApi/ShineMusic.Api）与 publish（内容根=ShineMusicApi/publish）
    /// 两种布局下都解析到仓库的 ShineMusicApi/tools/yt-dlp.exe。
    /// </summary>
    public string ExecutablePath { get; set; } = "../tools/yt-dlp.exe";

    /// <summary>可选 cookies 文件路径（YouTube 触发风控 403/登录校验时使用；留空表示不携带）。</summary>
    public string CookiesFile { get; set; } = string.Empty;

    /// <summary>
    /// 可选 HTTP/SOCKS 代理（传给 yt-dlp --proxy，如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080）。
    /// 国内网络访问 YouTube 需要时配置；留空表示直连。
    /// </summary>
    public string Proxy { get; set; } = string.Empty;

    /// <summary>
    /// 传给 yt-dlp --js-runtimes 的 JS 运行时（YouTube 签名/挑战解密必需，2026 年起无运行时则拿不到音频格式）。
    /// 默认 node（本机 Node ≥22 即可）；留空则不传该参数。
    /// </summary>
    public string JsRuntimes { get; set; } = "node";

    /// <summary>
    /// bgutil PO Token 插件目录（传给 yt-dlp --plugin-dirs）。YouTube CDN 直链 403 时需要 POT；
    /// 目录不存在则跳过（优雅降级）。默认 ../tools/yt-dlp-plugins。
    /// </summary>
    public string PotPluginDir { get; set; } = "../tools/yt-dlp-plugins";

    /// <summary>
    /// bgutil POT 生成脚本的 server 目录（传给 youtubepot-bgutilscript:server_home）。
    /// 目录不存在则跳过。默认 ../tools/bgutil-pot/server（需先 npm ci 再 npx tsc 编译）。
    /// </summary>
    public string PotServerHome { get; set; } = "../tools/bgutil-pot/server";

    /// <summary>
    /// YouTube 下载用的 player_client 列表（逗号分隔，作为独立 --extractor-args 传递）。
    /// 默认客户端不会触发 POT 流程导致 CDN 403；mweb 会触发 gvs POT 请求。留空用 yt-dlp 默认集。
    /// </summary>
    public string PlayerClients { get; set; } = "mweb,web_music";

    /// <summary>单次搜索子进程超时（秒）：scsearch 每条约 7s（实测 5 条 44s），放宽到 120s 覆盖默认 limit=20 的最坏情况。</summary>
    public int SearchTimeoutSeconds { get; set; } = 120;

    /// <summary>单曲元数据抓取超时（秒），默认 30s。</summary>
    public int MetadataTimeoutSeconds { get; set; } = 30;
}

/// <summary>下载行为限制。</summary>
public sealed class SourceDownloadLimits
{
    /// <summary>单文件下载超时（秒），无损原文件体积大，默认放宽到 120s。</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>单文件体积上限（字节），默认与上传单文件上限一致（250MB）。</summary>
    public long MaxFileSizeBytes { get; set; } = 262144000;

    /// <summary>并发下载任务数（1-4）；默认 1，避免触发平台限流。</summary>
    public int MaxConcurrentDownloads { get; set; } = 1;
}

// ───────────────────────── 通用 Provider 框架配置 ─────────────────────────

/// <summary>V2.0 Provider 框架总配置。</summary>
public sealed class SourceProviderFrameworkOptions
{
    /// <summary>
    /// 框架总开关。Phase 1 为纯加法：新服务只注册、不接管现有 SourceDownloadJob 下载链路，
    /// 因此关闭它不会影响既有功能；Phase 2 起接入调度时再把它变成真实闸门。
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>搜索预算与并发策略。</summary>
    public SourceProviderSearchOptions Search { get; set; } = new();

    /// <summary>健康检查 / 熔断参数（Phase 5 消费，Phase 1 只绑定并校验）。</summary>
    public SourceProviderHealthCheckOptions HealthCheck { get; set; } = new();

    /// <summary>质量策略声明（Phase 3 消费并强制执行）。</summary>
    public SourceQualityPolicyOptions QualityPolicy { get; set; } = new();

    /// <summary>按平台标识索引的调度策略；未配置的平台使用默认值。</summary>
    public Dictionary<string, SourceProviderPolicyOptions> Providers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>并发搜索预算：总预算与单源预算分离（提案 §4.3）。</summary>
public sealed class SourceProviderSearchOptions
{
    /// <summary>整轮搜索的总预算（秒）。默认 25，与既有 SearchBudgetSeconds 对齐但语义不同（总 vs 单源）。</summary>
    public int TotalBudgetSeconds { get; set; } = 25;

    /// <summary>单源默认超时（秒）。默认 8。</summary>
    public int ProviderTimeoutSeconds { get; set; } = 8;

    /// <summary>单源最大超时（秒）。默认 12；ProviderTimeoutSeconds 不得大于它。</summary>
    public int MaxProviderTimeoutSeconds { get; set; } = 12;

    /// <summary>最大并发 Provider 数。默认 5。</summary>
    public int MaxConcurrentProviders { get; set; } = 5;

    /// <summary>单源最多返回条目数。默认 20。</summary>
    public int MaxResultsPerProvider { get; set; } = 20;
}

/// <summary>Provider 健康检查 / 熔断参数（提案 §6；自动状态机属 Phase 5）。</summary>
public sealed class SourceProviderHealthCheckOptions
{
    /// <summary>是否启用健康记录。默认开启。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>巡检间隔（分钟）。默认 30。</summary>
    public int IntervalMinutes { get; set; } = 30;

    /// <summary>连续失败阈值。默认 5 次。</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>首次熔断冷却（秒）。默认 60。</summary>
    public int RecoverySeconds { get; set; } = 60;

    /// <summary>再次熔断冷却上限（秒）。默认 300。</summary>
    public int MaxRecoverySeconds { get; set; } = 300;
}

/// <summary>
/// 原文件质量策略；由 QualityGate 与 AudioAdmissionPolicy 共同执行。
/// </summary>
public sealed class SourceQualityPolicyOptions
{
    /// <summary>常用目标质量。默认 320K，不为每首曲目持续追求无损。</summary>
    public string PreferredQuality { get; set; } = "320K";

    /// <summary>最低实测 MP3/AAC 码率。默认 192K；未知编码不准入。</summary>
    public string MinimumQuality { get; set; } = "192K";

    /// <summary>允许合格有损回退；不绕过实测编码和 192kbps 硬下限。</summary>
    public bool AllowLossyFallback { get; set; } = true;

    /// <summary>是否允许试听片段。默认 false。</summary>
    public bool AllowPreview { get; set; }

    /// <summary>是否要求完整音频。默认 true。</summary>
    public bool RequireFullTrack { get; set; } = true;

    /// <summary>是否要求录音室原版。默认 true。</summary>
    public bool RequireStudioVersion { get; set; } = true;

    /// <summary>最低匹配分（提案 §9 的评分重构，Phase 2/3 裁决后启用）。</summary>
    public int MinimumMatchScore { get; set; } = 90;

    /// <summary>最低元数据分。</summary>
    public int MinimumMetadataScore { get; set; } = 75;
}

/// <summary>单平台调度策略。Priority 只决定调度顺序，**不是**质量等级（提案 §8 注意事项 1）。</summary>
public sealed class SourceProviderPolicyOptions
{
    /// <summary>该平台是否参与调度；同时要求注册的 provider 自身可用。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>调度优先级（值大者优先，相同则按 DI 注册顺序）。省略初始化器以避开 CA1805。</summary>
    public int Priority { get; set; }

    /// <summary>是否允许按平台曲目 Id 获取元数据；独立于搜索与下载。</summary>
    public bool MetadataEnabled { get; set; } = true;

    /// <summary>是否允许调度该平台的搜索能力。</summary>
    public bool SearchEnabled { get; set; } = true;

    /// <summary>是否允许调度该平台的音频资源解析与下载；不影响元数据获取。</summary>
    public bool DownloadEnabled { get; set; } = true;
}
