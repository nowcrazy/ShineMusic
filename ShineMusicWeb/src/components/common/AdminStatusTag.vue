<script setup lang="ts">
import type { TagProps } from 'element-plus'

withDefaults(defineProps<{
  status: string
  labels: Readonly<Record<string, string>>
  tones: Readonly<Record<string, TagProps['type']>>
  size?: TagProps['size']
  effect?: TagProps['effect']
}>(), {
  effect: 'light',
})
</script>

<template>
  <el-tag :type="tones[status] || 'info'" :size="size" :effect="effect">
    {{ labels[status] || status }}
  </el-tag>
</template>
