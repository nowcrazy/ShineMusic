<script setup lang="ts">
import PlayerBottomSpacer from '@/components/PlayerBottomSpacer.vue'
/**
 * 歌单解析导入页：外部平台或本系统分享链接统一交给服务端解析。
 * 创建歌单处理整份预览；复选框仅决定独立下载队列的歌曲。
 */
import { computed, ref } from 'vue'
import { onShow, onUnload } from '@dcloudio/uni-app'
import { useI18n } from 'vue-i18n'
import { Check, Link2, Loader, Minus, Music2 } from 'lucide-vue-next'
import { importPlaylist, parsePlaylistImport, queuePlaylistDownloads, type ApiPlaylistImportParse } from '@/services/playlist-import'
import { ApiError, captureApiContext, isApiContextCurrent, subscribeApiContextChange } from '@/services/http'
import { isAuthenticated, requireLogin, restoreSession, resumeSession, sessionStatus } from '@/services/session'

const { t } = useI18n()

// 页面状态：链接输入 / 新歌单名 / 解析中 / 导入中 / 预览结果
const url = ref('')
const name = ref('')
const parsing = ref(false)
const importing = ref(false)
const queueing = ref(false)
const preview = ref<ApiPlaylistImportParse | null>(null)
const parsedUrl = ref('')
const search = ref('')
const selected = ref(new Set<number>())
const queueMessage = ref('')
const stalePreview = ref(false)
const busy = computed(() => parsing.value || importing.value || queueing.value)
const matchedCount = computed(() => preview.value?.tracks.filter((track) => track.matched).length ?? 0)
const missingIndices = computed(() => preview.value?.tracks.flatMap((track, index) => track.matched ? [] : [index]) ?? [])
const selectedIndices = computed(() => missingIndices.value.filter((index) => selected.value.has(index)))
const selectionState = computed(() => !selectedIndices.value.length ? 'false'
  : selectedIndices.value.length === missingIndices.value.length ? 'true' : 'mixed')
const visibleTracks = computed(() => {
  const query = search.value.trim().toLocaleLowerCase()
  return (preview.value?.tracks ?? []).map((track, index) => ({ track, index }))
    .filter(({ track }) => !query || `${track.title} ${track.artists.join(' ')} ${track.albumTitle ?? ''}`.toLocaleLowerCase().includes(query))
})
// 服务端先判断平台；这里只为已确认的系统分享提供只读预览入口。
const sharedToken = computed(() => preview.value?.platform === 'shinemusic'
  ? parsedUrl.value.match(/\/share\/playlist\/([A-Za-z0-9_-]+)/)?.[1] ?? '' : '')
let alive = true
const stopContextSubscription = subscribeApiContextChange(() => {
  preview.value = null
  parsedUrl.value = ''
  selected.value = new Set()
  name.value = ''
  search.value = ''
  queueMessage.value = ''
  stalePreview.value = false
  parsing.value = importing.value = queueing.value = false
})
onShow(() => {
  if (sessionStatus.value === 'unknown') void restoreSession()
  if (sessionStatus.value === 'unavailable') void resumeSession()
})
onUnload(() => { alive = false; stopContextSubscription() })

function toggleAll() {
  if (busy.value || !isAuthenticated.value) return
  selected.value = selectionState.value === 'true' ? new Set() : new Set(missingIndices.value)
}

function toggleTrack(index: number) {
  if (busy.value || !isAuthenticated.value || preview.value?.tracks[index]?.matched) return
  const next = new Set(selected.value)
  if (next.has(index)) next.delete(index)
  else next.add(index)
  selected.value = next
}

async function handleParse() {
  if (busy.value || !requireLogin()) return
  const link = url.value.trim()
  if (!link) {
    uni.showToast({ title: t('importPage.urlRequired'), icon: 'none' })
    return
  }
  const context = captureApiContext()
  parsing.value = true
  preview.value = null
  parsedUrl.value = ''
  selected.value = new Set()
  queueMessage.value = ''
  search.value = ''
  stalePreview.value = false
  try {
    const result = await parsePlaylistImport(link)
    if (!alive || !isApiContextCurrent(context)) return
    preview.value = result
    parsedUrl.value = link
    selected.value = new Set(missingIndices.value)
    if (!name.value.trim()) name.value = result.name
  } catch (error) {
    if (alive && isApiContextCurrent(context)) uni.showToast({ title: error instanceof Error ? error.message : t('importPage.parseFailed'), icon: 'none' })
  } finally {
    if (alive && isApiContextCurrent(context)) parsing.value = false
  }
}

