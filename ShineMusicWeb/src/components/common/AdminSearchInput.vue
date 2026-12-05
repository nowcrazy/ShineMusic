<script setup lang="ts">
import { Search } from '@element-plus/icons-vue'

const model = defineModel<string>({ required: true })
</script>

<template>
  <el-input v-model="model">
    <template #prefix><el-icon><Search /></el-icon></template>
  </el-input>
</template>
