<script setup lang="ts">
/**
 * 管理员音源抓歌页：按后端音源目录搜索 → 勾选曲目下载 → 后台下载 + 评分 → 直通入库或转人工审核。
 *
 * 流程：
 * 1. 输入关键词搜索（可选定单一音源或全部聚合），结果标注音质徽章（无损/高码率/标准）与许可
 * 2. 勾选感兴趣的结果，点击「下载所选」批量创建下载任务（重复任务自动跳过）
 * 3. 任务列表轮询刷新：queued → downloading → import_queued → completed/failed
 *    - completed 且 autoPublished=true：评分达标已直通入库
 *    - completed 且 autoPublished=false：评分不足，已转人工审核（可跳导入审核页处理）
 *    - failed：对应音源仍已接入且下载已启用时可重试
 *
 * 访问控制：onShow 校验 isAdmin，非管理员 redirectTo 首页。
 */
import { computed, ref, onUnmounted } from 'vue'
import { onHide, onShow, onUnload } from '@dcloudio/uni-app'
import { useI18n } from 'vue-i18n'
import {
  AlertCircle,
  Check,
  DownloadCloud,
  ListMusic,
  Music2,
  RefreshCw,
  RotateCcw,
  Search,
  ShieldCheck,
} from 'lucide-vue-next'
import { isAdmin } from '@/services/session'
import { describeError } from '@/services/errors'
import { subscribeApiContextChange } from '@/services/http'
import {
  createDownloadTasks,
  createNeteaseLoginQr,
  disconnectNeteaseAccount,
  getNeteaseAccount,
  getNeteaseLoginQrStatus,
  getDownloadTasks,
  listSourceProviders,
  retryDownloadTask,
  searchSources,
  switchSource,
  SourceProviderLabel,
  SourceQualityLabel,
  SourceTaskStatus,
  SourceTaskStatusLabel,
  type ExternalDownloadTask,
  type NeteaseAccountState,
  type NeteaseLoginQr,
  type NeteaseLoginQrStatus,
  type SourceProviderFilter,
  type SourceSearchMode,
  type SourceSearchItem,
} from '@/services/admin-source-download'
import type { ApiSourceProvider } from '@/types/api.generated'

const { t } = useI18n()

// —— 搜索区状态 ——
const keyword = ref('')
const activeView = ref<'search' | 'tasks'>('search')
const expandedTaskId = ref('')
const providerFilter = ref<SourceProviderFilter>('all')
const searchMode = ref<SourceSearchMode>('title')
const searching = ref(false)
const searchError = ref('')
const searched = ref(false)
const results = ref<readonly SourceSearchItem[]>([])
const providerErrors = ref<readonly { provider: string; message: string }[]>([])
/** 已勾选的搜索结果（provider::providerTrackId 作为唯一键） */
const selectedKeys = ref<string[]>([])

// —— 任务区状态 ——
const tasks = ref<readonly ExternalDownloadTask[]>([])
const tasksLoading = ref(false)
const tasksError = ref('')
const statusFilter = ref('')
const taskSort = ref('createdAt:desc')
const creating = ref(false)
const retryingId = ref('')

// —— 后台网易账号；二维码与 key 只保留在当前可见页面内存中 ——
const neteaseAccount = ref<NeteaseAccountState | null>(null)
const neteaseLoading = ref(false)
const neteaseConnecting = ref(false)
const neteaseDisconnecting = ref(false)
const neteaseError = ref('')
const neteaseQr = ref<NeteaseLoginQr | null>(null)
const neteaseQrStatus = ref<NeteaseLoginQrStatus['status'] | null>(null)
const neteaseQrMessage = ref('')
const neteaseBusy = computed(() => neteaseLoading.value || neteaseConnecting.value || neteaseDisconnecting.value)
const neteaseAccountStatus = computed(() => {
  if (!neteaseAccount.value) return t(neteaseLoading.value ? 'sourceDownload.neteaseLoading' : 'sourceDownload.neteaseUnknown')
  if (!neteaseAccount.value.configured) return t('sourceDownload.neteaseNotConfigured')
  return t(neteaseAccount.value.authenticated ? 'sourceDownload.neteaseConnected' : 'sourceDownload.neteaseDisconnected')
})
let pageActive = false
let accountGeneration = 0
let accountRefreshPending = false
let qrGeneration = 0
let qrPolling = false
let qrPollTimer: ReturnType<typeof setTimeout> | null = null
const qrPollDelayMs = 2500

const resultSortOptions = [
  { value: 'quality', label: 'sourceDownload.sortQuality' },
  { value: 'year-desc', label: 'sourceDownload.sortYearNewest' },
  { value: 'year-asc', label: 'sourceDownload.sortYearOldest' },
  { value: 'title-asc', label: 'sourceDownload.sortTitleAsc' },
  { value: 'title-desc', label: 'sourceDownload.sortTitleDesc' },
  { value: 'duration-desc', label: 'sourceDownload.sortDuration' },
] as const
const resultSort = ref<(typeof resultSortOptions)[number]['value']>('quality')
const sortedResults = computed(() => [...results.value].sort((a, b) => {
  switch (resultSort.value) {
    case 'year-desc':
      return (b.releaseYear ?? Number.NEGATIVE_INFINITY) - (a.releaseYear ?? Number.NEGATIVE_INFINITY)
    case 'year-asc':
      return (a.releaseYear ?? Number.POSITIVE_INFINITY) - (b.releaseYear ?? Number.POSITIVE_INFINITY)
    case 'title-asc':
      return a.title.localeCompare(b.title)
    case 'title-desc':
      return b.title.localeCompare(a.title)
    case 'duration-desc':
      return (b.durationMs ?? 0) - (a.durationMs ?? 0)
    default: {
      if (searchMode.value === 'album' || searchMode.value === 'artist-album') {
        const groupOrder = `${a.albumTitle ?? ''}|${a.artists.join(',')}|${a.provider}`
          .localeCompare(`${b.albumTitle ?? ''}|${b.artists.join(',')}|${b.provider}`)
        if (groupOrder !== 0) return groupOrder
      }
      return (qualityRank[a.quality] ?? 3) - (qualityRank[b.quality] ?? 3)
    }
  }
}))
const taskSortOptions = [
  { value: 'createdAt:desc', label: 'sourceDownload.sortNewest' },
  { value: 'createdAt:asc', label: 'sourceDownload.sortOldest' },
  { value: 'releaseYear:desc', label: 'sourceDownload.sortYearNewest' },
  { value: 'releaseYear:asc', label: 'sourceDownload.sortYearOldest' },
  { value: 'title:asc', label: 'sourceDownload.sortTitleAsc' },
  { value: 'title:desc', label: 'sourceDownload.sortTitleDesc' },
  { value: 'status:asc', label: 'sourceDownload.sortStatus' },
] as const