/** 创建歌单始终处理已解析链接的整张歌单，不传任何选择或搜索条件。 */
async function handleImport() {
  if (!preview.value || !parsedUrl.value || busy.value || !requireLogin()) return
  const context = captureApiContext()
  importing.value = true
  try {
    const result = await importPlaylist(parsedUrl.value, name.value.trim() || undefined, true)
    if (!alive || !isApiContextCurrent(context)) return
    uni.showToast({ title: t('importPage.success', { matched: result.matched, pending: result.pending }), icon: 'none', duration: 2500 })
    setTimeout(() => {
      if (alive && isApiContextCurrent(context)) uni.redirectTo({ url: `/pages/playlist/detail?id=${encodeURIComponent(result.playlistId)}` })
    }, 600)
  } catch (error) {
    if (alive && isApiContextCurrent(context)) uni.showToast({ title: error instanceof Error ? error.message : t('importPage.importFailed'), icon: 'none' })
  } finally {
    if (alive && isApiContextCurrent(context)) importing.value = false
  }
}

async function handleQueue() {
  if (!preview.value?.snapshotId || !selectedIndices.value.length || busy.value || stalePreview.value || !requireLogin()) return
  const context = captureApiContext()
  queueing.value = true
  queueMessage.value = ''
  try {
    const result = await queuePlaylistDownloads(parsedUrl.value, [...selectedIndices.value], preview.value.snapshotId)
    if (!alive || !isApiContextCurrent(context)) return
    queueMessage.value = t('importPage.queueSuccess', { queued: result.queued, matched: result.matched })
    selected.value = new Set()
  } catch (error) {
    if (!alive || !isApiContextCurrent(context)) return
    if (error instanceof ApiError && (error.status === 400 || error.status === 409 || /snapshot|selection.*changed/i.test(error.code))) stalePreview.value = true
    queueMessage.value = stalePreview.value ? t('importPage.snapshotRequired')
      : error instanceof Error ? error.message : t('importPage.queueFailed')
  } finally {
    if (alive && isApiContextCurrent(context)) queueing.value = false
  }
}

function openSharedPreview() {
  if (sharedToken.value) uni.navigateTo({ url: `/pages/playlist/detail?shareToken=${encodeURIComponent(sharedToken.value)}` })
}
</script>

