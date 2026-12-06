<script setup lang="ts">
import AdminSearchInput from '@/components/common/AdminSearchInput.vue'
import PlaylistShareButton from '@/components/PlaylistShareButton.vue'
/**
 * 歌单解析导入：支持外部平台分享及本系统分享链接，
 * 解析预览后创建整张歌单并补齐，或仅下载勾选的缺失曲目。
 *
 * 注意：导入请求本身不做音源搜索（后端只做曲库匹配 + 落库，秒级返回），
 * 真正的搜索与下载由后台 worker 分轮推进，因此大歌单也不会卡住页面。
 */
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { Link, Download, MagicStick, Refresh } from '@element-plus/icons-vue'
import {
  importPlaylist,
  parsePlaylistImport,
  PlaylistImportPlatformLabel,
  queuePlaylistDownloads,
  rematchPlaylist,
  type PlaylistImportParseResult,
  type PlaylistRematchResult,
} from '@/services/playlist-import'
import { getPlaylist, getPlaylists } from '@/services/library'
import { describeError } from '@/services/errors'

const router = useRouter()
const form = reactive({ url: '', name: '' })
const parsing = ref(false)
const importing = ref(false)
const preview = ref<PlaylistImportParseResult | null>(null)
const parsedUrl = ref('')
const actionError = ref('')
const selectedIndices = ref(new Set<number>())
function selectTrack(index: number, selected: boolean) {
  if (importing.value || parsing.value || !preview.value?.tracks[index] || preview.value.tracks[index].matched) return
  if (selected) selectedIndices.value.add(index)
  else selectedIndices.value.delete(index)
}
function selectAllTracks(selected: boolean) {
  if (importing.value || parsing.value) return
  selectedIndices.value = new Set(selected ? unmatchedIndices.value : [])
}

/** 最近一次导入结果（用于展示「已加入队列」回执与跳转下载任务）。 */
const queuedResult = ref<{
  type: 'queue' | 'playlist'
  playlistId?: string
  total: number
  matched: number
  pending: number
} | null>(null)

const playlists = ref<{ id: string; name: string; trackCount: number }[]>([])
const rematchPlaylistId = ref('')
const rematching = ref(false)
const rematchResult = ref<PlaylistRematchResult | null>(null)

/** 补齐进度（按 pending 行状态聚合），用于直观展示「还在下载 / 待审核 / 无音源」。 */
interface BackfillProgress {
  total: number
  pending: number
  downloading: number
  needsReview: number
  noSource: number
  failed: number
  rejected: number
  skipped: number
}

/** 单条待补齐曲目的状态语义：关键是区分「还在流水线」与「已下载、只等人工入库」。 */
interface PendingStatusMeta {
  label: string
  type: 'primary' | 'warning' | 'info' | 'danger' | 'success'
  /** 后台是否还需要为它干活（决定是否继续轮询）。 */
  active: boolean
  hint: string
}

const PENDING_STATUS_META: Record<string, PendingStatusMeta> = {
  pending: { label: '排队中', type: 'warning', active: true, hint: '等后台搜索音源' },
  downloading: { label: '下载中', type: 'primary', active: true, hint: '后台正在下载/转码' },
  needs_review: {
    label: '待审核',
    type: 'info',
    active: false,
    hint: '已下载并处理，身份、版本、元数据或发布校验仍需人工确认',
  },
  no_source: {
    label: '无音源',
    type: 'danger',
    active: false,
    hint: '标题+艺人未与任何音源完全一致（常见于艺人别名、Live/重制版后缀、译名不同），未创建下载任务',
  },
  failed: {
    label: '失败',
    type: 'danger',
    active: false,
    hint: '下载、音频校验或导入处理失败；请到音源抓歌页查看关联任务的具体错误与逐源尝试记录',
  },
  rejected: {
    label: '已拒绝',
    type: 'info',
    active: false,
    hint: '音频已下载，但在「导入审核」页被拒绝，不会入库；重新下载也不会改变结果',
  },
  skipped: { label: '未下载', type: 'info', active: false, hint: '尚未加入下载队列，可重新补齐' },
}

