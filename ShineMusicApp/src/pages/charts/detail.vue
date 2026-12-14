<script setup lang="ts">
import TrackListHeader from '@/components/TrackListHeader.vue'
import PlayAllButton from '@/components/PlayAllButton.vue'
import CoverArt from '@/components/CoverArt.vue'
import { computed, onUnmounted, ref, watchEffect } from 'vue'
import { onLoad, onPullDownRefresh } from '@dcloudio/uni-app'
import { useI18n } from 'vue-i18n'
import TrackRow from '@/components/TrackRow.vue'
import PlayerBar from '@/components/PlayerBar.vue'
import { getCharts, getExternalCharts, chartLabel, type MusicChart, type ExternalChart } from '@/services/charts'
import { playQueue } from '@/services/player'
import { resolveUrl } from '@/services/http'
import type { Track } from '@/types/music'
import { useCapabilities } from '@/services/capabilities'

const { t, locale } = useI18n()
const capabilities = useCapabilities()
const id = ref('')
const genre = ref('')
const source = ref<'site' | 'netease' | 'qq'>('site')
const chart = ref<MusicChart>()
const externalChart = ref<ExternalChart>()
const loading = ref(true)
const error = ref(false)
const onlyPlayable = ref(false)
let sequence = 0
const isExternal = computed(() => source.value !== 'site')
const title = computed(() => isExternal.value ? externalChart.value?.title : chart.value ? chartLabel(chart.value, t) : '')
const playableTracks = computed<Track[]>(() => isExternal.value
  ? (externalChart.value?.tracks ?? []).flatMap(entry => entry.track ? [entry.track] : [])
  : chart.value?.tracks ?? [])
const externalEntries = computed(() => (externalChart.value?.tracks ?? []).filter(entry => !onlyPlayable.value || entry.track))
const listLabel = computed(() => isExternal.value
  ? t('chartsPage.playableCount', { total: externalChart.value?.tracks.length ?? 0, count: playableTracks.value.length })
  : t('homePage.trackCount', { count: playableTracks.value.length }))
