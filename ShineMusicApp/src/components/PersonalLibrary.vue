<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronRight, Download, Library, Trash2, Upload } from 'lucide-vue-next'
import CoverArt from './CoverArt.vue'
import { useCapabilities } from '@/services/capabilities'
import { resolveUrl } from '@/services/http'
import { downloadMyOriginalAudio } from '@/services/original-audio'
import { playTrack } from '@/services/player'
import { currentUser, isAuthenticated, requireLogin } from '@/services/session'
import { loadMyLibrary, myLibraryItems, myLibraryLoading, removeFromLibrary } from '@/services/user-library'
import { formatTime } from '@/utils/format'
import type { ApiUserLibraryItem, Track } from '@/types/music'

const { t } = useI18n()
const capabilities = useCapabilities()
const canUpload = computed(() => capabilities.capabilities.userUploads)
const error = ref(false)
const removingId = ref<string | null>(null)
const downloadingId = ref<string | null>(null)

/** Parent calls this after returning from upload/review pages; initial mount loads once. */
async function refresh() {
  if (!isAuthenticated.value || myLibraryLoading.value) return
  const userId = currentUser.value?.id
  error.value = false
  try { await loadMyLibrary(true) }
  catch { if (userId === currentUser.value?.id) error.value = true }
}
defineExpose({ refresh })
onMounted(() => void refresh())
watch(() => currentUser.value?.id, () => {
  error.value = false
  if (isAuthenticated.value) void refresh()
})

const queue = computed<Track[]>(() => myLibraryItems.value.map(item => ({
  id: item.trackId,
  title: item.title,
  artist: item.artists.join(', ') || t('homePage.unknownArtist'),
  album: item.albumTitle ?? '',
  albumId: null,
  cover: item.artworkUrl ? resolveUrl(item.artworkUrl) : '',
  duration: Math.round((item.durationMs ?? 0) / 1000),
  audioUrl: resolveUrl(`/api/v1/tracks/${item.trackId}/stream`),
  genres: [],
})))
function play(index: number) {
  if (queue.value[index]) playTrack(queue.value[index], queue.value)
}
function navigate(url: string) { if (requireLogin()) uni.navigateTo({ url }) }
function goLogin() { uni.navigateTo({ url: '/pages/auth/login' }) }

async function download(item: ApiUserLibraryItem) {
  if (item.isPublic || downloadingId.value || !requireLogin()) return
  downloadingId.value = item.trackId
  try {
    await downloadMyOriginalAudio(item.trackId, item.title)
    let message = 'homePage.originalDownloadStarted'
    // #ifdef APP-PLUS
    message = 'homePage.originalDownloadSaved'
    // #endif
    uni.showToast({ title: t(message), icon: 'none' })
  } catch (cause) {
    if ((cause as { code?: string })?.code !== 'original_download_cancelled') {
      uni.showToast({ title: cause instanceof Error ? cause.message : t('homePage.originalDownloadFailed'), icon: 'none' })
    }
  } finally { downloadingId.value = null }
}
function remove(item: ApiUserLibraryItem) {
  if (removingId.value || !requireLogin()) return
  const userId = currentUser.value?.id
  uni.showModal({
    title: t('homePage.removeFromLibrary'),
    content: t(item.isPublic ? 'homePage.removeFromLibraryConfirm' : 'libraryPage.recycleConfirm', { title: item.title }),
    confirmText: t('homePage.remove'),
    success: async ({ confirm }) => {
      if (!confirm || removingId.value || !isAuthenticated.value || userId !== currentUser.value?.id) return
      removingId.value = item.trackId
      try {
        await removeFromLibrary(item.trackId)
        uni.showToast({ title: t('homePage.removed'), icon: 'none' })
      } catch { uni.showToast({ title: t('homePage.operationFailed'), icon: 'none' }) }
      finally { removingId.value = null }
    },
  })
}
</script>

