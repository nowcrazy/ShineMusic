<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { onShow } from '@dcloudio/uni-app'
import { useI18n } from 'vue-i18n'
import { ArrowLeft, Bell, ChevronRight, Compass, Disc3, Heart, History, Library, ListMusic, MicVocal, Play, Plus, Search, Shapes, ListOrdered, UserRound } from 'lucide-vue-next'
import CoverArt from '@/components/CoverArt.vue'
import TrackRow from '@/components/TrackRow.vue'
import PlayerBar from '@/components/PlayerBar.vue'
import ProfileDrawer from '@/components/ProfileDrawer.vue'
import CatalogDirectory from '@/components/CatalogDirectory.vue'
import PersonalLibrary from '@/components/PersonalLibrary.vue'
import ChartBrowser from '@/components/ChartBrowser.vue'
import ContentState from '@/components/ContentState.vue'
import EmptyMusicState from '@/components/EmptyMusicState.vue'
import { getHomeFeed, peekHomeFeedCache, searchTracks } from '@/services/catalog'
import { getDailyRecommendations, peekDailyCache } from '@/services/recommend'
import { API_PREFIX, http, resolveUrl } from '@/services/http'
import { createPlaylist, getPlaylists, loadFavorites } from '@/services/library'
import { loadSavedCollections, savedCollections, savedCollectionsTotal, savedCollectionsLoading, savedCollectionsError, savingCollectionIds, toggleSavedCollection } from '@/services/saved-collections'
import { currentUser, isAuthenticated } from '@/services/session'
import { currentAvatarSource } from '@/services/avatar'
import { useCapabilities } from '@/services/capabilities'
import { refreshUnreadCount, unreadCount } from '@/services/notifications'
import { usePlayer } from '@/services/player'
import type { ApiCollectionSummary, ApiPlaylistSummary, Track } from '@/types/music'
import { ApiAlbumSummaryContract, ApiArtistSummaryContract, ApiPageResultContract } from '@/services/api-contracts'

const { t } = useI18n()
const capabilities = useCapabilities()
const { state: playerState } = usePlayer()
const tabs = ['为你', '发现', '曲库', '我的'] as const
const activeTab = ref<string>('为你')
const visitedTabs = ref<string[]>(['为你'])
const refreshingTab = ref<string | null>(null)
const chartBrowsers = ref<InstanceType<typeof ChartBrowser>[]>([])
const catalogDirectories = ref<InstanceType<typeof CatalogDirectory>[]>([])
async function exploreCharts() {
  setTab('为你')
  await nextTick()
  chartBrowsers.value.forEach(component => component.explore())
}
const labels: Record<string,string> = { '为你':'chartsPage.title', '发现':'homePage.tabDiscover', '曲库':'homePage.tabLibrary', '我的':'homePage.tabMine' }
const tabLabel = (tab: string) => t(labels[tab])
const drawerVisible = ref(false)
const avatarLetter = computed(() => currentUser.value?.displayName?.slice(0,1).toUpperCase() || 'S')
const unreadLabel = computed(() => unreadCount.value > 99 ? '99+' : String(unreadCount.value))
const goPage = (url: string) => uni.navigateTo({ url })
const goLogin = () => goPage('/pages/auth/login')
const onAvatarTap = () => { drawerVisible.value = true }
function onBellTap() { if (!isAuthenticated.value) goLogin(); else goPage('/pages/notifications/index') }
const collections = ref<readonly ApiCollectionSummary[]>([])
const recentTracks = ref<Track[]>([])
const displayCollections = computed(() => collections.value.filter(item => item.trackCount > 0))
const showAllCollections = ref(false)
const homeLoading = ref(false), loadError = ref(false)
let homeSequence = 0
async function loadHome() {
  if (homeLoading.value) return
  const seq = ++homeSequence
  homeLoading.value = true
  try { const home = await getHomeFeed(true); if (seq === homeSequence) { collections.value = home.collections; recentTracks.value = home.recentlyAdded; loadError.value = false } }
  catch { if (seq === homeSequence) loadError.value = true }
  finally { if (seq === homeSequence) homeLoading.value = false }
}
const dailyTracks = ref<Track[]>([]), dailyLoading = ref(false), dailyError = ref(false)
let dailySequence = 0
async function loadDaily() {
  if (dailyLoading.value) return
  const seq = ++dailySequence
  dailyLoading.value = true
  try { const result = await getDailyRecommendations(undefined, true); if (seq === dailySequence) { dailyTracks.value = result.tracks; dailyError.value = false } }
  catch { if (seq === dailySequence) dailyError.value = true }
  finally { if (seq === dailySequence) dailyLoading.value = false }
}
const goDaily = () => goPage('/pages/recommend/daily')
const coverOf = (collection: ApiCollectionSummary) => collection.artworkUrl ? resolveUrl(collection.artworkUrl) : ''
const goCollection = (collection: ApiCollectionSummary) => goPage(`/pages/catalog/collection?id=${encodeURIComponent(collection.id)}`)
const goAllSongs = () => goPage('/pages/catalog/tracks?sort=recent')
const albumPreview = computed(() => {
  const seen = new Set<string>()
  return recentTracks.value.filter(track => { if (!track.albumId || seen.has(track.albumId)) return false; seen.add(track.albumId); return true }).slice(0,2)
})
type Directory = 'artists' | 'albums' | 'genres'
const directory = ref<Directory | null>(null)
const directoryKeys = { artists:'homeDesign.artists', albums:'homeDesign.albums', genres:'homeDesign.styles' }
function openDirectory(mode: Directory) { directory.value = mode; query.value = '' }
const artistPreview = ref<{ id:string; name:string } | null>(null)
const artistError = ref(false)
const artistLoading = ref(false)
let artistSequence = 0
let discoverLoaded = false
async function loadArtist() {
  if (artistLoading.value) return
  const seq = ++artistSequence
  artistLoading.value = true
  try {
    const result = await http.get(`${API_PREFIX}/artists?page=1&pageSize=1`, ApiPageResultContract(ApiArtistSummaryContract), false)
    if (seq === artistSequence) { artistPreview.value = result.items[0] ?? null; artistError.value = false }
  } catch { if (seq === artistSequence) artistError.value = true }
  finally { if (seq === artistSequence) artistLoading.value = false }
}
const discoverFailed = computed(() => loadError.value && dailyError.value && artistError.value && !displayCollections.value.length && !dailyTracks.value.length && !artistPreview.value)
const discoverBusy = computed(() => homeLoading.value || dailyLoading.value || artistLoading.value)
const discoverEmpty = computed(() => !discoverBusy.value && !loadError.value && !dailyError.value && !artistError.value && !displayCollections.value.length && !dailyTracks.value.length && !artistPreview.value)
async function retryDiscover() {
  if (discoverBusy.value) return
  await Promise.allSettled([loadHome(), loadDaily(), loadArtist()])
}