<template>
  <scroll-view class="import-page" scroll-y :show-scrollbar="false">
    <view class="page-head">
      <text class="page-title">{{ t('importPage.title') }}</text>
      <text class="page-sub">{{ t('importPage.subtitle') }}</text>
      <text class="page-sub">{{ t('importPage.internalLinksHint') }}</text>
    </view>

    <view v-if="!isAuthenticated" class="session-notice">
      <text>{{ sessionStatus === 'anonymous' ? t('playlistShare.loginRequired') : t('services.sessionUnavailable') }}</text>
      <button v-if="sessionStatus === 'anonymous'" class="secondary-button" @tap="requireLogin">{{ t('nav.login') }}</button>
      <button v-else class="secondary-button" @tap="restoreSession">{{ t('app.retry') }}</button>
    </view>

    <!-- 链接输入区 -->
    <view class="url-card">
      <view class="url-input-row">
        <Link2 :size="18" class="url-icon" />
        <input
          v-model="url"
          class="url-input"
          :maxlength="16384"
          :placeholder="t('importPage.urlPlaceholder')"
          :disabled="busy"
          confirm-type="go"
          @confirm="handleParse"
        />
      </view>
      <button class="parse-button" :disabled="busy || !isAuthenticated" :aria-disabled="busy || !isAuthenticated" @tap="handleParse">
        <Loader v-if="parsing" :size="16" class="spin" />
        <text>{{ parsing ? t('importPage.parsing') : t('importPage.parse') }}</text>
      </button>
    </view>

    <!-- 解析预览 -->
    <template v-if="preview">
      <view class="summary-card">
        <image v-if="preview.coverUrl" class="summary-cover" :src="preview.coverUrl" mode="aspectFill" />
        <view v-else class="summary-cover placeholder"><Music2 :size="24" /></view>
        <view class="summary-copy">
          <text class="summary-name">{{ preview.name }}</text>
          <text class="summary-meta">{{ t('importPage.summary', { total: preview.total, matched: matchedCount, pending: preview.total - matchedCount }) }}</text>
        </view>
      </view>

      <button v-if="sharedToken" class="secondary-button shared-preview" @tap="openSharedPreview">{{ t('playlistShare.openPreview') }}</button>
      <view class="name-row">
        <input v-model="name" class="name-input" :disabled="busy" :placeholder="t('importPage.namePlaceholder')" maxlength="100" />
        <button class="import-button" :disabled="busy || !isAuthenticated" :aria-disabled="busy || !isAuthenticated" @tap="handleImport">
          <Loader v-if="importing" :size="16" class="spin" />
          <text>{{ importing ? t('importPage.importing') : t('importPage.import') }}</text>
        </button>
      </view>
      <text class="selection-hint">{{ t('importPage.selectionHint') }}</text>
      <view class="download-actions">
        <button class="secondary-button download-only" :disabled="busy || !isAuthenticated || !selectedIndices.length || !preview.snapshotId || stalePreview" :aria-disabled="busy || !isAuthenticated || !selectedIndices.length || !preview.snapshotId || stalePreview" @tap="handleQueue">
          <Loader v-if="queueing" :size="16" class="spin" />
          {{ queueing ? t('importPage.queueing') : t('importPage.downloadOnly') }}
        </button>
        <text class="selected-count">{{ t('importPage.selectedCount', { count: selectedIndices.length }) }}</text>
      </view>
      <text v-if="!preview.snapshotId || stalePreview" class="selection-hint">{{ t('importPage.snapshotRequired') }}</text>
      <text v-if="queueMessage" class="queue-message" role="status">{{ queueMessage }}</text>
      <input v-model="search" class="search-input" :placeholder="t('importPage.searchPlaceholder')" />
      <view class="selection-header">
        <view class="selection-checkbox" role="checkbox" :aria-label="t('importPage.selectAll')" :aria-checked="selectionState" :aria-disabled="busy || !missingIndices.length" :tabindex="busy || !missingIndices.length ? -1 : 0" @tap="toggleAll" @keydown.space.prevent="toggleAll" @keydown.enter.prevent="toggleAll">
          <Check v-if="selectionState === 'true'" :size="17" />
          <Minus v-else-if="selectionState === 'mixed'" :size="17" />
        </view>
        <text>{{ t('importPage.selectAll') }}</text>
      </view>
      <view class="track-list">
        <view v-for="{ track, index } in visibleTracks" :key="index" class="track-row">
          <view class="selection-checkbox" role="checkbox" :aria-label="t('importPage.selectTrack', { title: track.title })" :aria-checked="selected.has(index) ? 'true' : 'false'" :aria-disabled="track.matched || busy" :tabindex="track.matched || busy ? -1 : 0" @tap="toggleTrack(index)" @keydown.space.prevent="toggleTrack(index)" @keydown.enter.prevent="toggleTrack(index)">
            <Check v-if="selected.has(index)" :size="17" />
          </view>
          <text class="track-index">{{ index + 1 }}</text>
          <view class="track-copy">
            <text class="track-title">{{ track.title }}</text>
            <text class="track-artist">{{ track.artists.join(' / ') || '-' }}</text>
          </view>
          <view class="track-status" :class="track.matched ? 'matched' : 'pending'">
            <Check v-if="track.matched" :size="13" />
            <text>{{ track.matched ? t('importPage.matched') : t('importPage.willDownload') }}</text>
          </view>
        </view>
      </view>
      <text v-if="!visibleTracks.length" class="selection-hint">{{ t('importPage.noResults') }}</text>
    </template>

    <PlayerBottomSpacer style="--player-spacer-height: 120rpx" />
  </scroll-view>
</template>