<template>
  <view class="personal-library">
    <view v-if="!isAuthenticated" class="personal-state">
      <Library :size="27" />
      <text class="state-title">{{ t('homePage.libraryLoginTitle') }}</text>
      <text class="state-copy">{{ t('homePage.libraryLoginCopy') }}</text>
      <button class="primary-action" @tap="goLogin">{{ t('homePage.loginOrRegister') }}</button>
    </view>
    <template v-else>
      <view class="personal-tools">
        <text class="personal-count">{{ t('homePage.trackCount', { count: myLibraryItems.length }) }}</text>
        <button v-if="canUpload" class="upload-action" @tap="navigate('/pages/library/upload')"><Upload :size="17" /><text>{{ t('homePage.upload') }}</text></button>
      </view>
      <view class="workflow-links">
        <button v-if="capabilities.capabilities.userCollections" @tap="navigate('/pages/playlist/import')"><Download :size="15" /><text>{{ t('homePage.import') }}</text></button>
        <button @tap="navigate('/pages/library/upload?section=reviews')"><text>{{ t('libraryPage.reviewTab') }}</text><ChevronRight :size="15" /></button>
        <button @tap="navigate('/pages/library/upload?section=recycle')"><text>{{ t('libraryPage.recycleTab') }}</text><ChevronRight :size="15" /></button>
      </view>
      <view v-if="myLibraryLoading && !myLibraryItems.length" class="personal-state" role="status">{{ t('homePage.loading') }}</view>
      <button v-else-if="error" class="retry-action" @tap="refresh">{{ t('app.error') }} · {{ t('app.retry') }}</button>
      <view v-else-if="!myLibraryItems.length" class="personal-state">
        <Library :size="27" />
        <text class="state-title">{{ t('homePage.libraryEmptyTitle') }}</text>
        <text class="state-copy">{{ t('homePage.libraryEmptyCopy') }}</text>
        <button v-if="canUpload" class="primary-action" @tap="navigate('/pages/library/upload')">{{ t('nav.libraryUpload') }}</button>
      </view>
      <view v-for="(item, index) in myLibraryItems" :key="item.trackId" class="personal-row" :class="{ removing: removingId === item.trackId }">
        <button class="track-main" :aria-label="t('homePage.play') + ' ' + item.title" @tap="play(index)">
          <view class="track-cover"><CoverArt :size="96" :src="queue[index]?.cover" :seed="item.title" :rounded="7" :icon-size="18" /></view>
          <view class="track-copy"><text class="track-title">{{ item.title }}</text><text class="track-artist">{{ item.artists.join(', ') || t('homePage.unknownArtist') }}</text><text class="track-visibility">{{ t(item.isPublic ? 'homePage.publicBadge' : 'homePage.privateBadge') }}</text></view>
        </button>
        <text class="track-duration">{{ formatTime(Math.round((item.durationMs ?? 0) / 1000)) }}</text>
        <button v-if="!item.isPublic" class="row-action" :disabled="!!downloadingId" :aria-label="t('homePage.downloadOriginal') + ' ' + item.title" @tap="download(item)"><Download :size="17" /></button>
        <button class="row-action" :disabled="!!removingId" :aria-label="t('homePage.removeFromLibrary') + ' ' + item.title" @tap="remove(item)"><Trash2 :size="17" /></button>
      </view>
    </template>
  </view>
</template>

<style scoped lang="scss">
button { margin: 0; padding: 0; background: transparent; color: inherit; line-height: 1.5; }
button::after { border: 0; }
button:focus-visible { outline: 2px solid var(--sm-accent); outline-offset: 3px; }
.personal-library { color: var(--sm-text); }
.personal-tools { display: flex; justify-content: space-between; align-items: center; gap: 16px; margin-bottom: 18px; }
.personal-count { font-size: 12px; color: var(--sm-text-2); }
.upload-action { display: flex; align-items: center; gap: 7px; color: var(--sm-accent); font-size: 13px; min-height: 40px; }
.workflow-links { display: flex; flex-wrap: wrap; gap: 8px 20px; padding-bottom: 16px; margin-bottom: 10px; border-bottom: 1px solid var(--sm-divider); }
.workflow-links button { display: flex; align-items: center; gap: 5px; font-size: 12px; color: var(--sm-text-2); min-height: 32px; }
.personal-row { display: flex; align-items: center; gap: 3px; padding: 11px 0; }
.personal-row.removing { opacity: .5; }
.track-main { flex: 1; min-width: 0; display: flex; align-items: center; gap: 12px; text-align: left; }
.track-cover { width: 46px; height: 46px; flex: none; }
.track-copy { flex: 1; min-width: 0; }
.track-title { display: block; font-size: 13px; font-weight: 600; overflow-wrap: anywhere; }
.track-artist { display: block; font-size: 11px; color: var(--sm-text-2); margin-top: 4px; overflow-wrap: anywhere; }
.track-visibility { display: block; font-size: 10px; color: var(--sm-text-3); margin-top: 3px; }
.track-duration { font-size: 10px; color: var(--sm-text-3); padding: 0 4px; }
.row-action { display: grid; place-items: center; flex: none; width: 34px; min-height: 42px; color: var(--sm-text-3); }
.row-action:disabled { opacity: .4; }
.personal-state { display: flex; flex-direction: column; align-items: center; gap: 12px; padding: 40px 12px; color: var(--sm-text-2); text-align: center; font-size: 13px; }
.state-title { font-size: 16px; color: var(--sm-text); }
.state-copy { font-size: 12px; line-height: 1.7; }
.primary-action { background: var(--sm-accent); color: var(--sm-accent-ink); border-radius: 24px; padding: 10px 20px; font-size: 13px; }
.retry-action { font-size: 13px; color: var(--sm-accent); padding: 20px 0; }
@media(max-width:360px) { .track-duration { display: none; } .track-main { gap: 9px; } .row-action { width: 32px; } }
</style>
