<script setup lang="ts">
defineOptions({ inheritAttrs: false })

withDefaults(defineProps<{
  currentPage?: number
  pageSize?: number
  total: number
  pageSizes?: number[]
  layout?: string
  disabled?: boolean
}>(), {
  pageSizes: () => [100, 150, 200, 500, 1000],
  layout: 'total, sizes, prev, pager, next',
  disabled: false,
})

const emit = defineEmits<{
  'update:currentPage': [value: number]
  'update:pageSize': [value: number]
  'current-change': [value: number]
  'size-change': [value: number]
}>()
</script>

<template>
  <div class="pagination">
    <el-pagination
      v-bind="$attrs"
      :current-page="currentPage"
      :page-size="pageSize"
      :total="total"
      :page-sizes="pageSizes"
      :layout="layout"
      :disabled="disabled"
      @update:current-page="emit('update:currentPage', $event)"
      @update:page-size="emit('update:pageSize', $event)"
      @current-change="emit('current-change', $event)"
      @size-change="emit('size-change', $event)"
    />
  </div>
</template>
