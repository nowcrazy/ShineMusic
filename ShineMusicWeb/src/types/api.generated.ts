/**
 * ============================================================================
 * 【自动生成，请勿手工修改】
 *
 * 本文件由 `dotnet run --project ShineMusicApi/tools/ContractGenerator` 从后端
 * `ShineMusicApi` 目录下的 `public sealed record` DTO 生成。
 *
 * 单一来源：后端 Contracts → App 与 Web 两份同名文件，内容完全一致。
 *
 * 修改契约的流程：
 *   1. 改后端 Contracts/ 下的 record；
 *   2. 跑 `yarn gen:contracts`（App / Web 任一目录）重新生成两份文件；
 *   3. `git diff` 里同步出现的前端变化就是「本次契约变更的影响面」。
 *
 * 若后端的改动没有反映到这里，说明命令没跑；直接手改本文件会在下次生成时被覆盖。
 *
 * 命名规则：C# `XxxDto` / `XxxRequest` / `XxxResponse` → TS `ApiXxx`。
 * 与历史手写名不一致的类型，在 `src/types/music.ts` 中以 export alias 收口，
 * 页面只需 import 老名字，迁移期不需要改业务代码。
 * ============================================================================
 */


/** 批量加入曲库请求：预检命中公共曲库的歌曲可直接引用，无需上传文件。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiAddToLibraryRequest {
  trackIds: readonly string[]
}

/** 管理员可见的精选歌单详情，保留发布状态和封面标识。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminCollectionDtos.cs` */
export interface ApiAdminCollectionDetail {
  id: string
  title: string
  description?: string | null
  artworkUrl?: string | null
  artworkId?: string | null
  isPublished: boolean
  tracks: readonly ApiTrack[]
}

/** 管理员可见的精选歌单摘要，包括草稿和空歌单。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminCollectionDtos.cs` */
export interface ApiAdminCollectionSummary {
  id: string
  title: string
  description?: string | null
  artworkUrl?: string | null
  trackCount: number
  isPublished: boolean
}

/** /// 管理员新建用户入参：邮箱/用户名/昵称/密码 + 初始角色（user / tempadmin / admin）。 /// 等价于命令行 --create-admin 的在线版——可在不停止服务的情况下直接创建任意角色账号， /// 尤其用于在线新增管理员，免去停服跑命令的麻烦。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminCreateUser {
  email: string
  userName: string
  displayName: string
  password: string
  role: string
}

/** 管理员查看用户歌单的基本信息、已入库曲目及待补齐条目。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export interface ApiAdminPlaylistDetail {
  playlist: ApiAdminPlaylistSummary
  tracks: readonly ApiTrack[]
  pendingTracks: readonly ApiPlaylistPendingTrack[]
}

/** 管理员歌单列表条目；用户个人歌单仍保持仅本人可见，管理员通过独立管理权限访问。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export interface ApiAdminPlaylistSummary {
  id: string
  name: string
  description?: string | null
  userId: string
  ownerDisplayName: string
  ownerUserName?: string | null
  ownerEmail?: string | null
  trackCount: number
  pendingTrackCount: number
  createdAtUtc: string
  updatedAtUtc: string
  artworkUrl?: string | null
}

/** 管理员重置用户密码入参。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminResetPassword {
  newPassword: string
}

/** 管理员修改用户角色入参：user 普通用户 / tempadmin 临时管理员（3 天）/ admin 管理员。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminSetRole {
  role: string
}

/** /// 管理端用户列表条目（含角色与锁定状态；IsLockedOut 表示当前处于锁定/禁用状态）。 /// Roles 为有效角色：临时管理员未过期时含 admin；TempAdminUntilUtc 仅临时管理员有值，到期自动降级。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminUserItem {
  id: string
  email?: string | null
  userName?: string | null
  displayName: string
  roles: readonly string[]
  tempAdminUntilUtc?: string | null
  createdAtUtc: string
  lockoutEnabled: boolean
  lockoutEnd?: string | null
  accessFailedCount: number
  isLockedOut: boolean
}

/** /// 专辑详情页数据。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiAlbumDetail {
  /** 专辑唯一标识。 */
  id: string
  /** 专辑标题。 */
  title: string
  /** 发行年份；未知时为 null。 */
  releaseYear?: number | null
  /** 专辑艺人列表（合辑可能包含多位艺人）。 */
  artists: readonly ApiArtistSummary[]
  /** 专辑封面地址；无封面时为 null。 */
  artworkUrl?: string | null
  /** 专辑包含的曲目列表。 */
  tracks: readonly ApiTrack[]
}

/** /// 专辑摘要信息，用于嵌套展示。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiAlbumSummary {
  /** 专辑唯一标识。 */
  id: string
  /** 专辑标题。 */
  title: string
}

/** /// 单条错误详情，错误码稳定可被客户端程序化处理，消息面向最终用户。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiErrorDetail {
  /** 机器可读的稳定错误码（如 authentication_required、permission_denied、internal_error）。 */
  code: string
  /** 面向用户的错误描述文案。 */
  message: string
  /** 请求跟踪标识，与服务端日志关联，便于问题排查。 */
  traceId: string
}

/** /// 所有 API 错误响应的统一外层结构。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiErrorResponse {
  /** 错误详情。 */
  error: ApiErrorDetail
  data?: unknown | null
}

/** 所有业务 JSON 响应的统一信封。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ApiResponse.cs` */
export interface ApiResponse<T> {
  /** 成功时的原始业务数据；失败时为 null。 */
  data?: T | null
  /** 成功时为 null；失败时的错误详情。 */
  error?: ApiErrorDetail | null
}

/** /// 艺人详情页数据。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiArtistDetail {
  /** 艺人唯一标识。 */
  id: string
  /** 艺人名称。 */
  name: string
  /** 艺人简介文案；未维护时为 null。 */
  biography?: string | null
  /** 该艺人关联的专辑摘要列表。 */
  albums: readonly ApiAlbumSummary[]
  /** 该艺人关联的曲目列表。 */
  tracks: readonly ApiTrack[]
}

/** /// 艺人摘要信息，用于嵌套在曲目、专辑等对象中。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiArtistSummary {
  /** 艺人唯一标识。 */
  id: string
  /** 艺人名称。 */
  name: string
}

/** 封面上传成功后的结果：封面标识与其读取地址。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiArtworkUploadResult {
  /** 封面唯一标识。 */
  id: string
  /** 封面读取地址。 */
  artworkUrl: string
}

/** /// 可播放音频流的技术信息，客户端据此选择播放地址与解码方式。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiAudio {
  /** 音频容器格式标识（如 m4a、flac）。 */
  container: string
  /** 音频编码格式标识（如 aac、flac）。 */
  codec: string
  /** 音频码率，单位 kbps；原始文件信息缺失时可能为 null。 */
  bitrateKbps?: number | null
}

/** /// 登录/刷新成功后返回给客户端的认证响应载荷：访问令牌 + 刷新令牌 + 令牌类型 + 有效期秒数。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Service/TokenService.cs` */
export interface ApiAuthToken {
  /** JWT 访问令牌。 */
  accessToken: string
  /** 刷新令牌明文（仅此一次随响应下发）。 */
  refreshToken: string
  /** 令牌类型（Bearer）。 */
  tokenType: string
  /** 访问令牌有效期（秒）。 */
  expiresIn: number
}

/** 头像上传/更换的响应，对应 POST /api/v1/me/avatar。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiAvatarUrl {
  avatarUrl?: string | null
}

/** /// 批量发布中单条的结果。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkPublishItemResult {
  /** 导入项标识。 */
  itemId: string
  /** 源文件显示名（前端方便识别）。 */
  displayName: string
  /** 是否发布成功。 */
  published: boolean
  /** 成功时返回的曲目标识；失败时为 null。 */
  trackId?: string | null
  /** 失败原因；成功时为 null。 */
  error?: string | null
  /** 仅本次重新匹配的判断与操作结果。 */
  diagnosis?: ApiImportDiagnosis | null
}

/** /// 批量发布候选（一键发布高分）结果。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkPublishResult {
  /** 本次扫描到的候选条目总数。 */
  total: number
  /** 实际发布成功的条数。 */
  success: number
  /** 每条的发布结果明细（成功/失败原因）。 */
  items: readonly ApiBulkPublishItemResult[]
}

/** /// 批量审核中单条的结果。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkReviewItemResult {
  /** 导入条目 Id。 */
  itemId: string
  /** 源文件显示名。 */
  displayName: string
  /** 是否审核操作成功。 */
  success: boolean
  /** 失败原因；成功时为 null。 */
  error?: string | null
}

/** /// 批量审核请求体：一次请求对多个导入条目执行「通过」或「拒绝」。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkReviewRequest {
  /** 要审核的导入条目 Id 列表。 */
  itemIds: readonly string[]
  /** 审核动作：approve=通过 / reject=拒绝。 */
  action: string
  /** 拒绝原因（reject 时必填，写入审计日志）；approve 时可省略。 */
  reason?: string | null
}