const STATUS_FALLBACK: PendingStatusMeta = { label: '未知', type: 'info', active: false, hint: '' }

interface PendingRowView {
  id: string
  title: string
  artists: string
  status: string
  meta: PendingStatusMeta
}

const progressRows = ref<PendingRowView[]>([])
const progressLoaded = ref(false)
const progressLoading = ref(false)
const progressError = ref('')
const publishedCount = ref(0)
const progressFilter = ref<'all' | 'active' | 'needs_review' | 'issue'>('all')

const progress = computed<BackfillProgress>(() => {
  const counts: BackfillProgress = {
    total: progressRows.value.length,
    pending: 0,
    downloading: 0,
    needsReview: 0,
    noSource: 0,
    failed: 0,
    rejected: 0,
    skipped: 0,
  }
  for (const row of progressRows.value) {
    switch (row.status) {
      case 'pending': counts.pending += 1; break
      case 'downloading': counts.downloading += 1; break
      case 'needs_review': counts.needsReview += 1; break
      case 'no_source': counts.noSource += 1; break
      case 'failed': counts.failed += 1; break
      case 'rejected': counts.rejected += 1; break
      case 'skipped': counts.skipped += 1; break
      default: break
    }
  }
  return counts
})

/** 是否还有后台在途任务（决定继续轮询还是收尾）。 */
const hasActiveWork = computed(() => progress.value.pending + progress.value.downloading > 0)

const filteredRows = computed(() => {
  switch (progressFilter.value) {
    case 'active':
      return progressRows.value.filter((row) => row.meta.active)
    case 'needs_review':
      return progressRows.value.filter((row) => row.status === 'needs_review')
    case 'issue':
      return progressRows.value.filter(
        (row) => row.status === 'no_source' || row.status === 'failed' || row.status === 'rejected',
      )
    default:
      return progressRows.value
  }
})

let progressTimer: ReturnType<typeof setInterval> | null = null
let progressRequest = 0

/** 拉取选中歌单的待补齐明细；仍有在途任务时保持轮询，全部收敛后自动停止。 */
async function loadProgress(playlistId = rematchPlaylistId.value) {
  const request = ++progressRequest
  if (!playlistId) {
    progressRows.value = []
    progressLoaded.value = false
    progressLoading.value = false
    progressError.value = ''
    return
  }
  progressLoading.value = true
  progressError.value = ''
  try {
    const { detail } = await getPlaylist(playlistId)
    // 期间切换了歌单：丢弃过期响应。
    if (request !== progressRequest || playlistId !== rematchPlaylistId.value) return
    publishedCount.value = detail.tracks.length
    progressRows.value = (detail.pendingTracks ?? []).map((row) => ({
      id: row.id,
      title: row.title,
      artists: row.artists.join(' / '),
      status: row.status,
      meta: PENDING_STATUS_META[row.status] ?? STATUS_FALLBACK,
    }))
    progressLoaded.value = true
    // 没有排队中/下载中的行了说明本轮已收敛，停掉轮询（待审核的不会自己变化，等人工发布后再刷新）。
    if (!hasActiveWork.value) stopProgressPolling()
  } catch (error) {
    if (request === progressRequest && playlistId === rematchPlaylistId.value) {
      progressError.value = describeError(error, '补齐进度加载失败，请刷新重试')
    }
  } finally {
    if (request === progressRequest) progressLoading.value = false
  }
}

function startProgressPolling() {
  stopProgressPolling()
  progressTimer = setInterval(() => { void loadProgress() }, 5000)
}

function stopProgressPolling() {
  if (progressTimer) {
    clearInterval(progressTimer)
    progressTimer = null
  }
}

