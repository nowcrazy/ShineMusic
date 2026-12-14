/**
 * 管理端曲库导入与审核服务：上传音频、查询导入批次/条目、试听、修正元数据、发布入库、拒绝。
 *
 * 对齐后端 /api/v1/admin/library 系列端点：
 * - POST   /imports                       （multipart 上传一批音频文件）
 * - GET    /imports                       （批次列表，支持 status 过滤与分页）
 * - GET    /imports/{id}                  （批次详情，含全部条目）
 * - GET    /import-items/{id}             （单条目详情）
 * - GET    /import-items/{id}/preview     （试听转码后音频流）
 * - PATCH  /import-items/{id}             （修正元数据：标题/艺人/专辑/曲序/碟序/年份/流派）
 * - POST   /import-items/{id}/publish     （审核通过，正式入库）
 * - DELETE /import-items/{id}             （拒绝，删除隔离区文件）
 * - POST   /import-items/bulk-review      （批量审核：通过 / 拒绝多个条目）
 */
import type { ApiPageResult } from '@/types/music'
import { watch } from 'vue'
import { sessionGeneration } from './session'
import { newImportUploadKey, planImportUploadBatches, sendImportUploadBatches } from './import-upload-batches'
import type {
  ApiBulkPublishResult, ApiEnrichImportItemResult,
  ApiImportScoreBreakdown,
  ApiImportPublicationRetry,
  ApiLibraryImportItemWithUploader,
  ApiLibraryImportItem,
  ApiRescoreImportItems,
  ApiImportRescoreResult,
  ApiVerifyImportScore,
} from '@/types/api.generated'
import { t } from '@/locale'
import { getAccessToken } from './tokens'
import { API_PREFIX, assertSessionRevisionCurrent, captureSessionRevision, http, request, resolveUrl } from './http'
import { uploadMultipart } from './files'
import {
  ApiBulkPublishResultContract, ApiImportDiagnosisContract, ApiBulkReviewItemResultContract, ApiImportMetadataContract,
  ApiImportPublicationRetryContract, ApiImportScoreBreakdownContract, ApiImportSourceFileContract,
  ApiImportTranscodeContract, ApiLibraryImportItemContract, ApiLibraryImportItemWithUploaderContract,
  ApiImportRescoreResultContract, ApiPageResultContract, ApiPublishImportItemResultContract, ApiSongRequestMatchContract,
  contract, type ApiContract,
} from '@/types/api.validation.generated'

export type EnrichResult = Omit<ApiEnrichImportItemResult, 'item'> & { item: LibraryImportItem }

/** 导入源文件信息 */
export interface ImportSourceFile {
  displayName: string
  sizeBytes: number
  container: string | null
  codec: string | null
}

/** 解析出的音频元数据 */
export interface ImportMetadata {
  title: string | null
  artists: string[]
  albumTitle: string | null
  trackNumber: number | null
  discNumber: number | null
  releaseYear: number | null
  genres: string[]
  durationMs: number | null
  container: string | null
  codec: string | null
  bitrateKbps: number | null
  artworkAvailable: boolean
  lyrics: string | null
  translatedLyrics?: string | null
  translationSource?: string | null
  /** 歌词来源：embedded / sidecar / lrclib / manual；无歌词时为 null */
  lyricsSource: string | null
  /** 歌词匹配置信度 0~1；外部源按相似度打分，其余为 1 */
  lyricsConfidence: number | null
  releaseDate?: string | null
  isrc?: string | null
  albumArtists?: string[] | null
  originalGenres?: string[] | null
  /** 用户定义的可选扩展元数据。 */
  extensionMetadata?: Record<string, unknown> | null
  /** 曲目市场地区：华语 / 欧美 / 日韩 / 其他。 */
  regionCategory?: string | null
  fieldAudit?: { field: string; source: string; sourceId: string | null; observedAtUtc: string; manualLocked: boolean; candidateJson?: string | null; candidateSource?: string | null; reason?: string | null }[] | null
}

/** 转码状态 */
export interface ImportTranscode {
  status: string | null
  outputFormat: string | null
  bitrateKbps: number | null
  errorCode: string | null
  errorMessage?: string | null
}

/** 与目标点歌需求的匹配结果（后端读取时实时计算，元数据改动后立即刷新） */
export interface SongRequestMatch {
  /** 结论：match=一致 / fuzzy=细微差异 / mismatch=不一致 */
  kind: 'match' | 'fuzzy' | 'mismatch'
  /** 待上架曲目的展示串（标题 - 艺人） */
  trackDisplay: string
  /** 目标需求的展示串（标题 - 艺人） */
  requestDisplay: string
  /** 是否会在发布时被强制阻断（由全局配置决定，true 表示管理员也无法覆盖） */
  blocking: boolean
  /** 给管理员看的中文提示 */
  message: string
}