/** /// 批量审核结果。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkReviewResult {
  /** 本次处理的条目总数。 */
  total: number
  /** 操作成功的条数。 */
  success: number
  /** 每条的执行结果明细。 */
  results: readonly ApiBulkReviewItemResult[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export interface ApiCatalogMapping {
  id: string
  trackId: string
  trackIdNamespace: string
  externalTrackId: string
  identifierType: string
  conflictTrackId?: string | null
  isActive: boolean
  verificationMethod?: string | null
  evidenceVersion?: string | null
  verifiedAtUtc?: string | null
  revokedAtUtc?: string | null
  revokeReason?: string | null
}

/** 应用一次元数据维护预览。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataApply {
  items: readonly ApiCatalogMetadataSelection[]
}

/** 一项实际或预计的字段变化。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataChange {
  field: string
  before?: string | null
  after?: string | null
  source: string
}

/** 已发布曲目元数据维护的只读范围。空范围会被拒绝，避免意外操作全库。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataPreview {
  trackIds: readonly string[]
}

/** 一批维护操作的结果。部分曲目失败时仍返回其他曲目的诊断。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataResult {
  items: readonly ApiCatalogMetadataRow[]
}

/** 回退已应用的维护操作。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataRollback {
  operationIds: readonly string[]
}

/** 逐曲维护诊断，供管理端逐项解释和显式确认。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataRow {
  trackId: string
  title: string
  version: string
  status: string
  changes: readonly ApiCatalogMetadataChange[]
  sharedAlbumTracks: number
  originalScore?: number | null
  estimatedScore?: number | null
  operationId?: string | null
  issues: readonly string[]
  canRepairStatus: boolean
}

/** 单曲维护应用选择。Version 必须来自同一次预览，避免覆盖较新的编辑。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export interface ApiCatalogMetadataSelection {
  trackId: string
  version: string
  repairStatus: boolean
}

/** 密码修改请求体，对应 POST /api/v1/me/password。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiChangePassword {
  currentPassword: string
  newPassword: string
}

/** 站内榜单，统计开始播放事件，不声称具备有效收听时长口径。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ChartDtos.cs` */
export interface ApiChart {
  id: string
  title: string
  description: string
  source: string
  computedAtUtc: string
  periodStartUtc?: string | null
  metric: string
  entries: readonly ApiChartEntry[]
  tracks: readonly ApiTrack[]
}

/** 与兼容的 Tracks 列表按顺序对应的排名和统计依据。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ChartDtos.cs` */
export interface ApiChartEntry {
  rank: number
  trackId: string
  listenerCount?: number | null
  playCount?: number | null
  favoriteCount?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ChartDtos.cs` */
export interface ApiChartsResponse {
  items: readonly ApiChart[]
}

/** /// 合集详情，包含完整曲目列表。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiCollectionDetail {
  /** 合集唯一标识。 */
  id: string
  /** 合集标题。 */
  title: string
  /** 合集描述；未填写时为 null。 */
  description?: string | null
  /** 合集封面地址；无封面时为 null。 */
  artworkUrl?: string | null
  /** 合集内的曲目列表。 */
  tracks: readonly ApiTrack[]
}

/** /// 合集（运营精选集或歌单）的摘要信息。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiCollectionSummary {
  /** 合集唯一标识。 */
  id: string
  /** 合集标题。 */
  title: string
  /** 合集描述；未填写时为 null。 */
  description?: string | null
  /** 合集封面地址；无封面时为 null。 */
  artworkUrl?: string | null
  /** 合集内曲目数量（冗余计数，避免列表场景再查明细）。 */
  trackCount: number
}

/** 点赞/取消点赞操作后的最新状态。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiCommentLikeResult {
  /** 该评论最新点赞总数。 */
  likeCount: number
  /** 操作后当前用户是否处于已点赞状态。 */
  likedByMe: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export interface ApiConfirmCatalogMapping {
  trackId: string
  trackIdNamespace: string
  externalTrackId: string
  identifierType?: string | null
  reason: string
  confirmed: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export interface ApiCreateCollection {
  title: string
  description?: string | null
  trackIds: readonly string[]
  artworkId?: string | null
}

/** 发表评论 / 回复的请求体。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiCreateComment {
  /** 评论文本，1~500 字符。 */
  content: string
  /** 父评论 Id（回复时传入，指向同一曲目的顶层评论）；顶层评论为 null。 */
  parentId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export interface ApiCreateInvitation {
  email?: string | null
}

/** /// 管理端创建歌词请求体。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiCreateLyric {
  /** 语言代码；可为空。 */
  language?: string | null
  /** 歌词格式：plain 或 lrc，默认 plain。 */
  format?: string | null
  /** 歌词正文，不能为空。 */
  content: string
  /** 是否设为该曲目默认歌词。 */
  isDefault: boolean
  /** original 或 translation，默认 original。 */
  role?: string | null
  /** 译文必须关联同曲目的原文。 */
  translationOfLyricId?: string | null
}

/** /// 创建歌单的请求体；字段均可空，实际必填规则由服务端校验。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiCreatePlaylist {
  /** 歌单名称。 */
  name?: string | null
  /** 歌单描述。 */
  description?: string | null
  /** 预先上传的封面图片资源标识；为 null 时自动使用第一首曲目的封面。 */
  artworkId?: string | null
}

/** /// 用户提交点歌（求歌）请求的请求体，描述希望曲库收录的歌曲；字段必填规则由服务端校验。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiCreateSongRequest {
  /** 期望收录的曲目标题。 */
  title?: string | null
  /** 艺人名称。 */
  artistName?: string | null
  /** 专辑名称。 */
  albumTitle?: string | null
  /** 用户附加说明/备注。 */
  note?: string | null
}

/** /// 创建下载任务请求。 /// 两种模式互斥： /// 1) 单 provider 模式（旧前端兼容）：Provider + ProviderTrackIds + Metadata； /// 2) 多候选换源模式（新前端）：Candidates —— 跨 provider 搜索结果已按音质从好到坏排序， /// 任务创建后自动带 CandidateProvidersJson，下载阶段按顺序依次尝试换源。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiCreateSourceDownloadTasks {
  provider?: string | null
  providerTrackIds?: readonly string[] | null
  metadata?: Record<string, ApiSourceSearchItem> | null
  candidates?: readonly ApiSourceSearchItem[] | null
  expectedTrack?: ApiSourceExpectedTrack | null
}

/** 创建下载任务响应：新建/重置入队的任务与因重复被跳过的平台曲目 Id。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiCreateSourceDownloadTasksResult {
  created: readonly ApiExternalDownloadTask[]
  skippedDuplicates: readonly string[]
}

/** /// 当前登录用户的资料快照，对应 GET /api/v1/me。 /// 前端据此决定「管理员入口显隐」与头像展示，但真正的权限判定始终以服务端为准。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiCurrentUser {
  /** 用户唯一标识。 */
  id: string
  /** 登录邮箱（与邀请绑定的邮箱一致）。 */
  email: string
  /** 展示昵称。 */
  displayName: string
  /** 角色码列表；包含 admin 表示管理员。 */
  roles: readonly string[]
  /** 头像读取地址（带版本参数用于缓存刷新）；未上传时为 null。 */
  avatarUrl?: string | null
}

/** /// 每日推荐结果（GET /api/v1/recommendations/daily）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiDailyRecommendation {
  /** 推荐日期（yyyy-MM-dd，服务器本地日期）。 */
  date: string
  /** 是否为基于该用户行为的个性化结果；false 表示热门/最新兜底。 */
  personalized: boolean
  /** 推荐曲目列表（默认 30 首，互不重复）。 */
  tracks: readonly ApiTrack[]
}

/** /// 元数据/歌词一键补全结果：更新后的导入项与本次实际补齐的字段清单。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiEnrichImportItemResult {
  /** 补全后的导入项最新状态（前端直接用它刷新表单）。 */
  item: ApiLibraryImportItem
  /** 本次补齐的字段标识列表（lyrics/translatedLyrics/album/genres/releaseYear/cover/trackNumber/discNumber/explicit）；空数组表示外部源均无命中。 */
  filled: readonly string[]
  /** 本次补全的判断与操作结果。 */
  diagnosis?: ApiImportDiagnosis | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ExternalChartDtos.cs` */
export interface ApiExternalChart {
  id: string
  title: string
  source: string
  sourceUrl: string
  updatedAt?: string | null
  fetchedAt?: string | null
  stale: boolean
  status: string
  tracks: readonly ApiExternalChartEntry[]
}

/** External ranking metadata; a missing local track must never change its official rank. */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ExternalChartDtos.cs` */
export interface ApiExternalChartEntry {
  rank: number
  sourceTrackId: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  artworkUrl?: string | null
  sourceUrl: string
  track?: ApiTrack | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ExternalChartDtos.cs` */
export interface ApiExternalCharts {
  source: string
  items: readonly ApiExternalChart[]
}

/** 外部下载任务视图（含评分与直通标记，供任务列表/详情展示）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiExternalDownloadTask {
  id: string
  provider: string
  providerTrackId: string
  title?: string | null
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  quality?: string | null
  license?: string | null
  sourcePageUrl?: string | null
  coverUrl?: string | null
  status: string
  autoScore?: number | null
  autoPublished: boolean
  errorCode?: string | null
  errorMessage?: string | null
  autoRetryCount: number
  nextRetryAtUtc?: string | null
  importItemId?: string | null
  createdAtUtc: string
  updatedAtUtc: string
  hasLyrics?: boolean | null
  releaseYear?: number | null
  attemptErrors?: readonly ApiTaskAttemptError[] | null
}

/** 任务分页响应。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiExternalDownloadTaskList {
  items: readonly ApiExternalDownloadTask[]
  total: number
  page: number
  pageSize: number
}

/** 已达到自动投递次数上限的待处理 outbox 消息；sent 历史不在此列表。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiFailedMessageOutbox {
  id: string
  queueName: string
  taskId: string
  attempts: number
  createdAtUtc: string
  availableAtUtc: string
  lastError?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiFailedMessageOutboxList {
  items: readonly ApiFailedMessageOutbox[]
  total: number
  page: number
  pageSize: number
}

/** /// 设置曲目反馈（PUT /api/v1/me/feedback/{trackId}）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiFeedback {
  /** 反馈类型：like / dislike / not_interested。 */
  kind: string
}

/** 关注关系状态快照。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiFollowStatus {
  /** 当前用户是否已关注目标用户。 */
  isFollowing: boolean
  /** 当前用户关注了多少人（关注数）。 */
  followersCount: number
  /** 目标用户的粉丝数（被多少人关注）。 */
  followingCount: number
}

