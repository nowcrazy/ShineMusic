<script setup lang="ts">
import AdminFilterBar from '@/components/common/AdminFilterBar.vue'
import AdminPageHeader from '@/components/common/AdminPageHeader.vue'
import AdminPagination from '@/components/common/AdminPagination.vue'
import AdminSearchInput from '@/components/common/AdminSearchInput.vue'
import SourceAttemptDiagnostics from '@/components/SourceAttemptDiagnostics.vue'
import SourcePlaybackCachePanel from '@/components/SourcePlaybackCachePanel.vue'

/**
 * 音源抓歌：按后端音源目录搜索并播放曲目，批量创建下载任务并查看历史结果。
 */
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ElMessage } from 'element-plus'
import { Close, Download, Refresh, Search, VideoPlay } from '@element-plus/icons-vue'
import {
  createDownloadTasks,
  createNeteaseQrLogin,
  disconnectNeteaseAccount,
  fetchSourceProviderAudio,
  getDownloadTasks,
  getNeteaseAccount,
  getNeteaseQrLoginStatus,
  getSourceProviders,
  isNeteaseLoginRequired,
  retryDownloadTask,
  searchSources,
  switchSource,
  SourceProviderLabel,
  type ExternalDownloadTask,
  type NeteaseAccountStatus,
  type NeteaseQrLogin,
  type NeteaseQrLoginStatus,
  type SourceProviderFilter,
  type SourceSearchMode,
  type SourceSearchItem,
} from '@/services/admin-source-download'
import { describeError } from '@/services/errors'
import { usePlayer } from '@/services/player'
import { isAdmin, sessionGeneration } from '@/services/session'
import { formatTime, formatDateTime } from '@/utils/format'
import type { ApiSourceProvider, ApiSourceProviderError } from '@/types/api.generated'

const { t } = useI18n()
const player = usePlayer()
const searchModeOptions: { value: SourceSearchMode; label: string }[] = [
  { value: 'title', label: 'sourceDownload.searchModeTitle' },
  { value: 'artist', label: 'sourceDownload.searchModeArtist' },
  { value: 'artist-track', label: 'sourceDownload.searchModeArtistTrack' },
  { value: 'artist-album', label: 'sourceDownload.searchModeArtistAlbum' },
  { value: 'album', label: 'sourceDownload.searchModeAlbum' },
]
const searchPlaceholderKeys: Record<SourceSearchMode, string> = {
  title: 'sourceDownload.titleSearchPlaceholder',
  artist: 'sourceDownload.artistSearchPlaceholder',
  'artist-track': 'sourceDownload.artistTrackSearchPlaceholder',
  'artist-album': 'sourceDownload.artistAlbumSearchPlaceholder',
  album: 'sourceDownload.albumSearchPlaceholder',
}

const taskStatusOptions = [
  { value: '', label: '全部状态' },
  { value: 'queued', label: '排队中' },
  { value: 'downloading', label: '下载中' },
  { value: 'import_queued', label: '入库处理中' },
  { value: 'completed', label: '已完成' },
  { value: 'failed', label: '失败' },
]

const taskStatusText: Record<string, string> = {
  queued: '排队中',
  downloading: '下载中',
  import_queued: '入库处理中',
  completed: '已完成',
  failed: '失败',
}

const taskStatusTone: Record<string, string> = {
  queued: 'info',
  downloading: 'primary',
  import_queued: 'warning',
  completed: 'success',
  failed: 'danger',
}

const qualityText: Record<string, string> = {
  lossless: '无损',
  high: '高品质',
  standard: '标准',
}

// ===== 搜索 =====
const searchForm = reactive({
  query: '',
  provider: 'all' as SourceProviderFilter,
  mode: 'title' as SourceSearchMode,
  limit: 20,
})
const searching = ref(false)
const providerCatalog = ref<ApiSourceProvider[]>([])
const providersLoading = ref(true)
const providersError = ref('')
const availableProviders = computed(() => providersLoading.value || providersError.value
  ? []
  : providerCatalog.value.filter(provider => provider.enabled))
const searchProviders = computed(() => availableProviders.value.filter(provider => provider.search.implemented && provider.search.enabled))
const downloadProviders = computed(() => availableProviders.value.filter(provider => provider.download.implemented && provider.download.enabled))
const providerOptions = computed<{ value: SourceProviderFilter; label: string }[]>(() => searchProviders.value.length
  ? [
      { value: 'all', label: '全部平台' },
      ...searchProviders.value.map(provider => ({ value: provider.provider, label: providerLabel(provider.provider) })),
    ]
  : [])
const canSearch = computed(() => searchProviders.value.length > 0 && (searchForm.provider === 'all'
  || searchProviders.value.some(provider => provider.provider === searchForm.provider)))
const canDownload = computed(() => downloadProviders.value.length > 0)
const providerNotice = computed(() => {
  if (providersLoading.value) return '正在加载音源目录…'
  if (providersError.value) return providersError.value
  if (providerCatalog.value.length === 0) return '暂无已接入音源，当前仅可查看历史下载任务。'
  if (searchProviders.value.length === 0) return '当前没有已启用搜索的音源。'
  return ''
})

// ===== 网易账号连接（平台凭据由后端保存，不随播放或下载请求发送给 CDN） =====
const showNeteaseAccount = computed(() => searchForm.provider === 'netease'
  || providerCatalog.value.some(provider => provider.provider === 'netease'))