// 自动刷新定时器
let pollTimer: ReturnType<typeof setInterval> | null = null
let taskPollInFlight = false

// 音质排序权重（与后端 SourceQualities.Rank 对齐，值越小越好）
const qualityRank: Record<string, number> = {
  lossless: 0,
  high: 1,
  standard: 2,
}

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
      { value: 'all', label: 'sourceDownload.providerAll' },
      ...searchProviders.value.map(provider => ({ value: provider.provider, label: providerLabel(provider.provider) })),
    ]
  : [])
const canSearch = computed(() => searchProviders.value.length > 0 && (providerFilter.value === 'all'
  || searchProviders.value.some(provider => provider.provider === providerFilter.value)))
const canDownload = computed(() => downloadProviders.value.length > 0)
const providerNotice = computed(() => {
  if (providersLoading.value) return t('sourceDownload.catalogLoading')
  if (providersError.value) return providersError.value
  if (providerCatalog.value.length === 0) return t('sourceDownload.catalogEmpty')
  if (searchProviders.value.length === 0) return t('sourceDownload.catalogSearchDisabled')
  return ''
})

function canDownloadProvider(provider: string): boolean {
  return downloadProviders.value.some(item => item.provider === provider)
}

function canSelectDownload(item: SourceSearchItem): boolean {
  return canDownloadProvider(item.provider)
}

function canRetryTask(task: ExternalDownloadTask): boolean {
  return task.status === SourceTaskStatus.Failed && canDownloadProvider(task.provider)
}

function canSwitchTask(task: ExternalDownloadTask): boolean {
  return canRetryTask(task) && downloadProviders.value.some(provider => provider.provider !== task.provider
    && provider.search.implemented && provider.search.enabled)
}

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

const statusFilters = ['', SourceTaskStatus.Queued, SourceTaskStatus.Downloading, SourceTaskStatus.ImportQueued, SourceTaskStatus.Completed, SourceTaskStatus.Failed]

/** 结果唯一键（跨音源同 id 不冲突） */
function resultKey(item: SourceSearchItem): string {
  return `${item.provider}::${item.providerTrackId}`
}

/** 已勾选数 */
const selectedCount = computed(() => results.value.filter(item => isSelected(item) && canSelectDownload(item)).length)

/** 是否存在活跃任务（决定轮询是否值得继续打接口） */
const hasActiveTasks = computed(() =>
  tasks.value.some((task) =>
    task.status === SourceTaskStatus.Queued ||
    task.status === SourceTaskStatus.Downloading ||
    task.status === SourceTaskStatus.ImportQueued))

// 权限拦截
onShow(() => {
  if (!isAdmin.value) {
    deactivatePage()
    uni.redirectTo({ url: '/pages/home/index' })
    return
  }
  pageActive = true
  void loadProviders()
  void loadTasks()
  void loadNeteaseAccount()
  startPolling()
})

onHide(deactivatePage)
onUnload(disposePage)
onUnmounted(disposePage)

function deactivatePage() {
  pageActive = false
  accountGeneration++
  stopPolling()
  clearNeteaseQr()
  neteaseAccount.value = null
  neteaseError.value = ''
}

const stopApiContextSubscription = subscribeApiContextChange(() => {
  accountGeneration++
  clearNeteaseQr()
  neteaseAccount.value = null
  neteaseError.value = ''
  if (pageActive) void loadNeteaseAccount()
})

function disposePage() {
  deactivatePage()
  stopApiContextSubscription()
}

/** 轮询任务列表：有活跃任务时每 3 秒静默刷新，全部终态后停止 */
function startPolling() {
  stopPolling()
  pollTimer = setInterval(() => {
    if (pageActive && hasActiveTasks.value && !tasksLoading.value) void refreshTasksSilently()
  }, 3000)
}

function stopPolling() {
  if (pollTimer) {
    clearInterval(pollTimer)
    pollTimer = null
  }
}

function isAccountCurrent(generation: number): boolean {
  return pageActive && isAdmin.value && generation === accountGeneration
}

function clearNeteaseQr() {
  qrGeneration++
  if (qrPollTimer !== null) clearTimeout(qrPollTimer)
  qrPollTimer = null
  neteaseQr.value = null
  neteaseQrStatus.value = null
  neteaseQrMessage.value = ''
}

async function loadNeteaseAccount() {
  if (!pageActive || !isAdmin.value) return
  if (neteaseBusy.value) {
    accountRefreshPending = true
    return
  }
  accountRefreshPending = false
  const generation = accountGeneration
  neteaseLoading.value = true
  neteaseError.value = ''
  try {
    const account = await getNeteaseAccount()
    if (!isAccountCurrent(generation)) return
    neteaseAccount.value = account
    if (account.authenticated) {
      const wasLoggingIn = neteaseQrStatus.value !== null
      clearNeteaseQr()
      if (account.authenticated && wasLoggingIn) neteaseQrStatus.value = 'authorized'
    }
  } catch (error) {
    if (isAccountCurrent(generation)) neteaseError.value = describeError(error, t('sourceDownload.neteaseLoadFailed'))
  } finally {
    neteaseLoading.value = false
    // 隐藏前的请求不可覆盖新页面状态；重新显示后再加载一次。
    if (pageActive && (accountRefreshPending || generation !== accountGeneration)) void loadNeteaseAccount()
  }
}

async function startNeteaseLogin() {
  if (!pageActive || !isAdmin.value || neteaseBusy.value || neteaseAccount.value?.authenticated) return
  clearNeteaseQr()
  const generation = accountGeneration
  const loginGeneration = qrGeneration
  neteaseConnecting.value = true
  neteaseError.value = ''
  try {
    const qr = await createNeteaseLoginQr()
    if (!isAccountCurrent(generation) || loginGeneration !== qrGeneration) return
    neteaseQr.value = qr
    neteaseQrStatus.value = 'waiting'
    scheduleNeteaseQrPoll(loginGeneration)
  } catch (error) {
    if (isAccountCurrent(generation)) neteaseError.value = describeError(error, t('sourceDownload.neteaseLoginFailed'))
  } finally {
    neteaseConnecting.value = false
    if (pageActive && (accountRefreshPending || generation !== accountGeneration)) void loadNeteaseAccount()
  }
}

function scheduleNeteaseQrPoll(generation: number) {
  if (!pageActive || !isAdmin.value || generation !== qrGeneration || !neteaseQr.value) return
  if (qrPollTimer !== null) clearTimeout(qrPollTimer)
  qrPollTimer = setTimeout(() => {
    qrPollTimer = null
    void pollNeteaseQr(generation)
  }, qrPollDelayMs)
}

