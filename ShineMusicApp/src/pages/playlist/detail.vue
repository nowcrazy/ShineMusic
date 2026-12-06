<script setup lang="ts">
import PlayerBottomSpacer from '@/components/PlayerBottomSpacer.vue'
import PageState from '@/components/PageState.vue'
import PlayAllButton from '@/components/PlayAllButton.vue'
/**
 * 歌单详情页：展示歌单信息与曲目，支持播放全部、添加曲目、重命名、删除歌单、移除单曲。
 * 进入参数：id 为本人歌单；shareToken 为共享只读预览（保存副本复用整单导入）。
 * 共享模式仅调用 playlist-shares 读取端点，不提供原歌单管理操作。
 */
import { computed, ref, watch } from 'vue'
import { onHide, onLoad, onShow, onUnload } from '@dcloudio/uni-app'
import { useI18n } from 'vue-i18n'
import { ListMusic, Loader, Pencil, Plus, Share2, Trash2, X } from 'lucide-vue-next'
import TrackRow from '@/components/TrackRow.vue'
import PlayerBar from '@/components/PlayerBar.vue'
import CoverArt from '@/components/CoverArt.vue'
import {
  deletePlaylist,
  getPlaylist,
  removePlaylistPendingTrack,
  removePlaylistTrack,
  renamePlaylist,
} from '@/services/library'
import { playQueue } from '@/services/player'
import { captureApiContext, isApiContextCurrent, resolveUrl, subscribeApiContextChange } from '@/services/http'
import { isAuthenticated, requireLogin, restoreSession, resumeSession, sessionStatus } from '@/services/session'
import { createPlaylistShare, getPlaylistShare, playlistShareUrl } from '@/services/playlist-sharing'
import { importPlaylist, rematchPlaylist } from '@/services/playlist-import'
import type { ApiPlaylistDetail, ApiPlaylistPendingTrack, Track } from '@/types/music'

const { t } = useI18n()

// 页面状态：歌单 ID / 歌单详情 / 曲目列表 / 待补齐曲目 / 加载中 / 加载失败
const playlistId = ref('')
const detail = ref<ApiPlaylistDetail | null>(null)
const tracks = ref<Track[]>([])
const pendings = ref<ApiPlaylistPendingTrack[]>([])
const loading = ref(true)
const loadError = ref(false)
const managing = ref(false)
const shareToken = ref('')
const shared = computed(() => Boolean(shareToken.value))
const sharing = ref(false)
const savingCopy = ref(false)
const rematching = ref(false)
const actionBusy = computed(() => sharing.value || savingCopy.value || rematching.value)
const pendingCounts = computed(() => {
  const counts = new Map<string, number>()
  for (const pending of pendings.value) counts.set(pending.status, (counts.get(pending.status) ?? 0) + 1)
  return [...counts].map(([status, count]) => ({ status, count }))
})

/** 列表行：正式曲目或待补齐条目（原歌单顺序合并渲染）。 */
type Row = { kind: 'track'; track: Track } | { kind: 'pending'; pending: ApiPlaylistPendingTrack }
const rows = ref<Row[]>([])

// 下载进行中的 pending 轮询定时器（8s）
let pollTimer: ReturnType<typeof setTimeout> | null = null
let refreshAfterPickingTracks = false
let alive = true
let pageActive = false
let loadVersion = 0
const stopContextSubscription = subscribeApiContextChange(() => {
  loadVersion++
  if (pollTimer) clearTimeout(pollTimer)
  pollTimer = null
  detail.value = null
  tracks.value = []
  pendings.value = []
  rows.value = []
  managing.value = false
  sharing.value = savingCopy.value = rematching.value = false
  loading.value = false
  loadError.value = false
})
watch(isAuthenticated, (authenticated) => {
  if (authenticated && pageActive && !loading.value && !detail.value && (playlistId.value || shareToken.value)) void load()
})

