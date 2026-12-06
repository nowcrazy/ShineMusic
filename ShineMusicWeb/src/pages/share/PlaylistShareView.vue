<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { CaretRight, Close, Headset, Refresh, VideoPause } from '@element-plus/icons-vue'
import AdminPlaybackControls from '@/components/AdminPlaybackControls.vue'
import PlaylistShareButton from '@/components/PlaylistShareButton.vue'
import type { ApiPlaylistDetail } from '@/types/music'
import { ApiError, resolveUrl } from '@/services/http'
import { describeError } from '@/services/errors'
import { currentUser, isAdmin, logout } from '@/services/session'
import { getPlaylistShare, playlistShareLink } from '@/services/playlist-share'
import { playlistPendingStatus } from '@/services/playlist-pending'
import { importPlaylist, type PlaylistImportResult } from '@/services/playlist-import'
import { isPlaylistTrackPlaying, playPlaylist, playPlaylistTrack } from '@/services/playlist-playback'
import { usePlayer } from '@/services/player'
import { formatTime } from '@/utils/format'

const route = useRoute()
const router = useRouter()
const { state: player, clearPlayer } = usePlayer()
const token = computed(() => typeof route.params.token === 'string' ? route.params.token : '')
const detail = ref<ApiPlaylistDetail | null>(null)
const loading = ref(false)
const refreshing = ref(false)
const loadError = ref('')
const canonicalLink = ref('')
const copyName = ref('')
const saving = ref(false)
const saveError = ref('')
const savedCopy = ref<PlaylistImportResult | null>(null)
const signingOut = ref(false)
let requestId = 0
let saveId = 0
let refreshTimer: ReturnType<typeof setTimeout> | null = null

const pendingRows = computed(() => [...(detail.value?.pendingTracks ?? [])]
  .sort((a, b) => a.sortOrder - b.sortOrder)
  .map((row) => ({ ...row, meta: playlistPendingStatus(row.status) })))
const pendingCounts = computed(() => {
  const counts = new Map<string, number>()
  for (const row of pendingRows.value) counts.set(row.status, (counts.get(row.status) ?? 0) + 1)
  return [...counts].map(([status, count]) => ({ status, count, meta: playlistPendingStatus(status) }))
})
const publishedTracks = computed(() => [...(detail.value?.tracks ?? [])])
const totalCount = computed(() => publishedTracks.value.length + pendingRows.value.length)

function stopRefresh() {
  if (refreshTimer !== null) clearTimeout(refreshTimer)
  refreshTimer = null
}

async function loadShare() {
  const request = ++requestId
  const currentToken = token.value
  stopRefresh()
  loading.value = !detail.value
  refreshing.value = !!detail.value
  loadError.value = ''
  try {
    canonicalLink.value = playlistShareLink(`/share/playlist/${currentToken}`)
    const next = await getPlaylistShare(currentToken)
    if (request !== requestId) return
    detail.value = next
    if (!copyName.value) copyName.value = next.name.slice(0, 100)
    // Review can publish a row later too: keep all missing statuses current while this page is open.
    if (next.pendingTracks?.length) {
      refreshTimer = setTimeout(() => {
        if (document.visibilityState !== 'hidden') void loadShare()
      }, 10000)
    }
  } catch (cause) {
    if (request !== requestId) return
    detail.value = null
    loadError.value = cause instanceof ApiError && cause.status === 404
      ? '歌单不存在或分享已失效'
      : describeError(cause, '加载分享歌单失败')
  } finally {
    if (request === requestId) {
      loading.value = false
      refreshing.value = false
    }
  }
}

async function saveCopy() {
  if (!detail.value || !canonicalLink.value || !copyName.value.trim() || refreshing.value || saving.value || savedCopy.value) return
  const request = ++saveId
  const url = canonicalLink.value
  const name = copyName.value.trim()
  saving.value = true
  saveError.value = ''
  try {
    const result = await importPlaylist(url, name, true)
    if (request !== saveId) return
    savedCopy.value = result
    ElMessage.success('已保存为自己的歌单')
  } catch (cause) {
    if (request === saveId) saveError.value = describeError(cause, '保存歌单失败，请重试')
  } finally {
    if (request === saveId) saving.value = false
  }
}

async function switchAccount() {
  if (signingOut.value) return
  signingOut.value = true
  const redirect = route.fullPath
  try {
    await logout()
    await router.replace({ name: 'login', query: { redirect } })
  } finally {
    signingOut.value = false
  }
}

function refreshOnReturn() {
  if (document.visibilityState !== 'hidden' && !loading.value && !refreshing.value) void loadShare()
}
watch(token, () => {
  saveId++
  detail.value = null
  copyName.value = ''
  canonicalLink.value = ''
  savedCopy.value = null
  saveError.value = ''
  saving.value = false
  void loadShare()
}, { immediate: true })
onMounted(() => {
  document.addEventListener('visibilitychange', refreshOnReturn)
  window.addEventListener('online', refreshOnReturn)
})
onBeforeUnmount(() => {
  requestId++
  saveId++
  stopRefresh()
  document.removeEventListener('visibilitychange', refreshOnReturn)
  window.removeEventListener('online', refreshOnReturn)
})
</script>