/** 完成一次检查后才计时；隐藏、卸载或更换二维码后丢弃旧响应。 */
async function pollNeteaseQr(generation: number) {
  const qr = neteaseQr.value
  if (!pageActive || !isAdmin.value || generation !== qrGeneration || !qr) return
  if (qrPolling || neteaseBusy.value) {
    scheduleNeteaseQrPoll(generation)
    return
  }
  qrPolling = true
  try {
    const result = await getNeteaseLoginQrStatus(qr.key)
    if (!pageActive || !isAdmin.value || generation !== qrGeneration) return
    if (result.status === 'authorized' || result.status === 'expired') {
      clearNeteaseQr()
      neteaseQrStatus.value = result.status
      neteaseQrMessage.value = result.message ?? ''
      if (result.status === 'authorized') await loadNeteaseAccount()
    } else {
      neteaseQrStatus.value = result.status
      neteaseQrMessage.value = result.message ?? ''
    }
  } catch (error) {
    if (pageActive && generation === qrGeneration) {
      clearNeteaseQr()
      neteaseError.value = describeError(error, t('sourceDownload.neteasePollFailed'))
    }
  } finally {
    qrPolling = false
    scheduleNeteaseQrPoll(generation)
  }
}

async function disconnectNetease() {
  if (!pageActive || !isAdmin.value || neteaseBusy.value || !(neteaseAccount.value?.configured || neteaseAccount.value?.authenticated)) return
  const generation = accountGeneration
  clearNeteaseQr()
  neteaseDisconnecting.value = true
  neteaseError.value = ''
  try {
    await disconnectNeteaseAccount()
    if (!isAccountCurrent(generation)) return
    neteaseAccount.value = { configured: false, authenticated: false, userId: null, nickname: null, avatarUrl: null, message: null }
  } catch (error) {
    if (isAccountCurrent(generation)) neteaseError.value = describeError(error, t('sourceDownload.neteaseDisconnectFailed'))
  } finally {
    neteaseDisconnecting.value = false
    if (pageActive && (accountRefreshPending || generation !== accountGeneration)) void loadNeteaseAccount()
  }
}

function copyNeteaseQrUrl() {
  if (!pageActive || !neteaseQr.value?.qrUrl) return
  const generation = qrGeneration
  uni.setClipboardData({
    data: neteaseQr.value.qrUrl,
    showToast: false,
    success: () => {
      if (pageActive && generation === qrGeneration) uni.showToast({ title: t('sourceDownload.neteaseLinkCopied'), icon: 'none' })
    },
    fail: () => {
      if (pageActive && generation === qrGeneration) neteaseError.value = t('sourceDownload.neteaseCopyFailed')
    },
  })
}

/** 加载目录与历史任务互不阻塞；目录失败时禁止所有下载写操作。 */
async function loadProviders() {
  providersLoading.value = true
  providersError.value = ''
  try {
    providerCatalog.value = await listSourceProviders()
  } catch (error) {
    providerCatalog.value = []
    providersError.value = t('sourceDownload.catalogLoadFailed', { error: describeError(error, t('sourceDownload.retryHint')) })
  } finally {
    providersLoading.value = false
    if (!searchProviders.value.some(provider => provider.provider === providerFilter.value)) providerFilter.value = 'all'
    const validKeys = new Set(results.value.filter(canSelectDownload).map(resultKey))
    selectedKeys.value = selectedKeys.value.filter(key => validKeys.has(key))
    if (!canSearch.value) {
      results.value = []
      providerErrors.value = []
      searchError.value = ''
      searched.value = false
    }
  }
}

/** 执行搜索 */
async function doSearch() {
  const query = keyword.value.trim()
  if (!canSearch.value || !query || searching.value) return
  searching.value = true
  searchError.value = ''
  searched.value = false
  try {
    await loadProviders()
    if (!canSearch.value) return
    const response = await searchSources(query, providerFilter.value, 20, searchMode.value)
    results.value = [...response.results]
    providerErrors.value = response.providerErrors
    searched.value = true
    // 音源切换后清掉已失效的勾选
    const validKeys = new Set(response.results.filter(canSelectDownload).map((item) => resultKey(item)))
    selectedKeys.value = selectedKeys.value.filter((key) => validKeys.has(key))
    // 提示过滤了不可下载的曲目
    if (response.filteredCount && response.filteredCount > 0 && response.results.length > 0) {
      uni.showToast({ title: t('sourceDownload.filteredUnavailable', { count: response.filteredCount }), icon: 'none' })
    }
  } catch (error) {
    searchError.value = describeError(error, t('sourceDownload.searchFailed'))
  } finally {
    searching.value = false
  }
}

/** 切换音源后自动重搜（已有关键词时） */
function switchProvider(value: SourceProviderFilter) {
  if (!canSearch.value || providerFilter.value === value || !providerOptions.value.some(option => option.value === value)) return
  providerFilter.value = value
  if (keyword.value.trim()) void doSearch()
}

function switchSearchMode(value: SourceSearchMode) {
  if (!canSearch.value || searchMode.value === value) return
  searchMode.value = value
  if (keyword.value.trim()) void doSearch()
}

/** 勾选/取消勾选 */
function toggleSelect(item: SourceSearchItem) {
  if (!canSelectDownload(item)) return
  const key = resultKey(item)
  const index = selectedKeys.value.indexOf(key)
  if (index >= 0) {
    selectedKeys.value.splice(index, 1)
  } else {
    selectedKeys.value.push(key)
  }
}

function isSelected(item: SourceSearchItem): boolean {
  return selectedKeys.value.includes(resultKey(item))
}

/** 下载所选：跨 provider 同曲结果合并为多候选换源任务，按音质排序提交 */
async function downloadSelected() {
  if (!canDownload.value || creating.value || selectedCount.value === 0) return
  const selectedItems = results.value.filter((item) => isSelected(item) && canSelectDownload(item))
  creating.value = true
  try {
    // 仅提交当前目录仍允许下载的已选结果。
    const result = await createDownloadTasks(selectedItems)
    const created = result.created.length
    const skipped = result.skippedDuplicates.length
    selectedKeys.value = []
    if (created > 0) {
      uni.showToast({ title: t('sourceDownload.downloadCreated', { count: created }), icon: 'none' })
    } else if (skipped > 0) {
      uni.showToast({ title: t('sourceDownload.downloadSkipped', { count: skipped }), icon: 'none' })
    }
    await loadTasks()
    activeView.value = 'tasks'
  } catch (error) {
    uni.showToast({ title: describeError(error, t('sourceDownload.downloadFailed')), icon: 'none' })
  } finally {
    creating.value = false
  }
}