/** 健康探针状态。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ApiResponse.cs` */
export interface ApiHealthStatus {
  /** 服务存活状态。 */
  status: string
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export interface ApiHistoricalCatalogMappingCandidate {
  downloadTaskId: string
  trackIdNamespace: string
  externalTrackId: string
  identifierType: string
  candidateTrackId: string
  sourceTitle?: string | null
  catalogTitle: string
}

/** 独立音频检查结果；仅公开受控原因与提示，不包含存储键、文件路径或内部异常。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportAudioCheck {
  status: string
  reason?: string | null
  messages: readonly string[]
}

/** 单次本地查询、补全与入库结果，独立于历史警告。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportDiagnosis {
  localReason: string
  audioStatus: string
  filled: readonly string[]
  missing: readonly string[]
  skipped: readonly string[]
  sources: readonly string[]
  candidates: readonly string[]
  beforeScore?: number | null
  afterScore?: number | null
  action: string
}

/** /// 从源文件解析出的音频元数据，管理员可在人工审核环节修正后再正式入库。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportMetadata {
  /** 曲目标题；标签缺失时为 null。 */
  title?: string | null
  /** 艺人名列表（原标签可能含多位艺人）。 */
  artists: readonly string[]
  /** 专辑标题；缺失时为 null。 */
  albumTitle?: string | null
  /** 碟内曲目号；缺失时为 null。 */
  trackNumber?: number | null
  /** 碟片号；缺失时为 null。 */
  discNumber?: number | null
  /** 发行年份；缺失时为 null。 */
  releaseYear?: number | null
  /** 流派标签列表。 */
  genres: readonly string[]
  /** 音频时长，单位毫秒；探测失败时为 null。 */
  durationMs?: number | null
  /** 容器格式标识；探测失败时为 null。 */
  container?: string | null
  /** 音频编码标识；探测失败时为 null。 */
  codec?: string | null
  /** 音频码率，单位 kbps；探测失败时为 null。 */
  bitrateKbps?: number | null
  /** 源文件中是否包含可提取的内嵌封面。 */
  artworkAvailable: boolean
  /** 当前歌词正文（可能来自内嵌标签、旁挂 .lrc、外部源自动匹配或人工补充）；无歌词时为 null。 */
  lyrics?: string | null
  /** 歌词来源标识：embedded / sidecar / lrclib / manual；无歌词时为 null。 */
  lyricsSource?: string | null
  /** 歌词匹配置信度（0~1）；外部源按相似度打分，其余为 1。 */
  lyricsConfidence?: number | null
  /** 完整发行日期。 */
  releaseDate?: string | null
  /** 国际标准录音代码。 */
  isrc?: string | null
  /** 专辑艺人。 */
  albumArtists?: readonly string[] | null
  /** 原始流派。 */
  originalGenres?: readonly string[] | null
  /** 来源、人工锁与冲突。 */
  fieldAudit?: readonly ApiMetadataFieldAudit[] | null
  /** 与原文配对的中文译文，缺失时为 null。 */
  translatedLyrics?: string | null
  /** 中文译文来源。 */
  translationSource?: string | null
  /** 用户定义的可选扩展元数据 JSON 对象。 */
  extensionMetadata?: Record<string, unknown> | null
  /** 可识别地区分类：华语 / 欧美 / 日韩 / 其他；无法判定时为 null。 */
  regionCategory?: string | null
}

/** 自动发布重试诊断；不包含内部异常、文件路径或输入指纹。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportPublicationRetry {
  /** 已经执行的自动发布次数。 */
  attempts: number
  /** 自动发布的最大尝试次数。 */
  maxAttempts: number
  /** scheduled / manual_review / exhausted。 */
  disposition: string
  /** 发布失败的机器可读原因。 */
  reason: string
  /** 受控的可读失败原因。 */
  message: string
  /** 下次执行时间（UTC），停止自动重试时为空。 */
  nextRetryAtUtc?: string | null
}

/** 单条评分变化；Reasons 为分项扣分与核验说明。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportRescoreItem {
  id: string
  oldScore?: number | null
  newScore: number
  policyVersion: number
  verificationStatus: string
  changed: boolean
  reasons: readonly string[]
}

/** 可续跑的分页评分处理结果。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportRescoreResult {
  items: readonly ApiImportRescoreItem[]
  page: number
  pageSize: number
  total: number
  updated: number
  skipped: number
  hasMore: boolean
}

/** 资料与匹配评分；V2 增加发行年、封面和核验状态，历史六维记录按 V1 展示。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportScoreBreakdown {
  total: number
  title: ApiScoreSegment
  artists: ApiScoreSegment
  album: ApiScoreSegment
  duration: ApiScoreSegment
  region: ApiScoreSegment
  lyrics: ApiScoreSegment
  releaseYear?: ApiScoreSegment | null
  artwork?: ApiScoreSegment | null
  policyVersion: number
  policyId?: string | null
  verificationStatus?: string | null
  scoredAt?: string | null
  isCurrent: boolean
  audioCheck?: ApiImportAudioCheck | null
}

/** /// 导入源文件的基础信息。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportSourceFile {
  /** 上传时的原始文件名，仅用于界面展示，不参与服务端存储路径拼装。 */
  displayName: string
  /** 源文件大小，单位字节。 */
  sizeBytes: number
  /** ffprobe 探测到的容器格式标识；探测失败时为 null。 */
  container?: string | null
  /** ffprobe 探测到的音频编码标识；探测失败时为 null。 */
  codec?: string | null
}

/** /// 单个导入文件的服务端转码状态。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportTranscode {
  /** 转码状态标识（排队中/处理中/完成/失败等）；未进入转码时为 null。 */
  status?: string | null
  /** 实际产出的目标格式标识；未产出时为 null。 */
  outputFormat?: string | null
  /** 产出音频码率，单位 kbps；未产出时为 null。 */
  bitrateKbps?: number | null
  /** 转码失败时的机器可读错误码；成功或未执行时为 null。 */
  errorCode?: string | null
  /** 安全的可读处理失败原因；不包含原始进程输出和服务器路径。 */
  errorMessage?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export interface ApiInvitationCode {
  code: string
  invitation: ApiInvitation
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export interface ApiInvitation {
  id: string
  email?: string | null
  status: string
  createdAt: string
  expiresAt: string
  sentAt?: string | null
  redeemedAt?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiInvitationValidation {
  email: string
  channel: string
  expiresAt: string
}

/** /// 一次批量上传形成的导入批次，包含批次内全部导入项。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiLibraryImportBatch {
  /** 批次唯一标识。 */
  id: string
  /** 批次整体处理状态标识。 */
  status: string
  /** 批次内的导入项列表。 */
  items: readonly ApiLibraryImportItem[]
  /** 批次创建时间（UTC）。 */
  createdAt: string
}

/** /// 批量导入中的单个文件项（一个源文件对应一个导入项）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiLibraryImportItem {
  /** 导入项唯一标识。 */
  id: string
  /** 导入项审核/处理状态标识。 */
  status: string
  /** 源文件基础信息。 */
  sourceFile: ApiImportSourceFile
  /** 解析出的音频元数据。 */
  metadata: ApiImportMetadata
  /** 服务端转码状态。 */
  transcode: ApiImportTranscode
  /** 非阻断性警告信息（如元数据缺失、标签可疑等），不阻止导入但提示管理员核对。 */
  warnings: readonly string[]
  /** 导入项创建时间（UTC）。 */
  createdAt: string
  /** 导入项最近更新时间（UTC）。 */
  updatedAt: string
  /** 关联的点歌需求标识；未关联时为 null。 */
  songRequestId?: string | null
  /** 与关联需求的匹配结果；未关联或元数据未解析时为 null。 */
  songRequestMatch?: ApiSongRequestMatch | null
  /** 自动评分总分（0-100）；未评分或评分机制未启用时为 null。 */
  autoScore?: number | null
  /** 是否由评分闸门自动发布；false 表示人工审核后发布或尚未发布。 */
  autoPublished: boolean
  /** 带规则版本的资料与匹配评分明细；历史六维记录兼容读取。 */
  scoreBreakdown?: ApiImportScoreBreakdown | null
  /** 自动发布的受控失败诊断，与音频处理/转码状态分别展示。 */
  publicationRetry?: ApiImportPublicationRetry | null
}