const neteaseAccount = ref<NeteaseAccountStatus | null>(null)
const neteaseAccountLoading = ref(false)
const neteaseAccountError = ref('')
const neteaseDisconnecting = ref(false)
const neteaseQr = ref<NeteaseQrLogin | null>(null)
const neteaseLoginStatus = ref<NeteaseQrLoginStatus['status'] | 'idle' | 'creating' | 'error'>('idle')
const neteaseLoginMessage = ref('')
const neteaseLoginActive = computed(() => ['creating', 'waiting', 'pending'].includes(neteaseLoginStatus.value))
const neteaseAccountLabel = computed(() => {
  if (neteaseAccountLoading.value) return '正在刷新状态…'
  if (neteaseAccount.value?.authenticated) return '已连接'
  if (neteaseAccount.value?.configured) return '需要重新登录'
  return neteaseAccount.value ? '未连接' : '尚未获取连接状态'
})
const NETEASE_POLL_INTERVAL_MS = 2500
// 后端未提供有效期字段；本地最多等待三分钟，用户可主动重新获取二维码。
const NETEASE_QR_LIFETIME_MS = 180000
let neteasePollTimer: ReturnType<typeof setTimeout> | null = null
let neteaseAccountController: AbortController | null = null
let neteaseLoginController: AbortController | null = null
let neteaseDisconnectController: AbortController | null = null

function cancelNeteaseLogin() {
  if (neteasePollTimer !== null) clearTimeout(neteasePollTimer)
  neteasePollTimer = null
  neteaseLoginController?.abort()
  neteaseLoginController = null
  neteaseQr.value = null
  neteaseLoginStatus.value = 'idle'
  neteaseLoginMessage.value = ''
}

function resetNeteaseAccount() {
  cancelNeteaseLogin()
  neteaseAccountController?.abort()
  neteaseDisconnectController?.abort()
  neteaseAccountController = neteaseDisconnectController = null
  neteaseAccountLoading.value = neteaseDisconnecting.value = false
  neteaseAccount.value = null
  neteaseAccountError.value = ''
}

function neteaseErrorMessage(error: unknown, fallback: string): string {
  if (isNeteaseLoginRequired(error)) {
    if (neteaseAccount.value) neteaseAccount.value = { ...neteaseAccount.value, authenticated: false }
    return '网易账号登录已失效，请重新扫码登录。'
  }
  return describeError(error, fallback)
}

async function refreshNeteaseAccount(force = false) {
  if (!isAdmin.value || !showNeteaseAccount.value || neteaseDisconnecting.value) return
  if (neteaseAccountController && !force) return
  neteaseAccountController?.abort()
  const controller = new AbortController()
  neteaseAccountController = controller
  neteaseAccountLoading.value = true
  neteaseAccountError.value = ''
  try {
    const account = await getNeteaseAccount(controller.signal)
    if (neteaseAccountController !== controller || controller.signal.aborted) return
    neteaseAccount.value = account
  } catch (error) {
    if (neteaseAccountController !== controller || controller.signal.aborted) return
    neteaseAccountError.value = neteaseErrorMessage(error, '网易账号状态获取失败，请重试')
    ElMessage.error(neteaseAccountError.value)
  } finally {
    if (neteaseAccountController === controller) {
      neteaseAccountController = null
      neteaseAccountLoading.value = false
    }
  }
}

async function startNeteaseLogin() {
  if (!isAdmin.value || !showNeteaseAccount.value || neteaseDisconnecting.value || neteaseLoginActive.value) return
  cancelNeteaseLogin()
  const controller = new AbortController()
  neteaseLoginController = controller
  neteaseLoginStatus.value = 'creating'
  neteaseLoginMessage.value = '正在获取登录二维码…'
  const current = () => neteaseLoginController === controller && !controller.signal.aborted
  const finish = (status: 'expired' | 'authorized' | 'error', message: string) => {
    cancelNeteaseLogin()
    neteaseLoginStatus.value = status
    neteaseLoginMessage.value = message
  }
  try {
    const qr = await createNeteaseQrLogin(controller.signal)
    if (!current()) return
    neteaseQr.value = qr
    neteaseLoginStatus.value = 'waiting'
    neteaseLoginMessage.value = '请使用网易云音乐 App 扫码登录。'
    const expiresAt = Date.now() + NETEASE_QR_LIFETIME_MS
    const poll = async () => {
      neteasePollTimer = null
      if (!current()) return
      if (Date.now() >= expiresAt) {
        finish('expired', '二维码已过期，请重新扫码登录。')
        return
      }
      try {
        const result = await getNeteaseQrLoginStatus(qr.key, controller.signal)
        if (!current()) return
        if (result.status === 'authorized') {
          finish('authorized', '扫码登录成功。')
          ElMessage.success('网易账号连接成功')
          await refreshNeteaseAccount(true)
          return
        }
        if (result.status === 'expired') {
          finish('expired', result.message || '二维码已过期，请重新扫码登录。')
          return
        }
        if (result.status !== 'waiting' && result.status !== 'pending') throw new Error('网易登录状态无效，请重新获取二维码')
        neteaseLoginStatus.value = result.status
        neteaseLoginMessage.value = result.message || (result.status === 'pending' ? '已扫码，请在网易云音乐 App 中确认登录。' : '等待扫码…')
        // 仅在上次请求结束后排下一次，避免慢请求造成重叠轮询。
        neteasePollTimer = setTimeout(() => { void poll() }, NETEASE_POLL_INTERVAL_MS)
      } catch (error) {
        if (!current()) return
        const message = neteaseErrorMessage(error, '查询网易扫码状态失败，请重新扫码登录')
        finish('error', message)
        ElMessage.error(message)
      }
    }
    neteasePollTimer = setTimeout(() => { void poll() }, NETEASE_POLL_INTERVAL_MS)
  } catch (error) {
    if (!current()) return
    const message = neteaseErrorMessage(error, '获取网易登录二维码失败，请重试')
    finish('error', message)
    ElMessage.error(message)
  }
}