/** 按原歌单顺序合并正式曲目与 pending 行：pending.sortOrder 命中的槽位渲染 pending，否则顺序取下一首正式曲目。 */
function buildRows() {
  const pendingBySlot = new Map(pendings.value.map((pending) => [pending.sortOrder, pending]))
  const total = pendings.value.reduce((size, pending) => Math.max(size, pending.sortOrder + 1), tracks.value.length + pendings.value.length)
  const merged: Row[] = []
  let cursor = 0
  for (let slot = 0; slot < total; slot++) {
    const pending = pendingBySlot.get(slot)
    if (pending) merged.push({ kind: 'pending', pending })
    else if (cursor < tracks.value.length) merged.push({ kind: 'track', track: tracks.value[cursor++] })
  }
  // 兜底：槽位耗尽后仍有剩余正式曲目（pending 被删除等场景），追加到尾部。
  while (cursor < tracks.value.length) merged.push({ kind: 'track', track: tracks.value[cursor++] })
  rows.value = merged
}

/** 存在下载中/等待下载的 pending 时 8s 轮询刷新（发布完成后自动转正为可播放）。 */
function schedulePoll() {
  if (pollTimer) {
    clearTimeout(pollTimer)
    pollTimer = null
  }
  if (pageActive && isAuthenticated.value && pendings.value.some((pending) => ['pending', 'queued', 'downloading', 'processing', 'importing', 'pending_publication'].includes(pending.status))) {
    pollTimer = setTimeout(() => void load(false), 8000)
  }
}

onHide(() => {
  pageActive = false
  if (pollTimer) clearTimeout(pollTimer)
  pollTimer = null
})
onUnload(() => {
  alive = false
  loadVersion++
  if (pollTimer) clearTimeout(pollTimer)
  stopContextSubscription()
})

/**
 * 解析 onLoad query：必须携带本人歌单 id 或只读分享 token。
 * @param options query，含 id 或 shareToken
 */
onLoad((options) => {
  playlistId.value = options?.id ?? ''
  shareToken.value = options?.shareToken ?? ''
  if (!playlistId.value && !shareToken.value) {
    loadError.value = true
    loading.value = false
    return
  }
  void load()
})

// 从添加曲目页返回时同步曲目和默认封面，首次进入仍由 onLoad 加载。
onShow(() => {
  pageActive = true
  if (refreshAfterPickingTracks || (!detail.value && !loading.value)) {
    refreshAfterPickingTracks = false
    void load()
  } else if (shared.value && detail.value) void load(false)
  else schedulePoll()
})

/**
 * 加载歌单详情与曲目，并以歌单名同步导航栏标题
 * @param showLoading 是否展示加载态（轮询刷新时为 false，避免闪烁）
 * 关键副作用：失败置 loadError；无论成败关闭 loading；合并 pending 行并按需排轮询
 */
async function load(showLoading = true) {
  if (!playlistId.value && !shareToken.value) { loading.value = false; loadError.value = true; return }
  if (showLoading) loading.value = true
  loadError.value = false
  if (sessionStatus.value === 'unknown') await restoreSession()
  else if (sessionStatus.value === 'unavailable') await resumeSession()
  if (!alive) return
  if (!isAuthenticated.value) { loading.value = false; return }
  const context = captureApiContext()
  const version = ++loadVersion
  try {
    const result = shared.value ? await getPlaylistShare(shareToken.value) : await getPlaylist(playlistId.value)
    if (!alive || version !== loadVersion || !isApiContextCurrent(context)) return
    detail.value = result.detail
    tracks.value = result.tracks
    pendings.value = result.detail.pendingTracks ? [...result.detail.pendingTracks] : []
    buildRows()
    schedulePoll()
    uni.setNavigationBarTitle({ title: result.detail.name })
  } catch {
    if (alive && version === loadVersion && isApiContextCurrent(context)) {
      loadError.value = true
      detail.value = null
      tracks.value = []
      pendings.value = []
      rows.value = []
    }
  } finally {
    if (alive && version === loadVersion && isApiContextCurrent(context)) loading.value = false
  }
}

/** 播放全部：歌单内曲目整体入队（空歌单不响应） */
function playAll() {
  if (tracks.value.length) playQueue(tracks.value)
}

async function handleShare() {
  if (shared.value || actionBusy.value || !detail.value || !requireLogin()) return
  const context = captureApiContext()
  sharing.value = true
  try {
    const result = await createPlaylistShare(playlistId.value)
    if (!alive || !isApiContextCurrent(context)) return
    await new Promise<void>((resolve, reject) => {
      uni.setClipboardData({ data: result.url, success: () => resolve(), fail: () => reject(new Error(t('playlistShare.shareFailed'))) })
    })
    if (alive && isApiContextCurrent(context)) uni.showToast({ title: t('playlistShare.shareCopied'), icon: 'none' })
  } catch (error) {
    if (alive && isApiContextCurrent(context)) uni.showToast({ title: error instanceof Error ? error.message : t('playlistShare.shareFailed'), icon: 'none' })
  } finally {
    if (alive && isApiContextCurrent(context)) sharing.value = false
  }
}

