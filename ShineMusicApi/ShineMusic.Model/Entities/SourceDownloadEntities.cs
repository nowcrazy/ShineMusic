// 职责：定义「外部音源抓歌」领域的持久化实体与状态机常量。
// ExternalDownloadTask 记录一次「从开放版权平台下载一首曲目」的任务全生命周期：
// 排队 → 下载中 → 已移交导入流水线 → 完成（直通入库/转人工审核）或失败。

using System.Diagnostics.CodeAnalysis;
using SqlSugar;

namespace ShineMusic.Model.Entities;

/// <summary>外部下载任务状态机常量。</summary>
public static class ExternalDownloadTaskStatuses
{
    /// <summary>已入队：等待后台下载服务拾取。</summary>
    public const string Queued = "queued";
    /// <summary>下载中：正在从音源平台拉取音频文件。</summary>
    public const string Downloading = "downloading";
    /// <summary>已移交导入流水线：文件已落隔离区并创建 LibraryImportItem（转码/歌词进行中）。</summary>
    public const string ImportQueued = "import_queued";
    /// <summary>终态：导入流水线处理完成（AutoPublished 区分直通入库还是转人工审核）。</summary>
    public const string Completed = "completed";
    /// <summary>终态：下载或移交失败（错误码见 ErrorCode，可重试）。</summary>
    public const string Failed = "failed";
}

/// <summary>
/// 外部音源下载任务：保存音源平台快照元数据（供展示与入库预填）、下载/评分结果，
/// 以及移交后的导入条目 Id（ImportItemId）供管理端跳转审核。
///
/// 多候选换源模型：搜索阶段可带回多个 provider 的同曲候选，任务按音质从好到坏依次尝试
/// （AttemptIndex 标记当前尝试，CandidateProvidersJson 保存所有候选），
/// 某个候选失败（非瞬时故障）自动换下一个，全挂则聚合所有 provider 的错误信息。
/// </summary>
[SugarTable("ExternalDownloadTasks")]
public sealed class ExternalDownloadTask
{
    /// <summary>无参构造：满足 SqlSugar Insertable/Updateable 的 new() 约束（required 成员由调用方填充）。</summary>
    [SetsRequiredMembers]
    public ExternalDownloadTask() { SourceProvider = null!; ProviderTrackId = null!; }

    /// <summary>任务唯一标识，Guid 主键（同时用作隔离区下载文件名主干）。</summary>
    [SugarColumn(IsPrimaryKey = true)]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// 当前正在尝试的音源平台标识。与 ProviderTrackId 构成唯一索引防重复抓取。
    /// 换源时会被更新为 CandidateProvidersJson 中下一个候选的 provider。
    /// </summary>
    public required string SourceProvider { get; set; }

    /// <summary>当前正在尝试的平台曲目 Id。换源时同步更新。</summary>
    public required string ProviderTrackId { get; set; }

    /// <summary>歌单中原始平台和曲目编号，换源时保留。</summary>
    [SugarColumn(IsNullable = true)]
    public string? OriginalPlatform { get; set; }
    [SugarColumn(IsNullable = true)]
    public string? OriginalTrackId { get; set; }
    /// <summary>出队复核命中的可播放曲目。歌单转正仍需复核实时可用性。</summary>
    [SugarColumn(IsNullable = true)]
    public Guid? ReusedTrackId { get; set; }

    /// <summary>
    /// 所有候选 provider 的曲目 Id 列表，JSON 数组：[{provider, providerTrackId, quality, title, artistsJson}]。
    /// 创建任务时按音质从好到坏排序，下载阶段按顺序依次尝试，AttemptIndex 标记当前位置。
    /// null 或空数组表示单 provider 任务（旧模型/兼容场景）。
    /// </summary>
    [SugarColumn(ColumnDataType = "text", IsNullable = true)]
    public string? CandidateProvidersJson { get; set; }

    /// <summary>
    /// 当前正在尝试 CandidateProvidersJson 中的第几个候选（0 起）。
    /// null 表示非换源任务（只有一个候选或旧模型创建）。
    /// </summary>
    [SugarColumn(IsNullable = true)]
    public int? AttemptIndex { get; set; }


    /// <summary>导入/人工请求的原始目标标题；为空表示历史任务或没有独立目标。</summary>
    [SugarColumn(IsNullable = true)]
    public string? ExpectedTitle { get; set; }

    /// <summary>原始目标艺人JSON；换源更新当前来源字段时不可覆盖。</summary>
    [SugarColumn(ColumnDataType = "text", IsNullable = true)]
    public string? ExpectedArtistsJson { get; set; }

    /// <summary>原始目标时长（毫秒），用于跨源身份和试听校验。</summary>
    [SugarColumn(IsNullable = true)]
    public long? ExpectedDurationMs { get; set; }

    /// <summary>原始目标专辑；为空表示未提供。</summary>
    [SugarColumn(IsNullable = true)]
    public string? ExpectedAlbumTitle { get; set; }
    /// <summary>平台返回的曲目标题（创建任务时的快照，入库时预填给导入条目）。</summary>
    [SugarColumn(IsNullable = true)]
    public string? Title { get; set; }

