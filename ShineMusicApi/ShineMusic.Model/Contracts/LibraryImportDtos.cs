using System.Text.Json;

// 媒体库批量导入对外契约：描述导入批次/导入项、源文件信息、解析出的元数据、转码状态，以及管理员审核修正请求。
namespace ShineMusic.Model.Contracts;

/// <summary>
/// 导入源文件的基础信息。
/// </summary>
/// <param name="DisplayName">上传时的原始文件名，仅用于界面展示，不参与服务端存储路径拼装。</param>
/// <param name="SizeBytes">源文件大小，单位字节。</param>
/// <param name="Container">ffprobe 探测到的容器格式标识；探测失败时为 null。</param>
/// <param name="Codec">ffprobe 探测到的音频编码标识；探测失败时为 null。</param>
public sealed record ImportSourceFileDto(string DisplayName, long SizeBytes, string? Container, string? Codec);

/// <summary>
/// 从源文件解析出的音频元数据，管理员可在人工审核环节修正后再正式入库。
/// </summary>
/// <param name="Title">曲目标题；标签缺失时为 null。</param>
/// <param name="Artists">艺人名列表（原标签可能含多位艺人）。</param>
/// <param name="AlbumTitle">专辑标题；缺失时为 null。</param>
/// <param name="TrackNumber">碟内曲目号；缺失时为 null。</param>
/// <param name="DiscNumber">碟片号；缺失时为 null。</param>
/// <param name="ReleaseYear">发行年份；缺失时为 null。</param>
/// <param name="Genres">流派标签列表。</param>
/// <param name="DurationMs">音频时长，单位毫秒；探测失败时为 null。</param>
/// <param name="Container">容器格式标识；探测失败时为 null。</param>
/// <param name="Codec">音频编码标识；探测失败时为 null。</param>
/// <param name="BitrateKbps">音频码率，单位 kbps；探测失败时为 null。</param>
/// <param name="ArtworkAvailable">源文件中是否包含可提取的内嵌封面。</param>
/// <param name="Lyrics">当前歌词正文（可能来自内嵌标签、旁挂 .lrc、外部源自动匹配或人工补充）；无歌词时为 null。</param>
/// <param name="LyricsSource">歌词来源标识：embedded / sidecar / lrclib / manual；无歌词时为 null。</param>
/// <param name="LyricsConfidence">歌词匹配置信度（0~1）；外部源按相似度打分，其余为 1。</param>
/// <param name="ReleaseDate">完整发行日期。</param>
/// <param name="Isrc">国际标准录音代码。</param>
/// <param name="AlbumArtists">专辑艺人。</param>
/// <param name="OriginalGenres">原始流派。</param>
/// <param name="FieldAudit">来源、人工锁与冲突。</param>
/// <param name="TranslatedLyrics">与原文配对的中文译文，缺失时为 null。</param>
/// <param name="TranslationSource">中文译文来源。</param>
/// <param name="ExtensionMetadata">用户定义的可选扩展元数据 JSON 对象。</param>
/// <param name="RegionCategory">可识别地区分类：华语 / 欧美 / 日韩 / 其他；无法判定时为 null。</param>
public sealed record ImportMetadataDto(
    string? Title,
    IReadOnlyList<string> Artists,
    string? AlbumTitle,
    int? TrackNumber,
    int? DiscNumber,
    int? ReleaseYear,
    IReadOnlyList<string> Genres,
    long? DurationMs,
    string? Container,
    string? Codec,
    int? BitrateKbps,
    bool ArtworkAvailable,
    string? Lyrics,
    string? LyricsSource,
    double? LyricsConfidence,
    string? ReleaseDate = null,
    string? Isrc = null,
    IReadOnlyList<string>? AlbumArtists = null,
    IReadOnlyList<string>? OriginalGenres = null,
    IReadOnlyList<MetadataFieldAuditDto>? FieldAudit = null,
    string? TranslatedLyrics = null,
    string? TranslationSource = null,
    IReadOnlyDictionary<string, JsonElement>? ExtensionMetadata = null,
    string? RegionCategory = null);