function formatDate(value: string | null | undefined) {
  if (!value) return t('chartsPage.unknownTime')
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return date.toLocaleString(locale.value, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}
async function load() {
  const request = ++sequence
  loading.value = true
  error.value = false
  try {
    if (source.value === 'site') {
      const charts = await getCharts(genre.value)
      if (request === sequence) chart.value = charts.find(item => item.id === id.value)
    } else {
      const charts = await getExternalCharts(source.value)
      if (request === sequence) externalChart.value = charts.find(item => item.id === id.value)
    }
  } catch {
    if (request === sequence) error.value = true
  } finally {
    if (request === sequence) loading.value = false
  }
}
function playAll() { if (playableTracks.value.length) playQueue(playableTracks.value) }
function requestSong() { uni.navigateTo({ url: '/pages/requests/index' }) }
onLoad(options => {
  id.value = String(options?.id ?? '')
  genre.value = String(options?.genre ?? '')
  source.value = options?.source === 'netease' || options?.source === 'qq' ? options.source : 'site'
  void load()
})
onUnmounted(() => { sequence++ })
onPullDownRefresh(async () => {
  try { await load() }
  finally { uni.stopPullDownRefresh() }
})
watchEffect(() => uni.setNavigationBarTitle({ title: title.value || t('homePage.chartsTitle') }))
</script>

<template>
  <view class="chart-page">
    <view v-if="loading" class="state" role="status">{{ t('homePage.loading') }}</view>
    <button v-if="error" class="retry" @tap="load">{{ t('app.error') }} · {{ t('app.retry') }}</button>
    <view v-if="!loading && !error && !chart && !externalChart" class="state">{{ t('homePage.chartMissing') }}</view>
    <template v-if="chart || externalChart">
      <text class="title">{{ title }}</text>
      <template v-if="isExternal && externalChart">
        <view class="chart-meta">
          <text class="source-name">{{ t(`chartsPage.${source}`) }}</text>
          <text v-if="externalChart.updatedAt">{{ t('chartsPage.updatedAt', { time: formatDate(externalChart.updatedAt) }) }}</text>
          <text v-else-if="externalChart.fetchedAt">{{ t('chartsPage.fetchedAt', { time: formatDate(externalChart.fetchedAt) }) }}</text>
        </view>
        <text class="description">{{ t('chartsPage.externalRules') }}</text>
        <view v-if="externalChart.stale" class="sync-notice" role="status">{{ t('chartsPage.stale') }}</view>
        <view v-if="externalChart.status === 'unavailable'" class="state">
          <text>{{ t('chartsPage.unavailable') }}</text>
          <button class="retry" @tap="load">{{ t('app.retry') }}</button>
        </view>
        <template v-else>
          <view class="list-tools">
            <view class="visibility-filters">
              <button :class="{ selected: !onlyPlayable }" :aria-pressed="!onlyPlayable" @tap="onlyPlayable = false">{{ t('chartsPage.allTracks') }}</button>
              <button :class="{ selected: onlyPlayable }" :aria-pressed="onlyPlayable" @tap="onlyPlayable = true">{{ t('chartsPage.playableOnly') }}</button>
            </view>
            <PlayAllButton :disabled="!playableTracks.length" :label="t('chartsPage.playAvailable')" :icon-size="15" :filled="false" @play="playAll" />
          </view>
          <text class="list-count">{{ listLabel }}</text>
          <view v-if="!externalEntries.length" class="state">{{ t(onlyPlayable ? 'chartsPage.noPlayable' : 'homePage.chartEmpty') }}</view>
          <template v-for="entry in externalEntries" :key="`${entry.rank}-${entry.sourceTrackId}`">
            <TrackRow v-if="entry.track" :track="entry.track" :index="entry.rank - 1" :queue="playableTracks" />
            <view v-else class="uncollected-row">
              <text class="entry-rank">{{ String(entry.rank).padStart(2, '0') }}</text>
              <view class="entry-cover"><CoverArt :size="96" :src="entry.artworkUrl ? resolveUrl(entry.artworkUrl) : ''" :seed="entry.title" :rounded="6" :icon-size="20" /></view>
              <view class="entry-copy">
                <text class="entry-title">{{ entry.title }}</text>
                <text class="entry-artist">{{ entry.artists.join(', ') }}<template v-if="entry.albumTitle"> · {{ entry.albumTitle }}</template></text>
                <text class="entry-status">{{ t('chartsPage.uncollected') }}</text>
              </view>
              <button v-if="capabilities.capabilities.songRequests" class="request-button" :aria-label="t('chartsPage.requestSong') + ' ' + entry.title" @tap="requestSong">{{ t('chartsPage.requestSong') }}</button>
            </view>
          </template>
        </template>
      </template>
      <template v-else-if="chart">
        <text class="description">{{ chartLabel(chart, t, true) }}</text>
        <text v-if="genre" class="genre">{{ genre }}</text>
        <TrackListHeader class="list-heading" :label="listLabel">
          <template #actions>
            <PlayAllButton v-if="playableTracks.length" :label="t('daily.play')" :icon-size="16" :filled="false" @play="playAll" />
          </template>
        </TrackListHeader>
        <view v-if="!playableTracks.length" class="state">{{ t('homePage.chartEmpty') }}</view>
        <TrackRow v-for="(track, index) in playableTracks" :key="track.id" :track="track" :index="index" :queue="playableTracks" />
      </template>
    </template>
  </view>
  <PlayerBar />
</template>

<style scoped lang="scss">
.chart-page { box-sizing: border-box; min-height: 100vh; max-width: 940px; margin: auto; padding: 28px 24px 160px; color: var(--sm-text); background: var(--sm-page-bg); }
button { margin: 0; color: inherit; line-height: 1.5; }
button::after { border: 0; }
button:focus-visible { outline: 2px solid var(--sm-accent); outline-offset: 3px; }
button[disabled] { opacity: .45; }
.title { display: block; font-size: 30px; line-height: 1.2; font-weight: 750; letter-spacing: -.025em; overflow-wrap: anywhere; }
.chart-meta { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 14px; margin-top: 16px; font-size: 11px; color: var(--sm-text-2); }
.source-name { color: var(--sm-text); font-weight: 600; }
.description { display: block; max-width: 65ch; margin-top: 14px; color: var(--sm-text-2); line-height: 1.7; font-size: 12px; }
.sync-notice { margin-top: 18px; padding: 12px 14px; border-radius: 12px; background: var(--sm-warn-soft); color: var(--sm-text); font-size: 12px; line-height: 1.6; }
.list-heading { --list-header-padding: 0; --list-header-gap: 16px; --list-header-margin: 28px 0 8px; --list-header-font-size: 12px; }
.list-tools { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 14px; margin: 28px 0 14px; }
.visibility-filters { display: flex; gap: 6px; }
.visibility-filters button { padding: 7px 11px; border-radius: 18px; font-size: 11px; background: var(--sm-surface); color: var(--sm-text-2); }
.visibility-filters .selected { background: var(--sm-text); color: var(--sm-bg); }
.chart-page :deep(.play-all-button) { --play-all-padding: 9px 14px; --play-all-font-size: 12px; --play-all-font-weight: 500; --play-all-shadow: none; }
.list-count { display: block; margin-bottom: 8px; color: var(--sm-text-2); font-size: 11px; }
.retry { margin: 16px 0; padding: 10px 16px; border-radius: 20px; background: var(--sm-surface); color: var(--sm-accent); font-size: 12px; }
.state { padding: 32px 0; font-size: 13px; line-height: 1.7; color: var(--sm-text-2); }
.genre { display: inline-block; margin-top: 16px; padding: 7px 14px; border-radius: 24px; font-size: 12px; background: var(--sm-surface); color: var(--sm-text-2); }
.uncollected-row { display: flex; gap: 12px; align-items: center; padding: 12px 0; border-bottom: 1px solid var(--sm-divider); }
.entry-rank { flex: none; width: 20px; font: italic 18px Georgia,serif; color: var(--sm-text-3); }
.entry-cover { flex: none; width: 48px; height: 48px; }
.entry-copy { flex: 1; min-width: 0; }
.entry-title { display: block; font-size: 13px; font-weight: 600; overflow-wrap: anywhere; }
.entry-artist { display: block; margin-top: 4px; font-size: 11px; color: var(--sm-text-2); overflow-wrap: anywhere; }
.entry-status { display: block; margin-top: 4px; font-size: 10px; color: var(--sm-text-2); }
.request-button { flex: none; padding: 8px 10px; border-radius: 18px; background: var(--sm-surface); color: var(--sm-text-2); font-size: 11px; }
@media(max-width:360px) { .chart-page { padding-right: 16px; padding-left: 16px; }.uncollected-row { gap: 8px; }.entry-cover { width: 40px; height: 40px; }.request-button { padding: 7px 8px; } }
</style>
