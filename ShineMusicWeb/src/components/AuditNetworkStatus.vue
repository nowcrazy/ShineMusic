<script setup lang="ts">
import { computed } from 'vue'
import type { AuditNetworkProbe } from '@/services/admin-logs'
import { formatDateTime } from '@/utils/format'
import { localIpSourceLabel, probeReasonLabel, probeStatusLabel } from '@/utils/network-probe'
const props = defineProps<{ row: AuditNetworkProbe & { localIpv4?: string | null } }>()
const probes = computed(() => [
  { label: '直连检测', status: props.row.directIpStatus, value: props.row.directIp, time: props.row.directIpCheckedAtUtc, reason: props.row.directIpReason, source: '' },
  { label: '局域网', status: props.row.localIpv4Status, value: props.row.localIpv4, time: props.row.localIpv4CheckedAtUtc, reason: props.row.localIpv4Reason, source: localIpSourceLabel(props.row.localIpv4Source) },
])
</script>

<template>
  <div class="network-status">
    <div v-for="probe in probes" :key="probe.label" class="probe">
      <div>
        {{ probe.label }}：<span :class="{ success: probe.status === 'success' }">{{ probeStatusLabel(probe.status, probe.value) }}</span>
        <span v-if="probe.source" class="meta"> · {{ probe.source }}</span>
      </div>
      <div v-if="probe.reason" class="meta">{{ probeReasonLabel(probe.reason) }}</div>
      <time v-if="probe.time" class="meta" :datetime="probe.time">{{ formatDateTime(probe.time) }}</time>
    </div>
  </div>
</template>

<style scoped>
.network-status { font-size: 12px; line-height: 1.5; }
.probe + .probe { margin-top: 4px; }
.meta { color: var(--adm-text-3); }
.success { color: var(--el-color-success); }
</style>