/** /// 带上传者信息的导入条目（管理端审核列表用）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiLibraryImportItemWithUploader {
  /** 导入条目本体。 */
  item: ApiLibraryImportItem
  /** 批次上传者用户 Id；用于区分管理员导入与用户上传。 */
  uploadedByUserId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowPage<T> {
  items: readonly T[]
  page: number
  pageSize: number
  total: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowResolveRequest {
  decision: string
  reason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowReview {
  id: string
  kind: string
  status: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  originalContainer?: string | null
  originalCodec?: string | null
  originalBitrateKbps?: number | null
  sampleRateHz?: number | null
  bitsPerSample?: number | null
  channels?: number | null
  codecProfile?: string | null
  expiresAtUtc: string
  sourceTrackId?: string | null
  existingTrackId?: string | null
  existingTrackTitle?: string | null
  existingTrackArtists: readonly string[]
  existingCodec?: string | null
  existingBitrateKbps?: number | null
  reviewReason: string
  resolutionReason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowSettings {
  privateReviewDays: number
  publicReviewDays: number
  recycleDays: number
  reminderHours: number
  mp3MinimumKbps: number
  aacLcMinimumKbps: number
  opusMinimumKbps: number
  vorbisMinimumKbps: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowTrack {
  trackId: string
  title: string
  artists: readonly string[]
  isPublic: boolean
  addedAtUtc: string
  recycleExpiresAtUtc?: string | null
}

/** /// 播放历史中的一条（某曲目最近一次收听 + 累计播放次数）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiListeningHistoryItem {
  /** 曲目展示信息。 */
  track: ApiTrack
  /** 最近一次收听时间（UTC）。 */
  lastPlayedAtUtc: string
  /** 累计播放次数。 */
  playCount: number
}

/** 登录审计条目（管理端日志页展示）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiLoginAuditItem {
  id: string
  login: string
  userId?: string | null
  result: string
  reason: string
  ip: string
  clientType?: string | null
  deviceInfo?: string | null
  createdAtUtc: string
  clientPlatform?: string | null
  publicIpv4?: string | null
  localIpv4?: string | null
  directIp?: string | null
  directIpStatus?: string | null
  directIpCheckedAtUtc?: string | null
  directIpReason?: string | null
  localIpv4Status?: string | null
  localIpv4CheckedAtUtc?: string | null
  localIpv4Reason?: string | null
  localIpv4Source?: string | null
  localIpv4s: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiLogin {
  email?: string | null
  username?: string | null
  password: string
  clientType?: string | null
}

/** /// 歌词展示信息，前端播放时按需拉取对应语言/格式的歌词。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiLyric {
  /** 歌词唯一标识。 */
  id: string
  /** 所属曲目 Id。 */
  trackId: string
  /** 语言代码（如 zh-CN、en）；未知时为 null。 */
  language?: string | null
  /** 歌词格式：plain（纯文本）或 lrc（带时间轴）。 */
  format: string
  /** 歌词正文内容。 */
  content: string
  /** 是否为该曲目默认展示的歌词。 */
  isDefault: boolean
  /** 最后更新时间（UTC）。 */
  updatedAtUtc: string
  /** original 原文或 translation 译文。 */
  role: string
  /** 译文对应的原文歌词标识。 */
  translationOfLyricId?: string | null
}

/** 仅管理员可见的失败消息及人工重放记录。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiMessageDeadLetter {
  id: string
  queueName: string
  taskId?: string | null
  bodyBase64: string
  failureReason: string
  failedAtUtc: string
  replayCount: number
  lastReplayAtUtc?: string | null
  replayedAtUtc?: string | null
  replayOutboxId?: string | null
  replayLeaseUntilUtc?: string | null
  lastReplayError?: string | null
  canReplay: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiMessageDeadLetterList {
  items: readonly ApiMessageDeadLetter[]
  total: number
  page: number
  pageSize: number
}

/** RabbitMQ 单个队列的运行状态。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiMessageQueueStatus {
  /** 队列名（vhost 内唯一）。 */
  name: string
  /** 业务角色说明（导入/下载队列等），未登记的队列回退为"未登记队列"。 */
  role: string
  /** 运行状态（running / down / idle 等，来自 Management API）。 */
  state: string
  /** 待消费消息数（积压）。 */
  messagesReady: number
  /** 已投递未确认数（正在处理中）。 */
  messagesUnacknowledged: number
  /** 在线消费者数量。 */
  consumers: number
  /** 消费端预取数（QoS），同时作为该通道的并行处理上限。 */
  prefetch: number
  /** 实际并行处理条数 = 在线消费者数 × 预取数。 */
  concurrency: number
  /** 消费模式：serial 串行 / parallel 并行 / offline 无消费者。 */
  mode: string
  /** 每秒发布速率；队列从未有流量时 Management API 不返回该字段，为 null。 */
  publishRate?: number | null
  /** 每秒投递速率；同上，无流量历史时为 null。 */
  deliverRate?: number | null
}

/** 队列中的具体业务任务；DetailsJson 不包含隔离存储内部路径或文件哈希。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiMessageQueueTask {
  id: string
  queueName: string
  state: string
  status: string
  title?: string | null
  artistsJson?: string | null
  albumTitle?: string | null
  originalFileName?: string | null
  provider?: string | null
  providerTrackId?: string | null
  sourcePageUrl?: string | null
  fileSizeBytes?: number | null
  container?: string | null
  codec?: string | null
  bitrateKbps?: number | null
  retryCount: number
  nextRetryAtUtc?: string | null
  errorCode?: string | null
  errorMessage?: string | null
  detailsJson: string
  createdAtUtc: string
  updatedAtUtc: string
}

/** 队列业务任务明细及匹配筛选条件的总数。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiMessageQueueTaskList {
  queueName: string
  state: string
  total: number
  page: number
  limit: number
  items: readonly ApiMessageQueueTask[]
}

/** 字段来源与冲突；ValueJson与CandidateJson存储字段值，允许人工锁定空值。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MetadataAuditDtos.cs` */
export interface ApiMetadataFieldAudit {
  field: string
  valueJson?: string | null
  source: string
  sourceId?: string | null
  observedAtUtc: string
  manualLocked: boolean
  candidateJson?: string | null
  candidateSource?: string | null
  reason?: string | null
}

/** /// 音乐首页的聚合数据，一次请求返回首页各区块内容。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiMusicHome {
  /** 首页主推/焦点曲目；未配置时为 null。 */
  featured?: ApiTrack | null
  /** 精选合集摘要列表。 */
  collections: readonly ApiCollectionSummary[]
  /** 最近入库曲目的分页结果。 */
  recentlyAdded: ApiPageResult<ApiTrack>
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NeteaseAccountDtos.cs` */
export interface ApiNeteaseAccountStatus {
  configured: boolean
  authenticated: boolean
  userId?: string | null
  nickname?: string | null
  avatarUrl?: string | null
  message?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NeteaseAccountDtos.cs` */
export interface ApiNeteaseQrLogin {
  key: string
  qrImage: string
  qrUrl: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NeteaseAccountDtos.cs` */
export interface ApiNeteaseQrLoginStatus {
  status: string
  message?: string | null
}

/** /// 站内信列表项。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NotificationDtos.cs` */
export interface ApiNotification {
  /** 消息唯一标识。 */
  id: string
  /** 消息类型（如 song_request.declined）。 */
  kind: string
  /** 标题。 */
  title: string
  /** 正文说明；无正文时为 null。 */
  body?: string | null
  /** 点击跳转的前端页面路径；无跳转时为 null。 */
  linkUrl?: string | null
  /** 关联资源类型；无关联时为 null。 */
  resourceType?: string | null
  /** 关联资源 Id；无关联时为 null。 */
  resourceId?: string | null
  /** 是否已读。 */
  isRead: boolean
  /** 创建时间（UTC）。 */
  createdAt: string
}

/** 操作审计条目（管理端日志页展示）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiOperationAuditItem {
  id: string
  actorUserId: string
  actorName?: string | null
  action: string
  resourceType: string
  resourceId: string
  resourceName?: string | null
  detailsJson?: string | null
  ip?: string | null
  clientType?: string | null
  deviceInfo?: string | null
  createdAtUtc: string
  clientPlatform?: string | null
  publicIpv4?: string | null
  localIpv4?: string | null
  directIp?: string | null
  directIpStatus?: string | null
  directIpCheckedAtUtc?: string | null
  directIpReason?: string | null
  localIpv4Status?: string | null
  localIpv4CheckedAtUtc?: string | null
  localIpv4Reason?: string | null
  localIpv4Source?: string | null
  localIpv4s: readonly string[]
}

/** /// 分页查询结果的统一包装。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiPageResult<T> {
  /** 当前页的数据列表。 */
  items: readonly T[]
  /** 当前页码，从 1 开始。 */
  page: number
  /** 每页条数。 */
  pageSize: number
  /** 符合查询条件的记录总数（用于客户端计算总页数）。 */
  total: number
}

/** /// 上报一条收听事件（POST /api/v1/me/play-events）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiPlayEvent {
  /** 被收听的曲目 ID。 */
  trackId: string
  /** 事件类型：play / complete / skip。 */
  eventType: string
  /** 事件发生时的播放进度（毫秒），可选。 */
  positionMs?: number | null
}