// Search is isolated from the finite library overview; stale requests cannot replace newer results.
const query = ref(''), searchResults = ref<Track[]>([]), searchPending = ref(false), searchError = ref(false), searched = ref(false)
const searchArtists = ref<{id:string;name:string}[]>([]), searchAlbums = ref<{id:string;title:string}[]>([])
let searchTimer: ReturnType<typeof setTimeout> | undefined, searchSequence = 0
function runSearch() {
  const seq = ++searchSequence
  if (searchTimer) clearTimeout(searchTimer)
  const keyword = query.value.trim()
  searchError.value = false; searched.value = false
  searchResults.value = []; searchArtists.value = []; searchAlbums.value = []
  searchPending.value = !!keyword
  if (!keyword) return
  searchTimer = setTimeout(() => void executeSearch(seq, keyword),280)
}
async function executeSearch(seq = ++searchSequence, keyword = query.value.trim()) {
    if (searchTimer) clearTimeout(searchTimer)
    if (!keyword) return
    searchPending.value = true
    const q = encodeURIComponent(keyword)
    const results = await Promise.allSettled([
      searchTracks(keyword),
      http.get(`${API_PREFIX}/artists?q=${q}&page=1&pageSize=5`, ApiPageResultContract(ApiArtistSummaryContract), false),
      http.get(`${API_PREFIX}/albums?q=${q}&page=1&pageSize=5`, ApiPageResultContract(ApiAlbumSummaryContract), false),
    ])
    if (seq !== searchSequence) return
    if (results[0].status === 'fulfilled') searchResults.value = results[0].value
    if (results[1].status === 'fulfilled') searchArtists.value = [...results[1].value.items]
    if (results[2].status === 'fulfilled') searchAlbums.value = [...results[2].value.items]
    searchError.value = results.some(result => result.status === 'rejected')
    searched.value = true; searchPending.value = false
}
watch(query, runSearch)
const searchEmpty = computed(() => !searchResults.value.length && !searchArtists.value.length && !searchAlbums.value.length)
function openSearch() { setTab('曲库'); directory.value = null; searchFocused.value = true }
const searchFocused = ref(false)
onUnmounted(() => { if (searchTimer) clearTimeout(searchTimer); ++searchSequence; ++homeSequence; ++dailySequence; ++artistSequence })