const matchedCount = computed(() => preview.value?.tracks.filter((track) => track.matched).length ?? 0)
const unmatchedIndices = computed(() => (preview.value?.tracks ?? [])
  .flatMap((track, index) => track.matched ? [] : [index]))
const unmatchedCount = computed(() => unmatchedIndices.value.length)
const selectedDownloadIndices = computed(() => unmatchedIndices.value.filter((index) => selectedIndices.value.has(index)))
const allTracksSelected = computed(() => unmatchedCount.value > 0 && selectedDownloadIndices.value.length === unmatchedCount.value)
const partiallySelected = computed(() => selectedDownloadIndices.value.length > 0 && !allTracksSelected.value)

/** 预览曲目关键词：本地匹配曲名 / 艺人 / 专辑（不必回源请求）。 */
const previewKeyword = ref('')
const previewTracks = computed(() => {
  const tracks = (preview.value?.tracks ?? []).map((track, sourceIndex) => ({ ...track, sourceIndex }))
  const term = previewKeyword.value.trim().toLowerCase()
  if (!term) return tracks
  return tracks.filter(
    (track) =>
      track.title.toLowerCase().includes(term) ||
      (track.albumTitle ?? '').toLowerCase().includes(term) ||
      track.artists.some((artist) => artist.toLowerCase().includes(term)),
  )
})

function formatDuration(durationMs: number | null): string {
  if (!durationMs || durationMs <= 0) return '-'
  const totalSeconds = Math.round(durationMs / 1000)
  const minutes = Math.floor(totalSeconds / 60)
  const seconds = totalSeconds % 60
  return `${minutes}:${String(seconds).padStart(2, '0')}`
}

async function handleParse() {
  if (parsing.value || importing.value) return
  const url = form.url.trim()
  if (!url) {
    ElMessage.warning('请先粘贴歌单链接')
    return
  }
  parsing.value = true
  preview.value = null
  selectedIndices.value.clear()
  previewKeyword.value = ''
  queuedResult.value = null
  actionError.value = ''
  try {
    preview.value = await parsePlaylistImport(url)
    parsedUrl.value = url
    if (!form.name.trim()) form.name = preview.value.name
    ElMessage.success(`解析成功，共 ${preview.value.total} 首，已匹配曲库 ${matchedCount.value} 首`)
  } catch (error) {
    actionError.value = describeError(error)
    ElMessage.error(actionError.value)
  } finally {
    parsing.value = false
  }
}

/**
 * 创建整张解析歌单；已有曲目直接关联，只有缺失曲目进入后台补齐。
 */
async function handleImport() {
  if (!preview.value || importing.value || parsing.value) return
  importing.value = true
  actionError.value = ''
  try {
    const result = await importPlaylist(parsedUrl.value, form.name.trim() || undefined, true)
    queuedResult.value = { type: 'playlist', ...result }
    ElMessage.success(`歌单已创建：共 ${result.total} 首，已有 ${result.matched} 首，待补齐 ${result.pending} 首`)
    preview.value = null
    form.url = ''
    form.name = ''
    selectedIndices.value.clear()
    rematchPlaylistId.value = result.playlistId
    progressRows.value = []
    progressLoaded.value = false
    startProgressPolling()
    await Promise.all([loadPlaylists(), loadProgress(result.playlistId)])
  } catch (error) {
    actionError.value = describeError(error)
    ElMessage.error(actionError.value)
  } finally {
    importing.value = false
  }
}