/** /// 用户歌单详情，包含完整曲目列表。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiPlaylistDetail {
  /** 歌单唯一标识。 */
  id: string
  /** 歌单名称。 */
  name: string
  /** 歌单描述；未填写时为 null。 */
  description?: string | null
  /** 歌单内的曲目列表。 */
  tracks: readonly ApiTrack[]
  /** 歌单最近更新时间（UTC）。 */
  updatedAt: string
  /** 歌单封面地址；未自定义时使用第一首曲目的封面，无可用封面时为 null。 */
  artworkUrl?: string | null
  /** 歌单导入产生的待补齐曲目（未匹配到曲库、静默下载进行中或失败的条目）。 */
  pendingTracks?: readonly ApiPlaylistPendingTrack[] | null
}

/** 独立下载队列响应，不包含歌单 Id，因为该操作不会创建歌单。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistDownloadQueue {
  total: number
  matched: number
  queued: number
}

/** 解析预览请求体。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportParseRequest {
  /** 外部平台歌单链接。 */
  url?: string | null
  /** Queue only: zero-based preview row indices; omitted means the whole playlist. */
  selectedIndices?: readonly number[] | null
  /** Preview snapshot required for an explicit selection. */
  snapshotId?: string | null
}

/** 解析预览响应。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportParseResponse {
  platform: string
  name: string
  coverUrl?: string | null
  total: number
  tracks: readonly ApiPlaylistImportPreviewTrack[]
  snapshotId?: string | null
}

/** 解析预览响应中的单条曲目。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportPreviewTrack {
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  matched: boolean
  matchedTrackId?: string | null
}

/** 原始快照与当前歌单计数；重复曲目合并后两者可能不同，快照不丢失。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistImportProgressDtos.cs` */
export interface ApiPlaylistImportProgress {
  playlistId: string
  originalCount?: number | null
  linkedCount: number
  pendingCount: number
  originalSnapshotJson?: string | null
  items: readonly ApiPlaylistImportProgressItem[]
}

/** 逐条保留来源与处理阶段，便于排查导入未完成原因。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistImportProgressDtos.cs` */
export interface ApiPlaylistImportProgressItem {
  position: number
  title: string
  sourcePlatform: string
  sourceTrackId?: string | null
  sourceUrl?: string | null
  status: string
  downloadTaskId?: string | null
  downloadStatus?: string | null
  importItemId?: string | null
  importStatus?: string | null
  errorCode?: string | null
  errorMessage?: string | null
  searchDiagnosticsJson?: string | null
}

/** 导入请求体。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportRequest {
  /** 外部平台歌单链接。 */
  url?: string | null
  /** 新歌单名称（留空则用原歌单名）。 */
  name?: string | null
  /** /// 未匹配曲目是否加入后台下载队列。缺省 true（加入队列）； /// 传 false 则仅导入歌单，未匹配曲目标记为跳过，不占用带宽，之后可在「重新补齐」中手动排入队列。 /// */
  downloadMissing?: boolean | null
}

/** 导入响应。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportResponse {
  /** 新歌单 Id。 */
  playlistId: string
  /** 原歌单曲目总数。 */
  total: number
  /** 已匹配曲库直接入歌单的数量。 */
  matched: number
  /** 进入待补齐（静默下载）的数量。 */
  pending: number
}

/** /// 歌单导入产生的待补齐曲目（前端灰色展示，发布完成后自动转正）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiPlaylistPendingTrack {
  /** 待补齐条目唯一标识。 */
  id: string
  /** 曲目标题。 */
  title: string
  /** 艺人名列表。 */
  artists: readonly string[]
  /** 专辑名。 */
  albumTitle?: string | null
  /** 时长（毫秒）。 */
  durationMs?: number | null
  /** 封面地址。 */
  coverUrl?: string | null
  /** 原歌单内排序序号（0 起）。 */
  sortOrder: number
  /** 状态：pending/downloading/no_source/failed。 */
  status: string
}

/** 重新补齐响应：各分项处理结果。 */
/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistRematch {
  /** 歌单 Id。 */
  playlistId: string
  /** 参与检查的待处理曲目总数。 */
  total: number
  /** 命中曲库直接转正的曲目数。 */
  promoted: number
  /** 成功重建下载任务的曲目数。 */
  retried: number
  /** 仍未找到可用音源的曲目数。 */
  noSource: number
  /** 下载仍在进行中、保持不动的曲目数。 */
  unchanged: number
}

/** 本人歌单的稳定分享入口；客户端以当前系统公开地址拼接 SharePath。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistShareDtos.cs` */
export interface ApiPlaylistShare {
  /** 原歌单标识。 */
  playlistId: string
  /** 由服务端生成的随机分享标识。 */
  shareToken: string
  /** Web 分享路径，固定为 /share/playlist/&lt;token&gt;。 */
  sharePath: string
}

/** /// 用户歌单的摘要信息，用于歌单列表等场景。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiPlaylistSummary {
  /** 歌单唯一标识。 */
  id: string
  /** 歌单名称。 */
  name: string
  /** 歌单描述；未填写时为 null。 */
  description?: string | null
  /** 歌单内曲目数量。 */
  trackCount: number
  /** 歌单信息（含曲目增删）的最近更新时间（UTC）。 */
  updatedAt: string
  /** 歌单封面地址；未自定义时使用第一首曲目的封面，无可用封面时为 null。 */
  artworkUrl?: string | null
}

/** 预检命中的曲目摘要。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiPrecheckMatch {
  /** 曲目 Id。 */
  trackId: string
  /** 曲目标题。 */
  title: string
  /** 艺人名列表。 */
  artists: readonly string[]
  /** 是否已公开（公开曲目可被任何用户引用）。 */
  isPublic: boolean
  /** 封面图 URL；无封面时为 null。 */
  artworkUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiPrivateOriginalStorage {
  usedBytes: number
  limitBytes: number
  remainingBytes?: number | null
  originalCount: number
}

/** 导入项发布成功后的结果：正式库中的曲目标识与该导入项的最新状态。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiPublishImportItemResult {
  /** 入库曲目标识。 */
  trackId: string
  /** 导入项发布后的状态标识（通常为 published）。 */
  status: string
}

/** 上传响应中进入处理队列的新歌：转码 + 歌词自动匹配完成后私有入库。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiQueuedUpload {
  itemId: string
  displayName: string
}

/** 管理员读取推荐策略时返回当前策略及下一生效版本。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiRecommendationStrategyAdmin {
  active: ApiRecommendationStrategyValues
  scheduled?: ApiRecommendationStrategyValues | null
  scheduledEffectiveDate?: string | null
}

/** 当前生效或排期生效的个性化推荐策略参数。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiRecommendationStrategyValues {
  dailyTrackCount: number
  artistAffinityWeight: number
  playCountWeight: number
  playCountCap: number
  skipPenalty: number
  favoriteBoost: number
  likeBoost: number
  dislikePenalty: number
  nonRepeatDays: number
  recentRecommendationPenalty: number
  newTrackBoostDays: number
  newTrackBoostMax: number
}

/** 上传响应中已引用（去重命中）的曲目：秒级加入曲库，无需等待处理。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiReferencedTrack {
  trackId: string
  title: string
  artists: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiRefreshToken {
  refreshToken?: string | null
  clientType?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiRegister {
  invitationToken?: string | null
  password: string
  displayName: string
  email?: string | null
}

/** 上传响应中无法引用/无法处理的文件（如他人私有曲目）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiRejectedUpload {
  displayName: string
  reason: string
}

/** /// 管理员重新开启已拒绝需求的请求体。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiReopenSongRequest {
  /** 重新开启原因，写入时间线并通知提交人。 */
  reason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export interface ApiReplaceCollectionTracks {
  trackIds: readonly string[]
}

