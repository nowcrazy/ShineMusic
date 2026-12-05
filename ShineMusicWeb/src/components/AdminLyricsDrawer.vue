<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { Aim, ArrowDown, Document, FullScreen, Headset, Loading } from '@element-plus/icons-vue'
import AdminPlaybackControls from './AdminPlaybackControls.vue'
import { getTrackLyrics } from '@/services/admin-catalog'
import { describeError } from '@/services/errors'
import { usePlayer } from '@/services/player'
import type { ApiLyric } from '@/types/music'
import { buildBilingualLyricLines, findActiveLyricIndex, getBilingualLyricPairs, isChineseLyric } from '@/utils/lyrics'

const props = defineProps<{ modelValue: boolean }>()
const emit = defineEmits<{ (event: 'update:modelValue', value: boolean): void }>()
const { state, seek } = usePlayer()
const visible = computed({
  get: () => props.modelValue,
  set: (value: boolean) => {
    if (!value) generation++
    emit('update:modelValue', value)
  },
})
const expanded = ref(false)
const versions = ref<ApiLyric[]>([])
const selectedId = ref('')
const loading = ref(false)
const error = ref('')
const coverFailed = ref(false)
const followLyrics = ref(true)
const lyricList = ref<HTMLElement | null>(null)
const bilingualPairs = computed(() => getBilingualLyricPairs(versions.value))
const selectedPair = computed(() => bilingualPairs.value.find((pair) => bilingualValue(pair.translation) === selectedId.value))
const selected = computed(() => selectedPair.value?.original ?? versions.value.find((lyric) => lyric.id === selectedId.value))
const translation = computed(() => selectedPair.value?.translation ?? null)
const lines = computed(() => buildBilingualLyricLines(selected.value ?? null, translation.value))
const hasSyncedTranslation = computed(() => lines.value.some((line) => line.translatedText?.trim()))
const unsyncedTranslation = computed(() => {
  const lyric = translation.value
  if (!lyric) return ''
  if (lyric.format !== 'lrc') return lyric.content.trim()
  const pairedTimes = new Set(lines.value.flatMap((line) => line.translationTime == null ? [] : [Math.round(line.translationTime * 1_000)]))
  // Keep unmatched text available for reading without guessing which original line it belongs to.
  return buildBilingualLyricLines(lyric, null)
    .filter((translated) => !pairedTimes.has(Math.round(translated.time * 1_000)))
    .map((line) => line.text).filter((text) => text.trim()).join('\n')
})
const syncLabel = computed(() => selectedPair.value
  ? hasSyncedTranslation.value ? '双语同步' : '双语对照'
  : lines.value.length ? '逐句同步' : selected.value ? '纯文本' : '')
const missingTranslation = computed(() => {
  const lyric = selected.value
  return lyric && lyric.role !== 'translation' && !isChineseLyric(lyric)
    && !bilingualPairs.value.some((pair) => pair.original.id.toLowerCase() === lyric.id.toLowerCase())
})
const activeIndex = computed(() => findActiveLyricIndex(lines.value, state.currentTime))
const canSeek = computed(() => state.duration > 0 && !state.isLoading && !state.audioError)
let generation = 0
let resizeObserver: ResizeObserver | null = null

async function load() {
  const request = ++generation
  const trackId = state.currentTrack?.id
  versions.value = []
  selectedId.value = ''
  error.value = ''
  loading.value = false
  followLyrics.value = true
  if (!props.modelValue || !trackId) return
  loading.value = true
  try {
    const result = await getTrackLyrics(trackId)
    if (request !== generation) return
    versions.value = result
    const preferred = result.find((lyric) => lyric.role !== 'translation' && lyric.isDefault)
      ?? result.find((lyric) => lyric.role !== 'translation') ?? result[0]
    const pairs = getBilingualLyricPairs(result)
    const pair = pairs.find((item) => item.original.id === preferred?.id) ?? pairs[0]
    selectedId.value = pair ? bilingualValue(pair.translation) : preferred?.id ?? ''
  } catch (cause) {
    if (request === generation) error.value = describeError(cause, '歌词加载失败')
  } finally {
    if (request === generation) loading.value = false
  }
}

