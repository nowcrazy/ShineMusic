/**
 * 管理端外部音源抓歌服务：按后端音源目录搜索 → 播放或创建下载任务 → 跟踪任务 → 重试失败任务。
 *
 * 对齐后端 /api/v1/admin/source-downloads 系列端点（仅管理员，受功能开关 SourceDownload 控制）：
 * - GET  /search?query=&provider=&limit=&mode=  精确搜索歌曲、歌手或专辑（provider=all 聚合各启用源）
 * - GET  /api/v1/admin/source-providers/{provider}/tracks/{providerTrackId}/stream  管理员鉴权音频
 * - POST /tasks                            批量创建下载任务（去重后入队）
 * - GET  /tasks?status=&page=&pageSize=&sortBy=&sortDirection=    任务分页列表
 * - GET  /tasks/{id}                       任务详情
 * - POST /tasks/{id}/retry                 重试失败任务
 */
import type {
  ApiCreateSourceDownloadTasksResult,
  ApiExternalDownloadTask,
  ApiExternalDownloadTaskList,
  ApiSourceSearch,
  ApiSourceProvider,
  ApiSourceSearchItem,
  ApiSwitchSourceResponse,
  ApiUnmatchedTrackList,
} from '@/types/api.generated'
import { API_PREFIX, captureSessionRevision, downloadBlob, fetchWithSession, http, readJsonResponse, request, resolveUrl } from './http'
import {
  ApiCreateSourceDownloadTasksResultContract, ApiExternalDownloadTaskContract, ApiExternalDownloadTaskListContract,
  ApiNeteaseQrLoginContract, ApiSourceProviderContract, ApiSourceSearchContract,
  ApiSwitchSourceResponseContract, ApiUnmatchedTrackListContract, contract, type ApiContract,
} from '@/types/api.validation.generated'

export type SourceProviderName = ApiSourceProvider['provider']
export type SourceProviderFilter = 'all' | SourceProviderName
export type SourceSearchMode = 'title' | 'artist' | 'artist-track' | 'artist-album' | 'album'

/** 音源展示名（界面徽章用；未知名称回退原始 id） */
export const SourceProviderLabel: Record<string, string> = {
  audius: 'Audius',
  jamendo: 'Jamendo',
  ytmusic: 'YT Music',
  kuwo: 'sourceDownload.providerKuwo',
  kugou: 'sourceDownload.providerKugou',
  migu: 'sourceDownload.providerMigu',
  netease: 'sourceDownload.providerNetease',
  qishui: 'sourceDownload.providerQishui',
  qq: 'sourceDownload.providerQq',
  bilibili: 'sourceDownload.providerBilibili',
  qianqian: 'sourceDownload.providerQianqian',
}

export type SourceSearchItem = ApiSourceSearchItem
export type ExternalDownloadTask = ApiExternalDownloadTask
/** 逐源诊断沿用生成契约，避免维护另一份字段定义。 */
export type TaskAttemptError = NonNullable<ExternalDownloadTask['attemptErrors']>[number]

/** 任务状态常量（与后端 ExternalDownloadTaskStatuses 对齐） */
export const SourceTaskStatus = {
  Queued: 'queued',
  Downloading: 'downloading',
  ImportQueued: 'import_queued',
  Completed: 'completed',
  Failed: 'failed',
} as const

/** 状态标签（值为 sourceDownload.status.* i18n key，界面用 t() 实时本地化） */
export const SourceTaskStatusLabel: Record<string, string> = {
  queued: 'sourceDownload.status.queued',
  downloading: 'sourceDownload.status.downloading',
  import_queued: 'sourceDownload.status.importQueued',
  completed: 'sourceDownload.status.completed',
  failed: 'sourceDownload.status.failed',
}

/** 音质徽章标签（值为 sourceDownload.quality.* i18n key） */
export const SourceQualityLabel: Record<string, string> = {
  lossless: 'sourceDownload.quality.lossless',
  high: 'sourceDownload.quality.high',
  standard: 'sourceDownload.quality.standard',
}

