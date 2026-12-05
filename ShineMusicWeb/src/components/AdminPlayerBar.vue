<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import { ArrowUp, Close, Document, Download, Headset } from '@element-plus/icons-vue'
import AdminLyricsDrawer from './AdminLyricsDrawer.vue'
import AdminPlaybackControls from './AdminPlaybackControls.vue'
import { describeError } from '@/services/errors'
import { downloadAdminOriginalAudio } from '@/services/original-audio'
import { usePlayer } from '@/services/player'

const { state, clearPlayer } = usePlayer()
const lyricsOpen = ref(false)
const downloading = ref(false)
const downloadError = ref('')
const coverFailed = ref(false)
let downloadGeneration = 0

watch(() => state.currentTrack?.id, () => {
  downloadGeneration++
  downloading.value = false
  downloadError.value = ''
  coverFailed.value = false
  if (!state.currentTrack) lyricsOpen.value = false
}, { flush: 'sync' })
watch(() => state.currentTrack?.cover, () => { coverFailed.value = false })
onBeforeUnmount(() => { downloadGeneration++ })

async function downloadOriginal() {
  const track = state.currentTrack
  if (!track || downloading.value) return
  const request = ++downloadGeneration
  downloading.value = true
  downloadError.value = ''
  try {
    await downloadAdminOriginalAudio(track.id, track.title)
  } catch (cause) {
    if (request === downloadGeneration) downloadError.value = describeError(cause, '原件下载失败')
  } finally {
    if (request === downloadGeneration) downloading.value = false
  }
}

function close() {
  lyricsOpen.value = false
  clearPlayer()
}
</script>

<template>
  <section v-if="state.currentTrack" class="admin-player" aria-label="音乐播放器" :aria-busy="state.isLoading">
    <div class="track-info">
      <button type="button" class="cover-button" title="展开封面与歌词" aria-label="展开封面与歌词" :aria-expanded="lyricsOpen" @click="lyricsOpen = !lyricsOpen">
        <img v-if="state.currentTrack.cover && !coverFailed" :src="state.currentTrack.cover" alt="" class="cover" @error="coverFailed = true">
        <span v-else class="cover cover-placeholder" aria-hidden="true"><el-icon><Headset /></el-icon></span>
        <span class="cover-overlay"><el-icon><ArrowUp /></el-icon></span>
      </button>
      <div class="track-text">
        <strong :title="state.currentTrack.title">{{ state.currentTrack.title }}</strong>
        <span :title="state.currentTrack.artist">{{ state.currentTrack.artist || '未知艺人' }}</span>
        <span class="track-status"><i :class="{ playing: state.isPlaying }" />{{ state.audioError ? '播放失败' : state.isLoading ? '正在加载音频' : state.isPlaying ? '正在播放' : '已暂停' }}</span>
      </div>
    </div>
    <AdminPlaybackControls class="bar-controls" />
    <div class="player-actions" role="group" aria-label="播放器选项">
      <button type="button" class="action-button lyrics-button" :class="{ active: lyricsOpen }" :aria-expanded="lyricsOpen" title="封面与歌词" @click="lyricsOpen = !lyricsOpen"><el-icon><Document /></el-icon><span class="action-label">歌词</span></button>
      <button type="button" class="action-button" :disabled="downloading" :title="downloading ? '下载中…' : '下载原件'" :aria-label="downloading ? '下载中…' : '下载原件'" @click="downloadOriginal"><el-icon><Download /></el-icon><span class="action-label">{{ downloading ? '下载中…' : '下载原件' }}</span></button>
      <span class="action-divider" aria-hidden="true" />
      <button type="button" class="action-button close-button" title="关闭播放器并停止播放" aria-label="关闭播放器并停止播放" @click="close"><el-icon><Close /></el-icon></button>
    </div>
    <p v-if="state.audioError" class="player-error" role="alert">{{ state.errorMessage || '播放失败，请重试或切换曲目。' }}</p>
    <p v-if="downloadError" class="player-error" role="alert">{{ downloadError }} <button type="button" :disabled="downloading" @click="downloadOriginal">重试下载</button></p>
  </section>
  <AdminLyricsDrawer v-model="lyricsOpen" />