/** 加载任务列表 */
async function loadTasks() {
  tasksLoading.value = true
  tasksError.value = ''
  try {
    const [sortBy, sortDirection] = taskSort.value.split(':')
    const result = await getDownloadTasks(statusFilter.value || undefined, 1, 50, sortBy, sortDirection)
    tasks.value = result.items
  } catch (error) {
    tasksError.value = describeError(error, t('sourceDownload.loadTasksFailed'))
  } finally {
    tasksLoading.value = false
  }
}

/** 静默刷新任务（不打 loading，不报错） */
async function refreshTasksSilently() {
  if (!pageActive || taskPollInFlight) return
  taskPollInFlight = true
  try {
    const [sortBy, sortDirection] = taskSort.value.split(':')
    const result = await getDownloadTasks(statusFilter.value || undefined, 1, 50, sortBy, sortDirection)
    tasks.value = result.items
  } catch {
    // 静默失败
  } finally {
    taskPollInFlight = false
  }
}

/** 切换任务状态筛选 */
function switchStatusFilter(value: string) {
  if (statusFilter.value === value) return
  statusFilter.value = value
  void loadTasks()
}

function switchTaskSort(value: string) {
  if (taskSort.value === value) return
  taskSort.value = value
  void loadTasks()
}

/** 重试失败任务 */
async function retryTask(task: ExternalDownloadTask) {
  if (retryingId.value || !canRetryTask(task)) return
  retryingId.value = task.id
  try {
    await retryDownloadTask(task.id)
    uni.showToast({ title: t('sourceDownload.retried'), icon: 'none' })
    await loadTasks()
  } catch (error) {
    uni.showToast({ title: describeError(error, t('sourceDownload.retryFailed')), icon: 'none' })
  } finally {
    retryingId.value = ''
  }
}

/** 换源：对已失败任务换一个音源平台重新创建下载任务 */
async function switchSourceForTask(task: ExternalDownloadTask) {
  if (retryingId.value || !canSwitchTask(task)) return
  retryingId.value = task.id
  try {
    const result = await switchSource(task.id)
    if (result.autoMatched) {
      uni.showToast({ title: providerLabel(result.newProvider), icon: 'none' })
    } else {
      uni.showToast({ title: result.message || t('sourceDownload.switchSourceFailed'), icon: 'none' })
    }
    await loadTasks()
  } catch (error) {
    uni.showToast({ title: describeError(error, t('sourceDownload.switchSourceFailed')), icon: 'none' })
  } finally {
    retryingId.value = ''
  }
}

/** 跳转导入审核页（处理转人工的条目） */
function goImportReview() {
  uni.navigateTo({ url: '/pages/admin/import' })
}

/** 状态标签 */
function statusLabel(status: string): string {
  const key = SourceTaskStatusLabel[status]
  return key ? t(key) : status
}

/** 音质标签 */
function qualityLabel(quality: string | null | undefined): string {
  if (!quality) return ''
  const key = SourceQualityLabel[quality]
  return key ? t(key) : quality
}

/** 音源展示名（ytmusic → YT Music 等，未知名称回退原始 id） */
function providerLabel(provider: string): string {
  const label = SourceProviderLabel[provider] ?? provider
  return label.startsWith('sourceDownload.') ? t(label) : label
}

/** 状态样式 */
function statusClass(status: string): string {
  switch (status) {
    case SourceTaskStatus.Completed:
      return 'status-ok'
    case SourceTaskStatus.Failed:
      return 'status-error'
    case SourceTaskStatus.Downloading:
    case SourceTaskStatus.ImportQueued:
      return 'status-warn'
    default:
      return 'status-info'
  }
}

/** 格式化时长 */
function formatDuration(ms: number | null | undefined): string {
  if (!ms) return t('sourceDownload.unknownDuration')
  const totalSec = Math.round(ms / 1000)
  const min = Math.floor(totalSec / 60)
  const sec = totalSec % 60
  return `${min}:${sec.toString().padStart(2, '0')}`
}
</script>