    /// <summary>艺人列表快照，JSON 数组字符串。</summary>
    [SugarColumn(ColumnDataType = "text")]
    public string ArtistsJson { get; set; } = "[]";

    /// <summary>专辑标题快照。</summary>
    [SugarColumn(IsNullable = true)]
    public string? AlbumTitle { get; set; }

    /// <summary>曲目发行年份快照。</summary>
    [SugarColumn(IsNullable = true)]
    public int? ReleaseYear { get; set; }

    /// <summary>流派列表快照，JSON 数组字符串（入库预填时经 GenreMoodMapper 映射为中文 mood）。</summary>
    [SugarColumn(ColumnDataType = "text")]
    public string GenresJson { get; set; } = "[]";

    /// <summary>时长（毫秒）快照。</summary>
    [SugarColumn(IsNullable = true)]
    public long? DurationMs { get; set; }

    /// <summary>音质等级快照：lossless（有无损原文件）/ high（≥256k）/ standard。</summary>
    [SugarColumn(IsNullable = true)]
    public string? AudioQualityTier { get; set; }

    /// <summary>曲目许可信息（如 CC-BY、CC0 等，来自平台）。</summary>
    [SugarColumn(IsNullable = true)]
    public string? License { get; set; }

    /// <summary>曲目在音源平台的页面链接（溯源/试听用）。</summary>
    [SugarColumn(IsNullable = true)]
    public string? SourcePageUrl { get; set; }

    /// <summary>封面图 URL（平台 CDN 地址，下载阶段拉取落隔离区）。</summary>
    [SugarColumn(IsNullable = true)]
    public string? CoverUrl { get; set; }

    /// <summary>任务状态，取值见 <see cref="ExternalDownloadTaskStatuses"/>。</summary>
    public string Status { get; set; } = ExternalDownloadTaskStatuses.Queued;

    /// <summary>当前持有任务租约的媒体 Worker 标识；旧记录为空表示尚未按租约模型认领。</summary>
    [SugarColumn(IsNullable = true)]
    public string? WorkerId { get; set; }

    /// <summary>当前租约失效时间（UTC）；只有超过该时间的处理中任务才允许被恢复。</summary>
    [SugarColumn(IsNullable = true, ColumnDataType = "timestamptz")]
    public DateTime? LeaseUntilUtc { get; set; }

    /// <summary>本次执行实例的 fencing 标识；状态/结果写入必须带此值，避免迟到实例覆盖新执行。</summary>
    [SugarColumn(IsNullable = true)]
    public Guid? AttemptId { get; set; }

    /// <summary>Fenced immutable download-prefix checkpoint metadata; never contains source URLs or request credentials.</summary>
    [SugarColumn(IsNullable = true, ColumnDataType = "text")]
    public string? DownloadCheckpointJson { get; set; }

    /// <summary>最近一次租约心跳时间（UTC），用于观测长任务是否仍在运行。</summary>
    [SugarColumn(IsNullable = true, ColumnDataType = "timestamptz")]
    public DateTime? LastHeartbeatAtUtc { get; set; }

    /// <summary>导入流水线完成后的自动评分（0-100）；未评分为 null。</summary>
    [SugarColumn(IsNullable = true)]
    public int? AutoScore { get; set; }

    /// <summary>是否因评分达标被自动直通入库（false 表示转人工审核或未处理完）。</summary>
    public bool IsAutoPublished { get; set; }

    /// <summary>失败错误码（机器可读）。</summary>
    [SugarColumn(IsNullable = true)]
    public string? ErrorCode { get; set; }

    /// <summary>面向用户的脱敏错误信息。</summary>
    [SugarColumn(IsNullable = true)]
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 多候选换源模式下的各 provider 尝试错误聚合，JSON 数组：[{provider, attemptIndex, errorCode, errorMessage}]。
    /// 全源失败终态时完整保留每个候选的失败原因，便于管理端排查。
    /// </summary>
    [SugarColumn(ColumnDataType = "text", IsNullable = true)]
    public string? AttemptErrorsJson { get; set; }

    /// <summary>显式手动重试的轮次；null 保留历史任务语义，同轮次租约恢复与自动退避共用该值。</summary>
    [SugarColumn(IsNullable = true)]
    public Guid? RetryRoundId { get; set; }

    /// <summary>自动重试已发生的次数（失败时按 30s/2min/10min 指数退避重排队，达 3 次才转 failed 终态）。</summary>
    public int AutoRetryCount { get; set; }

    /// <summary>下次自动重试的最早时间（UTC）；null 表示立即可被拾取。仅 queued 状态下有意义。</summary>
    [SugarColumn(IsNullable = true, ColumnDataType = "timestamptz")]
    public DateTime? NextRetryAtUtc { get; set; }

    /// <summary>移交导入流水线后关联的导入条目 Id（跳转审核页用）。</summary>
    [SugarColumn(IsNullable = true)]
    public Guid? ImportItemId { get; set; }

    /// <summary>发起任务的管理员用户 Id。</summary>
    public Guid CreatedByUserId { get; set; }

    /// <summary>任务创建时间（UTC）。</summary>
    [SugarColumn(ColumnDataType = "timestamptz")]
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>最近状态/字段更新时间（UTC）。</summary>
    [SugarColumn(ColumnDataType = "timestamptz")]
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
