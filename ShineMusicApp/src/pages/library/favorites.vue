<script setup lang="ts">
import PlayerBottomSpacer from '@/components/PlayerBottomSpacer.vue'
import PageState from '@/components/PageState.vue'
import TrackListHeader from '@/components/TrackListHeader.vue'
import PlayAllButton from '@/components/PlayAllButton.vue'
/**
 * 我的收藏页：已收藏曲目列表（红心曲库）。
 * 收藏状态来自 library 全局单例，进入时强制刷新一次，
 * 列表复用 TrackRow（自带红心/播放/不感兴趣能力）。
 */
import { ref } from 'vue'
import { onLoad } from '@dcloudio/uni-app'
import { useI18n } from 'vue-i18n'
import { Heart } from 'lucide-vue-next'
import EmptyState from '@/components/EmptyState.vue'
import PlayerBar from '@/components/PlayerBar.vue'
import TrackRow from '@/components/TrackRow.vue'
import { useFavorites } from '@/services/library'
import { isAuthenticated } from '@/services/session'
import { playQueue } from '@/services/player'

const { t } = useI18n()

const { favoriteTracks, loadFavorites } = useFavorites()
const loading = ref(true)
const loadError = ref(false)

async function load() {
  if (!isAuthenticated.value) {
    loading.value = false
    return
  }
  loading.value = true
  loadError.value = false
  try {
    await loadFavorites(true)
  } catch {
    loadError.value = true
  } finally {
    loading.value = false
  }
}

function goLogin() {
  uni.navigateTo({ url: '/pages/auth/login' })
}

function playAll() {
  if (isAuthenticated.value && !loading.value && !loadError.value && favoriteTracks.value.length) {
    playQueue(favoriteTracks.value)
  }
}

onLoad(() => void load())
</script>

<template>
  <view class="favorites-page">
    <PageState v-if="loading" class="page-state" :text="t('libraryPage.favLoading')" />
    <PageState v-else-if="loadError" class="page-state" :text="t('libraryPage.favLoadError')" />
    <template v-else>
      <EmptyState
        v-if="!isAuthenticated"
        :icon="Heart"
        :title="t('libraryPage.favLoginTitle')"
        :hint="t('libraryPage.favLoginCopy')"
        :action-text="t('libraryPage.goLogin')"
        @action="goLogin"
      />
      <EmptyState
        v-else-if="!favoriteTracks.length"
        :icon="Heart"
        :title="t('libraryPage.favEmptyTitle')"
        :hint="t('libraryPage.favEmptyCopy')"
      />
      <template v-else>
        <TrackListHeader class="list-head" variant="card" :label="t('catalog.trackCount', { count: favoriteTracks.length })">
          <template #actions>
            <PlayAllButton class="play-all" :label="t('catalogPage.playAll')" @play="playAll" />
          </template>
        </TrackListHeader>
        <TrackRow
          v-for="(track, index) in favoriteTracks"
          :key="track.id"
          :track="track"
          :index="index"
          :queue="favoriteTracks"
        />
      </template>
    </template>
    <PlayerBottomSpacer />
  </view>
  <PlayerBar />
</template>

<style lang="scss" scoped>
.favorites-page { min-height: 100vh; padding: 24rpx 40rpx 60rpx; background: var(--sm-page-bg); box-sizing: border-box; }
.page-state { --page-state-padding: 100rpx 20rpx; }
.list-head {
  --list-header-padding: 32rpx;
  --list-header-background: var(--sm-danger-soft);
  --list-header-border: var(--sm-danger-soft-border);
  --list-header-color: var(--sm-text);
  --list-header-font-size: 28rpx;
  --list-header-font-weight: 700;
}
.play-all {
  --play-all-gap: 12rpx;
  --play-all-padding: 12rpx 28rpx;
  --play-all-radius: var(--sm-radius-pill);
  --play-all-font-size: 24rpx;
  --play-all-font-weight: 400;
  --play-all-shadow: none;
}
</style>