/** 单个导入条目 */
export interface LibraryImportItem {
  id: string
  status: string
  sourceFile: ImportSourceFile
  metadata: ImportMetadata
  transcode: ImportTranscode
  warnings: string[]
  createdAt: string
  updatedAt: string
  /** 关联的点歌需求 id；null 表示未关联 */
  songRequestId: string | null
  /** 与关联需求的匹配结果；未关联或元数据未解析时为 null */
  songRequestMatch: SongRequestMatch | null
  /** 自动评分总分（0-100）；未评分时为 null */
  autoScore?: number | null
  /** 是否由评分闸门自动发布 */
  autoPublished: boolean
  /** 评分分项明细（音质/元数据/歌词） */
  scoreBreakdown?: ApiImportScoreBreakdown | null
  /** 自动发布诊断，与下载/转码完成分别展示。 */
  publicationRetry?: ApiImportPublicationRetry | null
}

/** 导入批次 */
export interface LibraryImportBatch {
  id: string
  status: string
  items: LibraryImportItem[]
  createdAt: string
}

const songRequestMatchContract: ApiContract<SongRequestMatch> = {
  check(value, path) {
    ApiSongRequestMatchContract.check(value, path)
    if (!['match', 'fuzzy', 'mismatch'].includes((value as SongRequestMatch).kind)) throw new Error('Invalid match kind')
  },
}
const importItemContract = contract.object<LibraryImportItem>({
  id: { contract: contract.string }, status: { contract: contract.string },
  sourceFile: { contract: ApiImportSourceFileContract }, metadata: { contract: ApiImportMetadataContract },
  transcode: { contract: ApiImportTranscodeContract }, warnings: { contract: contract.array(contract.string) },
  createdAt: { contract: contract.string }, updatedAt: { contract: contract.string },
  songRequestId: { contract: contract.nullable(contract.string) }, songRequestMatch: { contract: contract.nullable(songRequestMatchContract) },
  autoScore: { contract: contract.nullable(contract.number), optional: true }, autoPublished: { contract: contract.boolean },
  scoreBreakdown: { contract: contract.nullable(ApiImportScoreBreakdownContract), optional: true },
  publicationRetry: { contract: contract.nullable(ApiImportPublicationRetryContract), optional: true },
})
const importBatchContract = contract.object<LibraryImportBatch>({
  id: { contract: contract.string }, status: { contract: contract.string },
  items: { contract: contract.array(importItemContract) }, createdAt: { contract: contract.string },
})
const bulkReviewContract = contract.object<BulkReviewResult>({
  total: { contract: contract.number }, success: { contract: contract.number },
  results: { contract: contract.array(ApiBulkReviewItemResultContract) },
})
const enrichResultContract = contract.object<EnrichResult>({
  item: { contract: importItemContract }, filled: { contract: contract.array(contract.string) },
  diagnosis: { contract: contract.nullable(ApiImportDiagnosisContract), optional: true },
})
const unlinkResultContract: ApiContract<LibraryImportItem | void> = {
  check(value, path) {
    if (value === undefined) contract.empty.check(value, path)
    else importItemContract.check(value, path)
  },
}

/** 审核流程的状态常量（与后端 LibraryImportItemStatuses 对齐） */
export const ImportItemStatus = {
  Uploaded: 'uploaded',
  Validating: 'validating',
  ParsingMetadata: 'parsing_metadata',
  Transcoding: 'transcoding',
  PendingReview: 'pending_review',
  ReadyToPublish: 'ready_to_publish',
  PendingPublication: 'pending_publication',
  Published: 'published',
  Rejected: 'rejected',
  /** 身份三态闸门拒绝后的终态，不进入后台自动重试扫描 */
  IdentityRejected: 'identity_rejected',
  ProcessingFailed: 'processing_failed',
} as const

/** 状态标签（值为 importStatus.* i18n key，界面用 t() 实时本地化） */
export const ImportItemStatusLabel: Record<string, string> = {
  uploaded: 'importStatus.uploaded',
  validating: 'importStatus.validating',
  parsing_metadata: 'importStatus.parsingMetadata',
  transcoding: 'importStatus.transcoding',
  pending_review: 'importStatus.pendingReview',
  ready_to_publish: 'importStatus.readyToPublish',
  pending_publication: 'importStatus.pendingPublication',
  published: 'importStatus.published',
  rejected: 'importStatus.rejected',
  identity_rejected: 'importStatus.identityRejected',
  processing_failed: 'importStatus.processingFailed',
}

