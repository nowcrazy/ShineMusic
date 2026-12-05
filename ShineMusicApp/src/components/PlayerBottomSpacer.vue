<script setup lang="ts">
withDefaults(defineProps<{ safeArea?: boolean }>(), { safeArea: false })
</script>

<template>
  <view class="player-bottom-spacer" :class="{ 'player-bottom-spacer--safe': safeArea }" aria-hidden="true" />
</template>

<style scoped lang="scss">
.player-bottom-spacer { height: var(--player-spacer-height, 180rpx); }
.player-bottom-spacer--safe { height: calc(var(--player-spacer-height, 180rpx) + env(safe-area-inset-bottom)); }
</style>