export function getSourceProviders(): Promise<ApiSourceProvider[]> {
  return http.get<ApiSourceProvider[]>(`${API_PREFIX}/admin/source-providers`, contract.array(ApiSourceProviderContract))
}

/** configured 仅表示服务器保存了网易平台凭据，与音源开关无关。 */
export interface NeteaseAccountStatus {
  configured: boolean
  authenticated: boolean
  userId: string | null
  nickname: string | null
  avatarUrl: string | null
  message: string | null
}

export interface NeteaseQrLogin {
  key: string
  qrImage: string
  qrUrl: string
}

export interface NeteaseQrLoginStatus {
  status: 'waiting' | 'pending' | 'authorized' | 'expired'
  message: string | null
}

const neteaseAccountStatusContract = contract.object<NeteaseAccountStatus>({
  configured: { contract: contract.boolean }, authenticated: { contract: contract.boolean },
  userId: { contract: contract.nullable(contract.string) }, nickname: { contract: contract.nullable(contract.string) },
  avatarUrl: { contract: contract.nullable(contract.string) }, message: { contract: contract.nullable(contract.string) },
})
const neteaseQrStatusContract = contract.object<NeteaseQrLoginStatus>({
  status: { contract: { check(value, path) {
    contract.string.check(value, path)
    if (!['waiting', 'pending', 'authorized', 'expired'].includes(value as string)) throw new Error('Invalid QR status')
  } } },
  message: { contract: contract.nullable(contract.string) },
})

export function isNeteaseLoginRequired(error: unknown): boolean {
  if (!error || typeof error !== 'object') return false
  const detail = error as { status?: unknown; code?: unknown }
  return [301, 403].includes(Number(detail.status)) || ['301', '403'].includes(String(detail.code))
}

/** 可取消的同源管理 API 请求，沿用统一会话鉴权和响应契约校验。 */
async function requestNeteaseAccount<T>(method: 'GET' | 'POST' | 'DELETE', suffix: string, valueContract: ApiContract<T>, signal?: AbortSignal): Promise<T> {
  const revision = captureSessionRevision()
  const controller = new AbortController()
  const abort = () => controller.abort()
  signal?.throwIfAborted()
  signal?.addEventListener('abort', abort, { once: true })
  const timeout = setTimeout(abort, 15000)
  try {
    const response = await fetchWithSession(resolveUrl(`${API_PREFIX}/admin/source-providers/netease/${suffix}`), {
      method, signal: controller.signal, cache: 'no-store',
    }, revision)
    const result = await readJsonResponse(response, valueContract, revision)
    controller.signal.throwIfAborted()
    return result
  } catch (error) {
    if (controller.signal.aborted && !signal?.aborted) throw new Error('网易账号请求超时，请重试')
    throw error
  } finally {
    clearTimeout(timeout)
    signal?.removeEventListener('abort', abort)
  }
}

export function getNeteaseAccount(signal?: AbortSignal): Promise<NeteaseAccountStatus> {
  return requestNeteaseAccount('GET', 'account', neteaseAccountStatusContract, signal)
}

export async function createNeteaseQrLogin(signal?: AbortSignal): Promise<NeteaseQrLogin> {
  const result = await requestNeteaseAccount<NeteaseQrLogin>('POST', 'login/qr', ApiNeteaseQrLoginContract, signal)
  // 只展示后端返回的位图 base64，不能把鉴权请求或二维码图片转向第三方地址。
  const image = result.qrImage?.trim() ?? ''
  const match = image.match(/^data:image\/(png|jpe?g|gif|webp);base64,([a-z0-9+/=\s]+)$/i)
  const base64 = (match?.[2] ?? image).replace(/\s/g, '')
  if (!result.key || !base64 || !/^[a-z0-9+/]+={0,2}$/i.test(base64)) throw new Error('网易登录二维码无效，请重新获取')
  return { ...result, qrImage: `data:image/${match?.[1] ?? 'png'};base64,${base64}` }
}

export function getNeteaseQrLoginStatus(key: string, signal?: AbortSignal): Promise<NeteaseQrLoginStatus> {
  return requestNeteaseAccount('GET', `login/qr/${encodeURIComponent(key)}`, neteaseQrStatusContract, signal)
}