</template>

<style scoped>
.admin-player { position: sticky; bottom: 0; z-index: 20; flex-shrink: 0; display: grid; grid-template-columns: minmax(180px, 1fr) minmax(250px, 460px) minmax(180px, 1fr); align-items: center; gap: 20px; min-width: 0; padding: 12px 28px max(12px, env(safe-area-inset-bottom)); color: var(--adm-text); background: #ffffffed; backdrop-filter: blur(24px); border-top: 1px solid #dde9e2; box-shadow: 0 -8px 32px #163f2910; }
.track-info { display: flex; align-items: center; gap: 13px; min-width: 0; }
.cover-button { position: relative; flex: 0 0 56px; width: 56px; height: 56px; padding: 0; overflow: hidden; border: 0; border-radius: 12px; background: #e4f1e9; box-shadow: 0 3px 10px #143d231a; cursor: pointer; }
.cover { display: block; width: 100%; height: 100%; object-fit: cover; }
.cover-placeholder { display: grid; place-items: center; color: #389b6a; font-size: 24px; background: linear-gradient(135deg, #d3f1df, #a9d9c3); }
.cover-overlay { position: absolute; inset: 0; display: grid; place-items: center; background: #08291d8c; color: white; font-size: 22px; opacity: 0; transition: opacity .2s; }
.cover-button:hover .cover-overlay, .cover-button:focus-visible .cover-overlay { opacity: 1; }
.track-text { display: flex; flex-direction: column; align-items: flex-start; gap: 4px; min-width: 0; }
.track-text > * { max-width: 100%; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.track-text strong { font-size: 14px; font-weight: 650; }
.track-text > span { color: var(--adm-text-2); font-size: 12px; }
.track-text .track-status { display: inline-flex; align-items: center; gap: 5px; color: #789486; font-size: 10px; }
.track-status i { width: 5px; height: 5px; flex-shrink: 0; border-radius: 50%; background: #a4b9ac; }
.track-status i.playing { background: #16a66a; box-shadow: 0 0 0 3px #16a66a15; }
.player-actions { display: flex; align-items: center; justify-content: flex-end; gap: 6px; min-width: 0; }
.action-button { display: inline-flex; justify-content: center; align-items: center; gap: 6px; min-height: 34px; padding: 8px 10px; border: 0; border-radius: 9px; background: transparent; color: #6b8074; font: inherit; font-size: 12px; white-space: nowrap; cursor: pointer; transition: background .2s, color .2s; }
.action-button .el-icon { font-size: 17px; }
.action-button:hover:enabled, .action-button.active { color: #0b8d59; background: #eaf8f1; }
.lyrics-button { color: #178755; background: #f1f8f4; }
.action-button:disabled { opacity: .5; cursor: not-allowed; }
.close-button { padding-inline: 8px; color: #91a298; }
.action-divider { width: 1px; height: 18px; margin-inline: 4px; background: #e5ece8; }
button:focus-visible { outline: 2px solid var(--adm-primary); outline-offset: 3px; }
.player-error { grid-column: 1 / -1; margin: 0; color: var(--adm-danger); font-size: 12px; overflow-wrap: anywhere; }
.player-error button { border: 0; color: inherit; background: transparent; text-decoration: underline; cursor: pointer; }
@media (max-width: 1280px) { .admin-player { grid-template-columns: minmax(150px, 1fr) minmax(220px, 1.5fr) auto; gap: 14px; padding-inline: 18px; } .action-label { display: none; } .action-button { padding: 8px; } }
@media (max-width: 800px) { .admin-player { grid-template-columns: minmax(0, 1fr) auto; gap: 12px; padding: 12px 16px; } .bar-controls { grid-column: 1 / -1; grid-row: 2; } .cover-button { width: 48px; height: 48px; flex-basis: 48px; } .cover-overlay { opacity: .7; inset: auto 0 0; height: 16px; font-size: 12px; } }
@media (prefers-reduced-motion: reduce) { .cover-overlay, .action-button { transition: none; } }
</style>
