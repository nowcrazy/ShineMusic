<script setup lang="ts">
defineProps<{ text: string }>()
defineSlots<{ default(): unknown }>()
</script>

<template>
  <view class="page-state">{{ text }}<slot /></view>
</template>

<style scoped lang="scss">
.page-state {
  padding: var(--page-state-padding, 80rpx 20rpx);
  color: var(--sm-text-2);
  font-size: var(--page-state-font-size, 19rpx);
  text-align: var(--page-state-align, center);
}
</style>