async function handleSaveCopy() {
  if (!shared.value || actionBusy.value || !detail.value || !requireLogin()) return
  const context = captureApiContext()
  savingCopy.value = true
  try {
    const result = await importPlaylist(playlistShareUrl(`/share/playlist/${shareToken.value}`), detail.value.name, true)
    if (!alive || !isApiContextCurrent(context)) return
    uni.showToast({ title: t('importPage.success', { matched: result.matched, pending: result.pending }), icon: 'none', duration: 2500 })
    uni.navigateTo({ url: `/pages/playlist/detail?id=${encodeURIComponent(result.playlistId)}` })
  } catch (error) {
    if (alive && isApiContextCurrent(context)) uni.showToast({ title: error instanceof Error ? error.message : t('playlistShare.saveFailed'), icon: 'none' })
  } finally {
    if (alive && isApiContextCurrent(context)) savingCopy.value = false
  }
}

async function handleRematch() {
  if (shared.value || actionBusy.value || !pendings.value.length || !requireLogin()) return
  const context = captureApiContext()
  rematching.value = true
  try {
    const result = await rematchPlaylist(playlistId.value)
    if (!alive || !isApiContextCurrent(context)) return
    uni.showToast({ title: t('playlistPage.rematchSuccess', { ...result }), icon: 'none', duration: 3000 })
    await load(false)
  } catch (error) {
    if (alive && isApiContextCurrent(context)) uni.showToast({ title: error instanceof Error ? error.message : t('playlistPage.rematchFailed'), icon: 'none' })
  } finally {
    if (alive && isApiContextCurrent(context)) rematching.value = false
  }
}

/**
 * 重命名歌单：可编辑 Modal 弹窗，校验名称非空后提交并重新加载详情
 */
function handleRename() {
  if (shared.value || !detail.value || !requireLogin()) return
  const context = captureApiContext()
  uni.showModal({
    title: t('playlistPage.renameTitle'),
    editable: true,
    content: detail.value?.name,
    placeholderText: t('playlistPage.namePlaceholder'),
    success: async ({ confirm, content }) => {
      if (!confirm || !alive || !isApiContextCurrent(context)) return
      const name = (content ?? '').trim()
      if (!name) {
        uni.showToast({ title: t('playlistPage.nameRequired'), icon: 'none' })
        return
      }
      try {
        await renamePlaylist(playlistId.value, name)
        uni.showToast({ title: t('playlistPage.saved'), icon: 'none' })
        void load()
      } catch {
        uni.showToast({ title: t('playlistPage.saveFailed'), icon: 'none' })
      }
    },
  })
}

/**
 * 删除歌单：危险操作二次确认（红色确认按钮），成功后延迟返回上一页
 */
function handleDelete() {
  if (shared.value || !detail.value || !requireLogin()) return
  const context = captureApiContext()
  uni.showModal({
    title: t('playlistPage.deleteTitle'),
    content: t('playlistPage.deleteConfirm', { name: detail.value?.name ?? '' }),
    confirmText: t('playlistPage.delete'),
    confirmColor: '#d0553a',
    success: async ({ confirm }) => {
      if (!confirm || !alive || !isApiContextCurrent(context)) return
      try {
        await deletePlaylist(playlistId.value)
        uni.showToast({ title: t('playlistPage.deleted'), icon: 'none' })
        setTimeout(() => uni.navigateBack(), 400)
      } catch {
        uni.showToast({ title: t('playlistPage.deleteFailed'), icon: 'none' })
      }
    },
  })
}

/** 跳转“挑选歌曲”页，并透传当前歌单 id */
function goPickTracks() {
  if (shared.value || !requireLogin()) return
  refreshAfterPickingTracks = true
  uni.navigateTo({ url: `/pages/playlist/pick-track?id=${playlistId.value}` })
}

/**
 * 移除歌单中的单曲
 * @param track 要移除的曲目
 * 关键副作用：接口成功后移除该行，再刷新详情以同步首曲变化后的默认封面
 */
