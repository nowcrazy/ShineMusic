<script setup lang="ts">
import PlayerBottomSpacer from '@/components/PlayerBottomSpacer.vue'
import PageState from '@/components/PageState.vue'
/**
 * 关注 / 粉丝页：顶部切换「关注中」与「粉丝」两个分组。
 * - 关注中：GET /me/following，逐条可取消关注；
 * - 粉丝：  GET /me/followers，只读列表（展示谁在关注你）。
 */
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { onLoad } from '@dcloudio/uni-app'
import { UserRound, Users } from 'lucide-vue-next'
import EmptyState from '@/components/EmptyState.vue'
import PlayerBar from '@/components/PlayerBar.vue'
import { getFollowers, getFollowing, unfollowUser } from '@/services/follow'
import { isAuthenticated } from '@/services/session'
import type { ApiUserBrief } from '@/types/music'

const { t } = useI18n()

type Tab = 'following' | 'followers'

const tab = ref<Tab>('following')
const following = ref<ApiUserBrief[]>([])
const followers = ref<ApiUserBrief[]>([])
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
    const [followingResult, followersResult] = await Promise.all([
      getFollowing(1, 100),
      getFollowers(1, 100),
    ])
    following.value = [...followingResult.items]
    followers.value = [...followersResult.items]
  } catch {
    loadError.value = true
  } finally {
    loading.value = false
  }
}

function switchTab(next: Tab) {
  tab.value = next
}

async function handleUnfollow(user: ApiUserBrief) {
  try {
    await unfollowUser(user.id)
    following.value = following.value.filter((item) => item.id !== user.id)
    uni.showToast({ title: t('followPage.unfollowedToast'), icon: 'none' })
  } catch {
    uni.showToast({ title: t('followPage.operationFailed'), icon: 'none' })
  }
}

function goLogin() {
  uni.navigateTo({ url: '/pages/auth/login' })
}

onLoad(() => void load())
</script>

<template>
  <view class="follow-page">
    <!-- 顶部切换 -->
    <view class="follow-tabs">
      <view class="ftab" :class="{ active: tab === 'following' }" @tap="switchTab('following')">
        {{ $t('followPage.tabFollowing') }} {{ following.length }}
      </view>
      <view class="ftab" :class="{ active: tab === 'followers' }" @tap="switchTab('followers')">
        {{ $t('followPage.tabFollowers') }} {{ followers.length }}
      </view>
    </view>

    <PageState v-if="loading" class="page-state" :text="$t('followPage.loading')" />
    <PageState v-else-if="loadError" class="page-state" :text="$t('followPage.loadFailed')" />
    <template v-else>
      <EmptyState
        v-if="!isAuthenticated"
        :icon="UserRound"
        :title="$t('followPage.loginToView')"
        :hint="$t('followPage.loginHint')"
        :action-text="$t('auth.goLogin')"
        @action="goLogin"
      />

      <!-- 关注中 -->
      <template v-else-if="tab === 'following'">
        <EmptyState
          v-if="!following.length"
          :icon="UserRound"
          :title="$t('followPage.emptyFollowingTitle')"
          :hint="$t('followPage.emptyFollowingHint')"
          compact
        />
        <view v-else class="user-list">
          <view v-for="user in following" :key="user.id" class="user-item">
            <view class="user-avatar">{{ user.displayName.slice(0, 1) }}</view>
            <text class="user-name">{{ user.displayName }}</text>
            <view class="user-action" @tap="handleUnfollow(user)">{{ $t('followPage.unfollowBtn') }}</view>
          </view>
        </view>
      </template>

      <!-- 粉丝 -->
      <template v-else>
        <EmptyState
          v-if="!followers.length"
          :icon="Users"
          :title="$t('followPage.emptyFollowersTitle')"
          :hint="$t('followPage.emptyFollowersHint')"
          compact
        />
        <view v-else class="user-list">
          <view v-for="user in followers" :key="user.id" class="user-item">
            <view class="user-avatar">{{ user.displayName.slice(0, 1) }}</view>
            <text class="user-name">{{ user.displayName }}</text>
          </view>
        </view>
      </template>
    </template>
    <PlayerBottomSpacer />
  </view>
  <PlayerBar />
</template>

<style lang="scss" scoped>
.follow-page { min-height: 100vh; padding: 24rpx 40rpx 60rpx; background: var(--sm-page-bg); box-sizing: border-box; }

.follow-tabs { display: flex; gap: 12rpx; margin-bottom: 28rpx; padding: 8rpx; border-radius: 22rpx; background: var(--sm-surface-3); }
.ftab { flex: 1; padding: 20rpx; border-radius: var(--sm-radius-field); color: var(--sm-text-2); font-size: 26rpx; font-weight: 700; text-align: center; transition: background 160ms var(--sm-ease), color 160ms var(--sm-ease); }
.ftab.active { background: var(--sm-hero-ink-bg); color: var(--sm-hero-ink); }

.page-state { --page-state-padding: 100rpx 20rpx; }

.user-list { display: flex; flex-direction: column; }
.user-item { display: flex; align-items: center; gap: 20rpx; min-height: 104rpx; padding: 14rpx 20rpx; border-radius: 22rpx; background: var(--sm-surface-2); }
.user-item + .user-item { margin-top: 14rpx; }
.user-avatar { flex: none; display: grid; place-items: center; width: 64rpx; height: 64rpx; border-radius: 50%; background: var(--sm-accent-grad); color: var(--sm-accent-ink); font-size: 24rpx; font-weight: 800; }
.user-name { flex: 1; min-width: 0; overflow: hidden; color: var(--sm-text); font-size: 24rpx; font-weight: 700; text-overflow: ellipsis; white-space: nowrap; }
.user-action { flex: none; padding: 12rpx 26rpx; border-radius: 999rpx; border: 1rpx solid var(--sm-border-strong); color: var(--sm-text-2); font-size: 18rpx; font-weight: 700; }
.user-item { min-height: 144rpx; padding: 24rpx; border: 1px solid var(--sm-border); background: var(--sm-surface); }
.user-avatar { width: 88rpx; height: 88rpx; }
.user-action { min-height: 40px; display: flex; align-items: center; }
@media (min-width: 960px) { .follow-page { max-width: 800px; margin: auto; } }
</style>