watch(() => [props.modelValue, state.currentTrack?.id] as const, () => { void load() }, { immediate: true, flush: 'sync' })
watch(() => [state.currentTrack?.id, state.currentTrack?.cover], () => { coverFailed.value = false })
watch(selectedId, () => { followLyrics.value = true })
onBeforeUnmount(() => { generation++; resizeObserver?.disconnect() })

async function scrollToActive(smooth = true) {
  await nextTick()
  if (!props.modelValue || !followLyrics.value) return
  const container = lyricList.value
  if (!container) return
  container.style.setProperty('--lyric-inset', `${Math.max(24, (container.clientHeight - 64) / 2)}px`)
  const active = container.querySelector<HTMLElement>('[data-active="true"]')
  const top = active ? active.getBoundingClientRect().top - container.getBoundingClientRect().top + container.scrollTop - (container.clientHeight - active.clientHeight) / 2 : 0
  const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches
  container.scrollTo({ top: Math.max(0, top), behavior: smooth && !reducedMotion ? 'smooth' : 'auto' })
}
watch([activeIndex, selectedId, () => props.modelValue, loading], () => { void scrollToActive() }, { flush: 'post' })
watch(lyricList, (container) => {
  resizeObserver?.disconnect()
  if (container) {
    resizeObserver = new ResizeObserver(() => { void scrollToActive(false) })
    resizeObserver.observe(container)
  }
}, { flush: 'post' })

function resumeFollow() {
  followLyrics.value = true
  void scrollToActive()
}
function seekLine(time: number) {
  if (!canSeek.value) return
  seek(time)
  resumeFollow()
}
function handleLyricKey(event: KeyboardEvent) {
  if (['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '].includes(event.key)) followLyrics.value = false
}
function versionLabel(lyric: ApiLyric, index: number): string {
  const role = ({ original: '原文', translation: '翻译', romanization: '音译' } as Record<string, string>)[lyric.role] ?? lyric.role
  return `${lyric.isDefault ? '默认 · ' : ''}${role || '歌词'} · ${lyric.language || '未标注语言'} · ${lyric.format.toUpperCase()}${versions.value.length > 1 ? ` · ${index + 1}` : ''}`
}
function bilingualValue(lyric: ApiLyric): string {
  return `bilingual:${lyric.id}`
}
function languageLabel(lyric: ApiLyric | null | undefined, fallback: string): string {
  if (lyric && isChineseLyric(lyric)) return '中文'
  const language = lyric?.language?.toLowerCase().split(/[-_]/)[0] ?? ''
  const labels: Record<string, string> = { en: '英文', ja: '日文', ko: '韩文', fr: '法文', de: '德文', es: '西班牙文', ru: '俄文', pt: '葡萄牙文', it: '意大利文' }
  if (labels[language]) return labels[language]!
  return lyric?.language || fallback
}
function bilingualLabel(original: ApiLyric, translated: ApiLyric): string {
  return `双语 · ${languageLabel(original, '原文')} + ${languageLabel(translated, '译文')}`
}
</script>