async function handleRemove(track: Track) {
  if (shared.value || !requireLogin()) return
  try {
    await removePlaylistTrack(playlistId.value, track.id)
    tracks.value = tracks.value.filter((item) => item.id !== track.id) // 成功后本地移除
    rows.value = rows.value.filter((row) => row.kind !== 'track' || row.track.id !== track.id)
    await load(false)
  } catch {
    uni.showToast({ title: t('playlistPage.removeFailed'), icon: 'none' })
  }
}

/** 未完成条目展示实际阶段；未知状态保留服务端原值。 */
function pendingStatusText(status: string) {
  switch (status) {
    case 'downloading': return t('playlistPage.pendingDownloading')
    case 'pending':
    case 'queued': return t('playlistPage.pendingWaiting')
    case 'no_source': return t('playlistPage.pendingNoSource')
    case 'missing': return t('playlistPage.pendingMissing')
    case 'needs_review':
    case 'pending_review': return t('playlistPage.pendingNeedsReview')
    case 'processing':
    case 'importing':
    case 'pending_publication': return t('playlistPage.pendingProcessing')
    case 'skipped': return t('playlistPage.pendingSkipped')
    case 'failed': return t('playlistPage.pendingFailed')
    default: return status
  }
}

/**
 * 移除歌单中的一条待补齐（pending）曲目
 * 关键副作用：接口成功后直接本地过滤掉该行（成功即更新，失败保留并 toast）
 */
async function handleRemovePending(pending: ApiPlaylistPendingTrack) {
  if (shared.value || !requireLogin()) return
  try {
    await removePlaylistPendingTrack(playlistId.value, pending.id)
    pendings.value = pendings.value.filter((item) => item.id !== pending.id)
    buildRows()
  } catch {
    uni.showToast({ title: t('playlistPage.removeFailed'), icon: 'none' })
  }
}
</script>