export function disconnectNeteaseAccount(signal?: AbortSignal): Promise<void> {
  return requestNeteaseAccount('DELETE', 'account', contract.empty, signal)
}

/** 通过当前会话获取音频；调用方负责取消请求和释放播放用的 object URL。 */
export async function fetchSourceProviderAudio(
  provider: SourceProviderName,
  providerTrackId: string,
  signal?: AbortSignal,
): Promise<Blob> {
  const path = `${API_PREFIX}/admin/source-providers/${encodeURIComponent(provider)}/tracks/${encodeURIComponent(providerTrackId)}/stream`
  const blob = await downloadBlob(path, captureSessionRevision(), signal)
  signal?.throwIfAborted()
  if (!blob.type.toLowerCase().startsWith('audio/')) throw new Error('音源未返回可播放的音频，请重试')
  if (!blob.size) throw new Error('音频文件为空，请重试')
  return blob
}

/** 按精确条件搜索曲目或专辑。provider 缺省为 all（并行聚合各启用源，单源失败见 providerErrors）。
 *  聚合搜索可能触发多个外部源串行请求，超时放大到 90s。 */
export async function searchSources(
  query: string,
  provider: SourceProviderFilter = 'all',
  limit = 20,
  mode: SourceSearchMode = 'title',
): Promise<ApiSourceSearch> {
  const params = new URLSearchParams()
  params.set('query', query)
  params.set('provider', provider)
  params.set('limit', String(limit))
  params.set('mode', mode)
  return request<ApiSourceSearch>('GET', `${API_PREFIX}/admin/source-downloads/search?${params.toString()}`, ApiSourceSearchContract, undefined, {
    timeoutMs: 90000,
  })
}


/** 归一化标题+艺人作为同曲分组键。 */
function songKey(item: SourceSearchItem): string {
  return `${item.title.trim().toLowerCase()}|${item.artists.join(',').trim().toLowerCase()}`
}

/**
 * 批量创建下载任务，返回新建任务与被跳过的重复曲目。
 * 多候选换源模式：当选中的条目跨 provider 时，按音质排序后用 Candidates 模式提交——
 * 下载阶段自动按音质从好到坏逐个尝试，失败换源直到成功或全部耗尽（标注原因）。
 * 同一曲名+艺人的跨 provider 结果分到同一组，组装为多候选换源任务。
 * 不同曲目分到不同组，逐组提交。
 * @param items 搜索结果条目（可跨 provider，同曲不同源会组装为多候选换源任务）。
 */
export async function createDownloadTasks(
  items: SourceSearchItem[],
): Promise<ApiCreateSourceDownloadTasksResult> {
  if (items.length === 0) throw new Error('No tracks were selected for download.')

  // Require every known duration in a group to agree; avoid transitive 5-second chains.
  const groups: SourceSearchItem[][] = []
  for (const item of items) {
    const group = groups.find(list => list.every(other => songKey(other) === songKey(item)
      && (other.albumTitle ?? '').trim().toLowerCase() === (item.albumTitle ?? '').trim().toLowerCase()
      && (!(other.durationMs && item.durationMs) || Math.abs(other.durationMs - item.durationMs) <= 5000)))
    if (group) group.push(item)
    else groups.push([item])
  }

  const allCreated: ApiExternalDownloadTask[] = []
  const allSkipped: string[] = []

  for (const groupItems of groups) {
    // 单 provider 单条：旧模式。
    if (groupItems.length === 1) {
      const item = groupItems[0]
      const metadata: Record<string, ApiSourceSearchItem> = { [item.providerTrackId]: item }
      const result = await http.post<ApiCreateSourceDownloadTasksResult>(`${API_PREFIX}/admin/source-downloads/tasks`, ApiCreateSourceDownloadTasksResultContract, {
        provider: item.provider,
        providerTrackIds: [item.providerTrackId],
        metadata,
      })
      allCreated.push(...result.created)
      allSkipped.push(...result.skippedDuplicates)
      continue
    }

    // 同一 provider 多条：旧批量模式。
    const sameProvider = groupItems.every(i => i.provider === groupItems[0].provider)
    if (sameProvider) {
      const provider = groupItems[0].provider
      const providerTrackIds = groupItems.map((item) => item.providerTrackId)
      const metadata: Record<string, ApiSourceSearchItem> = {}
      for (const item of groupItems) metadata[item.providerTrackId] = item
      const result = await http.post<ApiCreateSourceDownloadTasksResult>(`${API_PREFIX}/admin/source-downloads/tasks`, ApiCreateSourceDownloadTasksResultContract, {
        provider,
        providerTrackIds,
        metadata,
      })
      allCreated.push(...result.created)
      allSkipped.push(...result.skippedDuplicates)
      continue
    }

    // Keep the first selection as the expected identity; quality must not replace it.
    const sorted = groupItems
    const primary = groupItems[0]
    const metadata: Record<string, ApiSourceSearchItem> = {}
    for (const item of sorted) metadata[item.providerTrackId] = item
    const result = await http.post<ApiCreateSourceDownloadTasksResult>(`${API_PREFIX}/admin/source-downloads/tasks`, ApiCreateSourceDownloadTasksResultContract, {
      provider: primary.provider,
      providerTrackIds: [primary.providerTrackId],
      metadata,
      candidates: sorted,
      expectedTrack: { title: primary.title, artists: primary.artists, durationMs: primary.durationMs, albumTitle: primary.albumTitle },
    })
    allCreated.push(...result.created)
    allSkipped.push(...result.skippedDuplicates)
  }

  return { created: allCreated, skippedDuplicates: allSkipped }
}