/** 分页预览或应用新版评分；默认只试算且不包含已发布条目。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiRescoreImportItems {
  dryRun: boolean
  page: number
  pageSize: number
  includePublished: boolean
  itemIds?: readonly string[] | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export interface ApiRevokeCatalogMapping {
  reason: string
}

/** 单项评分和证据状态；历史记录没有 Status。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiScoreSegment {
  score: number
  maxScore: number
  reason: string
  status?: string | null
}

/** /// 点歌请求的展示信息。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiSongRequest {
  /** 点歌请求唯一标识。 */
  id: string
  /** 曲目标题。 */
  title: string
  /** 艺人名称。 */
  artistName: string
  /** 专辑名称；用户未提供时为 null。 */
  albumTitle?: string | null
  /** 当前处理状态标识。 */
  status: string
  /** 该请求获得的支持票数，用于排序热门诉求。 */
  voteCount: number
  /** 当前查看用户是否已为该请求投过票。 */
  myVote: boolean
  /** 已采纳并匹配的曲库曲目标识；未匹配时为 null。 */
  matchedTrackId?: string | null
  /** 请求创建时间（UTC）。 */
  createdAt: string
  /** 请求最近更新时间（UTC）。 */
  updatedAt: string
  /** 是否由当前查看用户本人提交。 */
  createdByMe: boolean
}

/** /// 导入项元数据与目标点歌需求的匹配结果（读取时实时计算，元数据被修正后立即刷新）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiSongRequestMatch {
  /** 结论档位：match（一致）/ fuzzy（微小差异）/ mismatch（不一致）。 */
  kind: string
  /** 待上架曲目的展示串（标题 - 艺人）。 */
  trackDisplay: string
  /** 目标需求的展示串（标题 - 艺人）。 */
  requestDisplay: string
  /** 是否会在发布时被强制阻断（由全局配置决定）。 */
  blocking: boolean
  /** 给管理员看的中文提示。 */
  message: string
}

/** /// 点歌需求时间线上的单个事件，用于在卡片上展示「提交 → 纳入计划 → 处理中 → 已入库」的进度。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiSongRequestTimelineItem {
  /** 事件唯一标识。 */
  id: string
  /** 事件类型：submitted/planned/in_progress/fulfilled/declined/withdrawn/reopened。 */
  kind: string
  /** 变更前状态；提交事件为 null。 */
  fromStatus?: string | null
  /** 变更后状态。 */
  toStatus?: string | null
  /** 操作人身份：user/admin/system。 */
  actorKind: string
  /** 备注（拒绝原因/重新开启原因）；仅提交人本人与管理员可见，其余情况为 null。 */
  note?: string | null
  /** 事件发生时间（UTC）。 */
  createdAt: string
}

/** 经实测选择的来源身份；元数据和下载地址必须由服务器重新获取。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceDownloadRetryCandidate {
  provider: string
  providerTrackId: string
}

/** 可选的同任务候选恢复请求；空请求体保留原手动重试行为。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceDownloadRetry {
  expectedUpdatedAtUtc: string
  candidate?: ApiSourceDownloadRetryCandidate | null
}

/** 用户/原歌单要求的歌曲身份，与可变下载候选分开保存。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceExpectedTrack {
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
}

/** 同一字段在搜索与单曲详情中的来源可能不同。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceMetadataField {
  field: string
  search: ApiSourceMetadataFieldOrigin
  detail: ApiSourceMetadataFieldOrigin
}

/** 字段在某入口中的映射说明；Supported 不保证每首歌都有值。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceMetadataFieldOrigin {
  supported: boolean
  source: string
  meaning: string
}

/** 独立能力配置与实现声明；运行时健康不改写配置。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceProviderAbility {
  implemented: boolean
  enabled: boolean
  status: string
  evidence?: string | null
}

/** 音源能力目录；字段映射是代码声明，不是实时平台探测结果。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceProvider {
  provider: string
  priority: number
  enabled: boolean
  disabledReason?: string | null
  metadata: ApiSourceProviderAbility
  search: ApiSourceProviderAbility
  download: ApiSourceProviderAbility
  metadataFields: readonly ApiSourceMetadataField[]
}

/** 单个音源平台的错误说明（搜索聚合时单源失败不拖垮整体）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceProviderError {
  provider: string
  message: string
}

/** 音源搜索结果条目（跨平台统一模型，与 IMusicSourceProvider.SourceSearchResult 对齐）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceSearchItem {
  provider: string
  providerTrackId: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  genres: readonly string[]
  coverUrl?: string | null
  sourcePageUrl?: string | null
  license?: string | null
  quality: string
  isLosslessAvailable: boolean
  releaseYear?: number | null
}

/** 搜索响应：合并各平台结果 + 失败平台列表 + 因不可下载被过滤的数量。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceSearch {
  results: readonly ApiSourceSearchItem[]
  providerErrors: readonly ApiSourceProviderError[]
  filteredCount: number
}

/** /// 存储审计结果：曲库根目录下磁盘文件与数据库引用的对账明细。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageAudit {
  /** 数据库引用的存储键数量（MediaAsset + Artwork）。 */
  referencedFileCount: number
  /** 有文件引用的曲目数（每首对应原件/播放件/封面等多个文件，与文件数对照可消除歧义）。 */
  trackCount: number
  /** 磁盘上实际存在的文件数量（曲库根目录内）。 */
  diskFileCount: number
  /** 缺失文件数：数据库有引用但磁盘不存在（通常是误删或磁盘故障，只报告不自动修复）。 */
  missingFileCount: number
  /** 孤儿文件数：磁盘存在但数据库无任何引用（可安全清理）。 */
  orphanFileCount: number
  /** 孤儿文件合计可回收字节数。 */
  reclaimableBytes: number
  /** 空目录数量（无文件且无子目录，通常为删除残留）。 */
  emptyDirectoryCount: number
  /** 孤儿文件明细列表（含类型分类，便于前端预览）。 */
  orphans: readonly ApiStorageOrphanFile[]
  /** 缺失文件明细列表（含存储键与归属引用说明，便于人工排查）。 */
  missing: readonly ApiStorageMissingFile[]
  /** 空目录相对路径列表（含末尾斜杠的存储键形式）。 */
  emptyDirectories: readonly string[]
  /** 按曲目聚合的库内文件明细（音频 + 封面），末尾可能附带「其他引用」杂项组。 */
  groups: readonly ApiStorageFileGroup[]
}

/** /// 孤儿文件清理的执行结果。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageCleanup {
  /** 实际删除的孤儿文件数量。 */
  deletedOrphanCount: number
  /** 实际删除释放的字节数。 */
  deletedBytes: number
  /** 连带移除的空目录数量（孤儿删除后递归发现的）。 */
  removedEmptyDirectoryCount: number
}

/** /// 按曲目聚合的文件分组：一首曲目的全部关联文件（媒体资产 + 封面）放在一起展示。 /// TrackId 为 null 时是「其他引用」杂项组（仅被专辑/精选集引用或悬挂的封面记录）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageFileGroup {
  /** 曲目 Id；null 表示非曲目分组。 */
  trackId?: string | null
  /** 分组标题（曲目标题或「其他引用」）。 */
  title: string
  /** 艺术家名（多位的拼接，无则 null）。 */
  artists?: string | null
  /** 所属专辑标题（单曲为 null）。 */
  albumTitle?: string | null
  /** 曲目时长（毫秒）。 */
  durationMs?: number | null
  /** 曲目是否已发布（上架）。 */
  isPublished: boolean
  /** 组内在盘文件合计字节数。 */
  totalBytes: number
  /** 组内文件明细。 */
  files: readonly ApiStorageGroupFile[]
}

/** /// 单个磁盘文件的引用信息（相对曲库根目录的存储键与大小）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageFileRef {
  /** 相对存储键，形如 original/{trackId}/{assetId}.ext 或 artwork/{artworkId}.jpg。 */
  storageKey: string
  /** 文件大小（字节）。 */
  sizeBytes: number
}

/** 分组内的单个文件明细。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageGroupFile {
  /** 相对存储键。 */
  storageKey: string
  /** 在盘字节数；缺失时为 0。 */
  sizeBytes: number
  /** 文件类别：audio / artwork。 */
  kind: string
  /** 文件角色：primary（主资产）/ variant（转码产物）/ artwork（封面）。 */
  role: string
  /** 人类可读补充：音频为「容器 · 编码 · 码率」，封面为 MIME/共享说明，其他引用组为归属说明。 */
  detail?: string | null
  /** 文件是否在磁盘上存在（false 即缺失文件）。 */
  onDisk: boolean
  /** 媒体资产发布状态；封面行为 null。 */
  isPublished?: boolean | null
}