<template>
  <scroll-view class="detail-page" scroll-y :show-scrollbar="false">
    <!-- 加载中 / 失败或不存在 的状态提示 -->
    <PageState v-if="!isAuthenticated" class="state-text" :text="sessionStatus === 'anonymous' ? t('playlistShare.loginRequired') : t('services.sessionUnavailable')">
      <button v-if="sessionStatus === 'anonymous'" class="secondary-action" @tap="requireLogin">{{ t('nav.login') }}</button>
      <button v-else class="secondary-action" @tap="load()">{{ t('app.retry') }}</button>
    </PageState>
    <PageState v-else-if="loading" class="state-text" :text="t('playlistPage.loading')" />
    <PageState v-else-if="loadError || !detail" class="state-text" :text="t('playlistPage.notFound')"><button class="secondary-action" @tap="load()">{{ t('app.retry') }}</button></PageState>
    <template v-else>
      <!-- 歌单头部：封面、名称、简介与操作组（播放/添加/重命名/删除） -->
      <view class="detail-header">
        <view class="playlist-art">
          <CoverArt :src="detail.artworkUrl ? resolveUrl(detail.artworkUrl) : ''" :seed="detail.name" :rounded="8" :icon-size="36" />
        </view>
        <text class="detail-title">{{ detail.name }}</text>
        <text v-if="detail.description" class="detail-sub">{{ detail.description }}</text>
        <text class="detail-meta">{{ t('catalog.trackCount', { count: rows.length }) }}</text>
        <text class="detail-meta playable-count">{{ t('playlistPage.playableCount', { count: tracks.length }) }}</text>
        <text v-if="shared" class="detail-sub shared-notice">{{ t('playlistShare.readOnly') }}</text>
        <view class="header-actions">
          <PlayAllButton v-if="tracks.length" class="play-all" :label="t('playlistPage.playAll')" @play="playAll" />
          <button v-if="!shared" class="secondary-action" @tap="goPickTracks"><Plus :size="18" />{{ t('playlistPage.addTracks') }}</button>
          <button v-if="!shared" class="secondary-action share-button" :disabled="actionBusy" :aria-disabled="actionBusy" @tap="handleShare"><Share2 :size="18" />{{ sharing ? t('playlistShare.sharing') : t('playlistShare.share') }}</button>
          <button v-else class="secondary-action save-copy" :disabled="actionBusy" :aria-disabled="actionBusy" @tap="handleSaveCopy">{{ savingCopy ? t('playlistShare.saving') : t('playlistShare.saveCopy') }}</button>
        </view>
      </view>
      <view v-if="!shared" class="management-bar">
        <button class="secondary-action" :aria-expanded="managing" @tap="managing = !managing">{{ managing ? t('wallpaper.done') : t('app.edit') }}</button>
        <template v-if="managing">
          <button class="secondary-action" @tap="handleRename"><Pencil :size="16" />{{ t('playlistPage.renameTitle') }}</button>
          <button class="secondary-action danger" @tap="handleDelete"><Trash2 :size="16" />{{ t('playlistPage.delete') }}</button>
        </template>
      </view>
      <view v-if="pendings.length" class="pending-summary" role="status">
        <text v-for="item in pendingCounts" :key="item.status">{{ t('playlistPage.pendingCount', { status: pendingStatusText(item.status), count: item.count }) }}</text>
        <button v-if="!shared" class="secondary-action" :disabled="actionBusy" :aria-disabled="actionBusy" @tap="handleRematch">{{ rematching ? t('playlistPage.rematching') : t('playlistPage.rematch') }}</button>
      </view>
      <!-- 曲目列表：正式曲目与 pending 待补齐行按原歌单顺序合并；空歌单展示空态与添加入口 -->
      <view class="detail-list">
        <template v-for="(row, index) in rows" :key="row.kind === 'track' ? row.track.id : row.pending.id">
          <view v-if="row.kind === 'track'" class="removable-row">
            <view class="row-main">
              <TrackRow :track="row.track" :index="index" :queue="tracks" />
            </view>
            <button v-if="managing && !shared" class="remove-button" :aria-label="t('playlistPage.delete')" @tap.stop="handleRemove(row.track)"><X :size="15" /></button>
          </view>
          <!-- pending 行：灰色不可播放，展示下载状态；发布完成后轮询自动转正 -->
          <view v-else class="removable-row">
            <view class="row-main">
              <view class="pending-row">
                <text class="pending-index">{{ index + 1 }}</text>
                <view class="pending-copy">
                  <text class="pending-title">{{ row.pending.title }}</text>
                  <text class="pending-artist">{{ row.pending.artists.join(' / ') || '-' }}</text>
                </view>
                <view class="pending-status">
                  <Loader v-if="row.pending.status === 'downloading'" :size="12" class="spin" />
                  <text>{{ pendingStatusText(row.pending.status) }}</text>
                </view>
              </view>
            </view>
            <button v-if="managing && !shared" class="remove-button" :aria-label="t('playlistPage.delete')" @tap.stop="handleRemovePending(row.pending)"><X :size="15" /></button>
          </view>
        </template>
        <view v-if="!rows.length" class="empty-tip">
          <text>{{ t('playlistPage.empty') }}</text>
          <view v-if="!shared" class="add-button" @tap="goPickTracks"><Plus :size="15" /><text>{{ t('playlistPage.addTracks') }}</text></view>
        </view>
      </view>
      <PlayerBottomSpacer />
    </template>
  </scroll-view>

  <!-- 全局播放条 -->
  <PlayerBar />
</template>