<template>
  <div class="share-page">
    <header class="share-header">
      <span class="brand"><span aria-hidden="true">♪</span> ShineMusic <small>歌单分享</small></span>
      <div class="account">
        <span>{{ currentUser?.displayName || currentUser?.email }}</span>
        <el-button v-if="isAdmin" link @click="router.push('/dashboard')">管理后台</el-button>
        <el-button link :loading="signingOut" @click="switchAccount">切换账号</el-button>
      </div>
    </header>

    <main class="share-content" :aria-busy="loading || refreshing">
      <el-skeleton v-if="loading" class="panel" :rows="8" animated />
      <el-result v-else-if="loadError" icon="warning" :title="loadError" sub-title="请确认分享链接仍有效，或稍后重新加载。">
        <template #extra><el-button type="primary" :loading="loading" @click="loadShare">重新加载</el-button></template>
      </el-result>

      <template v-if="detail">
        <section class="playlist-hero panel">
          <img v-if="detail.artworkUrl" :src="resolveUrl(detail.artworkUrl)" class="playlist-cover" alt="歌单封面" />
          <div v-else class="playlist-cover cover-placeholder" aria-hidden="true"><el-icon><Headset /></el-icon></div>
          <div class="playlist-heading">
            <p class="eyebrow">朋友分享的歌单</p>
            <h1>{{ detail.name }}</h1>
            <p v-if="detail.description" class="description">{{ detail.description }}</p>
            <p class="stats">共 {{ totalCount }} 首 · 已入库可播放 {{ publishedTracks.length }} 首 · 待补齐 {{ pendingRows.length }} 首</p>
            <div class="actions">
              <el-button type="primary" :icon="CaretRight" :disabled="!publishedTracks.length" @click="playPlaylist(publishedTracks)">播放全部</el-button>
              <el-button :icon="Refresh" :loading="refreshing" :disabled="saving" @click="loadShare">刷新歌单</el-button>
            </div>
          </div>
        </section>

        <el-card shadow="never">
          <template #header><strong>保存为自己的歌单</strong></template>
          <p class="section-note">保存整张歌单，已有歌曲直接复用，缺失歌曲进入后台补齐。副本归你所有，之后独立维护。</p>
          <form class="save-row" @submit.prevent="saveCopy">
            <el-input v-model="copyName" aria-label="我的歌单名称" placeholder="我的歌单名称" maxlength="100" :disabled="saving || !!savedCopy" />
            <el-button type="primary" native-type="submit" :loading="saving" :disabled="!copyName.trim() || refreshing || !!savedCopy">
              {{ savedCopy ? '已保存副本' : '保存为我的歌单' }}
            </el-button>
          </form>
          <el-alert v-if="saveError" :title="saveError" type="error" :closable="false" show-icon class="notice" />
        </el-card>

        <el-card shadow="never">
          <template #header><strong>已入库歌曲 · {{ publishedTracks.length }} 首</strong></template>
          <el-empty v-if="!publishedTracks.length" description="暂时没有可播放的歌曲，缺失曲目状态见下方" />
          <el-table v-else :data="publishedTracks" row-key="id" stripe>
            <el-table-column label="播放" width="74">
              <template #default="{ row }">
                <el-button circle :aria-label="`${isPlaylistTrackPlaying(row, publishedTracks) ? '暂停' : '播放'} ${row.title}`"
                  :icon="isPlaylistTrackPlaying(row, publishedTracks) ? VideoPause : CaretRight"
                  @click="playPlaylistTrack(row, publishedTracks)" />
              </template>
            </el-table-column>
            <el-table-column prop="title" label="歌曲" min-width="180" show-overflow-tooltip />
            <el-table-column label="艺人" min-width="140" show-overflow-tooltip>
              <template #default="{ row }">{{ row.artists.map((artist) => artist.name).join(' / ') || '-' }}</template>
            </el-table-column>
            <el-table-column label="专辑" min-width="140" show-overflow-tooltip>
              <template #default="{ row }">{{ row.album?.title || '-' }}</template>
            </el-table-column>
            <el-table-column label="时长" width="88">
              <template #default="{ row }">{{ formatTime((row.durationMs || 0) / 1000) }}</template>
            </el-table-column>
          </el-table>
        </el-card>

        <el-card v-if="pendingRows.length" shadow="never">
          <template #header><strong>待补齐曲目 · {{ pendingRows.length }} 首</strong></template>
          <p class="section-note">以下为原歌单的最新补齐状态，尚未计入可播放歌曲。下载完成但待审核的歌曲，发布入库后才能播放。</p>
          <div class="status-tags">
            <el-tag v-for="item in pendingCounts" :key="item.status" :type="item.meta.type" effect="plain">{{ item.meta.label }} {{ item.count }}</el-tag>
          </div>
          <el-table :data="pendingRows" row-key="id" stripe>
            <el-table-column prop="title" label="歌曲" min-width="180" show-overflow-tooltip />
            <el-table-column label="艺人" min-width="140" show-overflow-tooltip>
              <template #default="{ row }">{{ row.artists.join(' / ') || '-' }}</template>
            </el-table-column>
            <el-table-column label="状态" width="112">
              <template #default="{ row }"><el-tag :type="row.meta.type" size="small">{{ row.meta.label }}</el-tag></template>
            </el-table-column>
            <el-table-column prop="meta.hint" label="说明" min-width="240" show-overflow-tooltip />
          </el-table>
        </el-card>
      </template>

      <section v-if="savedCopy" class="panel saved-copy" aria-live="polite">
        <el-alert title="已保存为自己的歌单" type="success" :closable="false" show-icon>
          共 {{ savedCopy.total }} 首，保存时已有 {{ savedCopy.matched }} 首，待补齐 {{ savedCopy.pending }} 首。
          <template v-if="savedCopy.pending">缺失歌曲已安排后台补齐，成功入库后会加入你的副本。</template>
          <template v-else>全部已入库，本次无需下载。</template>
          副本之后独立维护，不随原歌单的修改或删除而改变。
        </el-alert>
        <PlaylistShareButton :playlist-id="savedCopy.playlistId" />
      </section>
    </main>

    <section v-if="player.currentTrack" class="share-player panel" aria-label="音乐播放器" :aria-busy="player.isLoading">
      <div class="player-track"><strong>{{ player.currentTrack.title }}</strong><span>{{ player.currentTrack.artist }}</span></div>
      <AdminPlaybackControls />
      <el-button :icon="Close" circle aria-label="关闭播放器并停止播放" @click="clearPlayer" />
      <el-alert v-if="player.audioError" :title="player.errorMessage || '播放失败，请重试'" type="error" :closable="false" class="play-error" />
    </section>
  </div>