const myPlaylists = ref<readonly ApiPlaylistSummary[]>([])
const libraryLoading = ref(false), libraryError = ref(false)
const mineView = ref<'overview'|'personal'|'saved'|'playlists'>('overview')
const personalLibraries = ref<InstanceType<typeof PersonalLibrary>[]>([])
let librarySequence = 0
async function loadLibrary(force = false) {
  if (!isAuthenticated.value || libraryLoading.value) return
  const seq = ++librarySequence, userId = currentUser.value?.id
  libraryLoading.value = true; libraryError.value = false
  try {
    await Promise.allSettled([
      ...(capabilities.capabilities.editorialCollections ? [loadSavedCollections(force)] : []),
      loadFavorites(force),
      (async () => {
        if (!capabilities.capabilities.userCollections) return
        try { const result = await getPlaylists(); if (seq === librarySequence && userId === currentUser.value?.id) myPlaylists.value = result.items }
        catch { if (seq === librarySequence) libraryError.value = true }
      })(),
    ])
  }
  catch { if (seq === librarySequence) libraryError.value = true }
  finally { if (seq === librarySequence) libraryLoading.value = false }
}
function setTab(tab: string) {
  if (activeTab.value === tab) return
  if (!visitedTabs.value.includes(tab)) visitedTabs.value.push(tab)
  activeTab.value = tab
  if (tab === '我的') void loadLibrary()
  if (tab === '发现' && !discoverLoaded) { discoverLoaded = true; void loadArtist() }
}
async function refreshTab(tab: string) {
  if (refreshingTab.value !== null || activeTab.value !== tab) return
  refreshingTab.value = tab
  try {
    if (tab === '为你') await Promise.allSettled(chartBrowsers.value.map(component => component.refresh()))
    else if (tab === '发现') await retryDiscover()
    else if (tab === '曲库') {
      if (directory.value) await Promise.allSettled(catalogDirectories.value.map(component => component.refresh()))
      else if (query.value.trim()) await executeSearch()
      else await loadHome()
    } else {
      await Promise.allSettled([
        loadLibrary(true), refreshUnreadCount(),
        ...personalLibraries.value.map(component => component.refresh()),
      ])
    }
  } finally { refreshingTab.value = null }
}
const goPlaylist = (playlist: ApiPlaylistSummary) => goPage(`/pages/playlist/detail?id=${encodeURIComponent(playlist.id)}`)
async function refreshSaved() { try { await loadSavedCollections(true) } catch { /* retry stays visible */ } }
async function unsaveCollection(collection: ApiCollectionSummary) { try { await toggleSavedCollection(collection) } catch { uni.showToast({ title:t('homePage.operationFailed'),icon:'none' }) } }
const createSheetVisible = ref(false), newPlaylistName = ref(''), creatingPlaylist = ref(false)
function openCreatePlaylist() { newPlaylistName.value = ''; createSheetVisible.value = true }
function closeCreatePlaylist() { if (!creatingPlaylist.value) createSheetVisible.value = false }
async function confirmCreatePlaylist() {
  const name = newPlaylistName.value.trim()
  if (!name || creatingPlaylist.value) return
  creatingPlaylist.value = true
  const userId = currentUser.value?.id
  try { await createPlaylist(name); if (userId !== currentUser.value?.id) return; createSheetVisible.value = false; uni.showToast({title:t('homePage.playlistCreated'),icon:'none'}); await loadLibrary() }
  catch { uni.showToast({title:t('homePage.createFailed'),icon:'none'}) }
  finally { creatingPlaylist.value = false }
}
watch(() => currentUser.value?.id, () => {
  ++librarySequence; libraryLoading.value = false; myPlaylists.value = []; mineView.value = 'overview'; createSheetVisible.value = false
  ++dailySequence; dailyLoading.value = false; dailyError.value = false; dailyTracks.value = []; void loadDaily()
  if (activeTab.value === '我的') void loadLibrary()
})
onShow(() => { if (activeTab.value === '我的') { void loadLibrary(); personalLibraries.value.forEach(component => void component.refresh()) }; void refreshUnreadCount() })
onMounted(() => {
  const home = peekHomeFeedCache(); if (home) { collections.value = home.collections; recentTracks.value = home.recentlyAdded }
  const daily = peekDailyCache(); if (daily) dailyTracks.value = daily.tracks
  void loadHome(); void loadDaily()
})
</script>