/// <summary>
/// 单个导入文件的服务端转码状态。
/// </summary>
/// <param name="Status">转码状态标识（排队中/处理中/完成/失败等）；未进入转码时为 null。</param>
/// <param name="OutputFormat">实际产出的目标格式标识；未产出时为 null。</param>
/// <param name="BitrateKbps">产出音频码率，单位 kbps；未产出时为 null。</param>
/// <param name="ErrorCode">转码失败时的机器可读错误码；成功或未执行时为 null。</param>
/// <param name="ErrorMessage">安全的可读处理失败原因；不包含原始进程输出和服务器路径。</param>
public sealed record ImportTranscodeDto(string? Status, string? OutputFormat, int? BitrateKbps, string? ErrorCode, string? ErrorMessage = null);

/// <summary>
/// 导入项元数据与目标点歌需求的匹配结果（读取时实时计算，元数据被修正后立即刷新）。
/// </summary>
/// <param name="Kind">结论档位：match（一致）/ fuzzy（微小差异）/ mismatch（不一致）。</param>
/// <param name="TrackDisplay">待上架曲目的展示串（标题 - 艺人）。</param>
/// <param name="RequestDisplay">目标需求的展示串（标题 - 艺人）。</param>
/// <param name="Blocking">是否会在发布时被强制阻断（由全局配置决定）。</param>
/// <param name="Message">给管理员看的中文提示。</param>
public sealed record SongRequestMatchDto(
    string Kind,
    string TrackDisplay,
    string RequestDisplay,
    bool Blocking,
    string Message);

/// <summary>
/// 批量导入中的单个文件项（一个源文件对应一个导入项）。
/// </summary>
/// <param name="Id">导入项唯一标识。</param>
/// <param name="Status">导入项审核/处理状态标识。</param>
/// <param name="SourceFile">源文件基础信息。</param>
/// <param name="Metadata">解析出的音频元数据。</param>
/// <param name="Transcode">服务端转码状态。</param>
/// <param name="Warnings">非阻断性警告信息（如元数据缺失、标签可疑等），不阻止导入但提示管理员核对。</param>
/// <param name="CreatedAt">导入项创建时间（UTC）。</param>
/// <param name="UpdatedAt">导入项最近更新时间（UTC）。</param>
/// <param name="SongRequestId">关联的点歌需求标识；未关联时为 null。</param>
/// <param name="SongRequestMatch">与关联需求的匹配结果；未关联或元数据未解析时为 null。</param>
/// <param name="AutoScore">自动评分总分（0-100）；未评分或评分机制未启用时为 null。</param>
/// <param name="AutoPublished">是否由评分闸门自动发布；false 表示人工审核后发布或尚未发布。</param>
/// <param name="ScoreBreakdown">带规则版本的资料与匹配评分明细；历史六维记录兼容读取。</param>
/// <param name="PublicationRetry">自动发布的受控失败诊断，与音频处理/转码状态分别展示。</param>
public sealed record LibraryImportItemDto(
    Guid Id,
    string Status,
    ImportSourceFileDto SourceFile,
    ImportMetadataDto Metadata,
    ImportTranscodeDto Transcode,
    IReadOnlyList<string> Warnings,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    Guid? SongRequestId,
    SongRequestMatchDto? SongRequestMatch,
    double? AutoScore,
    bool AutoPublished,
    ImportScoreBreakdownDto? ScoreBreakdown,
    ImportPublicationRetryDto? PublicationRetry = null);

/// <summary>自动发布重试诊断；不包含内部异常、文件路径或输入指纹。</summary>
/// <param name="Attempts">已经执行的自动发布次数。</param>
/// <param name="MaxAttempts">自动发布的最大尝试次数。</param>
/// <param name="Disposition">scheduled / manual_review / exhausted。</param>
/// <param name="Reason">发布失败的机器可读原因。</param>
/// <param name="Message">受控的可读失败原因。</param>
/// <param name="NextRetryAtUtc">下次执行时间（UTC），停止自动重试时为空。</param>
public sealed record ImportPublicationRetryDto(int Attempts, int MaxAttempts, string Disposition,
    string Reason, string Message, DateTime? NextRetryAtUtc);

/// <summary>资料与匹配评分；V2 增加发行年、封面和核验状态，历史六维记录按 V1 展示。</summary>
public sealed record ImportScoreBreakdownDto(
    double Total,
    ScoreSegmentDto Title,
    ScoreSegmentDto Artists,
    ScoreSegmentDto Album,
    ScoreSegmentDto Duration,
    ScoreSegmentDto Region,
    ScoreSegmentDto Lyrics,
    ScoreSegmentDto? ReleaseYear = null,
    ScoreSegmentDto? Artwork = null,
    int PolicyVersion = 1,
    string? PolicyId = null,
    string? VerificationStatus = null,
    DateTime? ScoredAt = null,
    bool IsCurrent = false,
    ImportAudioCheckDto? AudioCheck = null);

