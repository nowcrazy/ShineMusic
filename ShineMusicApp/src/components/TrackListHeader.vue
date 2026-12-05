<script setup lang="ts">
withDefaults(defineProps<{ label: string; variant?: 'plain' | 'card' }>(), { variant: 'plain' })
defineSlots<{ label(): unknown; actions(): unknown }>()
</script>

<template>
  <view class="track-list-header" :class="{ 'track-list-header--card': variant === 'card' }">
    <text class="track-list-label"><slot name="label">{{ label }}</slot></text>
    <slot name="actions" />
  </view>
</template>

<style scoped lang="scss">
.track-list-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: var(--list-header-gap, 20rpx);
  padding: var(--list-header-padding, 26rpx 0 14rpx);
  margin: var(--list-header-margin, 0);
}
.track-list-header--card {
  padding: var(--list-header-padding, 24rpx 32rpx);
  margin: var(--list-header-margin, 0 0 32rpx);
  background: var(--list-header-background, var(--sm-surface));
  border: 1px solid var(--list-header-border, var(--sm-border));
  border-radius: var(--sm-radius-card);
}
.track-list-label {
  color: var(--list-header-color, var(--sm-text-2));
  font-size: var(--list-header-font-size, 18rpx);
  font-weight: var(--list-header-font-weight, normal);
}
</style>
