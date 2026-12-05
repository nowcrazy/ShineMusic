<script setup lang="ts">
import { Play } from 'lucide-vue-next'

const props = withDefaults(defineProps<{ label: string; disabled?: boolean; iconSize?: number; filled?: boolean }>(), {
  disabled: false,
  iconSize: 16,
  filled: true,
})
const emit = defineEmits<{ play: [] }>()

function play() {
  if (!props.disabled) emit('play')
}
</script>

<template>
  <button class="play-all-button" :disabled="disabled" @tap="play">
    <Play :size="iconSize" :fill="filled ? 'currentColor' : 'none'" />
    <text>{{ label }}</text>
  </button>
</template>

<style scoped lang="scss">
.play-all-button {
  display: flex;
  align-items: center;
  gap: var(--play-all-gap, 10rpx);
  margin: var(--play-all-margin, 0);
  padding: var(--play-all-padding, 16rpx 34rpx);
  border-radius: var(--play-all-radius, 44rpx);
  background: var(--play-all-background, var(--sm-accent));
  color: var(--play-all-color, var(--sm-accent-ink));
  font-size: var(--play-all-font-size, 20rpx);
  font-weight: var(--play-all-font-weight, 800);
  box-shadow: var(--play-all-shadow, 0 10rpx 30rpx var(--sm-accent-glow));
}
</style>