/// <summary>单项评分和证据状态；历史记录没有 Status。</summary>
public sealed record ScoreSegmentDto(double Score, double MaxScore, string Reason, string? Status = null);

/// <summary>独立音频检查结果；仅公开受控原因与提示，不包含存储键、文件路径或内部异常。</summary>
public sealed record ImportAudioCheckDto(string Status, string? Reason, IReadOnlyList<string> Messages);

/// <summary>分页预览或应用新版评分；默认只试算且不包含已发布条目。</summary>
public sealed record RescoreImportItemsRequest(bool DryRun = true, int Page = 1, int PageSize = 100,
    bool IncludePublished = false, IReadOnlyList<Guid>? ItemIds = null);

/// <summary>单条评分变化；Reasons 为分项扣分与核验说明。</summary>
public sealed record ImportRescoreItemDto(Guid Id, double? OldScore, int NewScore, int PolicyVersion,
    string VerificationStatus, bool Changed, IReadOnlyList<string> Reasons);

/// <summary>可续跑的分页评分处理结果。</summary>
public sealed record ImportRescoreResultDto(IReadOnlyList<ImportRescoreItemDto> Items, int Page, int PageSize,
    int Total, int Updated, int Skipped, bool HasMore);

/// <summary>管理员明确核对指定字段；填写字段与核验字段分别记录。</summary>
public sealed record VerifyImportScoreRequest(IReadOnlyList<string> Fields, string? Reason = null, DateTime? ExpectedUpdatedAt = null);

/// <summary>
/// 一次批量上传形成的导入批次，包含批次内全部导入项。
/// </summary>
/// <param name="Id">批次唯一标识。</param>
/// <param name="Status">批次整体处理状态标识。</param>
/// <param name="Items">批次内的导入项列表。</param>
/// <param name="CreatedAt">批次创建时间（UTC）。</param>
public sealed record LibraryImportBatchDto(Guid Id, string Status, IReadOnlyList<LibraryImportItemDto> Items, DateTime CreatedAt);

/// <summary>
/// 管理员人工审核导入项时提交的修正后元数据；未传字段保持原值。
/// </summary>
/// <param name="Title">修正后的曲目标题。</param>
/// <param name="Artists">修正后的艺人名列表。</param>
/// <param name="AlbumTitle">修正后的专辑标题。</param>
/// <param name="TrackNumber">修正后的碟内曲目号。</param>
/// <param name="DiscNumber">修正后的碟片号。</param>
/// <param name="ReleaseYear">修正后的发行年份。</param>
/// <param name="Genres">修正后的流派标签列表。</param>
/// <param name="Lyrics">修正后的歌词；传空字符串表示清空，不传则保持原值。</param>
/// <param name="SongRequestId">关联的点歌请求标识；当本次导入用于满足某条点歌诉求时传入，否则为 null。</param>
/// <param name="ReleaseDate">完整日期，空串清空。</param>
/// <param name="Isrc">ISRC，空串清空。</param>
/// <param name="AlbumArtists">专辑艺人，空数组清空。</param>
/// <param name="OriginalGenres">原始流派，空数组清空。</param>
/// <param name="TranslatedLyrics">中文译文；空字符串清空，不传保持原值。更换原文时需重新确认译文。</param>
/// <param name="ExtensionMetadata">用户定义的扩展字段；不传保持原值，空对象清除。</param>
/// <param name="RegionCategory">地区分类；空字符串清除，不传保持原值。</param>
public sealed record UpdateImportItemRequest(
    string? Title,
    IReadOnlyList<string>? Artists,
    string? AlbumTitle,
    int? TrackNumber,
    int? DiscNumber,
    int? ReleaseYear,
    IReadOnlyList<string>? Genres,
    string? Lyrics,
    Guid? SongRequestId,
    string? ReleaseDate = null,
    string? Isrc = null,
    IReadOnlyList<string>? AlbumArtists = null,
    IReadOnlyList<string>? OriginalGenres = null,
    string? TranslatedLyrics = null,
    IReadOnlyDictionary<string, JsonElement>? ExtensionMetadata = null,
    string? RegionCategory = null);