/** 批次状态标签（值为 importStatus.* i18n key，界面用 t() 实时本地化） */
export const ImportBatchStatusLabel: Record<string, string> = {
  queued: 'importStatus.queued',
  processing: 'importStatus.processing',
  completed: 'importStatus.completed',
  completed_with_errors: 'importStatus.completedWithErrors',
  failed: 'importStatus.failed',
  cancelled: 'importStatus.cancelled',
}

/**
 * 上传一批音频文件到导入队列。
 * 使用统一 multipart 请求层，文件字段名为 files。
 *
 * @param filePaths 本地文件路径数组（uni.chooseMessageFile / chooseFile 返回的 tempFilePath）
 * @param songRequestId 可选：关联的点歌需求 id，发布后自动标记该需求为已满足
 * @returns 新建的导入批次
 */
export async function uploadImportFiles(filePaths: string[], songRequestId?: string): Promise<LibraryImportBatch> {
  if (filePaths.length === 0) throw new Error(t('services.selectAtLeastOneAudioFile'))
  // Preserve the single-file entry point; batch callers use uploadImportFilesBatch.
  return uploadMultipart(`${API_PREFIX}/admin/library/imports`, importBatchContract, [{ field: 'files', source: filePaths[0] }],
    songRequestId ? { songRequestId } : {})
}

/**
 * 一次性上传「音频 + 同名歌词」的混合批次（仅 H5 可用）。
 *
 * 在一次 multipart 请求中携带多个文件；后端按文件名将歌词与音频配对。
 *
 * @param files 浏览器原生 File 对象数组（来自 uni.chooseFile 的 tempFiles）
 * @param songRequestId 可选：关联的点歌需求 id
 * @returns 新建的导入批次
 */
export async function uploadImportFilesBatch(
  files: File[], songRequestId?: string, revision = captureSessionRevision(), idempotencyKey = newImportUploadKey(),
): Promise<LibraryImportBatch> {
  if (files.length === 0) throw new Error(t('services.selectAtLeastOneFile'))
  return uploadMultipart(`${API_PREFIX}/admin/library/imports`, importBatchContract, files.map(file => ({
    field: 'files', source: file, filename: file.name,
  })), songRequestId ? { songRequestId } : {}, revision, undefined, idempotencyKey)
}

// A network outage can unmount the entire authenticated UI until the session is restored.
// Keep the exact unconfirmed batches in memory only, scoped to the original login/server.
interface PendingImportUpload {
  revision: number
  songRequestId?: string
  batches: { files: File[]; key: string }[]
}
let pending: PendingImportUpload | undefined
export function discardPendingImportUpload() { pending = undefined }
watch(sessionGeneration, discardPendingImportUpload, { flush: 'sync' })

export function getPendingImportUpload() {
  if (pending && pending.revision === captureSessionRevision()) {
    return { files: pending.batches.flatMap(batch => batch.files), songRequestId: pending.songRequestId }
  }
}

/** Automatically split large selections while keeping each audio/lyric pair together. */
export async function uploadImportFilesBatches(files: File[], songRequestId?: string, progress?: (completed: number, total: number) => void) {
  const revision = captureSessionRevision()
  const retry = getPendingImportUpload()
  const selection = new Set(files)
  // Pairing may reorder files relative to the picker. Match by File identity, never name/size.
  if (!pending || !retry || retry.songRequestId !== songRequestId || retry.files.length !== files.length ||
      !retry.files.every(file => selection.has(file))) {
    discardPendingImportUpload()
    pending = { revision, songRequestId, batches: planImportUploadBatches(files).map(files => ({ files, key: newImportUploadKey() })) }
  }
  const attempt = pending
  const result = await sendImportUploadBatches(attempt.batches.map(batch => batch.files),
    (batch, index) => uploadImportFilesBatch(batch, songRequestId, revision, attempt.batches[index].key), progress)
  assertSessionRevisionCurrent(revision)
  if (pending === attempt) {
    pending = result.remaining.length ? { ...attempt, batches: attempt.batches.slice(result.completed.length) } : undefined
  }
  return result
}

/**
 * 获取导入批次列表。
 *
 * @param status 按批次状态过滤（可选）
 * @param page 页码
 * @param pageSize 每页条数
 */