<template>
  <scroll-view class="sd-page" scroll-y :show-scrollbar="false">
    <!-- 页头 -->
    <view class="page-heading">
      <view class="heading-icon"><DownloadCloud :size="20" /></view>
      <view class="heading-copy">
        <text class="heading-title">{{ $t('sourceDownload.pageTitle') }}</text>
        <text class="heading-subtitle">{{ $t('sourceDownload.headingSubtitle') }}</text>
      </view>
    </view>

    <view class="netease-account-card">
      <view class="netease-account-heading">
        <view class="netease-account-title"><ShieldCheck :size="18" /><text>{{ $t('sourceDownload.neteaseAccountTitle') }}</text></view>
        <text class="badge status-badge" :class="neteaseAccount?.authenticated ? 'status-ok' : 'status-info'" role="status">{{ neteaseAccountStatus }}</text>
      </view>
      <text class="netease-account-hint">{{ $t('sourceDownload.neteaseAccountHint') }}</text>
      <view v-if="neteaseAccount?.authenticated" class="netease-account-profile">
        <image v-if="neteaseAccount.avatarUrl" class="netease-account-avatar" :src="neteaseAccount.avatarUrl" mode="aspectFill" />
        <view class="netease-account-identity">
          <text class="netease-account-name">{{ neteaseAccount.nickname || $t('sourceDownload.providerNetease') }}</text>
          <text v-if="neteaseAccount.userId" class="netease-account-hint">{{ $t('sourceDownload.neteaseUserId', { id: neteaseAccount.userId }) }}</text>
        </view>
      </view>
      <text v-if="neteaseAccount?.message" class="netease-account-hint">{{ neteaseAccount.message }}</text>
      <view class="netease-account-actions">
        <button class="netease-account-button" :disabled="neteaseBusy" @tap="loadNeteaseAccount"><RefreshCw :size="14" /><text>{{ neteaseLoading ? $t('sourceDownload.neteaseLoading') : $t('sourceDownload.refresh') }}</text></button>
        <button v-if="!neteaseAccount?.authenticated" class="netease-account-button primary" :disabled="neteaseBusy" @tap="startNeteaseLogin">{{ neteaseConnecting ? $t('sourceDownload.neteaseCreatingQr') : neteaseQrStatus ? $t('sourceDownload.neteaseRegenerateQr') : $t('sourceDownload.neteaseScanLogin') }}</button>
        <button v-if="neteaseAccount?.configured || neteaseAccount?.authenticated" class="netease-account-button danger" :disabled="neteaseBusy" @tap="disconnectNetease">{{ neteaseDisconnecting ? $t('sourceDownload.neteaseDisconnecting') : $t('sourceDownload.neteaseDisconnect') }}</button>
      </view>
      <view v-if="neteaseQr" class="netease-qr-panel">
        <image class="netease-qr-image" :src="neteaseQr.qrImage" mode="aspectFit" :aria-label="$t('sourceDownload.neteaseQrImage')" />
        <text class="netease-account-hint">{{ $t('sourceDownload.neteaseQrHint') }}</text>
        <view class="netease-account-actions">
          <button v-if="neteaseQr.qrUrl" class="netease-account-button" @tap="copyNeteaseQrUrl">{{ $t('sourceDownload.neteaseCopyLink') }}</button>
          <button class="netease-account-button" @tap="clearNeteaseQr">{{ $t('sourceDownload.neteaseCancelLogin') }}</button>
        </view>
      </view>
      <view v-if="neteaseQrStatus" class="netease-login-status" :class="{ success: neteaseQrStatus === 'authorized', expired: neteaseQrStatus === 'expired' }" role="status">
        <text>{{ $t(`sourceDownload.neteaseQrStatus.${neteaseQrStatus}`) }}</text>
        <text v-if="neteaseQrMessage" class="netease-account-hint">{{ neteaseQrMessage }}</text>
      </view>
      <text v-if="neteaseError" class="netease-account-error" role="alert">{{ neteaseError }}</text>
    </view>

    <view v-if="providerNotice" class="state-message" :class="{ error: !!providersError }" role="status">
      <AlertCircle :size="17" />
      <text>{{ providerNotice }}</text>
      <button v-if="providersError" class="task-details-toggle" @tap="loadProviders">{{ $t('sourceDownload.catalogReload') }}</button>
    </view>

    <view class="workspace-tabs">
      <button :class="{ active: activeView === 'search' }" @tap="activeView = 'search'">{{ $t('sourceDownload.searchBtn') }}</button>
      <button :class="{ active: activeView === 'tasks' }" @tap="activeView = 'tasks'">{{ $t('sourceDownload.tasksTitle') }}</button>
    </view>
    <view v-show="activeView === 'search'">
    <!-- 搜索区 -->
    <view class="search-card">
      <view class="search-row">
        <view class="search-input-wrap">
          <Search :size="16" class="search-input-icon" />
          <input
            v-model="keyword"
            class="search-input"
            :placeholder="$t(searchPlaceholderKeys[searchMode])"
            :disabled="!canSearch"
            confirm-type="search"
            @confirm="doSearch"
          />
        </view>
        <view class="search-btn" :class="{ disabled: !canSearch || searching || !keyword.trim() }" :aria-disabled="!canSearch || searching || !keyword.trim()" @tap="doSearch">
          <text>{{ searching ? $t('sourceDownload.searching') : $t('sourceDownload.searchBtn') }}</text>
        </view>
      </view>
      <view class="provider-row">
        <view
          v-for="option in searchModeOptions"
          :key="option.value"
          class="provider-chip"
          :class="{ active: searchMode === option.value, disabled: !canSearch }"
          :aria-disabled="!canSearch"
          @tap="switchSearchMode(option.value)"
        >
          <text>{{ $t(option.label) }}</text>
        </view>
      </view>
      <view class="provider-row">
        <view
          v-for="option in providerOptions"
          :key="option.value"
          class="provider-chip"
          :class="{ active: providerFilter === option.value, disabled: !canSearch }"
          :aria-disabled="!canSearch"
          @tap="switchProvider(option.value)"
        >
          <text>{{ option.label.startsWith('sourceDownload.') ? $t(option.label) : option.label }}</text>
        </view>
      </view>
    </view>

    <!-- 单源失败提示（不阻断其他源结果） -->
    <view v-if="providerErrors.length" class="provider-error-box">
      <AlertCircle :size="15" />
      <text>
        {{ $t('sourceDownload.providerErrorTitle') }}：
        {{ providerErrors.map((e) => `${providerLabel(e.provider)} (${e.message})`).join('；') }}
      </text>
    </view>

    <!-- 搜索结果 -->
    <view v-if="searchError" class="state-message error"><AlertCircle :size="17" /><text>{{ searchError }}</text></view>
    <view v-else-if="canSearch && !searched && !searching" class="state-message">
      <Search :size="26" />
      <text>{{ $t('sourceDownload.searchHint') }}</text>
    </view>
    <view v-else-if="canSearch && searched && !results.length" class="state-message">
      <Music2 :size="26" />
      <text>{{ $t('sourceDownload.noExactResults') }}</text>
    </view>
    <view v-else-if="canSearch" class="result-list">
      <view class="sort-row">
        <text class="sort-label">{{ $t('sourceDownload.sortLabel') }}</text>
        <view
          v-for="option in resultSortOptions"
          :key="option.value"
          class="sort-chip"
          :class="{ active: resultSort === option.value }"
          @tap="resultSort = option.value"
        >
          <text>{{ $t(option.label) }}</text>
        </view>
      </view>
      <view
        v-for="item in sortedResults"
        :key="resultKey(item)"
        class="result-row"
        :class="{ selected: isSelected(item) }"
        @tap="toggleSelect(item)"
      >
        <view class="result-check">
          <view class="checkbox" :class="{ checked: isSelected(item), disabled: !canSelectDownload(item) }" :aria-disabled="!canSelectDownload(item)">
            <Check v-if="isSelected(item)" :size="13" :stroke-width="3" />
          </view>
        </view>
        <view class="result-thumb">
          <image v-if="item.coverUrl" :src="item.coverUrl" mode="aspectFill" class="thumb-img" />
          <view v-else class="thumb-placeholder"><Music2 :size="18" /></view>
        </view>
        <view class="result-copy">
          <text class="result-title">{{ item.title || $t('sourceDownload.untitled') }}</text>
          <text class="result-meta">
            {{ item.artists.join(' / ') || $t('sourceDownload.unknownArtist') }}
            <text v-if="item.albumTitle"> · {{ item.albumTitle }}</text>
            <text v-if="item.releaseYear"> · {{ $t('sourceDownload.releaseYearLabel') }} {{ item.releaseYear }}</text>
            <text v-if="item.durationMs"> · {{ formatDuration(item.durationMs) }}</text>
          </text>
          <view class="result-badges">
            <text class="badge provider-badge">{{ providerLabel(item.provider) }}</text>
            <text v-if="!canSelectDownload(item)" class="badge license-badge">{{ $t('sourceDownload.searchOnly') }}</text>
            <text class="badge" :class="`quality-${item.quality}`">{{ qualityLabel(item.quality) }}</text>
            <text v-if="item.license" class="badge license-badge">{{ item.license }}</text>
          </view>
        </view>
      </view>
    </view>

    <!-- 下载所选（吸底操作条） -->
    <view v-if="selectedCount > 0" class="download-bar">
      <text class="download-count">{{ $t('sourceDownload.selectedCount', { count: selectedCount }) }}</text>
      <view class="download-btn" :class="{ disabled: creating || !canDownload }" :aria-disabled="creating || !canDownload" @tap="downloadSelected">
        <DownloadCloud :size="16" />
        <text>{{ $t('sourceDownload.downloadSelected') }}</text>
      </view>
    </view>
    </view>

    <!-- 任务区 -->
    <view v-show="activeView === 'tasks'" class="tasks-section">
      <view class="tasks-heading">
        <view class="tasks-title-wrap">
          <ListMusic :size="17" />
          <text class="tasks-title">{{ $t('sourceDownload.tasksTitle') }}</text>
        </view>
        <view class="refresh-button" @tap="loadTasks"><RefreshCw :size="16" /></view>
      </view>
      <view class="status-filter-row">
        <view
          v-for="value in statusFilters"
          :key="value || 'all'"
          class="status-chip"
          :class="{ active: statusFilter === value }"
          @tap="switchStatusFilter(value)"
        >
          <text>{{ value ? statusLabel(value) : $t('sourceDownload.filterAll') }}</text>
        </view>
        <view class="sort-row">
          <text class="sort-label">{{ $t('sourceDownload.sortLabel') }}</text>
          <view
            v-for="option in taskSortOptions"
            :key="option.value"
            class="sort-chip"
            :class="{ active: taskSort === option.value }"
            @tap="switchTaskSort(option.value)"
          >
            <text>{{ $t(option.label) }}</text>
          </view>
        </view>
      </view>

      <view v-if="tasksLoading" class="state-message">{{ $t('sourceDownload.loadingTasks') }}</view>
      <view v-else-if="tasksError" class="state-message error"><AlertCircle :size="17" /><text>{{ tasksError }}</text></view>
      <view v-else-if="!tasks.length" class="state-message">
        <Music2 :size="26" />
        <text>{{ $t('sourceDownload.noTasks') }}</text>
      </view>
      <view v-else class="task-list">
        <view v-for="task in tasks" :key="task.id" class="task-card">
          <view class="task-thumb">
            <image v-if="task.coverUrl" :src="task.coverUrl" mode="aspectFill" class="thumb-img" />
            <view v-else class="thumb-placeholder"><Music2 :size="18" /></view>
          </view>
          <view class="task-copy">
            <text class="task-title">{{ task.title || $t('sourceDownload.untitled') }}</text>
            <text class="task-meta">
              {{ task.artists.join(' / ') || $t('sourceDownload.unknownArtist') }}
              <text v-if="task.releaseYear"> · {{ $t('sourceDownload.releaseYearLabel') }} {{ task.releaseYear }}</text>
              <text v-if="task.durationMs"> · {{ formatDuration(task.durationMs) }}</text>
            </text>
            <view class="task-badges">
              <text class="badge provider-badge">{{ providerLabel(task.provider) }}</text>
              <text v-if="task.quality" class="badge" :class="`quality-${task.quality}`">{{ qualityLabel(task.quality) }}</text>
              <text class="badge status-badge" :class="statusClass(task.status)">{{ statusLabel(task.status) }}</text>
              <text
                v-if="task.status === SourceTaskStatus.Queued && task.autoRetryCount > 0"
                class="badge retry-badge"
              >{{ $t('sourceDownload.autoRetryBadge', { count: task.autoRetryCount, max: 3 }) }}</text>
              <text
                v-if="task.status === SourceTaskStatus.Completed && task.hasLyrics === false"
                class="badge no-lyrics-badge"
              >{{ $t('sourceDownload.noLyricsBadge') }}</text>
              <text v-if="task.autoPublished" class="badge published-badge">
                <ShieldCheck :size="11" /> {{ $t('sourceDownload.autoPublishedBadge') }}
              </text>
              <text v-else-if="task.status === SourceTaskStatus.Completed && task.importItemId" class="badge review-badge">
                {{ $t('sourceDownload.pendingReviewBadge') }}
              </text>
            </view>
            <button v-if="task.errorMessage || task.autoScore != null" class="task-details-toggle" :aria-expanded="expandedTaskId === task.id" @tap="expandedTaskId = expandedTaskId === task.id ? '' : task.id">{{ $t('homePage.more') }} {{ expandedTaskId === task.id ? '−' : '+' }}</button>
            <view v-if="expandedTaskId === task.id">
              <text v-if="task.autoScore != null" class="badge score-badge">{{ $t('sourceDownload.autoScoreLabel', { score: task.autoScore }) }}</text>
              <text v-if="task.errorMessage" class="task-error">{{ task.errorMessage }}</text>
            </view>
          </view>
          <view class="task-actions">
            <view
              v-if="task.status === SourceTaskStatus.Failed"
              class="action-btn retry"
              :class="{ disabled: retryingId === task.id || !canRetryTask(task) }"
              :aria-disabled="retryingId === task.id || !canRetryTask(task)"
              @tap.stop="retryTask(task)"
            >
              <RotateCcw :size="14" />
              <text>{{ $t('sourceDownload.retryBtn') }}</text>
            </view>
            <view
              v-if="task.status === SourceTaskStatus.Failed"
              class="action-btn switch"
              :class="{ disabled: retryingId === task.id || !canSwitchTask(task) }"
              :aria-disabled="retryingId === task.id || !canSwitchTask(task)"
              @tap.stop="switchSourceForTask(task)"
            >
              <RefreshCw :size="14" />
              <text>{{ $t('sourceDownload.switchSource') }}</text>
            </view>
            <view
              v-if="task.importItemId && !task.autoPublished"
              class="action-btn review"
              @tap.stop="goImportReview"
            >
              <text>{{ $t('sourceDownload.goReview') }}</text>
            </view>
          </view>
        </view>
      </view>
    </view>
  </scroll-view>