async function disconnectNetease() {
  if (!isAdmin.value || !showNeteaseAccount.value || neteaseDisconnecting.value) return
  cancelNeteaseLogin()
  neteaseAccountController?.abort()
  neteaseAccountController = null
  neteaseAccountLoading.value = false
  const controller = new AbortController()
  neteaseDisconnectController = controller
  neteaseDisconnecting.value = true
  neteaseAccountError.value = ''
  try {
    await disconnectNeteaseAccount(controller.signal)
    if (neteaseDisconnectController !== controller || controller.signal.aborted) return
    neteaseAccount.value = { configured: false, authenticated: false, userId: null, nickname: null, avatarUrl: null, message: null }
    ElMessage.success('已断开网易账号连接')
  } catch (error) {
    if (neteaseDisconnectController !== controller || controller.signal.aborted) return
    neteaseAccountError.value = neteaseErrorMessage(error, '断开网易账号失败，请重试')
    ElMessage.error(neteaseAccountError.value)
  } finally {
    if (neteaseDisconnectController === controller) {
      neteaseDisconnectController = null
      neteaseDisconnecting.value = false
    }
  }
}

watch(showNeteaseAccount, visible => {
  if (visible) void refreshNeteaseAccount()
  else resetNeteaseAccount()
}, { flush: 'sync' })
watch(sessionGeneration, resetNeteaseAccount, { flush: 'sync' })
watch(isAdmin, allowed => {
  resetNeteaseAccount()
  if (allowed && showNeteaseAccount.value) void refreshNeteaseAccount()
}, { flush: 'sync' })
onBeforeUnmount(resetNeteaseAccount)

function canDownloadProvider(provider: string): boolean {
  return downloadProviders.value.some(item => item.provider === provider)
}

function canSelectDownload(item: SourceSearchItem): boolean {
  return canDownloadProvider(item.provider)
}

function canRetryTask(task: ExternalDownloadTask): boolean {
  return task.status === 'failed' && canDownloadProvider(task.provider)
}

function canSwitchTask(task: ExternalDownloadTask): boolean {
  return canRetryTask(task) && downloadProviders.value.some(provider => provider.provider !== task.provider
    && provider.search.implemented && provider.search.enabled)
}
const results = ref<SourceSearchItem[]>([])
const providerErrors = ref<ApiSourceProviderError[]>([])
const selected = ref<SourceSearchItem[]>([])
const creating = ref(false)
const resultSort = ref('quality:asc')
const resultSortOptions = [
  { value: 'quality:asc', label: 'sourceDownload.sortQuality' },
  { value: 'releaseYear:desc', label: 'sourceDownload.sortYearNewest' },
  { value: 'releaseYear:asc', label: 'sourceDownload.sortYearOldest' },
  { value: 'title:asc', label: 'sourceDownload.sortTitleAsc' },
  { value: 'title:desc', label: 'sourceDownload.sortTitleDesc' },
  { value: 'durationMs:desc', label: 'sourceDownload.sortDuration' },
]
const sortedResults = computed(() => {
  const [field, direction] = resultSort.value.split(':')
  const sign = direction === 'desc' ? -1 : 1
  return [...results.value].sort((a, b) => {
    if (field === 'quality') {
      if (searchForm.mode === 'album' || searchForm.mode === 'artist-album') {
        const groupOrder = `${a.albumTitle ?? ''}|${a.artists.join(',')}|${a.provider}`
          .localeCompare(`${b.albumTitle ?? ''}|${b.artists.join(',')}|${b.provider}`)
        if (groupOrder !== 0) return groupOrder
      }
      return sign * ((qualityRank[a.quality] ?? 3) - (qualityRank[b.quality] ?? 3))
    }
    if (field === 'releaseYear') {
      if (a.releaseYear == null) return b.releaseYear == null ? 0 : 1
      if (b.releaseYear == null) return -1
      return sign * (a.releaseYear - b.releaseYear)
    }
    if (field === 'durationMs') return sign * ((a.durationMs ?? 0) - (b.durationMs ?? 0))
    const left = field === 'title' ? a.title : a.artists.join(' ')
    const right = field === 'title' ? b.title : b.artists.join(' ')
    return sign * left.localeCompare(right)
  })
})

// ===== 本页单曲播放 =====
const sourcePlaybackKey = ref('')
const sourcePlaybackTitle = ref('')
const sourcePlaybackLoading = ref(false)
const sourcePlaybackPlaying = ref(false)
const sourcePlaybackError = ref('')
const sourcePlaybackReady = ref(false)
const sourcePlaybackContainer = ref<HTMLDivElement | null>(null)
let sourcePlaybackController: AbortController | null = null
let sourcePlaybackAudio: HTMLAudioElement | null = null
let sourcePlaybackUrl: string | null = null
let sourcePlaybackGeneration = 0
let sourcePlaybackAttempt = 0

function canPlaySource(item: SourceSearchItem): boolean {
  return isAdmin.value && canDownloadProvider(item.provider)
}

function releaseSourcePlayback() {
  ++sourcePlaybackAttempt
  sourcePlaybackController?.abort()
  sourcePlaybackController = null
  if (sourcePlaybackAudio) {
    sourcePlaybackAudio.onplay = sourcePlaybackAudio.onplaying = sourcePlaybackAudio.onwaiting = sourcePlaybackAudio.onpause = null
    sourcePlaybackAudio.onended = sourcePlaybackAudio.onerror = null
    sourcePlaybackAudio.pause()
    sourcePlaybackAudio.removeAttribute('src')
    sourcePlaybackAudio.load()
    sourcePlaybackAudio.remove()
    sourcePlaybackAudio = null
  }
  if (sourcePlaybackUrl) URL.revokeObjectURL(sourcePlaybackUrl)
  sourcePlaybackUrl = null
}