/** 缺失文件明细：库有引用但磁盘不存在，附带归属引用说明（哪些曲目/专辑/精选集在引用它）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageMissingFile {
  /** 相对存储键。 */
  storageKey: string
  /** 文件类别：audio / artwork / other。 */
  kind: string
  /** 人类可读的归属引用列表，如「曲目《xxx》音频」「专辑《yyy》封面」。 */
  referencedBy: readonly string[]
}

/** 孤儿文件明细：存储键与大小之外附带类型分类（audio/artwork/other），便于前端决定是否可预览。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageOrphanFile {
  /** 相对存储键。 */
  storageKey: string
  /** 文件大小（字节）。 */
  sizeBytes: number
  /** 文件类别：audio（音频）/ artwork（封面图片）/ other（其他，按扩展名推断）。 */
  kind: string
}

/** /// 换源重试请求：对已失败任务换一个音源平台重新创建下载任务。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSwitchSourceRequest {
  /** 可选：指定目标音源平台。留空则自动在除当前 provider 外的所有已启用平台上搜索匹配。 */
  provider?: string | null
}

/** /// 换源重试响应：新创建的任务 + 换源来源信息。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSwitchSourceResponse {
  newTaskId: string
  newProvider: string
  newProviderTrackId: string
  title?: string | null
  artists: readonly string[]
  autoMatched: boolean
  message?: string | null
}

/** /// 服务端当前功能开关与上传限制的快照，客户端据此显隐功能入口并做上传前校验。 /// 各布尔字段与 Features 配置节一一对应。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiSystemCapabilities {
  /** 是否允许匿名试听。 */
  anonymousPlayback: boolean
  /** 是否开放用户个人歌单/收藏。 */
  userCollections: boolean
  /** 是否开放点歌功能。 */
  songRequests: boolean
  /** 是否开放管理员媒体库导入。 */
  adminLibraryImport: boolean
  /** 导入内容是否需人工审核。 */
  manualReview: boolean
  /** 是否开放运营精选合集。 */
  editorialCollections: boolean
  /** 是否采集播放/聆听事件。 */
  listeningEvents: boolean
  /** 是否启用个性化推荐。 */
  personalizedRecommendations: boolean
  /** 是否启用服务端转码。 */
  serverTranscoding: boolean
  /** 是否开放用户上传本地音频（扫码导入）：上传的歌曲默认私有、可立即收听，是否转公开由管理员审核决定。 */
  userUploads: boolean
  /** 允许上传的音频容器格式标识列表。 */
  allowedFormats: readonly string[]
  /** 单文件上传大小上限，单位字节；未配置限制时为 null。 */
  maxUploadSizeBytes?: number | null
  /** 修改密码要求达到的最低强度等级（0-4），由 PasswordPolicy:MinimumStrength 下发。 */
  minimumPasswordStrength: number
}

/** 单次下载尝试的安全诊断计数，不包含地址、请求头或响应正文。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiTaskAttemptDiagnostics {
  resolvedCandidates: number
  qualityFilteredCandidates: number
  downloadAttempts: number
  audioRejectedCandidates: number
  resolutionErrors: number
  downloadErrors: number
  resolution?: readonly ApiTaskResolutionDiagnostic[] | null
}

/** 下载任务单次换源尝试的失败记录（对应 AttemptErrorsJson 的单条）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiTaskAttemptError {
  provider: string
  attemptIndex: number
  errorCode?: string | null
  message?: string | null
  reasonCode?: string | null
  stage?: string | null
  diagnostics?: ApiTaskAttemptDiagnostics | null
  fallbackDiscoveryAttempted: boolean
  fallbackDiscoveryOutcome?: string | null
  fallbackCandidatesFound: number
}

/** 解析阶段的安全事件，仅记录固定阶段、原因码、HTTP 状态及候选数量。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiTaskResolutionDiagnostic {
  stage: string
  code: string
  httpStatus?: number | null
  candidateCount?: number | null
  resolverId?: string | null
}

/** /// 曲目评论（或回复）的展示信息。顶层评论的 <paramref name="Replies"/> 内嵌其回复列表； /// 回复本身的 Replies 恒为空。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiTrackComment {
  /** 评论唯一标识。 */
  id: string
  /** 被评论曲目 Id。 */
  trackId: string
  /** 发表用户 Id。 */
  userId: string
  /** 发表用户展示名（昵称）。 */
  userName: string
  /** 父评论 Id；顶层评论为 null。 */
  parentId?: string | null
  /** 评论文本。 */
  content: string
  /** 发表时间（UTC）。 */
  createdAtUtc: string
  /** 该评论的回复列表（仅顶层评论填充）。 */
  replies?: readonly ApiTrackComment[] | null
  /** 该评论的点赞总数。 */
  likeCount: number
  /** 当前用户是否已点赞（未登录恒为 false）。 */
  likedByMe: boolean
}

/** /// 曲目物理删除的执行结果：删除数据库行并同步清理磁盘文件。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiTrackDeleteResult {
  /** 被删除曲目的标识。 */
  trackId: string
  /** 被删除曲目的标题（删除前快照，便于审计追溯）。 */
  title: string
  /** 实际删除的磁盘文件数量（媒体资产 + 可能连带删除的封面）。 */
  deletedFileCount: number
  /** 实际删除释放的字节数。 */
  deletedBytes: number
  /** 封面是否随曲目一并删除（数据库行与文件；被其他曲目/专辑/精选集共享的封面会保留）。 */
  artworkDeleted: boolean
}

/** /// 曲目（可播放的单条音频）的完整展示信息。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiTrack {
  /** 曲目唯一标识。 */
  id: string
  /** 曲目标题。 */
  title: string
  /** 参与该曲目的艺人列表（支持多位艺人）。 */
  artists: readonly ApiArtistSummary[]
  /** 所属专辑摘要；单曲等无专辑场景为 null。 */
  album?: ApiAlbumSummary | null
  /** 在专辑碟片内的曲目序号；未知时为 null。 */
  trackNumber?: number | null
  /** 碟片号，用于多碟专辑；未知时为 null。 */
  discNumber?: number | null
  /** 发行年份；未知时为 null。 */
  releaseYear?: number | null
  /** 流派/风格标签列表。 */
  genres: readonly string[]
  /** 曲目时长，单位毫秒；探测失败时为 null。 */
  durationMs?: number | null
  /** 封面图片地址；无封面时为 null。 */
  artworkUrl?: string | null
  /** 可播放音频信息；未完成转码或当前功能开关不允许播放时为 null。 */
  audio?: ApiAudio | null
  /** 完整发行日期。 */
  releaseDate?: string | null
  /** ISRC。 */
  isrc?: string | null
  /** 专辑艺人。 */
  albumArtists?: readonly string[] | null
  /** 原始流派。 */
  originalGenres?: readonly string[] | null
  /** 用户定义的扩展元数据；播放和索引所需字段仍使用专用属性。 */
  extensionMetadata?: Record<string, unknown> | null
  /** 地区分类；未知时为 null。 */
  regionCategory?: string | null
  /** 核心资料缺失或无效的字段键；由服务端统一判定。 */
  missingCoreMetadata?: readonly string[] | null
}

/** 未匹配/无音源曲目：来自「加入下载队列」或「导入歌单」两条链路中未建任务的条目。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiUnmatchedTrack {
  /** 条目 Id。 */
  id: string
  /** 来源链路：queue（独立加入下载队列）/ playlist（歌单待补齐）。 */
  origin: string
  /** 曲目标题。 */
  title: string
  /** 艺人列表。 */
  artists: readonly string[]
  /** 专辑名。 */
  albumTitle?: string | null
  /** 来源平台标识（netease/qqmusic/kuwo/kugou/qishui 等）。 */
  sourcePlatform?: string | null
  /** 所属歌单名；queue 链路为 null。 */
  playlistName?: string | null
  /** 状态：no_source（搜索无匹配）/ failed（任务失败）。 */
  status: string
  /** 中文原因摘要（由逐源诊断生成）。 */
  reason: string
  /** 条目创建时间（UTC）。 */
  createdAtUtc: string
}