export async function getImportBatches(
  status?: string,
  page = 1,
  pageSize = 20,
): Promise<ApiPageResult<LibraryImportBatch>> {
  const params = new URLSearchParams()
  if (status) params.set('status', status)
  params.set('page', String(page))
  params.set('pageSize', String(pageSize))
  return http.get<ApiPageResult<LibraryImportBatch>>(`${API_PREFIX}/admin/library/imports?${params.toString()}`, ApiPageResultContract(importBatchContract))
}

/** 获取单个批次详情 */
export async function getImportBatch(batchId: string): Promise<LibraryImportBatch> {
  return http.get<LibraryImportBatch>(`${API_PREFIX}/admin/library/imports/${batchId}`, importBatchContract)
}

/** 获取单个导入条目详情 */
export async function getImportItem(itemId: string): Promise<LibraryImportItem> {
  return http.get<LibraryImportItem>(`${API_PREFIX}/admin/library/import-items/${itemId}`, importItemContract)
}

/**
 * 导入条目总列表（跨批次，按状态筛选），附带批次上传者 Id。
 *
 * @param status 条目状态（可选，如 pending_review / pending_publication）
 * @param sort 排序字段：created（默认）/ title / score / status / duration
 * @param order 排序方向：desc（默认）/ asc
 * @param q 关键词：匹配曲名 / 艺人 / 专辑 / 源文件名
 */
export async function listImportItems(
  status?: string,
  page = 1,
  pageSize = 20,
  sort?: string,
  order?: string,
  q?: string,
): Promise<ApiPageResult<ApiLibraryImportItemWithUploader>> {
  const params = new URLSearchParams()
  if (status) params.set('status', status)
  params.set('page', String(page))
  params.set('pageSize', String(pageSize))
  if (sort) params.set('sort', sort)
  if (order) params.set('order', order)
  if (q) params.set('q', q)
  return http.get<ApiPageResult<ApiLibraryImportItemWithUploader>>(
    `${API_PREFIX}/admin/library/import-items?${params.toString()}`,
    ApiPageResultContract(ApiLibraryImportItemWithUploaderContract),
  )
}

/** 获取试听地址（转码后的 m4a 流）。
 *  <audio> 元素无法携带 Authorization 头，因此将访问令牌以 query string 形式附加，
 *  后端 JWT 中间件仅对 /preview、/stream 路径接受该方式。 */
export function getPreviewUrl(itemId: string): string {
  const token = getAccessToken()
  const url = resolveUrl(`${API_PREFIX}/admin/library/import-items/${itemId}/preview`)
  return token ? `${url}?access_token=${encodeURIComponent(token)}` : url
}

/**
 * 上传歌词文件（.lrc / .txt）到指定导入条目，后端解析内容并写入 lyrics 字段。
 * 使用统一 multipart 请求层，文件字段名为 file。
 * @param itemId 导入条目 ID
 * @param filePath 本地歌词文件路径
 * @returns 更新后的导入条目
 */
export function uploadLyricsFile(itemId: string, filePath: string): Promise<LibraryImportItem> {
  return uploadMultipart(`${API_PREFIX}/admin/library/import-items/${itemId}/lyrics-file`, importItemContract, [
    { field: 'file', source: filePath },
  ])
}

/** 修正导入条目的元数据；歌词传空字符串清空，省略保持原值。 */
export async function updateImportItem(
  itemId: string,
  update: {
    title?: string
    artists?: string[]
    albumTitle?: string | null
    regionCategory?: string | null
    trackNumber?: number | null
    discNumber?: number | null
    releaseYear?: number | null
    genres?: string[]
    lyrics?: string | null
    translatedLyrics?: string | null
    releaseDate?: string
    isrc?: string
    albumArtists?: string[]
    originalGenres?: string[]
    extensionMetadata?: Record<string, unknown>
  },
): Promise<LibraryImportItem> {
  return http.patch<LibraryImportItem>(`${API_PREFIX}/admin/library/import-items/${itemId}`, importItemContract, update)
}

/**
 * 审核通过，正式发布入库。
 * 若条目关联了点歌需求且曲目与需求不一致，后端默认拒绝；
 * 传入 forceFulfill + overrideReason 可强制关联（需管理员确认）。
 */
export async function publishImportItem(
  itemId: string,
  options: { forceFulfill?: boolean; overrideReason?: string } = {},
): Promise<{ trackId: string; status: string }> {
  const params = new URLSearchParams()
  if (options.forceFulfill) params.set('forceFulfill', 'true')
  if (options.overrideReason) params.set('overrideReason', options.overrideReason)
  const query = params.toString()
  return http.post<{ trackId: string; status: string }>(
    `${API_PREFIX}/admin/library/import-items/${itemId}/publish${query ? `?${query}` : ''}`,
    ApiPublishImportItemResultContract,
  )
}

