<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronRight, Music2, UserRound } from 'lucide-vue-next'
import { getGenres } from '@/services/catalog'
import { API_PREFIX, http } from '@/services/http'
import type { ApiAlbumSummary, ApiArtistSummary, ApiPageResult } from '@/types/api.generated'
import { ApiAlbumSummaryContract, ApiArtistSummaryContract, ApiPageResultContract } from '@/services/api-contracts'

const props = defineProps<{
  mode: 'artists' | 'albums' | 'genres'
  /** Reuse the homepage genre data when available instead of requesting it again. */
  genres?: readonly string[]
}>()
const { t } = useI18n()
type Entry = { id: string; label: string }
const entries = ref<Entry[]>([])
const loading = ref(false)
const error = ref(false)
const page = ref(0)
const total = ref(0)
const pageSize = 20
let sequence = 0
const canLoadMore = computed(() => props.mode !== 'genres' && entries.value.length < total.value)

async function load(reset = true, preserve = false) {
  if (!reset && loading.value) return
  const request = ++sequence
  const mode = props.mode
  const nextPage = reset ? 1 : page.value + 1
  loading.value = true
  error.value = false
  if (reset && !preserve) { entries.value = []; total.value = 0; page.value = 0 }
  try {
    let items: Entry[]
    let count: number
    if (mode === 'genres') {
      // An empty parent value can also mean its initial request failed. Give the
      // directory its own request/retry path rather than treating it as final.
      const genres = props.genres?.length ? props.genres : await getGenres()
      items = genres.map(genre => ({ id: genre, label: genre }))
      count = items.length
    } else if (mode === 'artists') {
      const result = await http.get<ApiPageResult<ApiArtistSummary>>(
        `${API_PREFIX}/artists?page=${nextPage}&pageSize=${pageSize}`, ApiPageResultContract(ApiArtistSummaryContract), false,
      )
      items = result.items.map(item => ({ id: item.id, label: item.name }))
      count = result.total
    } else {
      const result = await http.get<ApiPageResult<ApiAlbumSummary>>(
        `${API_PREFIX}/albums?page=${nextPage}&pageSize=${pageSize}`, ApiPageResultContract(ApiAlbumSummaryContract), false,
      )
      items = result.items.map(item => ({ id: item.id, label: item.title }))
      count = result.total
    }
    if (request !== sequence) return
    entries.value = reset ? items : [...entries.value, ...items]
    page.value = nextPage
    // An empty page ends pagination even if the catalog changed between requests.
    total.value = items.length ? count : entries.value.length
  } catch {
    if (request === sequence) error.value = true
  } finally {
    if (request === sequence) loading.value = false
  }
}

defineExpose({ refresh: () => load(true, true) })

function open(entry: Entry) {
  if (props.mode === 'genres') {
    uni.navigateTo({ url: `/pages/catalog/tracks?genre=${encodeURIComponent(entry.id)}&title=${encodeURIComponent(entry.label)}` })
  } else {
    const page = props.mode === 'artists' ? 'artist' : 'album'
    uni.navigateTo({ url: `/pages/catalog/${page}?id=${encodeURIComponent(entry.id)}` })
  }
}

watch(() => props.mode, () => { void load() }, { immediate: true })
watch(() => props.genres, () => { if (props.mode === 'genres') void load() })
onBeforeUnmount(() => { sequence++ })
</script>

<template>
  <view class="catalog-directory">
    <view v-if="loading && !entries.length" class="directory-state" role="status">{{ t('catalogDirectory.loading') }}</view>
    <view v-else-if="!error && !entries.length" class="directory-state">{{ t(`catalogDirectory.empty.${mode}`) }}</view>
    <view v-if="entries.length" :class="{ 'genre-grid': mode === 'genres' }">
      <button v-for="entry in entries" :key="entry.id" class="directory-entry" :class="{ 'genre-entry': mode === 'genres' }" @tap="open(entry)">
        <view v-if="mode !== 'genres'" class="entry-icon" :class="{ 'artist-icon': mode === 'artists' }"><UserRound v-if="mode === 'artists'" :size="21" /><Music2 v-else :size="21" /></view>
        <text class="entry-label">{{ entry.label }}</text>
        <ChevronRight :size="16" class="entry-chevron" />
      </button>
    </view>
    <button v-if="error" class="directory-action" @tap="load(!entries.length)">{{ t('catalogDirectory.loadFailed') }} · {{ t('catalogDirectory.retry') }}</button>
    <button v-else-if="canLoadMore" class="directory-action" :disabled="loading" @tap="load(false)">{{ t(loading ? 'catalogDirectory.loading' : 'catalogDirectory.loadMore') }}</button>
    <button v-else-if="!loading && !entries.length" class="directory-action" @tap="load()">{{ t('catalogDirectory.refresh') }}</button>
  </view>
</template>

<style scoped lang="scss">
.catalog-directory { color: var(--sm-text); }
button { margin: 0; color: inherit; line-height: 1.5; }
button::after { border: 0; }
button:focus-visible { outline: 2px solid var(--sm-accent); outline-offset: 3px; }
.directory-entry { display: flex; align-items: center; gap: 14px; width: 100%; min-height: 72px; padding: 14px 0; background: transparent; text-align: left; border-bottom: 1px solid var(--sm-divider); border-radius: 0; }
.entry-icon { display: grid; place-items: center; width: 44px; height: 44px; flex: none; border-radius: 7px; background: var(--sm-surface-2); color: var(--sm-text-2); }
.artist-icon { border-radius: 50%; }
.entry-label { flex: 1; min-width: 0; font-size: 14px; overflow-wrap: anywhere; }
.entry-chevron { flex: none; color: var(--sm-text-3); }
.genre-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
.genre-entry { min-height: 76px; padding: 18px 14px; border: 0; border-radius: 10px; background: var(--sm-surface-2); }
.directory-state { padding: 32px 0; color: var(--sm-text-2); font-size: 13px; }
.directory-action { width: 100%; margin-top: 20px; padding: 12px; border-radius: 8px; background: var(--sm-surface-2); color: var(--sm-accent); font-size: 13px; }
.directory-action[disabled] { opacity: .6; }
</style>