function stopSourcePlayback() {
  ++sourcePlaybackGeneration
  releaseSourcePlayback()
  sourcePlaybackKey.value = ''
  sourcePlaybackTitle.value = ''
  sourcePlaybackLoading.value = false
  sourcePlaybackPlaying.value = false
  sourcePlaybackReady.value = false
  sourcePlaybackError.value = ''
}

function failSourcePlayback(error: unknown) {
  ++sourcePlaybackGeneration
  releaseSourcePlayback()
  sourcePlaybackLoading.value = false
  sourcePlaybackPlaying.value = false
  sourcePlaybackReady.value = false
  const message = describeError(error, '音频加载或播放失败').replace(/[。.!！\s]+$/, '')
  sourcePlaybackError.value = `${message}。可点击“重试播放”或尝试其他版本；若音源仅提供试听，请核对音源账号的完整播放权限。`
}

function pauseSharedPlayback() {
  // A playing track can also be buffering. Pause it before considering a
  // first load, so starting a preview retains the track's current position.
  if (player.state.isPlaying) player.togglePlayback()
  else if (player.state.isLoading) player.stopPlayback()
}

async function startSourcePlayback(audio: HTMLAudioElement, generation: number) {
  const attempt = ++sourcePlaybackAttempt
  const current = () => generation === sourcePlaybackGeneration && sourcePlaybackAudio === audio && attempt === sourcePlaybackAttempt
  pauseSharedPlayback()
  sourcePlaybackLoading.value = true
  try {
    await audio.play()
    if (!current()) return
    sourcePlaybackPlaying.value = !audio.paused
    sourcePlaybackLoading.value = false
  } catch (error) {
    if (!current()) return
    if (audio.paused && (error as { name?: string })?.name === 'AbortError') {
      sourcePlaybackPlaying.value = false
      sourcePlaybackLoading.value = false
      return
    }
    failSourcePlayback(error)
  }
}

async function playSource(item: SourceSearchItem) {
  if (!canPlaySource(item)) return
  if (sourcePlaybackKey.value === resultKey(item) && (sourcePlaybackLoading.value || sourcePlaybackPlaying.value)) return
  if (sourcePlaybackKey.value === resultKey(item) && sourcePlaybackAudio && !sourcePlaybackError.value) {
    await startSourcePlayback(sourcePlaybackAudio, sourcePlaybackGeneration)
    return
  }
  stopSourcePlayback()
  pauseSharedPlayback()
  const generation = sourcePlaybackGeneration
  const controller = new AbortController()
  sourcePlaybackController = controller
  sourcePlaybackKey.value = resultKey(item)
  sourcePlaybackTitle.value = item.title
  sourcePlaybackLoading.value = true
  try {
    const blob = await fetchSourceProviderAudio(item.provider, item.providerTrackId, controller.signal)
    if (generation !== sourcePlaybackGeneration || controller.signal.aborted) return
    sourcePlaybackUrl = URL.createObjectURL(blob)
    const audio = new Audio()
    sourcePlaybackAudio = audio
    const current = () => generation === sourcePlaybackGeneration && sourcePlaybackAudio === audio
    audio.preload = 'auto'
    audio.controls = true
    audio.setAttribute('aria-label', `${item.title}：暂停、继续、调整进度和音量`)
    audio.setAttribute('aria-describedby', 'source-playback-hint')
    audio.onplay = () => {
      if (!current() || audio.paused) return
      pauseSharedPlayback()
      sourcePlaybackLoading.value = true
    }
    audio.onplaying = () => {
      if (!current() || audio.paused) return
      pauseSharedPlayback()
      sourcePlaybackPlaying.value = true
      sourcePlaybackLoading.value = false
    }
    audio.onwaiting = () => { if (current() && !audio.paused) sourcePlaybackLoading.value = true }
    audio.onpause = () => {
      if (!current() || !audio.paused) return
      ++sourcePlaybackAttempt
      sourcePlaybackPlaying.value = false
      sourcePlaybackLoading.value = false
    }
    audio.onended = () => { if (current()) stopSourcePlayback() }
    audio.onerror = () => { if (current()) failSourcePlayback(new Error('音频无法解码或播放')) }
    audio.src = sourcePlaybackUrl
    sourcePlaybackContainer.value?.replaceChildren(audio)
    sourcePlaybackReady.value = true
    await startSourcePlayback(audio, generation)
  } catch (error) {
    if (generation !== sourcePlaybackGeneration || controller.signal.aborted) return
    failSourcePlayback(error)
  }
}

watch(sessionGeneration, stopSourcePlayback, { flush: 'sync' })
watch(isAdmin, allowed => { if (!allowed) stopSourcePlayback() }, { flush: 'sync' })
watch(() => player.state.isPlaying || player.state.isLoading, active => {
  if (active && sourcePlaybackKey.value) stopSourcePlayback()
}, { flush: 'sync' })
onBeforeUnmount(stopSourcePlayback)

// ===== 任务 =====
const taskLoading = ref(false)
const tasks = ref<ExternalDownloadTask[]>([])
const taskTotal = ref(0)
const taskPage = ref(1)
const taskPageSize = ref(100)
const taskStatus = ref('')
const taskSort = ref('createdAt:desc')
const taskSortOptions = [
  { value: 'createdAt:desc', label: 'sourceDownload.sortNewest' },
  { value: 'createdAt:asc', label: 'sourceDownload.sortOldest' },
  { value: 'releaseYear:desc', label: 'sourceDownload.sortYearNewest' },
  { value: 'releaseYear:asc', label: 'sourceDownload.sortYearOldest' },
  { value: 'title:asc', label: 'sourceDownload.sortTitleAsc' },
  { value: 'title:desc', label: 'sourceDownload.sortTitleDesc' },
  { value: 'status:asc', label: 'sourceDownload.sortStatus' },
]
/** 任务关键词：服务端匹配曲名 / 艺人 / 专辑。 */
const taskKeyword = ref('')

