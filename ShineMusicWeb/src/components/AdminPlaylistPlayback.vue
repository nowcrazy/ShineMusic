<script setup lang="ts">
import { computed, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { Delete, Headset, List, Plus, Switch, VideoPlay } from '@element-plus/icons-vue'
import AdminLyricsDrawer from './AdminLyricsDrawer.vue'
import AdminPlaybackControls from './AdminPlaybackControls.vue'
import { mapTrack } from '@/services/catalog'
import { playPlaylist } from '@/services/playlist-playback'
import { usePlayer } from '@/services/player'
import { formatTime } from '@/utils/format'
import type { ApiTrack } from '@/types/music'

const props = defineProps<{ tracks: readonly ApiTrack[]; loading?: boolean; title?: string }>()
const { state, enqueueTracks, playFromQueue, removeFromQueue, clearPlayer } = usePlayer()
const lyricsOpen = ref(false)
const queueOpen = ref(false)
const disabled = computed(() => props.loading || !props.tracks.length)

function enqueue() {
  const added = enqueueTracks(props.tracks.map(mapTrack))
  if (added) ElMessage.success(`已加入 ${added} 首曲目${added < props.tracks.length ? '，已跳过重复曲目' : ''}`)
  else ElMessage.info('歌单中的曲目已在播放队列中')
}
</script>

<template>
  <section class="playlist-playback" :aria-label="`${title || '歌单'}播放`">
    <div class="playlist-play-actions">
      <el-button type="primary" :icon="VideoPlay" :disabled="disabled" @click="playPlaylist(tracks)">播放全部</el-button>
      <el-button :icon="Switch" :disabled="disabled" @click="playPlaylist(tracks, 'shuffle')">随机播放</el-button>
      <el-button :icon="Plus" :disabled="disabled" @click="enqueue">加入播放队列</el-button>
    </div>
    <div v-if="state.currentTrack" class="playlist-current-player">
      <div class="current-heading">
        <div class="current-copy"><span class="now-label">正在播放</span><strong>{{ state.currentTrack.title }}</strong><span>{{ state.currentTrack.artist }}</span></div>
        <div class="player-tools">
          <el-button text :icon="Headset" @click="lyricsOpen = true">歌词</el-button>
          <el-button text :icon="List" @click="queueOpen = true">播放队列（{{ state.queue.length }}）</el-button>
        </div>
      </div>
      <AdminPlaybackControls />
      <p v-if="state.audioError" class="playback-error" role="alert">{{ state.errorMessage }}</p>
    </div>
    <div v-else-if="state.queue.length" class="idle-queue"><el-button text :icon="List" @click="queueOpen = true">播放队列（{{ state.queue.length }}）</el-button></div>
  </section>

  <AdminLyricsDrawer v-model="lyricsOpen" />
  <el-drawer v-model="queueOpen" title="播放队列" size="min(500px, 96vw)" append-to-body destroy-on-close>
    <div class="queue-heading"><span>共 {{ state.queue.length }} 首</span><el-button v-if="state.queue.length" text type="danger" :icon="Delete" @click="clearPlayer">清空并停止播放</el-button></div>
    <el-empty v-if="!state.queue.length" description="播放队列为空" :image-size="80" />
    <ol v-else class="playback-queue">
      <li v-for="(track, index) in state.queue" :key="track.id" :class="{ active: state.currentTrack?.id === track.id }">
        <button class="queue-track" type="button" :aria-label="`播放 ${track.title}`" :aria-current="state.currentTrack?.id === track.id ? 'true' : undefined" @click="playFromQueue(index)">
          <span class="queue-number">{{ index + 1 }}</span><span class="queue-copy"><strong>{{ track.title }}</strong><span>{{ track.artist }}</span></span><span class="queue-duration">{{ formatTime(track.duration) }}</span>
        </button>
        <el-button text type="danger" :icon="Delete" :aria-label="`从播放队列移除 ${track.title}`" @click="removeFromQueue(track.id)" />
      </li>
    </ol>
  </el-drawer>
</template>

<style scoped>
.playlist-playback { min-width: 0; margin-bottom: 18px; }
.playlist-play-actions { display: flex; flex-wrap: wrap; gap: 10px; }
.playlist-play-actions .el-button + .el-button, .player-tools .el-button + .el-button { margin-left: 0; }
.playlist-current-player { padding: 16px; margin-top: 16px; border: 1px solid var(--adm-border); border-radius: 12px; background: #f7fcf9; }
.current-heading { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 14px; }
.current-copy { display: flex; flex-direction: column; gap: 4px; min-width: 0; flex: 1; overflow-wrap: anywhere; }
.current-copy strong { color: var(--adm-text); font-size: 15px; }
.current-copy > span { color: var(--adm-text-2); font-size: 12px; }
.current-copy .now-label { color: #128b58; font-size: 11px; }
.player-tools { display: flex; flex-wrap: wrap; gap: 4px; }
.playback-error { color: var(--el-color-danger); font-size: 12px; margin: 12px 0 0; overflow-wrap: anywhere; }
.idle-queue { margin-top: 10px; }
.queue-heading { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px; color: var(--adm-text-2); font-size: 13px; margin-bottom: 14px; }
.playback-queue { margin: 0; padding: 0; list-style: none; }
.playback-queue li { display: flex; align-items: center; border-bottom: 1px solid var(--adm-border); padding: 4px; border-radius: 8px; }
.playback-queue li.active { background: #effaf3; }
.playback-queue li.active .queue-track { color: #128b58; }
.queue-track { flex: 1; display: flex; min-width: 0; align-items: center; gap: 10px; padding: 12px 4px; border: 0; background: transparent; color: var(--adm-text); font: inherit; text-align: left; cursor: pointer; }
.queue-track:hover { color: #128b58; }
.queue-track:focus-visible { outline: 2px solid #16a66a; outline-offset: 2px; border-radius: 4px; }
.queue-number { flex: none; width: 22px; font-size: 12px; text-align: center; color: var(--adm-text-3); }
.queue-copy { flex: 1; display: flex; flex-direction: column; min-width: 0; gap: 4px; }
.queue-copy strong { font-size: 14px; overflow-wrap: anywhere; }
.queue-copy span { font-size: 12px; color: var(--adm-text-2); overflow-wrap: anywhere; }
.queue-duration { flex: none; font-size: 11px; color: var(--adm-text-3); }
@media (max-width: 700px) {
  .playlist-current-player { padding: 12px; }
  .current-copy { flex-basis: 100%; }
  .player-tools { width: 100%; justify-content: space-between; }
}
</style>