<template>
  <el-drawer
    v-model="visible" title="正在播放 · 封面与歌词" :size="expanded ? '100%' : 'min(960px, 100vw)'"
    :with-header="false" class="admin-now-playing" append-to-body
    @opened="scrollToActive(false)"
  >
    <div v-if="state.currentTrack" class="now-playing" :class="{ expanded }">
      <header class="panel-header">
        <button type="button" class="panel-icon" title="收起歌词，继续播放" aria-label="收起歌词，继续播放" @click="visible = false"><el-icon><ArrowDown /></el-icon></button>
        <div class="panel-brand"><span class="status-dot" :class="{ playing: state.isPlaying }" />{{ state.isLoading ? '正在加载' : state.audioError ? '播放失败' : state.isPlaying ? '正在播放' : '已暂停' }}<span class="brand-divider">/</span><span>ShineMusic</span></div>
        <button type="button" class="panel-icon" :title="expanded ? '切换侧栏视图' : '展开沉浸视图'" :aria-label="expanded ? '切换侧栏视图' : '展开沉浸视图'" :aria-pressed="expanded" @click="expanded = !expanded"><el-icon><FullScreen /></el-icon></button>
      </header>
      <div class="listening-content">
        <section class="artwork-section" aria-label="歌曲信息">
          <div class="artwork" :class="{ 'artwork-fallback': !state.currentTrack.cover || coverFailed }">
            <img v-if="state.currentTrack.cover && !coverFailed" :src="state.currentTrack.cover" :alt="`${state.currentTrack.title} 封面`" @error="coverFailed = true">
            <template v-else><el-icon><Headset /></el-icon><span>ShineMusic</span></template>
          </div>
          <div class="track-heading">
            <span class="eyebrow">{{ state.currentTrack.album ? '正在聆听 · 专辑' : '正在聆听' }}</span>
            <h2>{{ state.currentTrack.title }}</h2>
            <p class="artist-name">{{ state.currentTrack.artist || '未知艺人' }}</p>
            <p v-if="state.currentTrack.album" class="album-name">{{ state.currentTrack.album }}</p>
            <div v-if="state.currentTrack.genres.length" class="genre-tags"><span v-for="genre in state.currentTrack.genres.slice(0, 3)" :key="genre">{{ genre }}</span></div>
          </div>
        </section>
        <section class="lyrics-section" aria-label="歌词">
          <div class="lyrics-toolbar">
            <span class="lyrics-label">歌词<span class="live-label">{{ syncLabel }}</span></span>
            <select v-if="versions.length" id="admin-lyric-version" v-model="selectedId" aria-label="歌词版本">
              <optgroup v-if="bilingualPairs.length" label="双语合并">
                <option v-for="pair in bilingualPairs" :key="bilingualValue(pair.translation)" :value="bilingualValue(pair.translation)">{{ bilingualLabel(pair.original, pair.translation) }}</option>
              </optgroup>
              <optgroup label="单独查看">
                <option v-for="(lyric, index) in versions" :key="lyric.id" :value="lyric.id">{{ versionLabel(lyric, index) }}</option>
              </optgroup>
            </select>
          </div>
          <p v-if="missingTranslation" class="translation-notice">暂无可用的中文译文，暂显示原文</p>
          <p v-if="unsyncedTranslation && lines.length" class="translation-notice">{{ hasSyncedTranslation ? '部分译文未匹配时间轴，可在歌词末尾对照阅读' : '译文暂无匹配时间轴，可在歌词末尾对照阅读' }}</p>
          <div v-if="loading" class="lyric-state" role="status"><el-icon class="is-loading"><Loading /></el-icon><strong>正在寻找这首歌的歌词</strong><span>音乐与文字，即将相遇</span></div>
          <div v-else-if="error" class="lyric-state" role="alert"><el-icon><Document /></el-icon><strong>歌词暂时加载失败</strong><span>{{ error }}</span><button type="button" class="text-button" @click="load">重新加载</button></div>
          <div v-else-if="!selected || !selected.content.trim()" class="lyric-state"><el-icon><Document /></el-icon><strong>暂无歌词</strong><span>让旋律陪你听完这首歌</span></div>
          <template v-else>
            <div ref="lyricList" class="lyric-viewport" tabindex="0" aria-label="歌词内容" @wheel.passive="followLyrics = false" @touchmove.passive="followLyrics = false" @pointerdown.self="followLyrics = false" @keydown="handleLyricKey">
              <ol v-if="lines.length" class="timed-lyrics">
                <li v-for="(line, index) in lines" :key="index" :data-active="index === activeIndex" :class="{ passed: activeIndex > index }">
                  <button type="button" :disabled="!canSeek" :aria-current="index === activeIndex ? 'true' : undefined" :aria-label="`跳转到歌词：${line.text || '间奏'}${line.translatedText ? `，${line.translatedText}` : ''}`" @click="seekLine(line.time)">
                    <span class="lyric-original" :lang="selected?.language || undefined">{{ line.text || '♪ · · ·' }}</span>
                    <span v-if="line.translatedText" class="lyric-translation" :lang="translation?.language || undefined">{{ line.translatedText }}</span>
                  </button>
                </li>
              </ol>
              <div v-else class="plain-lyrics"><p class="plain-hint">{{ selectedPair ? '双语对照 · 原文没有时间轴，暂不支持逐句同步' : '此版本没有时间轴，暂不支持逐句同步' }}</p><pre :lang="selected.language || undefined">{{ selected.content }}</pre></div>
              <section v-if="unsyncedTranslation" class="unsynced-translation" aria-label="译文对照">
                <h3>{{ languageLabel(translation, '') }}译文<span>未同步部分 · 对照阅读</span></h3>
                <pre :lang="translation?.language || undefined">{{ unsyncedTranslation }}</pre>
              </section>
            </div>
            <div class="lyrics-follow"><button v-if="lines.length && !followLyrics" type="button" class="text-button" @click="resumeFollow"><el-icon><Aim /></el-icon>回到当前歌词</button><span v-else-if="lines.length">点击歌词，可跳转到对应进度</span><span v-else>纯文本歌词</span></div>
          </template>
        </section>
      </div>
      <footer class="listening-footer">
        <AdminPlaybackControls dark class="detail-controls" />
        <p v-if="state.audioError" class="audio-error" role="alert">{{ state.errorMessage || '播放失败，请重试或切换曲目。' }}</p>
      </footer>
    </div>
  </el-drawer>