// 音质排序权重（与后端 SourceQualities.Rank 对齐，值越小越好）。
const qualityRank: Record<string, number> = {
  lossless: 0,
  high: 1,
  standard: 2,
}

function onSelectionChange(rows: SourceSearchItem[]) {
  selected.value = rows.filter(canSelectDownload)
}

function resultKey(item: SourceSearchItem): string {
  return `${item.provider}:${item.providerTrackId}`
}

function providerLabel(provider: string): string {
  const label = SourceProviderLabel[provider] || provider
  return label.startsWith('sourceDownload.') ? t(label) : label
}

async function loadProviders() {
  providersLoading.value = true
  providersError.value = ''
  try {
    providerCatalog.value = await getSourceProviders()
  } catch (error) {
    providerCatalog.value = []
    providersError.value = `音源目录加载失败，当前仅可查看历史下载任务。${describeError(error, '请稍后重试')}`
  } finally {
    providersLoading.value = false
    if (!searchProviders.value.some(provider => provider.provider === searchForm.provider)) searchForm.provider = 'all'
    selected.value = selected.value.filter(canSelectDownload)
    if (!canSearch.value) {
      results.value = []
      providerErrors.value = []
    }
  }
}

async function runSearch() {
  if (!canSearch.value || searching.value) return
  if (!searchForm.query.trim()) {
    ElMessage.warning('请输入搜索关键词')
    return
  }
  stopSourcePlayback()
  searching.value = true
  try {
    await loadProviders()
    if (!canSearch.value) return
    const result = await searchSources(
      searchForm.query.trim(),
      searchForm.provider,
      searchForm.limit,
      searchForm.mode,
    )
    // 按音质从好到坏排序：lossless → high → standard → unknown。
    results.value = [...result.results]
    providerErrors.value = [...result.providerErrors]
    selected.value = []
    if (results.value.length === 0) ElMessage.info(t('sourceDownload.noExactResults'))
    else if (result.filteredCount && result.filteredCount > 0)
      ElMessage.info(`已过滤 ${result.filteredCount} 首不可下载的曲目（VIP/无版权/占位资源）`)
  } catch (error) {
    ElMessage.error(describeError(error, '音源搜索失败'))
  } finally {
    searching.value = false
  }
}

async function downloadSelected() {
  if (!canDownload.value || creating.value) return
  const selectedItems = selected.value.filter(canSelectDownload)
  if (selectedItems.length === 0) {
    ElMessage.warning('请先选择要下载的曲目')
    return
  }
  creating.value = true
  try {
    const result = await createDownloadTasks(selectedItems)
    ElMessage.success(
      `已创建 ${result.created.length} 个下载任务` +
        (result.skippedDuplicates.length ? `，跳过 ${result.skippedDuplicates.length} 首重复曲目` : ''),
    )
    selected.value = []
    await loadTasks()
  } catch (error) {
    ElMessage.error(describeError(error, '创建下载任务失败'))
  } finally {
    creating.value = false
  }
}

async function loadTasks() {
  taskLoading.value = true
  try {
    const [sortBy, sortDirection] = taskSort.value.split(':')
    const result = await getDownloadTasks(
      taskStatus.value || undefined,
      taskPage.value,
      taskPageSize.value,
      taskKeyword.value.trim() || undefined,
      sortBy,
      sortDirection,
    )
    tasks.value = [...result.items]
    taskTotal.value = result.total
  } catch (error) {
    ElMessage.error(describeError(error, '任务列表加载失败'))
  } finally {
    taskLoading.value = false
  }
}

function changeTaskFilter() {
  taskPage.value = 1
  void loadTasks()
}

function handleTaskSortChange({
  prop,
  order,
}: {
  prop: string | null
  order: 'ascending' | 'descending' | null
}) {
  const fieldMap: Record<string, string> = {
    title: 'title',
    releaseYear: 'releaseYear',
    status: 'status',
  }
  if (!order || !prop || !fieldMap[prop]) return
  taskSort.value = `${fieldMap[prop]}:${order === 'ascending' ? 'asc' : 'desc'}`
  taskPage.value = 1
  void loadTasks()
}

async function retry(task: ExternalDownloadTask) {
  if (!canRetryTask(task)) return
  try {
    await retryDownloadTask(task.id)
    ElMessage.success('已重新排队')
    await loadTasks()
  } catch (error) {
    ElMessage.error(describeError(error, '重试失败'))
  }
}

async function switchSourceForTask(task: ExternalDownloadTask) {
  if (!canSwitchTask(task)) return
  try {
    const result = await switchSource(task.id)
    if (result.autoMatched) {
      ElMessage.success(`已换源到 ${providerLabel(result.newProvider)}，新任务已创建`)
    } else {
      ElMessage.warning(result.message || `换源到 ${providerLabel(result.newProvider)}，请确认后下载`)
    }
    await loadTasks()
  } catch (error) {
    ElMessage.error(describeError(error, '换源失败'))
  }
}

onMounted(() => {
  void loadProviders()
  void loadTasks()
})
</script>