/** 仅将未匹配曲库的歌曲加入下载队列，不创建用户歌单。 */
async function handleQueueDownloads() {
  if (!preview.value || importing.value || parsing.value || selectedDownloadIndices.value.length === 0) return
  if (!preview.value.snapshotId) {
    actionError.value = '预览快照不可用，请重新解析歌单后选择下载'
    return
  }
  importing.value = true
  actionError.value = ''
  try {
    const result = await queuePlaylistDownloads(parsedUrl.value, selectedDownloadIndices.value, preview.value.snapshotId)
    queuedResult.value = {
      type: 'queue',
      total: result.total,
      matched: result.matched,
      pending: result.queued,
    }
    ElMessage.success(`已加入下载队列：${result.queued} 首待处理，${result.matched} 首已在曲库中跳过`)
    preview.value = null
    form.url = ''
    form.name = ''
    selectedIndices.value.clear()
  } catch (error) {
    actionError.value = describeError(error)
    ElMessage.error(actionError.value)
  } finally {
    importing.value = false
  }
}

/** 跳转到「音源下载」页查看队列进度。 */
function goDownloadTasks() {
  router.push({ name: 'source-download' })
}

/** 拉取当前用户歌单列表（补齐选择器数据源）。 */
async function loadPlaylists() {
  try {
    const page = await getPlaylists()
    playlists.value = page.items.map((item) => ({ id: item.id, name: item.name, trackCount: item.trackCount }))
  } catch (error) {
    ElMessage.error(describeError(error, '歌单列表加载失败'))
  }
}

/** 重新补齐选中歌单的缺失曲目：逐条重跑匹配（查曲库 → 搜索音源 → 重建下载任务）。 */
async function handleRematch() {
  if (!rematchPlaylistId.value) {
    ElMessage.warning('请先选择要补齐的歌单')
    return
  }
  rematching.value = true
  rematchResult.value = null
  try {
    rematchResult.value = await rematchPlaylist(rematchPlaylistId.value)
    queuedResult.value = null // 补齐结果以最新待补齐行状态为准。
    ElMessage.success('已重新排队，后台补齐中')
    await loadPlaylists()
    startProgressPolling()
    await loadProgress()
  } catch (error) {
    ElMessage.error(describeError(error, '补齐失败'))
  } finally {
    rematching.value = false
  }
}

onMounted(loadPlaylists)
onUnmounted(() => { stopProgressPolling(); progressRequest++ })

/** 跳转到导入审核页，检查评分、身份冲突及发布条件。 */
function goReviewImport() {
  router.push({ name: 'import' })
}

/** 切换歌单时刷新进度面板。 */
function handlePlaylistChange() {
  stopProgressPolling()
  rematchResult.value = null
  progressFilter.value = 'all'
  progressRows.value = []
  progressLoaded.value = false
  if (rematchPlaylistId.value) startProgressPolling()
  void loadProgress()
}
</script>