</template>

<style>
.admin-now-playing.el-drawer { --el-drawer-padding-primary: 0; color: #eef9f2; background: #13291f; box-shadow: -20px 0 80px #00180e40; }
.admin-now-playing > .el-drawer__body { padding: 0; overflow: hidden; }
</style>

<style scoped>
.now-playing { display: flex; flex-direction: column; height: 100%; min-height: 0; overflow: hidden; background: radial-gradient(ellipse at 5% 20%, #39644b5c, transparent 56%), radial-gradient(ellipse at 100% 100%, #3f554333, transparent 50%), linear-gradient(135deg, #192f24, #101f19); }
.panel-header { display: flex; align-items: center; justify-content: space-between; flex-shrink: 0; gap: 12px; padding: 22px 28px; }
.panel-icon { display: grid; place-items: center; width: 36px; height: 36px; flex-shrink: 0; padding: 0; color: #ccddd3; background: #ffffff08; border: 1px solid #ffffff12; border-radius: 50%; font-size: 18px; cursor: pointer; transition: background .2s; }
.panel-icon:hover { color: #fff; background: #ffffff18; }
.panel-brand { display: flex; align-items: center; gap: 9px; color: #d8e6dd; font-size: 12px; letter-spacing: 1px; }
.panel-brand > span:last-child { color: #91aa9b; font-size: 11px; letter-spacing: 1.5px; }
.brand-divider { margin-inline: 4px; opacity: .3; }
.status-dot { height: 6px; width: 6px; border-radius: 50%; background: #829a8b; }
.status-dot.playing { background: #7ce5ac; box-shadow: 0 0 12px #7ce5ac60; }
.listening-content { display: grid; grid-template-columns: minmax(0, .95fr) minmax(0, 1.05fr); flex: 1; min-height: 0; width: 100%; max-width: 1260px; margin: 0 auto; gap: clamp(28px, 4vw, 64px); padding: 20px 48px 12px; }
.artwork-section { display: flex; flex-direction: column; justify-content: center; min-width: 0; min-height: 0; padding-block: 12px; }
.artwork { width: min(100%, 340px, 38vh); aspect-ratio: 1; flex-shrink: 0; position: relative; overflow: hidden; border: 1px solid #ffffff24; border-radius: 18px; background: #284537; box-shadow: 0 24px 54px #00000045, 0 2px 8px #0003; }
.artwork img { display: block; height: 100%; width: 100%; object-fit: cover; }
.artwork-fallback { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 18px; background: radial-gradient(circle at 25% 20%, #689f73, transparent 70%), linear-gradient(145deg, #345d46, #1b3729); }
.artwork-fallback .el-icon { font-size: 68px; color: #d4e9cf; }
.artwork-fallback span { font-size: 12px; color: #c2d9c4; letter-spacing: 4px; }
.track-heading { min-width: 0; margin-top: 30px; overflow: auto; scrollbar-width: thin; }
.eyebrow { color: #95b29e; font-size: 10px; letter-spacing: 2px; }
.track-heading h2 { margin: 10px 0 10px; color: #f5fcf7; font-size: clamp(24px, 2.4vw, 36px); line-height: 1.25; font-weight: 650; letter-spacing: -.6px; overflow-wrap: anywhere; }
.artist-name { margin: 0; color: #c7dace; font-size: 15px; line-height: 1.6; overflow-wrap: anywhere; }
.album-name { margin: 7px 0 0; color: #95ae9e; font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }
.genre-tags { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 18px; }
.genre-tags span { padding: 4px 9px; border: 1px solid #ffffff16; border-radius: 5px; color: #b7cdbd; font-size: 10px; }
.lyrics-section { display: flex; flex-direction: column; position: relative; min-width: 0; min-height: 0; }
.lyrics-toolbar { display: flex; align-items: center; flex-wrap: wrap; justify-content: space-between; flex-shrink: 0; gap: 10px; min-height: 36px; }
.lyrics-label { color: #d7e7dd; font-size: 12px; }
.live-label { margin-left: 10px; color: #88a18f; font-size: 10px; }
.lyrics-toolbar select { max-width: 100%; min-width: 0; padding: 6px 24px 6px 9px; border: 1px solid #ffffff18; border-radius: 6px; color: #c0d5c7; background: #ffffff08; font: inherit; font-size: 10px; cursor: pointer; color-scheme: dark; }
.lyrics-toolbar option { color: #d6e8dc; background: #1a3025; }
.translation-notice { flex-shrink: 0; margin: 10px 0 0; color: #a4bcac; font-size: 10px; line-height: 1.7; }
.lyric-viewport { flex: 1; position: relative; min-height: 0; overflow: auto; overscroll-behavior: contain; scrollbar-width: thin; scrollbar-color: #799d8433 transparent; mask-image: linear-gradient(to bottom, transparent, #000 9%, #000 89%, transparent); }
.timed-lyrics { padding: var(--lyric-inset, 100px) 4px; margin: 0; list-style: none; }
.timed-lyrics li { padding: 14px 0; color: #8fa697; transition: color .35s, opacity .35s; }
.timed-lyrics li.passed { color: #8fa697; opacity: .65; }
.timed-lyrics li[data-active="true"] { color: #c4f8d5; opacity: 1; }
.timed-lyrics button { display: block; width: 100%; padding: 0; border: 0; background: transparent; color: inherit; text-align: left; white-space: pre-wrap; overflow-wrap: anywhere; font: inherit; font-size: clamp(18px, 1.5vw, 23px); font-weight: 550; line-height: 1.75; cursor: pointer; transition: color .2s; }
.timed-lyrics li[data-active="true"] button { font-weight: 700; text-shadow: 0 0 28px #8edaa329; }
.timed-lyrics button:hover:enabled { color: #e8ffef; }
.timed-lyrics button:disabled { cursor: default; }
.lyric-original { display: block; }
.lyric-translation { display: block; margin-top: 5px; color: #a3bca9; font-size: .7em; font-weight: 400; line-height: 1.7; }
.timed-lyrics li[data-active="true"] .lyric-translation { color: #b4e7c3; }
.lyrics-follow { display: flex; align-items: center; justify-content: center; min-height: 40px; flex-shrink: 0; color: #8ca694; font-size: 10px; }
.text-button { display: inline-flex; align-items: center; gap: 6px; padding: 7px 12px; border: 1px solid #b7e4c629; border-radius: 20px; color: #b7ebc8; background: #a9dfb70a; font: inherit; font-size: 11px; cursor: pointer; }
.text-button:hover { background: #a9dfb71a; }
.plain-lyrics { padding: 34px 4px; color: #b5cdbd; }
.plain-hint { margin: 0 0 24px; color: #9bb8a5; font-size: 11px; }
.plain-lyrics pre { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; font: inherit; font-size: 18px; line-height: 2.3; }
.unsynced-translation { margin: 0 4px 28px; padding: 18px 16px; border: 1px solid #ffffff16; border-radius: 10px; background: #ffffff04; }
.unsynced-translation h3 { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 0 0 14px; color: #c3dccb; font-size: 12px; font-weight: 500; }
.unsynced-translation h3 span { color: #92ae9b; font-size: 10px; font-weight: 400; }
.unsynced-translation pre { margin: 0; color: #b2c9b9; white-space: pre-wrap; overflow-wrap: anywhere; font: inherit; font-size: 14px; line-height: 2; }
.lyric-state { display: flex; flex: 1; flex-direction: column; align-items: center; justify-content: center; gap: 14px; padding: 30px 8px; text-align: center; }
.lyric-state > .el-icon { padding: 16px; width: 64px; height: 64px; margin-bottom: 8px; border: 1px solid #ffffff10; border-radius: 18px; color: #aac8b3; font-size: 28px; }
.lyric-state strong { color: #c8dece; font-size: 15px; font-weight: 500; }
.lyric-state > span { max-width: 100%; color: #94b29d; font-size: 12px; line-height: 1.7; overflow-wrap: anywhere; }
.listening-footer { flex-shrink: 0; padding: 22px 48px max(28px, env(safe-area-inset-bottom)); background: #0b191321; border-top: 1px solid #ffffff0c; }
.detail-controls { max-width: 500px; margin-inline: auto; }
.audio-error { max-width: 600px; margin: 12px auto 0; color: #ffc0ad; text-align: center; font-size: 12px; overflow-wrap: anywhere; }
button:focus-visible, select:focus-visible, .lyric-viewport:focus-visible { outline: 2px solid #9aebba; outline-offset: 4px; }
.expanded .listening-content { gap: clamp(40px, 7vw, 120px); padding-inline: 80px; }
.expanded .artwork { width: min(100%, 430px, 43vh); }
.expanded .timed-lyrics button { font-size: clamp(21px, 2vw, 28px); }
@media (max-width: 760px) { .listening-content, .expanded .listening-content { padding-inline: 24px; gap: 24px; } .panel-header { padding: 18px 20px; } .track-heading { margin-top: 24px; } .listening-footer { padding: 18px 28px 24px; } .timed-lyrics button { font-size: 18px; } }
@media (max-width: 560px) { .panel-header { padding: 12px 16px; } .panel-brand { gap: 7px; font-size: 11px; } .listening-content, .expanded .listening-content { display: flex; flex-direction: column; gap: 22px; padding: 8px 24px 0; } .artwork-section { flex-direction: row; align-items: center; justify-content: flex-start; gap: 18px; padding: 0; flex-shrink: 0; } .artwork, .expanded .artwork { width: 104px; border-radius: 12px; } .artwork-fallback .el-icon { font-size: 32px; } .artwork-fallback span { display: none; } .track-heading { margin: 0; max-height: 120px; } .track-heading h2 { margin: 6px 0; font-size: 22px; } .artist-name { font-size: 12px; } .album-name { margin-top: 3px; font-size: 11px; } .eyebrow { font-size: 9px; letter-spacing: 1px; } .genre-tags { display: none; } .lyrics-section { flex: 1; } .lyrics-toolbar { min-height: 30px; } .timed-lyrics button, .expanded .timed-lyrics button { text-align: center; font-size: 21px; } .listening-footer { padding: 14px 24px max(18px, env(safe-area-inset-bottom)); } }
@media (max-height: 550px) and (min-width: 561px) { .panel-header { padding-block: 10px; } .listening-content { padding-top: 0; } .artwork { width: min(100%, 29vh); } .track-heading { margin-top: 14px; } .track-heading h2 { font-size: 24px; } .genre-tags { display: none; } .listening-footer { padding-block: 12px; } }
@media (prefers-reduced-motion: reduce) { .panel-icon, .timed-lyrics li, .timed-lyrics button { transition: none; } .is-loading { animation: none; } }
</style>
