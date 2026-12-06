<script setup lang="ts">
import PlayerBottomSpacer from '@/components/PlayerBottomSpacer.vue'
import PageState from '@/components/PageState.vue'
import TrackListHeader from '@/components/TrackListHeader.vue'
/**
 * 通用曲目列表页：按条件展示曲目并支持触底分页加载。
 * 进入参数（onLoad query，均可选）：
 * - genre：风格名（同时作为导航栏标题，title 可覆盖）；title：导航栏标题；
 * - artistId / albumId：按艺人或专辑过滤；sort：title | duration | recent。
 * 对应后端接口：services/catalog.getTracks（分页查询，每页 pageSize=20）。
 */
import { ref } from 'vue'
import { onLoad, onReachBottom } from '@dcloudio/uni-app'
import TrackRow from '@/components/TrackRow.vue'
import PlayerBar from '@/components/PlayerBar.vue'
import { getTracks, type TrackQuery } from '@/services/catalog'
import type { Track } from '@/types/music'

// 列表与分页状态：当前曲目 / 首屏加载 / 加载更多 / 失败态 / 当前页码 / 每页条数 / 总条数 / 查询条件
const tracks = ref<readonly Track[]>([])
const loading = ref(true)
const loadingMore = ref(false)
const loadError = ref(false)
const page = ref(1)
const pageSize = 20
const total = ref(0)
const query = ref<TrackQuery>({ page: 1, pageSize, sort: 'recent' })
let requestVersion = 0

/**
 * 解析 onLoad query 组装查询条件并设置导航栏标题，随后加载第一页
 * @param options query：genre / title / artistId / albumId / sort
 */
onLoad((options) => {
  if (options?.genre) {
    query.value.genre = decodeURIComponent(options.genre)
    uni.setNavigationBarTitle({ title: query.value.genre })
  }
  if (options?.title) uni.setNavigationBarTitle({ title: decodeURIComponent(options.title) })
  if (options?.artistId) query.value.artistId = options.artistId
  if (options?.albumId) query.value.albumId = options.albumId
  if (options?.sort === 'title' || options?.sort === 'duration' || options?.sort === 'recent') {
    query.value.sort = options.sort
  }
  void load()
})

/**
 * 加载第一页：用 query 条件请求并覆盖列表
 * 关键副作用：失败置 loadError；结束后关闭首屏 loading
 */
async function load() {
  const version = ++requestVersion
  loading.value = true
  loadError.value = false
  page.value = 1
  try {
    const result = await getTracks({ ...query.value, page: 1 })
    if (version !== requestVersion) return
    tracks.value = result.items
    total.value = result.total
  } catch {
    if (version === requestVersion) loadError.value = true
  } finally {
    if (version === requestVersion) loading.value = false
  }
}

function selectSort(sort: 'recent' | 'title') {
  if (query.value.sort === sort || loading.value || loadingMore.value) return
  query.value.sort = sort
  void load()
}

/**
 * 触底分页加载：正在加载或已加载全部时跳过；页码 +1 后请求下一页并追加
 * 关键副作用：请求失败时回滚页码（下次触底可重试同一页）
 */
onReachBottom(async () => {
  if (loading.value || loadError.value || loadingMore.value || tracks.value.length >= total.value) return
  loadingMore.value = true
  try {
    page.value += 1
    const result = await getTracks({ ...query.value, page: page.value })
    tracks.value = [...tracks.value, ...result.items] // 追加下一页结果
  } catch {
    page.value -= 1 // 失败回滚页码
  } finally {
    loadingMore.value = false
  }
})
</script>

<template>
  <view class="list-page">
    <!-- 加载中 / 失败状态 -->
    <PageState v-if="loading" class="state-text" :text="$t('catalogPage.loading')" />
    <view v-else-if="loadError" class="state-text">
      <PageState :text="$t('catalogPage.tracksUnavailable')" />
      <button class="state-retry" @tap="load">{{ $t('app.retry') }}</button>
    </view>
    <template v-else>
      <!-- 列表头部：总数 -->
      <TrackListHeader class="list-head" variant="card" :label="$t('catalogPage.totalCount', { count: total })" />
      <view class="list-sort" role="group" :aria-label="$t('homePage.publicLibrarySortRecent')">
        <button :class="{ selected: query.sort === 'recent' }" :aria-pressed="query.sort === 'recent'" :disabled="loadingMore" @tap="selectSort('recent')">{{ $t('homePage.publicLibrarySortRecent') }}</button>
        <button :class="{ selected: query.sort === 'title' }" :aria-pressed="query.sort === 'title'" :disabled="loadingMore" @tap="selectSort('title')">{{ $t('homePage.publicLibrarySortTitle') }}</button>
      </view>
      <TrackRow
        v-for="(track, index) in tracks"
        :key="track.id"
        :track="track"
        :index="index"
        :queue="tracks"
      />
      <!-- 列表尾部：空态 / 已全部加载 / 正在加载下一页 -->
      <PageState v-if="!tracks.length" class="state-text" :text="$t('catalogPage.noTracksYet')" />
      <view v-else-if="tracks.length >= total" class="list-end">{{ $t('catalogPage.endOfList') }}</view>
      <view v-else-if="loadingMore" class="list-end">{{ $t('catalogPage.loadingMore') }}</view>
    </template>
    <PlayerBottomSpacer />
  </view>

  <!-- 全局播放条 -->
  <PlayerBar />
</template>

<style lang="scss" scoped>
/* 曲目列表（方向 B · 玻璃质感） */
.list-page { min-height: 100vh; padding: 24rpx 40rpx 60rpx; background: var(--sm-page-bg); box-sizing: border-box; }
.list-head {
  --list-header-margin: 0 0 24rpx;
  --list-header-color: var(--sm-text);
  --list-header-font-size: 26rpx;
  --list-header-font-weight: 700;
}
.list-end { padding: 36rpx 0 20rpx; color: var(--sm-text-3); font-size: 17rpx; text-align: center; }
.list-sort { display: flex; gap: 12px; margin-bottom: 16px; }
.list-sort button, .state-retry { margin: 0; padding: 8px 12px; border: 0; border-radius: 8px; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 12px; line-height: 1.5; }
.list-sort button::after, .state-retry::after { border: 0; }
.list-sort button.selected { color: var(--sm-accent); background: var(--sm-accent-soft); }
.state-retry { margin: 12px auto; }
</style>