</template>

<style lang="scss" scoped>
/* 音源抓歌管理页：搜索区 + 结果列表 + 吸底下载条 + 任务列表 */
.workspace-tabs { display: flex; gap: 12rpx; margin-bottom: 24rpx; }
.workspace-tabs button { display: flex; flex: 1; min-width: 0; min-height: 44px; align-items: center; justify-content: center; margin: 0; padding: 16rpx 24rpx; background: var(--sm-surface); color: var(--sm-text-2); border: 1px solid var(--sm-border); border-radius: 16rpx; font-size: 26rpx; line-height: 1.4; }
.workspace-tabs button.active { background: var(--sm-accent-soft); color: var(--sm-accent); border-color: var(--sm-accent); }
.workspace-tabs button::after { border: 0; }
.task-details-toggle { margin: 12rpx 0 0; padding: 0 18rpx; width: fit-content; font-size: 24rpx; color: var(--sm-text-2); background: var(--sm-surface-2); }
.task-details-toggle::after { border: 0; }
.sd-page { min-height: 100vh; padding: 0 30rpx 220rpx; background: var(--sm-page-bg); box-sizing: border-box; }
.page-heading { display: flex; align-items: center; gap: 20rpx; padding: calc(env(safe-area-inset-top) + 40rpx) 8rpx 24rpx; }
.heading-icon { display: grid; flex: none; place-items: center; width: 72rpx; height: 72rpx; border-radius: 22rpx; background: var(--sm-accent-soft); color: var(--sm-accent); }
.heading-copy { display: flex; min-width: 0; flex-direction: column; gap: 6rpx; }
.heading-title { color: var(--sm-text); font-size: 34rpx; font-weight: 800; }
.heading-subtitle { color: var(--sm-text-3); font-size: 18rpx; }