<template>
  <div class="page">
    <el-card shadow="never">
      <template #header>
        <div class="card-header">
          <span>歌单解析导入</span>
        </div>
      </template>

      <el-alert
        type="info"
        :closable="false"
        class="tip"
        title="支持本系统分享链接、网易云音乐、QQ 音乐、酷我音乐、酷狗音乐、汽水音乐和 YouTube Music。可粘贴歌单链接或整段分享文案；支持的平台短链接会自动展开，汽水还支持公开专辑。YouTube Music 需要服务端具备可访问网络。"
      />

      <div class="url-row">
        <el-input
          v-model="form.url"
          placeholder="粘贴歌单链接或整段分享文案"
          :maxlength="16384"
          clearable
          :disabled="parsing || importing"
          size="large"
          @keyup.enter="handleParse"
        >
          <template #prefix>
            <el-icon><Link /></el-icon>
          </template>
        </el-input>
        <el-button type="primary" size="large" :disabled="importing" :loading="parsing" @click="handleParse">
          <el-icon v-if="!parsing"><Refresh /></el-icon>
          解析
        </el-button>
      </div>
      <el-alert v-if="actionError" type="error" :title="actionError" :closable="false" show-icon class="queue-result" />

      <el-alert
        v-if="queuedResult"
        type="success"
        show-icon
        class="queue-result"
        @close="queuedResult = null"
      >
        <template #title>
          <span v-if="queuedResult.type === 'queue'">
            共 {{ queuedResult.total }} 首，{{ queuedResult.matched }} 首已在曲库中跳过，
            <b>{{ queuedResult.pending }} 首已加入后台下载队列</b>。后台会逐首搜索音源并下载，期间可离开本页。
          </span>
          <span v-else>
            歌单已生成：共 {{ queuedResult.total }} 首，创建时已有 {{ queuedResult.matched }} 首，
            待补齐 {{ queuedResult.pending }} 首。
            <template v-if="queuedResult.pending">缺失曲目已安排后台补齐，发布入库后自动加入歌单；实际状态见下方进度。</template>
            <template v-else>全部歌曲已在曲库，本次无需下载。</template>
          </span>
          <el-button v-if="queuedResult.pending > 0" link type="primary" class="queue-link" @click="goDownloadTasks">
            查看下载任务 →
          </el-button>
        </template>
      </el-alert>
      <div v-if="queuedResult?.type === 'playlist' && queuedResult.playlistId" class="queue-result">
        <PlaylistShareButton :playlist-id="queuedResult.playlistId" />
      </div>
    </el-card>

    <el-card v-if="preview" shadow="never" class="result-card">
      <template #header>
        <div class="card-header">
          <div class="playlist-info">
            <img v-if="preview.coverUrl" :src="preview.coverUrl" class="cover" alt="" />
            <div>
              <div class="playlist-name">
                {{ preview.name }}
                <el-tag size="small" effect="plain">{{ PlaylistImportPlatformLabel[preview.platform] ?? preview.platform }}</el-tag>
              </div>
              <div class="playlist-stats">
                共 {{ preview.total }} 首 · 已匹配曲库 {{ matchedCount }} 首 · 待补齐 {{ unmatchedCount }} 首
              </div>
            </div>
          </div>
          <div class="import-bar">
            <AdminSearchInput
              v-model="previewKeyword"
              placeholder="搜索曲名 / 艺人 / 专辑"
              clearable
              class="preview-search"
            />
            <el-input v-model="form.name" placeholder="导入歌单名称" class="name-input" maxlength="100" :disabled="importing" />
            <el-button
              type="primary"
              :loading="importing"
              :disabled="parsing || importing"
              title="创建整张解析歌单，已有曲目直接关联，只有缺失曲目下载"
              @click="handleImport"
            >
              创建歌单并下载
            </el-button>
            <el-button
              :loading="importing"
              :disabled="selectedDownloadIndices.length === 0 || parsing || importing"
              title="仅下载勾选的缺失曲目，不创建歌单；搜索不会改变已选范围"
              @click="handleQueueDownloads"
            >
              <el-icon v-if="!importing"><Download /></el-icon>
              仅下载
            </el-button>
            <span class="playlist-stats">已选 {{ selectedDownloadIndices.length }} 首</span>
          </div>
        </div>
      </template>

      <div class="tip">
        勾选仅用于「仅下载」，创建歌单会处理整张歌单。已选 {{ selectedDownloadIndices.length }} 首（含搜索隐藏的选择）。
        搜索仅筛选显示；表头全选覆盖整份解析结果中的待下载歌曲。
        <el-button link :disabled="importing || selectedDownloadIndices.length === 0" @click="selectAllTracks(false)">清空全部选择</el-button>
      </div>
      <el-table :data="previewTracks" row-key="sourceIndex" stripe max-height="560">
        <el-table-column label="选择" width="65">
          <template #header>
            <el-checkbox :model-value="allTracksSelected" :indeterminate="partiallySelected"
              :disabled="importing || unmatchedCount === 0" aria-label="全选或清空整张歌单的待下载曲目"
              @change="(value) => selectAllTracks(!!value)" />
          </template>
          <template #default="{ row }">
            <el-checkbox :model-value="selectedIndices.has(row.sourceIndex)" :disabled="row.matched || importing"
              :aria-label="`选择 ${row.title}`" @change="(value) => selectTrack(row.sourceIndex, !!value)" />
          </template>
        </el-table-column>
        <el-table-column label="#" width="60">
          <template #default="{ row }">{{ row.sourceIndex + 1 }}</template>
        </el-table-column>
        <el-table-column prop="title" label="标题" sortable min-width="220" show-overflow-tooltip />
        <el-table-column prop="artists" label="艺人" sortable min-width="160" show-overflow-tooltip>
          <template #default="{ row }">{{ row.artists.join(' / ') || '-' }}</template>
        </el-table-column>
        <el-table-column prop="albumTitle" label="专辑" sortable min-width="160" show-overflow-tooltip>
          <template #default="{ row }">{{ row.albumTitle || '-' }}</template>
        </el-table-column>
        <el-table-column prop="durationMs" label="时长" sortable width="90">
          <template #default="{ row }">{{ formatDuration(row.durationMs) }}</template>
        </el-table-column>
        <el-table-column prop="matched" label="状态" sortable width="110">
          <template #default="{ row }">
            <el-tag v-if="row.matched" type="success" size="small">已匹配</el-tag>
            <el-tag v-else type="warning" size="small">待下载</el-tag>
          </template>
        </el-table-column>
      </el-table>
    </el-card>

    <el-card shadow="never" class="result-card">
      <template #header>
        <div class="card-header">
          <span>重新补齐缺失曲目</span>
        </div>
      </template>

      <el-alert
        type="info"
        :closable="false"
        class="tip"
        title="歌单里出现「待补齐 / 无音源」曲目，或下载任务丢失时使用：会逐条重跑匹配（先查曲库，命中直接转正），未命中的重新排入后台补齐队列。点击后立即返回，补齐在后台继续，无需停留在本页。"
      />

      <div class="rematch-row">
        <el-select
          v-model="rematchPlaylistId"
          placeholder="选择要补齐的歌单"
          filterable
          class="rematch-select"
          @change="handlePlaylistChange"
        >
          <el-option v-for="item in playlists" :key="item.id" :label="item.name" :value="item.id">
            <span>{{ item.name }}</span>
            <span class="option-count">{{ item.trackCount }} 首</span>
          </el-option>
        </el-select>
        <el-button type="primary" :loading="rematching" @click="handleRematch">
          <el-icon v-if="!rematching"><MagicStick /></el-icon>
          重新补齐
        </el-button>
      </div>
      <div v-if="rematchPlaylistId" class="progress-row">
        <el-button link type="primary" :loading="progressLoading" @click="loadProgress()">刷新进度</el-button>
        <span v-if="progressLoaded" class="progress-label">已入库 {{ publishedCount }} 首 · 待补齐 {{ progress.total }} 首</span>
      </div>
      <el-alert v-if="progressError" :title="progressError" type="warning" :closable="false" show-icon class="queue-result" />

      <div v-if="progressLoaded" class="progress-row">
        <span class="progress-label">补齐进度：</span>
        <el-tag v-if="progress.total === 0" type="success" effect="plain">全部已入库</el-tag>
        <el-tag v-if="progress.downloading" type="primary" effect="plain">下载中 {{ progress.downloading }}</el-tag>
        <el-tag v-if="progress.pending" type="warning" effect="plain">排队中 {{ progress.pending }}</el-tag>
        <el-tag v-if="progress.needsReview" type="info" effect="plain">待审核 {{ progress.needsReview }}</el-tag>
        <el-tag v-if="progress.noSource" type="danger" effect="plain">无音源 {{ progress.noSource }}</el-tag>
        <el-tag v-if="progress.failed" type="danger" effect="plain">失败 {{ progress.failed }}</el-tag>
        <el-tag v-if="progress.rejected" type="info" effect="plain">已拒绝 {{ progress.rejected }}</el-tag>
        <el-tag v-if="progress.skipped" effect="plain">未下载 {{ progress.skipped }}</el-tag>
        <el-button v-if="progress.needsReview" link type="primary" @click="goReviewImport">
          去发布待审核曲目 →
        </el-button>
      </div>

      <div v-if="progressLoaded && progress.needsReview" class="progress-note">
        <b>{{ progress.needsReview }} 首曲目需要审核</b>。请核对身份、版本、元数据及发布校验结果。
        请到「导入审核」页核对歌曲版本和元数据；发布成功后会自动回填歌单。
      </div>

      <template v-if="progressLoaded && progressRows.length">
        <div class="progress-toolbar">
          <el-radio-group v-model="progressFilter" size="small">
            <el-radio-button value="all">待补齐合计 {{ progress.total }}</el-radio-button>
            <el-radio-button value="active">进行中 {{ progress.pending + progress.downloading }}</el-radio-button>
            <el-radio-button value="needs_review">待审核 {{ progress.needsReview }}</el-radio-button>
            <el-radio-button value="issue">异常 {{ progress.noSource + progress.failed + progress.rejected }}</el-radio-button>
          </el-radio-group>
        </div>

        <el-table :data="filteredRows" size="small" max-height="360" class="progress-table">
          <el-table-column type="index" label="#" width="52" />
          <el-table-column prop="title" label="曲目" sortable min-width="200" show-overflow-tooltip />
          <el-table-column prop="artists" label="艺人" sortable min-width="150" show-overflow-tooltip>
            <template #default="{ row }">{{ row.artists || '-' }}</template>
          </el-table-column>
          <el-table-column prop="meta.label" label="状态" sortable width="110">
            <template #default="{ row }">
              <el-tag :type="row.meta.type" size="small" effect="plain">{{ row.meta.label }}</el-tag>
            </template>
          </el-table-column>
          <el-table-column prop="meta.hint" label="说明" sortable min-width="260" show-overflow-tooltip />
        </el-table>
      </template>

      <el-alert
        v-if="rematchResult"
        type="success"
        :closable="false"
        show-icon
        class="rematch-result"
        :title="`检查 ${rematchResult.total} 首：转正 ${rematchResult.promoted} 首 · 重新排队 ${rematchResult.retried} 首 · 仍无音源 ${rematchResult.noSource} 首 · 下载中保持 ${rematchResult.unchanged} 首`"
      />
    </el-card>
  </div>
