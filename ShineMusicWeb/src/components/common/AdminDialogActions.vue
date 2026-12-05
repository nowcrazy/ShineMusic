<script setup lang="ts">
import type { ButtonProps } from 'element-plus'

withDefaults(defineProps<{
  cancelText?: string
  confirmText?: string
  cancelIcon?: ButtonProps['icon']
  loading?: boolean
  cancelDisabled?: boolean
  confirmDisabled?: boolean
}>(), {
  cancelText: '取消',
  confirmText: '保存',
  loading: false,
  cancelDisabled: false,
  confirmDisabled: false,
})

const emit = defineEmits<{
  cancel: []
  confirm: []
}>()
</script>

<template>
  <el-button :icon="cancelIcon" :disabled="cancelDisabled" @click="emit('cancel')">{{ cancelText }}</el-button>
  <el-button type="primary" :loading="loading" :disabled="confirmDisabled" @click="emit('confirm')">{{ confirmText }}</el-button>
</template>
