<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronRight, Play } from 'lucide-vue-next'
import CoverArt from './CoverArt.vue'
import ContentState from './ContentState.vue'
import EmptyMusicState from './EmptyMusicState.vue'
import { chartLabel, getCharts, getExternalCharts, type MusicChart, type ExternalChart, type ExternalSource } from '@/services/charts'
import { playTrack, playQueue } from '@/services/player'
import { resolveUrl } from '@/services/http'
import type { Track } from '@/types/music'

const { t, locale } = useI18n()
type Source = 'site' | ExternalSource
const sources: Source[] = ['site', 'netease', 'qq']
const source = ref<Source>('netease')
const siteCharts = ref<MusicChart[]>([])
const externalCharts = ref<ExternalChart[]>([])
const loading = ref(true), error = ref(false), showAll = ref(false)
let sequence = 0
let loadingSource: Source | null = null
const externalCache = new Map<ExternalSource, ExternalChart[]>()
const hasContent = computed(() => source.value === 'site' ? siteCharts.value.length > 0 : externalCharts.value.length > 0)
const siteOrder = ['weekly-plays', 'favorites', 'new-arrivals', 'all-time-plays']
const orderedSite = computed(() => [...siteCharts.value].sort((a, b) => siteOrder.indexOf(a.id) - siteOrder.indexOf(b.id)))
const shownSite = computed(() => showAll.value ? orderedSite.value : orderedSite.value.filter(chart => chart.id !== 'all-time-plays'))
const siteEmpty = computed(() => siteCharts.value.length > 0 && siteCharts.value.filter(chart => chart.id !== 'new-arrivals').every(chart => !chart.tracks.length))
const siteLibraryEmpty = computed(() => !siteCharts.value.some(chart => chart.tracks.length))
async function load() {
  if (loading.value && loadingSource === source.value) return
  const seq = ++sequence, selected = source.value
  loading.value = true; loadingSource = selected
  try {
    if (selected === 'site') {
      const charts = await getCharts()
      if (seq === sequence) { siteCharts.value = charts; error.value = false }
    } else {
      const charts = await getExternalCharts(selected)
      if (seq === sequence) { externalCache.set(selected, charts); externalCharts.value = charts; error.value = false }
    }
  } catch { if (seq === sequence) error.value = true }
  finally { if (seq === sequence) { loading.value = false; loadingSource = null } }
}
function select(value: Source) {
  if (source.value === value) return
  source.value = value; showAll.value = false
  error.value = false
  externalCharts.value = value === 'site' ? [] : externalCache.get(value) ?? []
  try { uni.setStorageSync('shine-music.chart-source', value) } catch { /* optional preference */ }
  void load()
}
function open(id: string) { uni.navigateTo({ url: `/pages/charts/detail?id=${encodeURIComponent(id)}${source.value === 'site' ? '' : `&source=${source.value}`}` }) }
function playable(chart: ExternalChart): Track[] { return chart.tracks.flatMap(entry => entry.track ? [entry.track] : []) }
function cover(src: string | null | undefined) { return src ? resolveUrl(src) : '' }
function date(value: string) {
  const parsed = new Date(value)
  return Number.isNaN(parsed.getTime()) ? value : parsed.toLocaleDateString(locale.value, { month: 'short', day: 'numeric' })
}
function count(chart: MusicChart, id: string) {
  const entry = chart.entries?.find(row => row.trackId === id)
  if (entry?.listenerCount != null) return t('chartsPage.listeners', { count: entry.listenerCount })
  if (entry?.favoriteCount != null) return t('chartsPage.favorites', { count: entry.favoriteCount })
  return ''
}
onMounted(() => {
  try { const saved = uni.getStorageSync('shine-music.chart-source'); if (sources.includes(saved)) source.value = saved } catch { /* default source */ }
  void load()
})
onUnmounted(() => { sequence++ })
defineExpose({ refresh: load, explore: () => select('netease') })
</script>