/** 换源：对已失败任务换一个音源平台重新创建下载任务。 */
export async function switchSource(taskId: string, provider?: string): Promise<ApiSwitchSourceResponse> {
  return http.post<ApiSwitchSourceResponse>(`${API_PREFIX}/admin/source-downloads/tasks/${taskId}/switch-source`, ApiSwitchSourceResponseContract, {
    provider: provider ?? null,
  })
}

/** 任务分页列表（可按状态过滤、按曲名/艺人/专辑搜关键词）。 */
export async function getDownloadTasks(
  status?: string,
  page = 1,
  pageSize = 20,
  q?: string,
  sortBy = 'createdAt',
  sortDirection = 'desc',
): Promise<ApiExternalDownloadTaskList> {
  const params = new URLSearchParams()
  if (status) params.set('status', status)
  if (q) params.set('q', q)
  params.set('page', String(page))
  params.set('pageSize', String(pageSize))
  params.set('sortBy', sortBy)
  params.set('sortDirection', sortDirection)
  return http.get<ApiExternalDownloadTaskList>(`${API_PREFIX}/admin/source-downloads/tasks?${params.toString()}`, ApiExternalDownloadTaskListContract)
}

/** 任务详情。 */
export async function getDownloadTask(taskId: string): Promise<ExternalDownloadTask> {
  return http.get<ExternalDownloadTask>(`${API_PREFIX}/admin/source-downloads/tasks/${taskId}`, ApiExternalDownloadTaskContract)
}

/** 重试失败任务（仅 failed 状态可重试）。 */
export async function retryDownloadTask(taskId: string): Promise<ExternalDownloadTask> {
  return http.post<ExternalDownloadTask>(`${API_PREFIX}/admin/source-downloads/tasks/${taskId}/retry`, ApiExternalDownloadTaskContract)
}

/**
 * 未匹配 / 无音源曲目列表（只读）：合并「独立加入下载队列」与「导入歌单待补齐」两条链路，
 * 仅返回 no_source / failed 两类，不会创建下载任务。
 */
export async function getUnmatchedTracks(
  options: { status?: string; q?: string; page?: number; pageSize?: number } = {},
): Promise<ApiUnmatchedTrackList> {
  const params = new URLSearchParams()
  if (options.status) params.set('status', options.status)
  if (options.q) params.set('q', options.q)
  params.set('page', String(options.page ?? 1))
  params.set('pageSize', String(options.pageSize ?? 100))
  return http.get<ApiUnmatchedTrackList>(`${API_PREFIX}/admin/source-downloads/unmatched?${params.toString()}`, ApiUnmatchedTrackListContract)
}
