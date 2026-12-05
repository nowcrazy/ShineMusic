<script setup lang="ts">
defineProps<{ message: string; retryText?: string }>()
const emit = defineEmits<{ retry: [] }>()
</script>

<template>
  <el-alert :title="message" type="error" :closable="false" show-icon>
    <template v-if="retryText" #default>
      <el-button link type="primary" @click="emit('retry')">{{ retryText }}</el-button>
    </template>
  </el-alert>
</template>
