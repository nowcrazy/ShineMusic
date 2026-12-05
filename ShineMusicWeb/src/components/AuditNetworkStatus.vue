<script setup lang="ts">
import { computed } from 'vue'
import type { AuditNetworkProbe } from '@/services/admin-logs'
import { formatDateTime } from '@/utils/format'
import { localIpAddresses, localIpSourceLabel, probeReasonLabel, probeStatusLabel } from '@/utils/network-probe'
const props = defineProps<{ row: AuditNetworkProbe & { localIpv4?: string | null } }>()
const probes = computed(() => [
  { label: '公网出口', status: props.row.directIpStatus, value: props.row.directIp, time: props.row.directIpCheckedAtUtc, reason: props.row.directIpReason, source: '', count: 0 },
  { label: '本机内网', status: props.row.localIpv4Status, value: localIpAddresses(props.row)[0], time: props.row.localIpv4CheckedAtUtc, reason: props.row.localIpv4Reason, source: localIpSourceLabel(props.row.localIpv4Source), count: localIpAddresses(props.row).length },
])
</script>

<template>
  <div class="network-status">
    <div v-for="probe in probes" :key="probe.label" class="probe">
      <div>
        {{ probe.label }}：<span :class="{ success: probe.status === 'success' }">{{ probe.status === 'success' && probe.count ? `已采集 ${probe.count} 个地址` : probeStatusLabel(probe.status, probe.value) }}</span>
        <span v-if="probe.source" class="meta"> · {{ probe.source }}</span>
      </div>
      <div v-if="probe.label === '本机内网' && props.row.localIpv4Source === 'webrtc'" class="meta">可能包含虚拟网卡；浏览器可能隐藏部分地址</div>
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