<style lang="scss" scoped>
/* 歌单详情（方向 B · 玻璃质感） */
.detail-page { height: 100vh; padding: 32rpx 40rpx 0; box-sizing: border-box; background: var(--sm-page-bg); }
.detail-header { display: flex; flex-direction: column; align-items: flex-start; padding: 40rpx; background: var(--sm-surface); border: 1px solid var(--sm-border); border-radius: var(--sm-radius-card); }
.playlist-art { display: grid; place-items: center; align-self: center; width: 260rpx; height: 260rpx; border: 1rpx solid var(--sm-border-strong); border-radius: 26rpx; background: var(--sm-cover-bg); color: var(--sm-cover-ink); box-shadow: 0 18rpx 44rpx var(--sm-art-shadow); }
.playlist-image { width: 100%; height: 100%; border-radius: inherit; }
.detail-title { margin-top: 28rpx; color: var(--sm-text); font-size: 38rpx; font-weight: 800; }
.detail-sub { margin-top: 12rpx; color: var(--sm-text-2); font-size: 20rpx; line-height: 1.6; }
.detail-meta { margin-top: 14rpx; color: var(--sm-text-2); font-size: 17rpx; }
.header-actions { display: flex; align-items: center; gap: 16rpx; margin-top: 26rpx; }
.icon-action { display: grid; place-items: center; width: 72rpx; height: 72rpx; border: 1rpx solid var(--sm-border); border-radius: 50%; background: var(--sm-surface-3); color: var(--sm-text-2); -webkit-backdrop-filter: blur(10px); backdrop-filter: blur(10px); }
.icon-action.danger { color: var(--sm-danger); }
.detail-list { margin-top: 20rpx; }
.removable-row { display: flex; align-items: center; gap: 8rpx; }
.row-main { flex: 1; min-width: 0; }
.remove-button { display: grid; flex: none; place-items: center; width: 44rpx; height: 44rpx; border-radius: 50%; background: var(--sm-danger-soft); color: var(--sm-danger); }
/* pending 待补齐行：整体降透明度表示灰色不可播放 */
.pending-row { display: flex; align-items: center; gap: 18rpx; padding: 20rpx 0; opacity: 0.45; }
.pending-index { flex: none; width: 44rpx; color: var(--sm-text-3); font-size: 18rpx; text-align: center; }
.pending-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 6rpx; }
.pending-title { overflow: hidden; color: var(--sm-text); font-size: 21rpx; font-weight: 600; text-overflow: ellipsis; white-space: nowrap; }
.pending-artist { overflow: hidden; color: var(--sm-text-2); font-size: 17rpx; text-overflow: ellipsis; white-space: nowrap; }
.pending-status { display: flex; flex: none; align-items: center; gap: 6rpx; color: var(--sm-text-3); font-size: 16rpx; }
.spin { animation: sm-spin 1s linear infinite; }
@keyframes sm-spin { to { transform: rotate(360deg); } }
.empty-tip { display: flex; flex-direction: column; align-items: center; gap: 22rpx; padding: 70rpx 0; color: var(--sm-text-2); font-size: 19rpx; }
.add-button { display: flex; align-items: center; gap: 8rpx; padding: 14rpx 28rpx; border-radius: 40rpx; background: var(--sm-accent); color: var(--sm-accent-ink); font-size: 18rpx; font-weight: 700; }
.header-actions, .management-bar { display: flex; flex-wrap: wrap; align-items: center; gap: 16rpx; }
.management-bar { justify-content: flex-end; margin-top: 24rpx; }
.secondary-action { display: flex; align-items: center; gap: 10rpx; margin: 0; padding: 12rpx 20rpx; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 24rpx; border-radius: var(--sm-radius-pill); }
.secondary-action.danger { color: var(--sm-danger); }
.remove-button { margin: 0; padding: 0; min-width: 40px; min-height: 40px; }
.pending-row { opacity: .7; }
@media (min-width: 960px) { .detail-header { display: grid; grid-template-columns: 240px minmax(0, 1fr); gap: 16px 40px; padding: 40px; } .playlist-art { grid-row: 1 / 6; width: 240px; height: 240px; } .detail-title { margin: 0; font-size: 36px; } .header-actions { flex-wrap: wrap; margin-top: 8px; } }
.detail-page { padding: 28px 24px 0; max-width: 940px; margin: auto; }
.detail-header { display: grid; grid-template-columns: 112px minmax(0,1fr); gap: 8px 20px; padding: 0; border: 0; background: transparent; }
.playlist-art { grid-row: 1 / 4; width: 112px; height: 112px; border: 0; box-shadow: none; border-radius: 8px; }
.detail-title { margin: 0; font-size: 24px; line-height: 1.3; overflow-wrap: anywhere; }
.detail-sub, .detail-meta { margin: 0; font-size: 12px; }
.header-actions { grid-column: 1 / -1; margin-top: 16px; gap: 12px; }
.play-all, .secondary-action { margin: 0; font-size: 12px; line-height: 1.5; padding: 10px 16px; box-shadow: none; }
button::after { border: 0; }
.management-bar { margin-top: 24px; }
@media(min-width:800px) { .detail-page { padding: 32px 32px 0; } .detail-header { grid-template-columns: 180px minmax(0,1fr); } .playlist-art { width: 180px; height: 180px; } .detail-title { font-size: 32px; } }
.pending-summary { display: flex; align-items: center; gap: 16rpx; flex-wrap: wrap; margin-top: 24rpx; color: var(--sm-text-2); font-size: 24rpx; }
.shared-notice, .playable-count { grid-column: 1 / -1; }
button[disabled] { opacity: .5; }
</style>
