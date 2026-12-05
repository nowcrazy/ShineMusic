<script setup lang="ts">
import type { TableColumnCtx, TableProps } from 'element-plus'
import { formatTime } from '@/utils/format'
import type { ApiTrack } from '@/types/music'

withDefaults(defineProps<{
  tracks: ApiTrack[]
  emptyText: string
  artistText: (track: ApiTrack) => string
  rowClassName?: TableProps<ApiTrack>['rowClassName']
  actionsWidth?: number
}>(), { actionsWidth: 100 })

const emit = defineEmits<{
  'row-dblclick': [row: ApiTrack, column: TableColumnCtx<ApiTrack>, event: MouseEvent]
}>()

defineSlots<{
  actions(props: { row: ApiTrack; $index: number }): unknown
}>()
</script>

<template>
  <el-table
    :data="tracks"
    row-key="id"
    :row-class-name="rowClassName"
    :empty-text="emptyText"
    @row-dblclick="(row, column, event) => emit('row-dblclick', row, column, event)"
  >
    <el-table-column type="index" label="#" width="48" />
    <el-table-column prop="title" label="曲目" min-width="180" show-overflow-tooltip />
    <el-table-column label="艺人" min-width="130" show-overflow-tooltip>
      <template #default="{ row }">{{ artistText(row) }}</template>
    </el-table-column>
    <el-table-column label="专辑" min-width="130" show-overflow-tooltip>
      <template #default="{ row }">{{ row.album?.title || '—' }}</template>
    </el-table-column>
    <el-table-column label="时长" width="75">
      <template #default="{ row }">{{ formatTime((row.durationMs || 0) / 1000) }}</template>
    </el-table-column>
    <el-table-column label="操作" :width="actionsWidth" fixed="right">
      <template #default="{ row, $index }"><slot name="actions" :row="row" :$index="$index" /></template>
    </el-table-column>
  </el-table>
</template>

<style scoped>
:deep(.current-track) { --el-table-tr-bg-color: #effaf3; color: #128b58; }
</style>