/* 后台网易账号连接 */
.netease-account-card { display: flex; flex-direction: column; gap: 18rpx; margin-bottom: 24rpx; padding: 28rpx; border: 1rpx solid var(--sm-border); border-radius: var(--sm-radius-card); background: var(--sm-surface); }
.netease-account-heading { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 14rpx; }
.netease-account-title { display: flex; align-items: center; gap: 12rpx; color: var(--sm-text); font-size: 28rpx; font-weight: 700; }
.netease-account-hint { display: block; color: var(--sm-text-2); font-size: 24rpx; line-height: 1.6; overflow-wrap: anywhere; }
.netease-account-profile { display: flex; align-items: center; gap: 18rpx; }
.netease-account-avatar { flex: none; width: 80rpx; height: 80rpx; border-radius: 50%; }
.netease-account-identity { flex: 1; min-width: 0; }
.netease-account-name { color: var(--sm-text); font-size: 28rpx; overflow-wrap: anywhere; }
.netease-account-actions { display: flex; flex-wrap: wrap; gap: 14rpx; }
.netease-account-button { display: flex; min-height: 44px; align-items: center; justify-content: center; gap: 10rpx; margin: 0; padding: 14rpx 22rpx; border: 1rpx solid var(--sm-border); border-radius: 18rpx; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 24rpx; line-height: 1.4; }
.netease-account-button::after { border: 0; }
.netease-account-button.primary { background: var(--sm-accent); color: var(--sm-accent-ink); border-color: var(--sm-accent); }
.netease-account-button.danger, .netease-account-error, .netease-login-status.expired { color: var(--sm-danger); }
.netease-account-button[disabled] { opacity: .5; }
.netease-qr-panel { display: flex; flex-direction: column; align-items: center; gap: 18rpx; padding-top: 12rpx; text-align: center; }
.netease-qr-image { width: 360rpx; max-width: 100%; height: 360rpx; padding: 12rpx; box-sizing: border-box; border-radius: 12rpx; background: #fff; }
.netease-login-status { display: flex; flex-direction: column; gap: 8rpx; color: var(--sm-text-2); font-size: 26rpx; line-height: 1.6; }
.netease-login-status.success { color: var(--sm-accent); }
.netease-account-error { font-size: 24rpx; line-height: 1.6; overflow-wrap: anywhere; }

/* 搜索卡片 */
.search-card { padding: 24rpx; border: 1rpx solid var(--sm-border); border-radius: 24rpx; background: var(--sm-surface); }
.search-row { display: flex; align-items: center; gap: 16rpx; }
.search-input-wrap { position: relative; display: flex; flex: 1; min-width: 0; align-items: center; }
.search-input-icon { position: absolute; left: 22rpx; color: var(--sm-text-3); }
.search-input { flex: 1; min-width: 0; height: 48px; padding: 0 22rpx 0 60rpx; border: 1rpx solid var(--sm-border); border-radius: 38rpx; background: var(--sm-surface-2); color: var(--sm-text); font-size: 16px; }
.search-btn { display: flex; flex: none; align-items: center; justify-content: center; min-height: 48px; padding: 0 28rpx; border-radius: 38rpx; background: var(--sm-accent); color: var(--sm-accent-ink); font-size: 24rpx; font-weight: 700; white-space: nowrap; }
.search-btn.disabled { opacity: .5; }
.provider-row { display: flex; flex-wrap: wrap; gap: 14rpx; margin-top: 18rpx; }
.provider-chip { display: flex; flex: none; min-height: 36px; align-items: center; justify-content: center; padding: 12rpx 20rpx; border: 1rpx solid var(--sm-border); border-radius: 30rpx; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 24rpx; font-weight: 600; line-height: 1.4; white-space: nowrap; }
.provider-chip.active { border-color: var(--sm-accent-soft-border); background: var(--sm-accent-soft); color: var(--sm-accent); }
.provider-chip.disabled, .checkbox.disabled { opacity: .5; }

/* 音源错误提示 */
.provider-error-box { display: flex; align-items: center; gap: 12rpx; margin-top: 20rpx; padding: 18rpx 22rpx; border: 1rpx solid var(--sm-danger-soft-border); border-radius: 18rpx; background: var(--sm-danger-soft); color: var(--sm-danger); font-size: 18rpx; }

/* 状态消息 */
.state-message { display: flex; flex-direction: column; align-items: center; gap: 16rpx; padding: 70rpx 0; color: var(--sm-text-3); font-size: 24rpx; line-height: 1.65; text-align: center; }
.state-message.error { flex-direction: row; justify-content: center; color: var(--sm-danger); }

/* 搜索结果列表 */
.result-list { display: flex; flex-direction: column; gap: 16rpx; margin-top: 24rpx; }
.result-row { display: flex; align-items: center; gap: 18rpx; padding: 18rpx; border: 1rpx solid var(--sm-border); border-radius: 22rpx; background: var(--sm-surface); transition: border-color .2s ease; }
.result-row.selected { border-color: var(--sm-accent); box-shadow: 0 0 0 2rpx var(--sm-accent-soft-border); }
.result-check { flex: none; }
.checkbox { display: grid; place-items: center; width: 40rpx; height: 40rpx; border: 2rpx solid var(--sm-border-strong); border-radius: 12rpx; background: var(--sm-surface-2); color: var(--sm-accent-ink); }
.checkbox.checked { border-color: var(--sm-accent); background: var(--sm-accent); }
.result-thumb { flex: none; width: 96rpx; height: 96rpx; border-radius: 16rpx; overflow: hidden; background: var(--sm-surface-3); }
.thumb-img { width: 100%; height: 100%; }
.thumb-placeholder { display: grid; place-items: center; width: 100%; height: 100%; color: var(--sm-text-3); }
.result-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 6rpx; }
.result-title { overflow: hidden; color: var(--sm-text); font-size: 24rpx; font-weight: 700; text-overflow: ellipsis; white-space: nowrap; }
.result-meta { overflow: hidden; color: var(--sm-text-2); font-size: 18rpx; text-overflow: ellipsis; white-space: nowrap; }
.result-badges { display: flex; flex-wrap: wrap; gap: 10rpx; margin-top: 4rpx; }
.sort-row { display: flex; flex-wrap: wrap; align-items: center; gap: 10rpx; margin-bottom: 14rpx; }
.result-list > .sort-row { grid-column: 1 / -1; }
.status-filter-row > .sort-row { flex-basis: 100%; }
.sort-label { color: var(--sm-text-2); font-size: 18rpx; }
.sort-chip { padding: 8rpx 16rpx; border: 1rpx solid var(--sm-border); border-radius: 24rpx; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 17rpx; }
.sort-chip.active { border-color: var(--sm-accent-soft-border); background: var(--sm-accent-soft); color: var(--sm-accent); }