<template>
  <view class="app-shell">
    <template v-for="tab in tabs" :key="tab">
      <scroll-view v-if="visitedTabs.includes(tab)" v-show="activeTab === tab" class="page-scroll" :data-testid="`home-panel-${tab}`" scroll-y :show-scrollbar="false" :refresher-enabled="refreshingTab === null || refreshingTab === tab" :refresher-triggered="refreshingTab === tab" refresher-background="transparent" @refresherrefresh="refreshTab(tab)">
        <view class="topbar">
          <view class="title-lockup">
            <button v-if="tab === tabs[2] && directory" class="icon-button" :aria-label="t('homeDesign.back')" @tap="directory = null"><ArrowLeft :size="21" /></button>
            <button v-if="tab === tabs[3] && mineView !== 'overview'" class="icon-button" :aria-label="t('homeDesign.back')" @tap="mineView = 'overview'"><ArrowLeft :size="21" /></button>
            <text class="page-title">{{ tab === tabs[2] && directory ? t(directoryKeys[directory]) : tab === tabs[3] && mineView !== 'overview' ? t(mineView === 'personal' ? 'homeDesign.mine' : mineView === 'saved' ? 'homeDesign.saved' : 'homePage.myPlaylists') : tabLabel(tab) }}</text>
          </view>
          <view class="topbar-actions">
            <button v-if="tab !== tabs[3] && tab !== tabs[2]" class="icon-button" :aria-label="t('app.search')" @tap="openSearch"><Search :size="20" /></button>
            <button v-if="tab === tabs[3]" class="icon-button bell-wrap" :aria-label="t('nav.notifications')" @tap="onBellTap"><Bell :size="20" /><text v-if="unreadCount" class="bell-badge">{{ unreadLabel }}</text></button>
            <button class="avatar" :aria-label="t('homePage.settings')" @tap="onAvatarTap"><image v-if="currentAvatarSource" class="avatar-img" :src="currentAvatarSource" mode="aspectFill" /><text v-else>{{ avatarLetter }}</text></button>
          </view>
        </view>

        <ChartBrowser v-if="tab === tabs[0]" ref="chartBrowsers" />

        <view v-else-if="tab === tabs[1]" class="page-content discover-content">
          <ContentState v-if="discoverFailed" :title="t('contentState.discoverTitle')" :description="t('contentState.discoverHint')" :busy="discoverBusy" @retry="retryDiscover" />
          <EmptyMusicState v-else-if="discoverEmpty" :title="t('contentState.quietDiscover')" :description="t('contentState.quietDiscoverHint')"><button class="empty-primary" @tap="exploreCharts">{{ t('contentState.browseCharts') }}<ChevronRight :size="15" /></button></EmptyMusicState>
          <template v-else>
          <ContentState v-if="loadError" compact :title="t(displayCollections.length ? 'contentState.cachedHint' : 'contentState.collectionsTitle')" :description="t(displayCollections.length ? 'contentState.cachedDescription' : 'contentState.failureHint')" :busy="homeLoading" @retry="loadHome" />
          <ContentState v-else-if="homeLoading && !displayCollections.length" mode="loading" :title="t('homePage.loading')" />
          <button v-if="displayCollections[0]" class="editorial-hero" @tap="goCollection(displayCollections[0])">
            <view class="hero-art"><CoverArt eager :src="coverOf(displayCollections[0])" :seed="displayCollections[0].title" :rounded="20" :icon-size="64" /></view><view class="hero-shade" />
            <view class="hero-copy"><text class="hero-label">{{ t('homeDesign.featured') }}</text><text class="hero-title">{{ displayCollections[0].title }}</text><text class="hero-description">{{ displayCollections[0].description || t('homePage.trackCount', {count:displayCollections[0].trackCount}) }}</text></view><view class="hero-play"><Play :size="19" /></view>
          </button>
          <template v-if="displayCollections.length > 1">
            <view class="section-heading"><text class="section-title">{{ t('homeDesign.today') }}</text><button v-if="displayCollections.length > 3 && !showAllCollections" class="text-action" @tap="showAllCollections = true">{{ t('homeDesign.all') }}<ChevronRight :size="13" /></button></view>
            <view class="collection-shelf"><button v-for="collection in showAllCollections ? displayCollections.slice(1) : displayCollections.slice(1,3)" :key="collection.id" class="shelf-card" @tap="goCollection(collection)"><view class="shelf-cover"><CoverArt :src="coverOf(collection)" :seed="collection.title" :rounded="12" :icon-size="32" /></view><text class="shelf-title">{{ collection.title }}</text><text class="muted">{{ t('homePage.trackCount',{count:collection.trackCount}) }}</text></button></view>
          </template>
          <view v-if="dailyTracks.length || dailyLoading || dailyError" class="section-heading"><text class="section-title">{{ t('homeDesign.picks') }}</text><button v-if="dailyTracks.length" class="text-action" @tap="goDaily">{{ t('homeDesign.all') }}<ChevronRight :size="13" /></button></view>
          <ContentState v-if="dailyError" compact :title="t(dailyTracks.length ? 'contentState.cachedHint' : 'contentState.dailyTitle')" :description="t('contentState.failureHint')" :busy="dailyLoading" @retry="loadDaily" />
          <ContentState v-else-if="dailyLoading && !dailyTracks.length" mode="loading" :title="t('homePage.loading')" />
          <TrackRow v-for="track in dailyTracks.slice(0,2)" :key="track.id" class="overview-track" :track="track" :queue="dailyTracks" :show-heart="false" />
          <view v-if="artistPreview" class="artist-section"><view class="section-heading"><text class="section-title">{{ t('homeDesign.artist') }}</text></view><button class="artist-card" @tap="goPage(`/pages/catalog/artist?id=${encodeURIComponent(artistPreview.id)}`)"><view class="artist-portrait"><MicVocal :size="27" /></view><view class="track-copy"><text class="track-title">{{ artistPreview.name }}</text><text class="muted">{{ t('homeDesign.artistHint') }}</text><text class="artist-link">{{ t('homeDesign.viewArtist') }}</text></view><ChevronRight :size="16" /></button></view>
          <ContentState v-if="artistError" compact :title="t(artistPreview ? 'contentState.cachedHint' : 'contentState.artistTitle')" :description="t('contentState.failureHint')" :busy="artistLoading" @retry="loadArtist" />
          <ContentState v-else-if="artistLoading && !artistPreview" mode="loading" :title="t('homePage.loading')" />
          </template>
        </view>

        <view v-else-if="tab === tabs[2]" class="page-content library-wrap">
          <CatalogDirectory v-if="directory" ref="catalogDirectories" :mode="directory" />
          <template v-else>
            <view class="search-box"><Search :size="18" /><input v-model="query" :focus="searchFocused" confirm-type="search" :placeholder="t('homeDesign.search')" :aria-label="t('homeDesign.search')" @blur="searchFocused = false" /></view>
            <template v-if="query.trim()">
              <view v-if="searchPending" class="state-text" role="status">{{ t('homePage.searching') }}</view><ContentState v-if="searchError" compact :title="t('contentState.searchTitle')" :description="t('contentState.failureHint')" :busy="searchPending" @retry="runSearch" /><view v-if="searched && searchEmpty && !searchError" class="state-text">{{ t('homePage.noMatch') }}</view>
              <template v-if="searchResults.length"><view class="section-heading"><text class="section-title">{{ t('homeDesign.searchSongs') }}</text></view><TrackRow v-for="track in searchResults" :key="track.id" :track="track" :queue="searchResults" /></template>
              <template v-if="searchArtists.length"><view class="section-heading"><text class="section-title">{{ t('homeDesign.artists') }}</text></view><button v-for="artist in searchArtists" :key="artist.id" class="directory-link" @tap="goPage(`/pages/catalog/artist?id=${encodeURIComponent(artist.id)}`)">{{ artist.name }}<ChevronRight :size="16" /></button></template>
              <template v-if="searchAlbums.length"><view class="section-heading"><text class="section-title">{{ t('homeDesign.albums') }}</text></view><button v-for="album in searchAlbums" :key="album.id" class="directory-link" @tap="goPage(`/pages/catalog/album?id=${encodeURIComponent(album.id)}`)">{{ album.title }}<ChevronRight :size="16" /></button></template>
            </template>
            <template v-else>
              <view class="directory-entries"><button @tap="goAllSongs"><ListMusic :size="23" /><text>{{ t('homeDesign.songs') }}</text></button><button @tap="openDirectory('artists')"><MicVocal :size="23" /><text>{{ t('homeDesign.artists') }}</text></button><button @tap="openDirectory('albums')"><Disc3 :size="23" /><text>{{ t('homeDesign.albums') }}</text></button><button @tap="openDirectory('genres')"><Shapes :size="23" /><text>{{ t('homeDesign.styles') }}</text></button></view>
              <view class="library-recent"><view v-if="recentTracks.length || loadError || homeLoading" class="section-heading"><text class="section-title">{{ t('homePage.recentlyAdded') }}</text><button v-if="recentTracks.length" class="text-action" @tap="goAllSongs">{{ t('homeDesign.all') }}<ChevronRight :size="13" /></button></view><ContentState v-if="loadError" compact :title="t(recentTracks.length ? 'contentState.cachedHint' : 'contentState.recentTitle')" :description="t('contentState.failureHint')" :busy="homeLoading" @retry="loadHome" /><ContentState v-else-if="homeLoading && !recentTracks.length" mode="loading" :title="t('homePage.loading')" /><EmptyMusicState v-else-if="!recentTracks.length" :title="t('contentState.quietLibrary')" :description="t('contentState.quietLibraryHint')"><button class="empty-primary" @tap="exploreCharts">{{ t('contentState.browseCharts') }}<ChevronRight :size="15" /></button><button v-if="capabilities.capabilities.userUploads" class="empty-secondary" @tap="isAuthenticated ? goPage('/pages/library/upload') : goLogin()">{{ t('contentState.uploadMusic') }}</button></EmptyMusicState><TrackRow v-for="track in recentTracks.slice(0,3)" :key="track.id" class="overview-track" :track="track" :queue="recentTracks" :show-heart="false" /></view>
              <template v-if="albumPreview.length"><view class="section-heading"><text class="section-title">{{ t('homeDesign.libraryAlbums') }}</text><button class="text-action" @tap="openDirectory('albums')">{{ t('homeDesign.all') }}<ChevronRight :size="13" /></button></view><view class="collection-shelf album-shelf"><button v-for="album in albumPreview" :key="album.albumId!" class="shelf-card" @tap="goPage(`/pages/catalog/album?id=${encodeURIComponent(album.albumId!)}`)"><view class="shelf-cover"><CoverArt :src="album.cover" :seed="album.album" :rounded="12" :icon-size="32" /></view><text class="shelf-title">{{ album.album }}</text><text class="muted">{{ album.artist }}</text></button></view></template>
            </template>
          </template>
        </view>

        <view v-else class="page-content mine-content">
          <PersonalLibrary v-if="mineView === 'personal'" ref="personalLibraries" />
          <template v-else-if="!isAuthenticated"><view class="login-card"><view class="guest-identity"><view class="profile-avatar"><UserRound :size="28" :stroke-width="1.5" /></view><view class="track-copy"><text class="profile-name">{{ t('identityDesign.signedOut') }}</text><text class="muted">{{ t('identityDesign.syncHint') }}</text></view></view><button class="login-button" @tap="goLogin">{{ t('identityDesign.signIn') }}</button></view><view class="personal-entries"><button @tap="goLogin"><Heart :size="24" /><text>{{ t('homePage.favoriteMusic') }}</text></button><button @tap="goLogin"><History :size="24" /><text>{{ t('nav.playHistory') }}</text></button><button @tap="mineView = 'personal'"><Library :size="24" /><text>{{ t('homeDesign.mine') }}</text></button></view></template>
          <view v-else-if="mineView === 'saved'" class="saved-collections"><view v-if="savedCollectionsLoading" class="state-text">{{ t('homePage.loading') }}</view><ContentState v-else-if="savedCollectionsError" compact :title="t(savedCollections.length ? 'contentState.cachedHint' : 'contentState.savedTitle')" :description="t('contentState.failureHint')" :busy="savedCollectionsLoading" @retry="refreshSaved" /><view v-else-if="!savedCollections.length" class="state-text">{{ t('homePage.savedEmpty') }}</view><view v-for="collection in savedCollections" :key="collection.id" class="saved-row"><button class="saved-link" @tap="goCollection(collection)"><view class="saved-cover"><CoverArt :size="96" :src="coverOf(collection)" :seed="collection.title" :rounded="10" /></view><view class="track-copy"><text class="track-title">{{ collection.title }}</text><text class="muted">{{ t('homePage.trackCount',{count:collection.trackCount}) }}</text></view></button><button class="icon-button unsave" :disabled="savingCollectionIds.size > 0" :aria-label="t('homePage.unsaveCollection') + ' ' + collection.title" @tap="unsaveCollection(collection)"><Heart :size="18" fill="currentColor" /></button></view></view>
          <template v-else>
            <template v-if="mineView === 'overview'"><button class="profile-card" @tap="goPage('/pages/profile/index')"><view class="profile-avatar"><image v-if="currentAvatarSource" class="avatar-img" :src="currentAvatarSource" mode="aspectFill" /><text v-else>{{ avatarLetter }}</text></view><view class="track-copy"><text class="profile-name">{{ currentUser?.displayName }}</text><text class="muted">{{ t('homeDesign.edit') }}</text></view></button><view class="personal-entries"><button @tap="goPage('/pages/library/favorites')"><Heart :size="24" /><text>{{ t('homePage.favoriteMusic') }}</text></button><button @tap="goPage('/pages/history/index')"><History :size="24" /><text>{{ t('nav.playHistory') }}</text></button><button @tap="mineView = 'personal'"><Library :size="24" /><text>{{ t('homeDesign.mine') }}</text></button></view></template>
            <view v-if="capabilities.capabilities.userCollections" class="library-block"><view class="section-heading"><text class="section-title">{{ t('homePage.myPlaylists') }}</text><view class="playlist-heading-actions"><button class="icon-button" :aria-label="t('homePage.createPlaylist')" @tap="openCreatePlaylist"><Plus :size="20" /></button></view></view><view v-if="libraryLoading && !myPlaylists.length" class="state-text">{{ t('homePage.loading') }}</view><ContentState v-else-if="libraryError" compact :title="t(myPlaylists.length ? 'contentState.cachedHint' : 'contentState.playlistsTitle')" :description="t('contentState.failureHint')" :busy="libraryLoading" @retry="loadLibrary" /><EmptyMusicState v-else-if="!myPlaylists.length" :title="t('contentState.quietPlaylists')" :description="t('contentState.quietPlaylistsHint')"><button class="empty-primary" @tap="openCreatePlaylist"><Plus :size="16" />{{ t('homePage.createPlaylist') }}</button></EmptyMusicState><view class="playlist-grid"><button v-for="playlist in mineView === 'playlists' ? myPlaylists : myPlaylists.slice(0,3)" :key="playlist.id" class="playlist-tile" @tap="goPlaylist(playlist)"><view class="playlist-tile-cover"><CoverArt :size="96" :src="playlist.artworkUrl ? resolveUrl(playlist.artworkUrl) : ''" :seed="playlist.name" :rounded="10" :icon-size="26" /></view><view class="track-copy"><text class="playlist-tile-name">{{ playlist.name }}</text><text class="muted">{{ t('homePage.trackCount',{count:playlist.trackCount}) }}</text></view><ChevronRight :size="16" /></button></view><button v-if="mineView === 'overview' && myPlaylists.length > 3" class="directory-link" @tap="mineView = 'playlists'">{{ t('homeDesign.morePlaylists') }}<ChevronRight :size="16" /></button></view>
            <button v-if="mineView === 'overview' && capabilities.capabilities.editorialCollections" class="saved-entry" @tap="mineView = 'saved'"><text>{{ t('homeDesign.saved') }}</text><view><text class="muted">{{ savedCollectionsTotal || '' }}</text><ChevronRight :size="16" /></view></button>
          </template>
        </view>
        <view class="bottom-spacer" :class="{'has-player':playerState.currentTrack}" />
      </scroll-view>
    </template>
    <PlayerBar :with-tabbar="true" />
    <ProfileDrawer v-model="drawerVisible" />
    <view class="tabbar"><button v-for="tab in tabs" :key="tab" class="tab-item" :class="{active:activeTab === tab}" :aria-current="activeTab === tab ? 'page' : undefined" @tap="setTab(tab)"><ListOrdered v-if="tab === tabs[0]" :size="20" /><Compass v-else-if="tab === tabs[1]" :size="20" /><Library v-else-if="tab === tabs[2]" :size="20" /><UserRound v-else :size="20" /><text>{{ tabLabel(tab) }}</text></button></view>
    <view v-if="createSheetVisible" class="sheet-mask" @tap="closeCreatePlaylist"><view class="sheet-dialog" @tap.stop><text class="sheet-title">{{ t('homePage.createPlaylist') }}</text><input v-model="newPlaylistName" class="sheet-input" maxlength="60" :placeholder="t('homePage.playlistNamePlaceholder')" :focus="true" confirm-type="done" @confirm="confirmCreatePlaylist" /><view class="sheet-actions"><button class="sheet-btn ghost" :disabled="creatingPlaylist" @tap="closeCreatePlaylist">{{ t('homePage.cancel') }}</button><button class="sheet-btn primary" :disabled="creatingPlaylist || !newPlaylistName.trim()" @tap="confirmCreatePlaylist">{{ t(creatingPlaylist ? 'homePage.creating' : 'homePage.createBtn') }}</button></view></view></view>
  </view>