<template>
  <view class="charts">
    <view class="source-tabs" role="group" :aria-label="t('chartsPage.title')">
      <button v-for="item in sources" :key="item" :class="{ selected: source === item }" :aria-pressed="source === item" @tap="select(item)">{{ t(`chartsPage.${item}`) }}</button>
    </view>
    <text class="source-intro">{{ t(source === 'site' ? 'chartsPage.siteIntro' : 'chartsPage.externalIntro') }}</text>
    <ContentState v-if="error" :title="t(hasContent ? 'contentState.cachedHint' : 'contentState.chartsTitle')" :description="hasContent ? undefined : t('contentState.failureHint')" :compact="hasContent" :busy="loading" @retry="load" />
    <view v-else-if="loading && !hasContent" class="loading-state" role="status"><view class="loading-line" /><text>{{ t('homePage.loading') }}</text><view v-for="row in 3" :key="row" class="loading-row"><view class="loading-cover" /><view class="loading-copy"><view /><view /></view></view></view>
    <view v-else-if="loading" class="refresh-status" role="status">{{ t('contentState.retrying') }}</view>
    <template v-if="hasContent || (!loading && !error)">
    <template v-if="source === 'site'">
      <EmptyMusicState v-if="siteLibraryEmpty" :title="t('contentState.quietCharts')" :description="t('contentState.quietChartsHint')"><button class="empty-primary" @tap="select('netease')">{{ t('contentState.browseNetease') }}<ChevronRight :size="15" /></button><button class="empty-secondary" @tap="select('qq')">{{ t('contentState.browseQq') }}</button></EmptyMusicState>
      <text v-else-if="siteEmpty" class="empty-note">{{ t('chartsPage.emptySite') }}</text>
      <view v-for="chart in siteLibraryEmpty ? [] : shownSite.filter(item => item.tracks.length)" :key="chart.id" class="chart-section" :class="{ 'lead-section': chart.id === 'weekly-plays' }">
        <view class="section-head"><button class="heading-link" @tap="open(chart.id)"><text class="chart-title">{{ chartLabel(chart, t) }}</text><ChevronRight :size="18" /></button><button v-if="chart.tracks.length" class="play-chart" :aria-label="t('daily.play') + ' ' + chartLabel(chart,t)" @tap="playQueue(chart.tracks)"><Play :size="15" /></button></view>
        <text class="chart-rule">{{ chartLabel(chart, t, true) }}</text>
        <view v-if="!chart.tracks.length" class="empty-chart">{{ t('chartsPage.emptyChart') }}</view>
        <button v-for="(track, rank) in chart.tracks.slice(0,3)" :key="track.id" class="preview-row" :aria-label="track.title + ' ' + track.artist" @tap="playTrack(track,chart.tracks)">
          <text class="rank" :class="{ 'top-rank': rank === 0 }">{{ String(rank + 1).padStart(2,'0') }}</text>
          <view class="preview-cover"><CoverArt :size="96" :src="track.cover" :seed="track.title" :rounded="7" :icon-size="20" /></view>
          <view class="track-copy"><text class="track-title">{{ track.title }}</text><text class="artist">{{ track.artist }}</text></view>
          <text v-if="count(chart,track.id)" class="metric">{{ count(chart,track.id) }}</text><Play v-else :size="14" class="row-play" />
        </button>
        <button v-if="chart.tracks.length > 3" class="see-all" @tap="open(chart.id)">{{ t('chartsPage.openChart') }}<ChevronRight :size="13" /></button>
      </view>
      <button v-if="!showAll && orderedSite.some(chart => chart.id === 'all-time-plays' && chart.tracks.length)" class="more-charts" @tap="showAll = true">{{ t('chartsPage.moreCharts') }}<ChevronRight :size="15" /></button>
    </template>
    <template v-else>
      <ContentState v-if="!externalCharts.length" mode="empty" :title="t('contentState.chartsEmpty')" />
      <view v-for="(chart, chartIndex) in externalCharts" :key="chart.id" class="chart-section external-section" :class="{ 'lead-section': chartIndex === 0 }">
        <view class="section-head"><button class="heading-link" @tap="open(chart.id)"><text class="chart-title">{{ chart.title }}</text><ChevronRight :size="18" /></button><button v-if="playable(chart).length" class="play-chart" :aria-label="t('chartsPage.playAvailable') + ' ' + chart.title" @tap="playQueue(playable(chart))"><Play :size="15" /></button></view>
        <view class="chart-meta"><text>{{ chart.status === 'unavailable' ? t('chartsPage.unavailable') : t('chartsPage.playableCount', { total: chart.tracks.length, count: playable(chart).length }) }}</text><text v-if="chart.updatedAt">{{ t('chartsPage.updatedAt', {time:date(chart.updatedAt)}) }}</text><text v-else-if="chart.fetchedAt">{{ t('chartsPage.fetchedAt',{time:date(chart.fetchedAt)}) }}</text></view>
        <view v-if="chart.stale" class="sync-notice">{{ t('chartsPage.stale') }}</view>
        <button v-if="chart.status === 'unavailable'" class="retry" :disabled="loading" @tap="load">{{ t(loading ? 'contentState.retrying' : 'contentState.retry') }}</button>
        <template v-else>
          <button v-for="entry in chart.tracks.slice(0,3)" :key="`${entry.rank}-${entry.sourceTrackId}`" class="preview-row" @tap="open(chart.id)">
            <text class="rank" :class="{ 'top-rank': entry.rank === 1 }">{{ String(entry.rank).padStart(2,'0') }}</text>
            <view class="preview-cover"><CoverArt :size="96" :src="cover(entry.artworkUrl)" :seed="entry.title" :rounded="7" :icon-size="20" /></view>
            <view class="track-copy"><text class="track-title">{{ entry.title }}</text><text class="artist">{{ entry.artists.join(', ') }}</text></view>
            <text v-if="!entry.track" class="uncollected">{{ t('chartsPage.uncollected') }}</text><Play v-else :size="14" class="row-play" />
          </button>
          <button class="see-all" @tap="open(chart.id)">{{ t('chartsPage.openChart') }}<ChevronRight :size="13" /></button>
        </template>
      </view>
    </template>
    </template>
  </view>