/** 拒绝导入条目，删除隔离区文件 */
export async function rejectImportItem(itemId: string): Promise<void> {
  return http.delete<void>(`${API_PREFIX}/admin/library/import-items/${itemId}`, contract.empty)
}

/** 批量审核动作：approve=通过 / reject=拒绝 */
export type BulkReviewAction = 'approve' | 'reject'

/** POST /import-items/bulk-review 请求体 */
export interface BulkReviewPayload {
  itemIds: string[]
  action: BulkReviewAction
  /** reject 时必填，会写入审计日志；approve 时可省略 */
  reason?: string
}

/** 批量审核中单个条目的执行结果 */
export interface BulkReviewItemResult {
  itemId: string
  displayName: string
  success: boolean
  error: string | null
}

/** POST /import-items/bulk-review 响应体 */
export interface BulkReviewResult {
  total: number
  success: number
  results: BulkReviewItemResult[]
}

/**
 * 一键发布所有「自动发布候选」：pending_review + AutoScore ≥ 阈值 + 转码成功 + 非用户上传。
 * 后端逐条走 PublishAsync，失败条目记录原因后继续。
 */
export async function bulkPublishCandidates(threshold?: number): Promise<ApiBulkPublishResult> {
  const query = threshold != null ? `?threshold=${threshold}` : ''
  return http.post<ApiBulkPublishResult>(
    `${API_PREFIX}/admin/library/import-items/bulk-publish-candidates${query}`,
    ApiBulkPublishResultContract,
  )
}

/** 显式重新匹配并校验全部待入库条目；不受页面筛选、分页和选中项限制。 */
export async function rematchPublishImportItems(): Promise<ApiBulkPublishResult> {
  return request<ApiBulkPublishResult>(
    'POST',
    `${API_PREFIX}/admin/library/import-items/rematch-publish`,
    ApiBulkPublishResultContract,
    undefined,
    { timeoutMs: 15 * 60 * 1000 },
  )
}

/**
 * 批量审核导入条目：一次请求对多个条目执行「通过」或「拒绝」。
 * - approve：置为元数据已审核 + ready_to_publish
 * - reject：置为新终态 identity_rejected（不进入后台自动重试扫描），reason 必填并写入审计日志
 * 与 bulkPublishCandidates 一致，复用统一 http.post（鉴权头 / 401 刷新 / 错误解包由 http 层负责）。
 */
export async function bulkReviewImportItems(payload: BulkReviewPayload): Promise<BulkReviewResult> {
  return http.post<BulkReviewResult>(
    `${API_PREFIX}/admin/library/import-items/bulk-review`,
    bulkReviewContract,
    payload,
  )
}

/**
 * 一键补全先读取可复用的本地资料，再按缺项查询来源。
 * 返回更新后的条目与本次补齐的字段清单（lyrics/album/genres/releaseYear/cover/...）。
 */
export async function enrichImportItem(
  itemId: string,
): Promise<EnrichResult> {
  return http.post<EnrichResult>(
    `${API_PREFIX}/admin/library/import-items/${itemId}/enrich`,
    enrichResultContract,
  )
}

/**
 * 解除导入条目与点歌需求的关联。
 * 用于批量上传时误把多个条目挂到同一需求上，发布前逐条解绑。
 */
export async function unlinkImportItemSongRequest(itemId: string): Promise<LibraryImportItem> {
  const result = await http.delete(`${API_PREFIX}/admin/library/import-items/${itemId}/song-request`, unlinkResultContract)
  return result ?? getImportItem(itemId)
}

/**
 * 软删除导入条目（从列表移除，记录不物理删除）。
 * 仅对终态条目（已拒绝/已发布/处理失败）生效。
 */
export async function dismissImportItem(itemId: string): Promise<void> {
  return http.post<void>(`${API_PREFIX}/admin/library/import-items/${itemId}/dismiss`, contract.empty)
}

/** Preview or apply a bounded page of scoring updates. */
export function rescoreImportItems(request: ApiRescoreImportItems): Promise<ApiImportRescoreResult> {
  return http.post<ApiImportRescoreResult>(`${API_PREFIX}/admin/import-items/rescore`, ApiImportRescoreResultContract, request)
}

/** Record an administrator's explicit verification of selected fields. */
export function verifyImportScore(itemId: string, request: ApiVerifyImportScore): Promise<ApiLibraryImportItem> {
  return http.post<ApiLibraryImportItem>(`${API_PREFIX}/admin/import-items/${itemId}/verify-score`, ApiLibraryImportItemContract, request)
}