</template>

<style scoped lang="scss">
.empty-primary { display:flex; align-items:center; gap:8px; min-height:44px; padding:10px 16px; background:var(--sm-accent); color:var(--sm-accent-ink); border-radius:24px; font-size:13px; }
.empty-secondary { min-height:44px; padding:10px 4px; color:var(--sm-text-2); font-size:13px; }
.app-shell { width:100%; min-height:100vh; background:var(--sm-page-bg); color:var(--sm-text); }
.page-scroll { height:100vh; height:100dvh; }
button { margin:0; padding:0; background:transparent; color:inherit; font:inherit; line-height:1.5; text-align:left; border-radius:8px; }
button::after { border:0; }
button:focus-visible,input:focus-visible { outline:2px solid var(--sm-accent); outline-offset:3px; }
.topbar { padding:calc(env(safe-area-inset-top) + 24px) 24px 22px; display:flex; align-items:center; justify-content:space-between; gap:10px; }
.title-lockup { display:flex; align-items:center; gap:8px; min-width:0; }
.page-title { font-size:28px; font-weight:600; overflow-wrap:anywhere; }
.topbar-actions { display:flex; align-items:center; gap:7px; flex:none; }
.icon-button { min-width:44px; min-height:44px; display:flex; align-items:center; justify-content:center; border-radius:50%; }
.avatar { width:32px; height:32px; flex:none; border-radius:50%; display:grid; place-items:center; background:var(--sm-avatar-bg); color:var(--sm-cover-ink); font-size:13px; }
.avatar-img { width:100%; height:100%; border-radius:50%; }
.bell-wrap { position:relative; }.bell-badge { position:absolute; top:0; right:0; background:var(--sm-danger); color:var(--sm-accent-ink); font-size:9px; border-radius:10px; padding:0 3px; }
.page-content { padding:0 24px; }
.section-heading { display:flex; align-items:center; justify-content:space-between; gap:12px; margin:26px 0 13px; }.section-heading.first { margin-top:0; }
.section-title { font-size:18px; font-weight:600; }
.text-action { display:flex; align-items:center; gap:2px; font-size:11px; color:var(--sm-text-2); padding:7px 0 7px 6px; min-height:44px; box-sizing:border-box; flex:none; }
.muted { display:block; font-size:11px; line-height:1.6; color:var(--sm-text-2); margin-top:4px; overflow-wrap:anywhere; }
.track-copy { flex:1; min-width:0; }
.track-title { display:block; font-size:13px; font-weight:500; overflow-wrap:anywhere; }
.editorial-hero { position:relative; width:100%; min-height:200px; isolation:isolate; display:flex; align-items:flex-end; padding:25px 22px; box-sizing:border-box; border-radius:14px; overflow:hidden; background:var(--sm-hero-bg); color:white; }
.hero-art,.hero-shade { position:absolute; inset:0; z-index:-1; }.hero-shade { background:var(--sm-hero-shade); }
.hero-copy { min-width:0; padding-right:42px; }.hero-label { display:block; font-size:11px; margin-bottom:18px; opacity:.9; }
.hero-title { display:block; font:28px/1.35 Georgia,'Songti SC',serif; overflow-wrap:anywhere; }.hero-description { display:block; font-size:11px; line-height:1.6; margin-top:10px; }
.hero-play { position:absolute; bottom:22px; right:19px; width:42px; height:42px; display:grid; place-items:center; border-radius:50%; background:var(--sm-accent); color:var(--sm-accent-ink); }
.collection-shelf { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:14px; }.shelf-card { width:100%; min-width:0; }.shelf-cover { width:100%; aspect-ratio:1.25; }.album-shelf .shelf-cover { aspect-ratio:1; }.shelf-title { display:block; margin-top:9px; font-size:13px; font-weight:500; overflow-wrap:anywhere; }
.overview-track :deep(.tr-duration),.overview-track :deep(.tr-more) { display:none; }.overview-track { border:0; padding:8px 0; }.overview-track :deep(.tr-cover) { width:44px; height:44px; }.overview-track :deep(.tr-title) { font-weight:500; }
.artist-card { display:flex; align-items:center; gap:14px; width:100%; }.artist-portrait { width:64px; height:64px; border-radius:50%; display:grid; place-items:center; background:var(--sm-surface); color:var(--sm-text-2); flex:none; }.artist-link { display:block; color:var(--sm-text-2); margin-top:6px; font-size:11px; }
.search-box { display:flex; align-items:center; gap:10px; padding:13px; border-radius:10px; background:var(--sm-surface); color:var(--sm-text-2); margin-bottom:23px; }.search-box input { min-width:0; flex:1; font-size:13px; color:var(--sm-text); }
.directory-entries,.personal-entries { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:5px; padding:0 0 23px; border-bottom:1px solid var(--sm-divider); }.directory-entries button,.personal-entries button { display:flex; flex-direction:column; align-items:center; justify-content:center; gap:10px; min-height:62px; font-size:11px; }
.directory-link { display:flex; align-items:center; justify-content:space-between; gap:12px; width:100%; padding:17px 0; border-bottom:1px solid var(--sm-divider); border-radius:0; font-size:13px; }
.profile-card { display:flex; gap:14px; align-items:center; width:100%; margin-bottom:26px; }.profile-avatar { width:58px; height:58px; flex:none; border-radius:50%; display:grid; place-items:center; background:var(--sm-avatar-bg); color:var(--sm-cover-ink); font:26px Georgia,serif; }.profile-name { display:block; font-size:21px; font-weight:500; overflow-wrap:anywhere; }.personal-entries { grid-template-columns:repeat(3,minmax(0,1fr)); }.personal-entries button:first-child { color:var(--sm-accent); }.personal-entries text { color:var(--sm-text); }
.playlist-heading-actions { display:flex; }.playlist-tile { display:flex; gap:14px; align-items:center; width:100%; padding:10px 0; }.playlist-tile-cover { width:57px; height:57px; flex:none; }.playlist-tile-name { display:block; font-size:13px; font-weight:500; overflow-wrap:anywhere; }
.saved-entry { display:flex; align-items:center; justify-content:space-between; gap:12px; width:100%; padding:15px; border:1px solid var(--sm-divider); border-radius:10px; font-size:13px; margin-top:24px; }.saved-entry > view { display:flex; align-items:center; gap:10px; }.saved-entry .muted { margin:0; }.saved-row { display:flex; align-items:center; gap:8px; }.saved-link { display:flex; align-items:center; gap:12px; padding:10px 0; flex:1; min-width:0; }.saved-cover { width:57px; height:57px; flex:none; }.unsave { color:var(--sm-accent); flex:none; }
.state-text { padding:20px 0; font-size:13px; line-height:1.7; color:var(--sm-text-2); }.login-card { display:flex; flex-direction:column; gap:24px; padding:16px 0 28px; }.guest-identity { display:flex; align-items:center; gap:16px; }.guest-identity .muted { font-size:13px; margin-top:7px; }.login-button { padding:12px 20px; background:var(--sm-accent); color:var(--sm-accent-ink); text-align:center; border-radius:24px; font-size:14px; }
.tabbar { position:fixed; z-index:3; bottom:0; left:0; right:0; display:flex; height:56px; padding:0 16px env(safe-area-inset-bottom); background:var(--sm-tabbar-bg); backdrop-filter:blur(16px); }.tab-item { display:flex; flex:1; flex-direction:column; align-items:center; justify-content:center; gap:5px; min-width:0; font-size:10px; color:var(--sm-text-3); }.tab-item.active { color:var(--sm-accent); }.bottom-spacer { height:calc(85px + env(safe-area-inset-bottom)); }.bottom-spacer.has-player { height:calc(156px + env(safe-area-inset-bottom)); }
.sheet-mask { position:fixed; inset:0; z-index:60; display:flex; align-items:center; justify-content:center; padding:24px; background:var(--sm-mask); }.sheet-dialog { width:100%; max-width:440px; padding:24px; border-radius:12px; background:var(--sm-bg-soft); }.sheet-title { display:block; font-size:20px; }.sheet-input { box-sizing:border-box; height:48px; margin-top:20px; padding:0 12px; background:var(--sm-surface); border:1px solid var(--sm-border); border-radius:8px; font-size:14px; }.sheet-actions { display:flex; gap:12px; margin-top:24px; }.sheet-btn { flex:1; padding:12px; text-align:center; font-size:14px; }.sheet-btn.ghost { background:var(--sm-surface); }.sheet-btn.primary { background:var(--sm-accent); color:var(--sm-accent-ink); }
@media(min-width:800px) { .app-shell { max-width:760px; margin:auto; }.page-content { padding-left:32px; padding-right:32px; }.topbar { padding-left:32px; padding-right:32px; }.editorial-hero { min-height:260px; }.tabbar { left:max(0px,calc((100vw - 760px) / 2)); right:max(0px,calc((100vw - 760px) / 2)); }.shelf-cover { aspect-ratio:1.7; } }
@media(max-width:360px) { .topbar,.page-content { padding-left:18px; padding-right:18px; }.page-title { font-size:26px; }.section-title { font-size:17px; } }
</style>