</template>

<style scoped>
.share-page { min-height: 100%; display: flex; flex-direction: column; }
.share-header { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 16px; padding: 20px max(24px, calc((100vw - 1120px) / 2)); background: #fff; border-bottom: 1px solid var(--adm-border); }
.brand { display: flex; align-items: center; gap: 10px; font-weight: 700; font-size: 19px; }
.brand > span { display: grid; place-items: center; width: 34px; height: 34px; border-radius: 10px; color: white; background: var(--adm-primary); }
.brand small { color: var(--adm-text-2); font-size: 13px; font-weight: 400; }
.account { display: flex; align-items: center; gap: 12px; color: var(--adm-text-2); }
.account > span { max-width: 220px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.share-content { width: min(1120px, 100%); flex: 1; margin: 0 auto; padding: 28px 24px; display: flex; flex-direction: column; gap: 20px; }
.playlist-hero { display: flex; gap: 24px; align-items: center; }
.playlist-cover { width: 160px; height: 160px; flex-shrink: 0; object-fit: cover; border-radius: 12px; }
.cover-placeholder { display: grid; place-items: center; color: var(--adm-primary); font-size: 52px; background: var(--adm-primary-soft); }
.playlist-heading { min-width: 0; }
h1 { margin: 8px 0 12px; font-size: 28px; overflow-wrap: anywhere; }
.eyebrow { margin: 0; color: var(--adm-primary-strong); font-size: 12px; }
.description { color: var(--adm-text-2); white-space: pre-wrap; overflow-wrap: anywhere; line-height: 1.6; }
.stats, .section-note { color: var(--adm-text-2); line-height: 1.7; }
.section-note { margin: 0 0 16px; }
.actions, .save-row, .status-tags { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
.save-row > .el-input { max-width: 360px; flex: 1; min-width: 170px; }
.status-tags { margin-bottom: 16px; }
.notice { margin-top: 16px; }
.saved-copy { display: flex; align-items: flex-start; flex-direction: column; gap: 14px; }
.share-player { position: sticky; bottom: 0; z-index: 20; width: 100%; display: grid; align-items: center; grid-template-columns: minmax(120px, 1fr) minmax(230px, 460px) auto; gap: 24px; padding: 16px max(24px, calc((100vw - 1072px) / 2)); border-radius: 0; box-shadow: 0 -8px 28px #163f2910; background: #fffffff5; }
.player-track { min-width: 0; display: flex; flex-direction: column; gap: 6px; }
.player-track > * { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.player-track > span { color: var(--adm-text-2); font-size: 12px; }
.play-error { grid-column: 1 / -1; }
@media (max-width: 640px) {
  .share-header { padding: 16px; }
  .share-content { padding: 20px 12px; }
  .playlist-hero { align-items: flex-start; gap: 16px; }
  .playlist-cover { width: 88px; height: 88px; }
  h1 { font-size: 22px; }
  .account { font-size: 12px; }
  .share-player { grid-template-columns: minmax(0, 1fr) auto; gap: 12px; padding: 12px 16px max(12px, env(safe-area-inset-bottom)); }
  .share-player > .playback-controls { grid-column: 1 / -1; grid-row: 2; }
  .save-row > .el-button { margin-left: 0; }
}
</style>