/* 徽章 */
.badge { display: inline-flex; align-items: center; gap: 5rpx; padding: 4rpx 14rpx; border-radius: 24rpx; font-size: 16rpx; font-weight: 700; }
.provider-badge { background: var(--sm-surface-3); color: var(--sm-text-2); text-transform: uppercase; letter-spacing: .06em; }
.quality-lossless { background: var(--sm-accent-soft); color: var(--sm-accent); }
.quality-high { background: var(--sm-info-soft); color: var(--sm-accent-2); }
.quality-standard { background: var(--sm-surface-3); color: var(--sm-text-3); }
.license-badge { background: var(--sm-surface-3); color: var(--sm-text-3); }
.status-badge.status-ok { background: var(--sm-accent-soft); color: var(--sm-accent); }
.status-badge.status-warn { background: var(--sm-info-soft); color: var(--sm-accent-2); }
.status-badge.status-error { background: var(--sm-danger-soft); color: var(--sm-danger); }
.status-badge.status-info { background: var(--sm-surface-3); color: var(--sm-text-2); }
.score-badge { background: var(--sm-accent-3-soft); color: var(--sm-accent-3); }
.no-lyrics-badge { background: var(--sm-warn-soft, rgba(230, 162, 60, 0.12)); color: var(--sm-warn, #b26a00); }
.retry-badge { background: var(--sm-info-soft); color: var(--sm-accent-2); }
.published-badge { background: var(--sm-accent-soft); color: var(--sm-accent); }
.review-badge { background: var(--sm-info-soft); color: var(--sm-accent-2); }

/* 吸底下载条 */
.download-bar { position: fixed; right: 30rpx; bottom: calc(env(safe-area-inset-bottom) + 30rpx); left: 30rpx; z-index: 50; display: flex; align-items: center; justify-content: space-between; padding: 20rpx 24rpx; border: 1rpx solid var(--sm-border-strong); border-radius: 26rpx; background: var(--sm-surface); box-shadow: 0 12rpx 40rpx rgba(0, 0, 0, .3); }
.download-count { color: var(--sm-text-2); font-size: 20rpx; font-weight: 600; }
.download-btn { display: flex; align-items: center; gap: 10rpx; padding: 16rpx 30rpx; border-radius: 34rpx; background: var(--sm-accent); color: var(--sm-accent-ink); font-size: 21rpx; font-weight: 700; }
.download-btn.disabled { opacity: .5; }

/* 任务区 */
.tasks-section { margin-top: 40rpx; }
.tasks-heading { display: flex; align-items: center; justify-content: space-between; padding: 0 8rpx; }
.tasks-title-wrap { display: flex; align-items: center; gap: 12rpx; color: var(--sm-text); }
.tasks-title { font-size: 26rpx; font-weight: 800; }
.refresh-button { display: grid; place-items: center; width: 60rpx; height: 60rpx; border: 1rpx solid var(--sm-border); border-radius: 50%; background: var(--sm-surface); color: var(--sm-text-2); }
.status-filter-row { display: flex; flex-wrap: wrap; gap: 12rpx; margin-top: 18rpx; }
.status-chip { padding: 10rpx 24rpx; border: 1rpx solid var(--sm-border); border-radius: 28rpx; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 19rpx; font-weight: 600; }
.status-chip.active { border-color: var(--sm-accent-soft-border); background: var(--sm-accent-soft); color: var(--sm-accent); }

/* 任务卡片 */
.task-list { display: flex; flex-direction: column; gap: 16rpx; margin-top: 20rpx; }
.task-card { display: flex; gap: 18rpx; padding: 20rpx; border: 1rpx solid var(--sm-border); border-radius: 22rpx; background: var(--sm-surface); }
.task-thumb { flex: none; width: 88rpx; height: 88rpx; border-radius: 16rpx; overflow: hidden; background: var(--sm-surface-3); }
.task-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 6rpx; }
.task-title { overflow: hidden; color: var(--sm-text); font-size: 23rpx; font-weight: 700; text-overflow: ellipsis; white-space: nowrap; }
.task-meta { overflow: hidden; color: var(--sm-text-2); font-size: 17rpx; text-overflow: ellipsis; white-space: nowrap; }
.task-badges { display: flex; flex-wrap: wrap; gap: 8rpx; margin-top: 4rpx; }
.task-error { color: var(--sm-danger); font-size: 16rpx; }
.task-actions { display: flex; flex-direction: column; justify-content: center; gap: 10rpx; }
.action-btn { display: flex; align-items: center; gap: 8rpx; padding: 12rpx 20rpx; border-radius: 26rpx; font-size: 18rpx; font-weight: 700; }
.action-btn.retry { border: 1rpx solid var(--sm-accent-soft-border); background: var(--sm-accent-soft); color: var(--sm-accent); }
.action-btn.retry.disabled { opacity: .5; }
.action-btn.switch { border: 1rpx solid var(--sm-info-soft-border, var(--sm-border)); background: var(--sm-info-soft, var(--sm-surface-2)); color: var(--sm-accent-2); }
.action-btn.switch.disabled { opacity: .5; }
.action-btn.review { border: 1rpx solid var(--sm-border); background: var(--sm-surface-2); color: var(--sm-text-2); }
.heading-title { font-size: 40rpx; }
.heading-subtitle, .result-meta, .task-meta { font-size: 24rpx; }
.search-card, .task-card, .result-row { border-radius: var(--sm-radius-card); padding: 28rpx; }
.download-bar { background: var(--sm-bg-soft); }
.action-btn { min-height: 40px; }
@media (min-width: 960px) { .result-list, .task-list { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 24px; } .download-bar { left: max(24px, calc((100vw - 1040px) / 2)); right: max(24px, calc((100vw - 1040px) / 2)); } }
</style>