/** 未匹配曲目分页响应；NoSource / TaskFailed 为不受分页影响的总数，用于标签页计数。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiUnmatchedTrackList {
  items: readonly ApiUnmatchedTrack[]
  total: number
  page: number
  pageSize: number
  noSource: number
  taskFailed: number
}

/** /// 未读消息数，供顶部角标轮询。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NotificationDtos.cs` */
export interface ApiUnreadNotificationCount {
  /** 未读条数。 */
  count: number
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export interface ApiUpdateAdminAlbum {
  title?: string | null
  artists?: readonly string[] | null
  releaseYear?: number | null
  artworkId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export interface ApiUpdateAdminArtist {
  name?: string | null
  biography?: string | null
}

/** 管理员修改用户歌单名称和描述；null 保留原值，空描述清除已有描述。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export interface ApiUpdateAdminPlaylist {
  name?: string | null
  description?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export interface ApiUpdateAdminTrack {
  title?: string | null
  artists?: readonly string[] | null
  albumId?: string | null
  trackNumber?: number | null
  discNumber?: number | null
  releaseYear?: number | null
  genres?: readonly string[] | null
  artworkId?: string | null
  extensionMetadata?: Record<string, unknown> | null
  regionCategory?: string | null
  clearTrackNumber?: boolean | null
  clearDiscNumber?: boolean | null
  clearReleaseYear?: boolean | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export interface ApiUpdateCollection {
  title?: string | null
  description?: string | null
  isPublished?: boolean | null
  artworkId?: string | null
}

/** 昵称修改请求体，对应 POST /api/v1/me/display-name。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiUpdateDisplayName {
  displayName: string
}

/** /// 管理员人工审核导入项时提交的修正后元数据；未传字段保持原值。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiUpdateImportItem {
  /** 修正后的曲目标题。 */
  title?: string | null
  /** 修正后的艺人名列表。 */
  artists?: readonly string[] | null
  /** 修正后的专辑标题。 */
  albumTitle?: string | null
  /** 修正后的碟内曲目号。 */
  trackNumber?: number | null
  /** 修正后的碟片号。 */
  discNumber?: number | null
  /** 修正后的发行年份。 */
  releaseYear?: number | null
  /** 修正后的流派标签列表。 */
  genres?: readonly string[] | null
  /** 修正后的歌词；传空字符串表示清空，不传则保持原值。 */
  lyrics?: string | null
  /** 关联的点歌请求标识；当本次导入用于满足某条点歌诉求时传入，否则为 null。 */
  songRequestId?: string | null
  /** 完整日期，空串清空。 */
  releaseDate?: string | null
  /** ISRC，空串清空。 */
  isrc?: string | null
  /** 专辑艺人，空数组清空。 */
  albumArtists?: readonly string[] | null
  /** 原始流派，空数组清空。 */
  originalGenres?: readonly string[] | null
  /** 中文译文；空字符串清空，不传保持原值。更换原文时需重新确认译文。 */
  translatedLyrics?: string | null
  /** 用户定义的扩展字段；不传保持原值，空对象清除。 */
  extensionMetadata?: Record<string, unknown> | null
  /** 地区分类；空字符串清除，不传保持原值。 */
  regionCategory?: string | null
}

/** /// 管理端更新歌词请求体（所有字段可选，仅更新提供的字段）。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiUpdateLyric {
  /** 语言代码；传空字符串表示清空。 */
  language?: string | null
  /** 歌词格式：plain 或 lrc。 */
  format?: string | null
  /** 歌词正文。 */
  content?: string | null
  /** 是否设为默认歌词。 */
  isDefault?: boolean | null
  /** original 或 translation；不传保持原值。 */
  role?: string | null
  /** 译文关联的原文；改为 original 时清空关联。 */
  translationOfLyricId?: string | null
}

/** /// 更新歌单信息的请求体；未传字段表示不修改。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiUpdatePlaylist {
  /** 新的歌单名称。 */
  name?: string | null
  /** 新的歌单描述。 */
  description?: string | null
  /** 新封面图片资源标识。 */
  artworkId?: string | null
  /** 是否移除自定义封面并恢复首曲封面；不能与 ArtworkId 同时指定。 */
  clearArtwork: boolean
}

/** 管理员提交的个性化推荐策略；所有数值均由数据注解限制有效范围。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiUpdateRecommendationStrategy {
  dailyTrackCount: number
  artistAffinityWeight: number
  playCountWeight: number
  playCountCap: number
  skipPenalty: number
  favoriteBoost: number
  likeBoost: number
  dislikePenalty: number
  nonRepeatDays: number
  recentRecommendationPenalty: number
  newTrackBoostDays: number
  newTrackBoostMax: number
}

/** /// 管理员处理点歌请求的请求体。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiUpdateSongRequest {
  /** 目标状态标识（如待处理、已采纳、已拒绝等，取值由服务端约定）。 */
  status?: string | null
  /** 管理员处理备注，对用户可见或留档。 */
  adminNote?: string | null
  /** 采纳时匹配到的正式曲库曲目标识；未匹配时为 null。 */
  matchedTrackId?: string | null
}

/** 自定义主题配置更新请求体，对应 PUT /api/v1/me/theme；颜色传 null 表示清除该槽位。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiUpdateUserTheme {
  accent?: string | null
  accent2?: string | null
  accent3?: string | null
  maskOpacity: number
  enabled: boolean
}

/** /// 预检请求中的单个文件指纹，由客户端在上传前读取本地文件标签得到。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckFile {
  /** 本地文件名。 */
  fileName: string
  /** 文件大小（字节）；读取失败时为 null。 */
  sizeBytes?: number | null
  /** 标签中的标题；无标签时为 null。 */
  title?: string | null
  /** 标签中的首位艺人；无标签时为 null。 */
  artist?: string | null
  /** 时长（毫秒）；读取失败时为 null。 */
  durationMs?: number | null
}

/** 批量预检请求：上传前把本地文件指纹批量发给服务端查重。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckRequest {
  files: readonly ApiUploadPrecheckFile[]
}

/** 批量预检响应。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckResponse {
  results: readonly ApiUploadPrecheckResult[]
}

/** 单个文件的预检结果。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckResult {
  /** 与请求对应的本地文件名。 */
  fileName: string
  /** 命中的曲目；未命中为 null（客户端应上传该文件）。 */
  match?: ApiPrecheckMatch | null
}

/** 用户对某曲目的反馈记录。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiUserFeedback {
  trackId: string
  kind: string
  updatedAtUtc: string
}

/** 我的曲库条目。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserLibraryItem {
  /** 曲目 Id。 */
  trackId: string
  /** 曲目标题。 */
  title: string
  /** 艺人名列表。 */
  artists: readonly string[]
  /** 专辑标题；无专辑时为 null。 */
  albumTitle?: string | null
  /** 时长（毫秒）。 */
  durationMs?: number | null
  /** 封面图 URL；无封面时为 null。 */
  artworkUrl?: string | null
  /** 是否已公开（私有曲目仅本人可见）。 */
  isPublic: boolean
  /** 加入曲库时间（UTC）。 */
  addedAtUtc: string
}

/** 用户公开摘要（关注列表 / 评论作者展示用）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiUserSummary {
  /** 用户唯一标识。 */
  id: string
  /** 展示名（昵称）。 */
  displayName: string
}

/** /// 用户自定义图片主题配置，对应 GET/PUT /api/v1/me/theme 与 POST /api/v1/me/theme/wallpaper 的响应。 /// 颜色为前端取色后的 #RRGGBB；从未配置过时各颜色字段为 null。 /// */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiUserTheme {
  /** 主强调色（#RRGGBB）；未配置为 null。 */
  accent?: string | null
  /** 次强调色（#RRGGBB）；可空。 */
  accent2?: string | null
  /** 第三强调色（#RRGGBB）；可空。 */
  accent3?: string | null
  /** 壁纸暗色遮罩不透明度（0-0.85）。 */
  maskOpacity: number
  /** 是否启用自定义主题（多端同步的开关事实源）。 */
  enabled: boolean
  /** 壁纸读取地址（带版本参数）；未上传为 null。地址需携带登录态请求取回。 */
  wallpaperUrl?: string | null
}

/** 当前用户上传批次的处理进度；接收文件成功不代表音频已完成入库。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserUploadBatch {
  /** 上传批次标识。 */
  id: string
  /** 批次处理状态。 */
  status: string
  /** 本批次用户上传文件的逐项处理结果。 */
  items: readonly ApiUserUploadItem[]
  /** 上传时间（UTC）。 */
  createdAt: string
}

/** 上传文件当前阶段、可播放曲目标识与安全的失败原因。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserUploadItem {
  /** 上传条目标识。 */
  itemId: string
  /** 原始文件展示名。 */
  displayName: string
  /** 排队、校验、解析、转码、已入库或失败状态。 */
  status: string
  /** 入库后可播放的曲目标识；尚未入库时为 null。 */
  trackId?: string | null
  /** 失败错误码；正常处理时为 null。 */
  errorCode?: string | null
  /** 安全的可读失败原因，不含服务器路径或工具输出。 */
  errorMessage?: string | null
  /** 最近处理时间（UTC）。 */
  updatedAt: string
}

/** 用户上传响应：区分“已引用”（秒级加入曲库）与“处理中”（新歌走转码与歌词匹配）。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserUploadResponse {
  batchId?: string | null
  referenced: readonly ApiReferencedTrack[]
  queued: readonly ApiQueuedUpload[]
  rejected: readonly ApiRejectedUpload[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiValidateInvitation {
  invitationToken?: string | null
}

/** 管理员明确核对指定字段；填写字段与核验字段分别记录。 */
/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiVerifyImportScore {
  fields: readonly string[]
  reason?: string | null
  expectedUpdatedAt?: string | null
}