</template>

<style scoped>
.page {
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.card-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  flex-wrap: wrap;
}

.tip {
  margin-bottom: 16px;
}

.queue-result {
  margin-top: 16px;
}

.queue-link {
  margin-left: 8px;
}

.url-row {
  display: flex;
  gap: 12px;
}

.rematch-row {
  display: flex;
  align-items: center;
  gap: 12px;
}

.rematch-select {
  width: 320px;
}

.progress-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 16px;
}

.progress-label {
  font-size: 13px;
  color: var(--el-text-color-secondary);
}

.progress-note {
  margin-top: 10px;
  padding: 10px 12px;
  font-size: 13px;
  line-height: 1.6;
  color: var(--el-text-color-regular);
  background: var(--el-fill-color-light);
  border-radius: 6px;
}

.progress-toolbar {
  margin-top: 14px;
}

.progress-table {
  margin-top: 8px;
}

.option-count {
  float: right;
  margin-left: 16px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}

.rematch-result {
  margin-top: 12px;
}

.playlist-info {
  display: flex;
  align-items: center;
  gap: 12px;
}

.cover {
  width: 48px;
  height: 48px;
  border-radius: 6px;
  object-fit: cover;
}

.playlist-name {
  display: flex;
  align-items: center;
  gap: 8px;
  font-weight: 600;
}

.playlist-stats {
  margin-top: 4px;
  color: var(--el-text-color-secondary);
  font-size: 13px;
}

.import-bar {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
}

.name-input {
  width: 260px;
}

.preview-search {
  width: 240px;
}
</style>