<template>
  <div class="page">
    <AdminPageHeader title="音源抓歌" description="从外部平台搜索并播放曲目，派发下载任务，自动入库或转人工审核">
      <template #actions>
        <el-button :icon="Refresh" :loading="taskLoading" @click="loadTasks">刷新任务</el-button>
      </template>
    </AdminPageHeader>

    <el-alert
      v-if="providerNotice"
      :title="providerNotice"
      :type="providersError ? 'error' : 'info'"
      :closable="false"
      show-icon
    >
      <el-button v-if="providersError" link type="primary" @click="loadProviders">重新加载音源目录</el-button>
    </el-alert>

    <section v-if="showNeteaseAccount" class="panel netease-account" aria-labelledby="netease-account-title">
      <div class="panel-title">
        <span id="netease-account-title">网易云音乐账号连接</span>
        <el-tag :type="neteaseAccount?.authenticated ? 'success' : neteaseAccount?.configured ? 'warning' : 'info'" size="small">
          {{ neteaseAccountLabel }}
        </el-tag>
      </div>
      <p class="text-faint">平台登录凭据仅保存在服务器，连接状态与音源启用开关无关。</p>
      <p v-if="neteaseAccount?.authenticated" class="netease-account-identity">
        当前账号：{{ neteaseAccount.nickname || '网易云音乐用户' }}<span v-if="neteaseAccount.userId">（ID：{{ neteaseAccount.userId }}）</span>
      </p>
      <p v-else-if="neteaseAccount?.configured" class="text-faint">服务器已有平台凭据，但登录未通过验证，请重新扫码登录。</p>
      <p v-else-if="neteaseAccount" class="text-faint">尚未配置网易平台登录凭据，可扫码连接账号。</p>
      <p v-if="neteaseAccount?.message && !neteaseAccountError" class="text-faint">{{ neteaseAccount.message }}</p>
      <el-alert v-if="neteaseAccountError" :title="neteaseAccountError" type="error" :closable="false" show-icon />
      <div class="netease-account-actions">
        <el-button :icon="Refresh" :loading="neteaseAccountLoading" :disabled="neteaseDisconnecting || !isAdmin" @click="refreshNeteaseAccount()">刷新状态</el-button>
        <el-button type="primary" :loading="neteaseLoginStatus === 'creating'" :disabled="neteaseLoginActive || neteaseDisconnecting || !isAdmin" @click="startNeteaseLogin">
          {{ neteaseAccount?.authenticated ? '重新扫码登录' : '扫码登录' }}
        </el-button>
        <el-button v-if="neteaseLoginActive" :icon="Close" @click="cancelNeteaseLogin">取消扫码</el-button>
        <el-button type="danger" plain :loading="neteaseDisconnecting" :disabled="!isAdmin || neteaseAccountLoading || (!neteaseAccount?.configured && !neteaseAccount?.authenticated)" @click="disconnectNetease">断开登录</el-button>
      </div>
      <div v-if="neteaseLoginStatus !== 'idle'" class="netease-login" role="status" aria-live="polite">
        <img v-if="neteaseQr" :src="neteaseQr.qrImage" alt="网易云音乐登录二维码，请使用网易云音乐 App 扫描" class="netease-qr-image" referrerpolicy="no-referrer" />
        <p :class="{ 'netease-login-error': neteaseLoginStatus === 'error' || neteaseLoginStatus === 'expired' }">{{ neteaseLoginMessage }}</p>
      </div>
    </section>

    <SourcePlaybackCachePanel v-if="isAdmin" />

    <div class="panel">
      <div class="panel-title">搜索音源</div>
      <AdminFilterBar class="filter-bar">
        <el-select v-model="searchForm.mode" :disabled="!canSearch" style="width: 110px">
          <el-option
            v-for="option in searchModeOptions"
            :key="option.value"
            :label="t(option.label)"
            :value="option.value"
          />
        </el-select>
        <AdminSearchInput
          v-model="searchForm.query"
          :placeholder="t(searchPlaceholderKeys[searchForm.mode])"
          :disabled="!canSearch"
          style="width: 280px"
          clearable
          @keyup.enter="runSearch"
        />
        <el-select v-model="searchForm.provider" :disabled="!canSearch" style="width: 150px">
          <el-option
            v-for="option in providerOptions"
            :key="option.value"
            :label="option.label.startsWith('sourceDownload.') ? t(option.label) : option.label"
            :value="option.value"
          />
        </el-select>
        <el-select v-model="searchForm.limit" :disabled="!canSearch" style="width: 110px">
          <el-option v-for="count in [10, 20, 30, 50]" :key="count" :label="`${count} 条`" :value="count" />
        </el-select>
        <el-select v-model="resultSort" style="width: 150px" :placeholder="t('sourceDownload.sortLabel')">
          <el-option
            v-for="option in resultSortOptions"
            :key="option.value"
            :label="t(option.label)"
            :value="option.value"
          />
        </el-select>
        <el-button type="primary" :icon="Search" :loading="searching" :disabled="!canSearch" @click="runSearch">搜索</el-button>
        <el-button
          type="success"
          :icon="Download"
          :loading="creating"
          :disabled="!canDownload || !selected.some(canSelectDownload)"
          @click="downloadSelected"
        >
          下载选中（{{ selected.length }}）
        </el-button>
      </AdminFilterBar>

      <el-alert
        v-if="providerErrors.length"
        class="provider-errors"
        type="warning"
        :closable="false"
        show-icon
        title="部分平台搜索失败"
      >
        <div v-for="error in providerErrors" :key="error.provider">
          {{ providerLabel(error.provider) }}：{{ error.message }}
        </div>
      </el-alert>

      <section
        v-show="sourcePlaybackKey && !sourcePlaybackError"
        class="source-playback"
        aria-labelledby="source-playback-title"
      >
        <div class="source-playback-details">
          <strong id="source-playback-title">当前曲目：{{ sourcePlaybackTitle }}</strong>
          <span id="source-playback-hint">完整音频加载后播放，可暂停、继续、拖动进度和调整音量。</span>
          <span role="status" aria-live="polite">
            {{ sourcePlaybackLoading ? (sourcePlaybackReady ? '正在缓冲…' : '正在加载完整音频…') : sourcePlaybackPlaying ? '正在播放' : '已暂停，继续播放将保留当前进度' }}
          </span>
        </div>
        <div v-show="sourcePlaybackReady" ref="sourcePlaybackContainer" class="source-playback-controls" />
        <el-button size="small" plain :icon="Close" @click="stopSourcePlayback">停止播放</el-button>
      </section>

      <el-alert
        v-if="sourcePlaybackError"
        class="playback-feedback"
        type="error"
        :title="`${sourcePlaybackTitle}：${sourcePlaybackError}`"
        :closable="false"
        show-icon
        role="alert"
      />

      <el-table
        v-loading="searching"
        :data="sortedResults"
        :row-key="resultKey"
        style="margin-top: 14px"
        :empty-text="providerNotice || '输入关键词搜索外部音源'"
        @selection-change="onSelectionChange"
      >
        <el-table-column type="selection" width="46" :selectable="canSelectDownload" />
        <el-table-column label="曲名 / 艺人" prop="title" sortable min-width="240">
          <template #default="{ row }">
            <div class="title-cell">
              <strong>{{ row.title }}</strong>
              <span class="text-faint">{{ row.artists.join('、') || '未知艺人' }}</span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="平台 / 下载能力" prop="provider" sortable width="190">
          <template #default="{ row }">
            <el-tag size="small" type="info">{{ providerLabel(row.provider) }}</el-tag>
            <el-tag size="small" :type="canSelectDownload(row) ? 'success' : 'warning'">
              {{ canSelectDownload(row) ? '下载已启用' : '仅搜索 · 下载未启用' }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column label="专辑" prop="albumTitle" sortable min-width="150">
          <template #default="{ row }">{{ row.albumTitle || '—' }}</template>
        </el-table-column>
        <el-table-column :label="t('sourceDownload.releaseYearLabel')" prop="releaseYear" sortable width="100">
          <template #default="{ row }">{{ row.releaseYear ?? '—' }}</template>
        </el-table-column>
        <el-table-column label="时长" prop="durationMs" sortable width="80">
          <template #default="{ row }">{{ formatTime((row.durationMs ?? 0) / 1000) }}</template>
        </el-table-column>
        <el-table-column label="音质" prop="quality" sortable width="90">
          <template #default="{ row }">
            <el-tag size="small" :type="row.isLosslessAvailable ? 'success' : 'info'">
              {{ qualityText[row.quality] || row.quality }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column label="来源页" prop="sourcePageUrl" sortable width="90">
          <template #default="{ row }">
            <a v-if="row.sourcePageUrl" :href="row.sourcePageUrl" target="_blank" rel="noreferrer">打开</a>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
        <el-table-column label="播放" width="190" fixed="right">
          <template #default="{ row }">
            <div class="playback-actions">
              <el-button
                size="small"
                type="primary"
                plain
                :icon="VideoPlay"
                :disabled="!canPlaySource(row) || (sourcePlaybackKey === resultKey(row) && sourcePlaybackPlaying)"
                :loading="sourcePlaybackKey === resultKey(row) && sourcePlaybackLoading"
                :aria-label="`${sourcePlaybackKey === resultKey(row) && sourcePlaybackReady && !sourcePlaybackPlaying ? '继续播放' : '播放'} ${row.title}`"
                :aria-busy="sourcePlaybackKey === resultKey(row) && sourcePlaybackLoading"
                @click="playSource(row)"
              >
                {{ sourcePlaybackKey === resultKey(row) && sourcePlaybackLoading ? '加载中' : sourcePlaybackKey === resultKey(row) && sourcePlaybackPlaying ? '播放中' : sourcePlaybackKey === resultKey(row) && sourcePlaybackError ? '重试播放' : sourcePlaybackKey === resultKey(row) && sourcePlaybackReady ? '继续播放' : '播放' }}
              </el-button>
              <el-button
                v-if="sourcePlaybackKey === resultKey(row) && !sourcePlaybackError"
                size="small"
                plain
                :icon="Close"
                :aria-label="`停止播放 ${row.title}`"
                @click="stopSourcePlayback"
              >停止</el-button>
            </div>
            <span
              v-if="sourcePlaybackKey === resultKey(row) && sourcePlaybackError"
              class="playback-status is-error"
              role="status"
            >播放失败，可重试</span>
            <span v-else-if="!canPlaySource(row)" class="playback-status">当前音源未启用播放</span>
          </template>
        </el-table-column>
      </el-table>
    </div>

    <div class="panel">
      <div class="panel-title">
        下载任务
        <AdminSearchInput
          v-model="taskKeyword"
          placeholder="搜索曲名 / 艺人 / 专辑"
          size="small"
          clearable
          class="task-keyword"
          @keyup.enter="changeTaskFilter"
          @clear="changeTaskFilter"
        />
        <el-select v-model="taskStatus" style="width: 150px" size="small" placeholder="全部状态" @change="changeTaskFilter">
          <el-option v-for="option in taskStatusOptions" :key="option.value" :label="option.label" :value="option.value" />
        </el-select>
        <el-select v-model="taskSort" style="width: 170px" size="small" @change="changeTaskFilter">
          <el-option
            v-for="option in taskSortOptions"
            :key="option.value"
            :label="t(option.label)"
            :value="option.value"
          />
        </el-select>
      </div>
      <p class="text-faint">已完成（completed）表示下载流程完成，可能包含待审核任务；发布结果需另行核实。</p>

      <el-table
        v-loading="taskLoading"
        :data="tasks"
        row-key="id"
        empty-text="暂无下载任务"
        @sort-change="handleTaskSortChange"
      >
        <el-table-column label="曲名 / 艺人" prop="title" sortable="custom" min-width="230">
          <template #default="{ row }">
            <div class="title-cell">
              <strong>{{ row.title || row.providerTrackId }}</strong>
              <span class="text-faint">{{ row.artists.join('、') || '—' }}</span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="平台" prop="provider" sortable width="110">
          <template #default="{ row }">
            <el-tag size="small" type="info">{{ providerLabel(row.provider) }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column :label="t('sourceDownload.releaseYearLabel')" prop="releaseYear" sortable="custom" width="100">
          <template #default="{ row }">{{ row.releaseYear ?? '—' }}</template>
        </el-table-column>
        <el-table-column label="状态" prop="status" sortable="custom" width="110">
          <template #default="{ row }">
            <el-tag size="small" :type="(taskStatusTone[row.status] as any) || 'info'">
              {{ taskStatusText[row.status] || row.status }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column label="音质" prop="quality" sortable width="90">
          <template #default="{ row }">{{ row.quality ? qualityText[row.quality] || row.quality : '—' }}</template>
        </el-table-column>
        <el-table-column label="自动发布" prop="autoPublished" sortable width="90">
          <template #default="{ row }">
            <el-tag v-if="row.autoPublished" size="small" type="success">是</el-tag>
            <span v-else class="text-faint">否</span>
          </template>
        </el-table-column>
        <el-table-column :label="t('sourceDownload.failReason')" prop="errorMessage" sortable min-width="180">
          <template #default="{ row }">
            <el-popover v-if="row.status === 'failed' || row.attemptErrors?.length" placement="left" :width="420" trigger="click">
              <template #reference>
                <span class="fail-reason">{{ row.errorMessage || row.errorCode || '查看逐源诊断' }}</span>
              </template>
              <SourceAttemptDiagnostics :task="row" />
            </el-popover>
            <span v-else-if="row.errorMessage" class="text-muted">{{ row.errorCode || '' }} {{ row.errorMessage }}</span>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
        <el-table-column label="重试" prop="autoRetryCount" sortable width="70">
          <template #default="{ row }">{{ row.autoRetryCount }}</template>
        </el-table-column>
        <el-table-column label="下次重试（UTC+8）" prop="nextRetryAtUtc" sortable width="175">
          <template #default="{ row }">
            <span v-if="row.status === 'queued' && row.nextRetryAtUtc">{{ formatDateTime(row.nextRetryAtUtc) }}</span>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
        <el-table-column label="操作" width="130" fixed="right">
          <template #default="{ row }">
            <template v-if="row.status === 'failed'">
              <el-button link type="primary" :disabled="!canRetryTask(row)" @click="retry(row)">重试</el-button>
              <el-button link type="warning" :disabled="!canSwitchTask(row)" @click="switchSourceForTask(row)">换源</el-button>
            </template>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
      </el-table>

      <AdminPagination
        v-model:current-page="taskPage"
        v-model:page-size="taskPageSize"
        :total="taskTotal"
        @current-change="loadTasks"
        @size-change="changeTaskFilter"
      />
    </div>
  </div>
</template>

<style scoped>
.netease-account-identity {
  overflow-wrap: anywhere;
}

.netease-account-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 12px;
}

.netease-account-actions :deep(.el-button + .el-button) {
  margin-left: 0;
}

.netease-login {
  margin-top: 16px;
  overflow-wrap: anywhere;
}

.netease-qr-image {
  display: block;
  width: 208px;
  max-width: 100%;
  height: auto;
  padding: 8px;
  background: #fff;
  border: 1px solid var(--el-border-color);
  border-radius: var(--el-border-radius-base);
}

.netease-login-error {
  color: var(--el-color-danger);
}

.provider-errors {
  margin-top: 14px;
  font-size: 12px;
}

.source-playback {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  min-width: 0;
  margin-top: 14px;
  padding: 12px;
  border: 1px solid var(--el-border-color);
  border-radius: var(--el-border-radius-base);
}

.source-playback-details {
  display: flex;
  flex: 1 1 220px;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
  overflow-wrap: anywhere;
}

.source-playback-details span {
  color: var(--adm-text-2);
  font-size: 12px;
}

.source-playback-controls {
  flex: 1 1 320px;
  min-width: 0;
  max-width: 100%;
}

.source-playback-controls :deep(audio) {
  display: block;
  width: 100%;
  min-width: 0;
  max-width: 100%;
}

.source-playback-controls :deep(audio:focus-visible) {
  outline: 2px solid var(--el-color-primary);
  outline-offset: 2px;
}

.playback-feedback {
  margin-top: 14px;
}

.playback-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}

.playback-actions :deep(.el-button + .el-button) {
  margin-left: 0;
}

.playback-actions :deep(.el-button:focus-visible) {
  outline: 2px solid var(--el-color-primary);
  outline-offset: 2px;
}

.playback-status {
  display: block;
  margin-top: 4px;
  color: var(--adm-text-2);
  font-size: 12px;
}

.playback-status.is-error {
  color: var(--el-color-danger);
}

.task-keyword {
  width: 240px;
  margin-left: 12px;
}

.title-cell {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.title-cell strong,
.title-cell span {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

/* === 失败原因浮层：逐源尝试明细 === */
.fail-reason {
  border-bottom: 1px dashed var(--adm-text-3);
  color: var(--adm-text-2);
  cursor: pointer;
}

</style>
