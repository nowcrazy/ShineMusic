<script setup lang="ts">
import { computed } from 'vue'
import { CaretRight, DArrowLeft, DArrowRight, Loading, RefreshRight, Sort, Switch, VideoPause } from '@element-plus/icons-vue'
import { usePlayer } from '@/services/player'
import { formatTime } from '@/utils/format'

defineProps<{ dark?: boolean }>()
const { state, togglePlayback, nextTrack, previousTrack, cyclePlayMode, seek } = usePlayer()
const duration = computed(() => Number.isFinite(state.duration) ? Math.max(0, state.duration) : 0)
const position = computed(() => Number.isFinite(state.currentTime) ? Math.min(duration.value, Math.max(0, state.currentTime)) : 0)
const progress = computed(() => duration.value ? position.value / duration.value * 100 : 0)
const modeLabel = computed(() => ({ order: '顺序播放', shuffle: '随机播放', one: '单曲循环' })[state.playMode])
const playLabel = computed(() => state.audioError ? '重试播放' : state.isLoading ? '暂停加载' : state.isPlaying ? '暂停' : '播放')

function changePosition(event: Event) {
  const value = Number((event.target as HTMLInputElement).value)
  if (Number.isFinite(value)) seek(value)
}
</script>

<template>
  <div class="playback-controls" :class="{ dark }">
    <div class="transport" role="group" aria-label="播放控制">
      <button class="icon-button mode-button" type="button" :title="modeLabel" :aria-label="`播放模式：${modeLabel}，点击切换`" @click="cyclePlayMode">
        <el-icon><Switch v-if="state.playMode === 'shuffle'" /><RefreshRight v-else-if="state.playMode === 'one'" /><Sort v-else /></el-icon>
        <span v-if="state.playMode === 'one'" class="repeat-one">1</span>
      </button>
      <button class="icon-button" type="button" title="上一首" aria-label="上一首" :disabled="!state.queue.length" @click="previousTrack"><el-icon><DArrowLeft /></el-icon></button>
      <button class="icon-button play-button" type="button" :title="playLabel" :aria-label="playLabel" :aria-busy="state.isLoading" @click="togglePlayback">
        <el-icon><RefreshRight v-if="state.audioError" /><Loading v-else-if="state.isLoading" class="is-loading" /><VideoPause v-else-if="state.isPlaying" /><CaretRight v-else /></el-icon>
      </button>
      <button class="icon-button" type="button" title="下一首" aria-label="下一首" :disabled="!state.queue.length" @click="nextTrack"><el-icon><DArrowRight /></el-icon></button>
      <span class="queue-position" :title="`本次播放队列，第 ${state.queueIndex + 1} 首，共 ${state.queue.length} 首`">{{ state.queueIndex + 1 }}<span>/{{ state.queue.length }}</span></span>
    </div>
    <div class="progress">
      <span>{{ formatTime(position) }}</span>
      <input
        type="range" min="0" :max="duration || 1" step="0.1" :value="position" :style="{ '--progress': `${progress}%` }"
        :disabled="!duration || state.isLoading || state.audioError" aria-label="播放进度"
        :aria-valuetext="`${formatTime(position)} / ${formatTime(duration)}`" @input="changePosition"
      >
      <span>{{ formatTime(duration) }}</span>
    </div>
  </div>
</template>

<style scoped>
.playback-controls { --control-text: #344d42; --control-muted: #86988f; --control-hover: #eaf8f1; --progress-track: #e3ece7; --control-accent: #16a66a; min-width: 0; width: 100%; }
.playback-controls.dark { --control-text: #effbf4; --control-muted: #a0b9ad; --control-hover: #ffffff14; --progress-track: #ffffff26; --control-accent: #7ce5ac; }
.transport { display: flex; justify-content: center; align-items: center; gap: 18px; margin-bottom: 8px; }
.icon-button { position: relative; display: grid; place-items: center; width: 30px; height: 30px; padding: 0; border: 0; border-radius: 50%; color: var(--control-text); background: transparent; font: inherit; font-size: 19px; cursor: pointer; transition: background .18s, transform .18s; }
.icon-button:hover:enabled { background: var(--control-hover); color: var(--control-accent); }
.icon-button:active:enabled { transform: scale(.94); }
.icon-button:disabled { opacity: .35; cursor: not-allowed; }
.mode-button { font-size: 17px; color: var(--control-muted); }
.repeat-one { position: absolute; top: 10px; left: 13px; font-size: 7px; line-height: 1; }
.play-button { width: 40px; height: 40px; color: #fff; background: #16a66a; font-size: 24px; box-shadow: 0 4px 12px #16a66a26; }
.play-button:hover:enabled { color: #fff; background: #0b8d59; transform: scale(1.06); }
.dark .play-button { color: #133c28; background: #7ce5ac; box-shadow: 0 4px 20px #7ce5ac20; }
.dark .play-button:hover:enabled { color: #133c28; background: #a0f0c5; }
.queue-position { width: 30px; color: var(--control-text); font-size: 11px; font-variant-numeric: tabular-nums; white-space: nowrap; text-align: center; }
.queue-position span { color: var(--control-muted); }
.progress { display: flex; align-items: center; gap: 10px; color: var(--control-muted); font-size: 11px; font-variant-numeric: tabular-nums; }
.progress > span { min-width: 30px; text-align: center; }
.progress input { appearance: none; -webkit-appearance: none; flex: 1; min-width: 0; width: 0; height: 20px; margin: 0; border-radius: 10px; background: transparent; cursor: pointer; }
.progress input::-webkit-slider-runnable-track { height: 4px; border-radius: 10px; background: linear-gradient(to right, var(--control-accent) var(--progress), var(--progress-track) var(--progress)); }
.progress input::-moz-range-track { height: 4px; border-radius: 10px; background: linear-gradient(to right, var(--control-accent) var(--progress), var(--progress-track) var(--progress)); }
.progress input::-webkit-slider-thumb { appearance: none; width: 11px; height: 11px; margin-top: -3.5px; border: 2px solid var(--control-accent); border-radius: 50%; background: #fff; box-shadow: 0 1px 4px #0002; }
.progress input::-moz-range-thumb { width: 8px; height: 8px; border: 2px solid var(--control-accent); border-radius: 50%; background: #fff; }
.progress input:disabled { cursor: not-allowed; opacity: .5; }
button:focus-visible, input:focus-visible { outline: 2px solid var(--control-accent); outline-offset: 4px; }
@media (prefers-reduced-motion: reduce) { .icon-button { transition: none; } .is-loading { animation: none; } }
</style>