/// <summary>
/// 带上传者信息的导入条目（管理端审核列表用）。
/// </summary>
/// <param name="Item">导入条目本体。</param>
/// <param name="UploadedByUserId">批次上传者用户 Id；用于区分管理员导入与用户上传。</param>
public sealed record LibraryImportItemWithUploaderDto(LibraryImportItemDto Item, Guid? UploadedByUserId);
/// <summary>导入项发布成功后的结果：正式库中的曲目标识与该导入项的最新状态。</summary>
/// <param name="TrackId">入库曲目标识。</param>
/// <param name="Status">导入项发布后的状态标识（通常为 published）。</param>
public sealed record PublishImportItemResultDto(Guid TrackId, string Status);

/// <summary>
/// 批量发布候选（一键发布高分）结果。
/// </summary>
/// <param name="Total">本次扫描到的候选条目总数。</param>
/// <param name="Success">实际发布成功的条数。</param>
/// <param name="Items">每条的发布结果明细（成功/失败原因）。</param>
public sealed record BulkPublishResultDto(int Total, int Success, IReadOnlyList<BulkPublishItemResult> Items);

/// <summary>
/// 批量发布中单条的结果。
/// </summary>
/// <param name="ItemId">导入项标识。</param>
/// <param name="DisplayName">源文件显示名（前端方便识别）。</param>
/// <param name="Published">是否发布成功。</param>
/// <param name="TrackId">成功时返回的曲目标识；失败时为 null。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
/// <param name="Diagnosis">仅本次重新匹配的判断与操作结果。</param>
public sealed record BulkPublishItemResult(
    Guid ItemId,
    string DisplayName,
    bool Published,
    Guid? TrackId,
    string? Error,
    ImportDiagnosisDto? Diagnosis = null);

/// <summary>单次本地查询、补全与入库结果，独立于历史警告。</summary>
public sealed record ImportDiagnosisDto(string LocalReason, string AudioStatus,
    IReadOnlyList<string> Filled, IReadOnlyList<string> Missing, IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Sources, IReadOnlyList<string> Candidates,
    double? BeforeScore, double? AfterScore, string Action);

/// <summary>
/// 元数据/歌词一键补全结果：更新后的导入项与本次实际补齐的字段清单。
/// </summary>
/// <param name="Item">补全后的导入项最新状态（前端直接用它刷新表单）。</param>
/// <param name="Filled">本次补齐的字段标识列表（lyrics/translatedLyrics/album/genres/releaseYear/cover/trackNumber/discNumber/explicit）；空数组表示外部源均无命中。</param>
/// <param name="Diagnosis">本次补全的判断与操作结果。</param>
public sealed record EnrichImportItemResultDto(LibraryImportItemDto Item, IReadOnlyList<string> Filled,
    ImportDiagnosisDto? Diagnosis = null);

/// <summary>
/// 批量审核请求体：一次请求对多个导入条目执行「通过」或「拒绝」。
/// </summary>
/// <param name="ItemIds">要审核的导入条目 Id 列表。</param>
/// <param name="Action">审核动作：approve=通过 / reject=拒绝。</param>
/// <param name="Reason">拒绝原因（reject 时必填，写入审计日志）；approve 时可省略。</param>
public sealed record BulkReviewRequestDto(
    IReadOnlyList<Guid> ItemIds,
    string Action,
    string? Reason);

/// <summary>
/// 批量审核中单条的结果。
/// </summary>
/// <param name="ItemId">导入条目 Id。</param>
/// <param name="DisplayName">源文件显示名。</param>
/// <param name="Success">是否审核操作成功。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
public sealed record BulkReviewItemResultDto(
    Guid ItemId,
    string DisplayName,
    bool Success,
    string? Error);

/// <summary>
/// 批量审核结果。
/// </summary>
/// <param name="Total">本次处理的条目总数。</param>
/// <param name="Success">操作成功的条数。</param>
/// <param name="Results">每条的执行结果明细。</param>
public sealed record BulkReviewResultDto(
    int Total,
    int Success,
    IReadOnlyList<BulkReviewItemResultDto> Results);


/// <summary>封面上传成功后的结果：封面标识与其读取地址。</summary>
/// <param name="Id">封面唯一标识。</param>
/// <param name="ArtworkUrl">封面读取地址。</param>
public sealed record ArtworkUploadResultDto(Guid Id, string ArtworkUrl);