</template>

<style scoped lang="scss">
.empty-primary { display:flex; align-items:center; gap:8px; min-height:44px; padding:10px 16px; background:var(--sm-accent); color:var(--sm-accent-ink); border-radius:24px; font-size:13px; }
.empty-secondary { min-height:44px; padding:10px 4px; color:var(--sm-text-2); font-size:13px; }
.charts { padding:0 24px; color:var(--sm-text); }
button { margin:0; padding:0; background:transparent; color:inherit; text-align:left; font:inherit; line-height:1.5; border-radius:8px; }
button::after { border:0; }
button:focus-visible { outline:2px solid var(--sm-accent); outline-offset:3px; }
button:active { opacity:.7; }
.source-tabs { display:flex; gap:6px; padding:4px; background:var(--sm-surface); border-radius:12px; }
.source-tabs button { flex:1; min-height:44px; padding:8px 5px; text-align:center; font-size:13px; color:var(--sm-text-2); }
.source-tabs .selected { background:var(--sm-text); color:var(--sm-bg); }
.source-intro { display:block; margin:14px 0 24px; font-size:12px; line-height:1.7; color:var(--sm-text-2); }
.chart-section { padding:22px 0; border-top:1px solid var(--sm-border); }
.chart-section:first-of-type { padding-top:0; border-top:0; }
.lead-section { padding:20px 16px 12px; margin-bottom:8px; border:0; border-radius:12px; background:var(--sm-muted-soft); }
.section-head { display:flex; align-items:center; gap:12px; }
.heading-link { display:flex; flex:1; align-items:center; justify-content:space-between; gap:10px; min-height:40px; min-width:0; }
.heading-link > svg { flex:none; color:var(--sm-text-2); }
.chart-title { font-size:19px; font-weight:650; overflow-wrap:anywhere; }
.lead-section .chart-title { font-size:23px; }
.play-chart { display:grid; place-items:center; width:36px; height:36px; border-radius:50%; background:var(--sm-accent); color:var(--sm-accent-ink); flex:none; }
.chart-rule { display:block; margin:4px 0 12px; font-size:11px; line-height:1.7; color:var(--sm-text-2); max-width:65ch; }
.chart-meta { display:flex; justify-content:space-between; flex-wrap:wrap; gap:4px 12px; margin:2px 0 12px; color:var(--sm-text-2); font-size:10px; line-height:1.7; }
.preview-row { width:100%; display:flex; align-items:center; gap:10px; min-height:64px; padding:8px 0; box-sizing:border-box; }
.rank { width:22px; flex:none; color:var(--sm-text-2); font:italic 19px Georgia,serif; font-variant-numeric:tabular-nums; }
.top-rank { color:var(--sm-accent); }
.preview-cover { width:42px; height:42px; flex:none; }
.track-copy { min-width:0; flex:1; }
.track-title { display:block; font-size:13px; font-weight:550; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.artist { display:block; margin-top:4px; color:var(--sm-text-2); font-size:10px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.metric,.uncollected { max-width:82px; flex:none; color:var(--sm-text-2); font-size:10px; text-align:right; }
.row-play { color:var(--sm-text-2); flex:none; }
.see-all { display:flex; align-items:center; justify-content:center; gap:3px; width:100%; min-height:40px; font-size:11px; color:var(--sm-text-2); }
.empty-chart { padding:20px 0; font-size:12px; color:var(--sm-text-2); }
.empty-note,.sync-notice { display:block; padding:12px 14px; margin-bottom:16px; border-radius:12px; font-size:12px; line-height:1.7; background:var(--sm-surface); color:var(--sm-text-2); }
.sync-notice { margin:10px 0; background:var(--sm-warn-soft); }
.retry { min-height:44px; padding:10px 0; font-size:13px; color:var(--sm-accent); }
.state,.loading-state { padding:32px 0; color:var(--sm-text-2); font-size:13px; line-height:1.7; }
.loading-line { height:3px; width:48px; margin-bottom:16px; background:var(--sm-accent); border-radius:3px; }
.loading-row { display:flex; gap:12px; align-items:center; padding:14px 0; }
.loading-cover { width:44px; height:44px; border-radius:7px; background:var(--sm-surface); }
.loading-copy { flex:1; }.loading-copy view { height:12px; width:68%; border-radius:4px; background:var(--sm-surface); }.loading-copy view + view { margin-top:10px; width:40%; height:9px; }
.refresh-status { padding:0 0 16px; font-size:12px; color:var(--sm-text-2); }
.more-charts { display:flex; align-items:center; justify-content:space-between; width:100%; padding:16px 0; border-top:1px solid var(--sm-border); color:var(--sm-text-2); font-size:12px; }
@media(min-width:800px) { .charts { max-width:820px; margin:0 auto; padding:0 32px; } .lead-section { padding:24px; } .preview-row { min-height:72px; } }
@media(max-width:360px) { .charts { padding:0 16px; } .source-tabs button { font-size:12px; } .metric { max-width:60px; } }
</style>