<style lang="scss" scoped>
/* 歌单解析导入（沿用方向 B 设计令牌） */
.import-page { height: 100vh; padding: 32rpx 40rpx 0; box-sizing: border-box; background: var(--sm-page-bg); }
.page-head { display: flex; flex-direction: column; gap: 10rpx; padding: 12rpx 0 24rpx; }
.page-title { color: var(--sm-text); font-size: 36rpx; font-weight: 800; }
.page-sub { color: var(--sm-text-2); font-size: 19rpx; line-height: 1.6; }
.url-card { padding: 28rpx; border: 1rpx solid var(--sm-border); border-radius: 24rpx; background: var(--sm-surface-3); }
.url-input-row { display: flex; align-items: center; gap: 14rpx; }
.url-icon { flex: none; color: var(--sm-text-3); }
.url-input { flex: 1; min-width: 0; color: var(--sm-text); font-size: 22rpx; }
.parse-button { display: flex; align-items: center; justify-content: center; gap: 8rpx; margin-top: 22rpx; padding: 18rpx 0; border-radius: 44rpx; background: var(--sm-accent); color: var(--sm-accent-ink); font-size: 22rpx; font-weight: 800; box-shadow: 0 10rpx 30rpx var(--sm-accent-glow); }
.parse-button.disabled { opacity: 0.6; }
.summary-card { display: flex; align-items: center; gap: 18rpx; margin-top: 32rpx; }
.summary-cover { width: 96rpx; height: 96rpx; border-radius: 16rpx; }
.summary-cover.placeholder { display: grid; place-items: center; background: var(--sm-cover-bg); color: var(--sm-cover-ink); }
.summary-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 8rpx; }
.summary-name { overflow: hidden; color: var(--sm-text); font-size: 24rpx; font-weight: 700; text-overflow: ellipsis; white-space: nowrap; }
.summary-meta { color: var(--sm-text-2); font-size: 18rpx; }
.name-row { display: flex; align-items: center; gap: 16rpx; margin-top: 24rpx; }
.name-input { flex: 1; min-width: 0; padding: 16rpx 22rpx; border: 1rpx solid var(--sm-border); border-radius: 16rpx; background: var(--sm-surface-3); color: var(--sm-text); font-size: 21rpx; }
.import-button { display: flex; flex: none; align-items: center; gap: 8rpx; padding: 16rpx 30rpx; border-radius: 40rpx; background: var(--sm-accent); color: var(--sm-accent-ink); font-size: 20rpx; font-weight: 800; }
.import-button.disabled { opacity: 0.6; }
.track-list { margin-top: 28rpx; }
.track-row { display: flex; align-items: center; gap: 18rpx; padding: 18rpx 0; border-bottom: 1rpx solid var(--sm-border); }
.track-index { flex: none; width: 44rpx; color: var(--sm-text-3); font-size: 18rpx; text-align: center; }
.track-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 6rpx; }
.track-title { overflow: hidden; color: var(--sm-text); font-size: 21rpx; font-weight: 600; text-overflow: ellipsis; white-space: nowrap; }
.track-artist { overflow: hidden; color: var(--sm-text-2); font-size: 17rpx; text-overflow: ellipsis; white-space: nowrap; }
.track-status { display: flex; flex: none; align-items: center; gap: 6rpx; font-size: 16rpx; }
.track-status.matched { color: var(--sm-accent); }
.track-status.pending { color: var(--sm-text-3); }
.spin { animation: sm-spin 1s linear infinite; }
@keyframes sm-spin { to { transform: rotate(360deg); } }
.url-card { padding: 40rpx; background: var(--sm-surface); border-radius: var(--sm-radius-card); }
.url-input { min-height: 48px; font-size: 16px; }
.page-sub, .track-artist { font-size: 24rpx; }
.track-row { padding: 24rpx; margin-top: 16rpx; border: 1px solid var(--sm-border); border-radius: var(--sm-radius-field); background: var(--sm-surface); }
.name-row { flex-wrap: wrap; }
@media (min-width: 960px) { .import-page { max-width: 880px; margin: auto; } }
.session-notice, .selection-header, .download-actions { display: flex; align-items: center; gap: 16rpx; margin-top: 24rpx; flex-wrap: wrap; color: var(--sm-text-2); font-size: 24rpx; }
.selection-hint, .queue-message { display: block; margin-top: 20rpx; color: var(--sm-text-2); font-size: 24rpx; line-height: 1.6; }
.queue-message { color: var(--sm-accent); }
.secondary-button { display: flex; align-items: center; gap: 8rpx; margin: 0; padding: 18rpx 26rpx; border: 1rpx solid var(--sm-border); border-radius: 40rpx; background: var(--sm-surface); color: var(--sm-text); font-size: 24rpx; }
.shared-preview { margin-top: 24rpx; }
.search-input { display: block; width: 100%; height: 48px; min-height: 48px; box-sizing: border-box; margin-top: 24rpx; padding: 0 20rpx; border: 1rpx solid var(--sm-border); border-radius: 16rpx; color: var(--sm-text); font-size: 24rpx; }
.selection-checkbox { display: flex; align-items: center; justify-content: center; flex: none; width: 40rpx; height: 40rpx; border: 2rpx solid var(--sm-border-strong); border-radius: 8rpx; color: var(--sm-accent); cursor: pointer; }
.selection-checkbox[aria-checked='true'], .selection-checkbox[aria-checked='mixed'] { border-color: var(--sm-accent); background: var(--sm-surface-2); }
.selection-checkbox[aria-disabled='true'] { opacity: .4; cursor: default; }
.selection-checkbox:focus-visible { outline: 2px solid var(--sm-accent); outline-offset: 3px; }
button[disabled] { opacity: .5; }
button::after { border: 0; }
.track-list { margin-top: 12rpx; }
.track-row { gap: 12rpx; padding: 20rpx 12rpx; }
.name-input { min-width: 200rpx; }
.parse-button { margin-bottom: 0; }
</style>
