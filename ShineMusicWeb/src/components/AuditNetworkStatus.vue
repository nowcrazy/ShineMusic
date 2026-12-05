<script setup lang="ts">
import { computed } from 'vue'
import type { AuditNetworkProbe } from '@/services/admin-logs'
import { localIpAddresses, localIpSourceLabel, probeReasonLabel, probeStatusLabel } from '@/utils/network-probe'

const props = defineProps<{ row: AuditNetworkProbe & { localIpv4?: string | null } }>()

const probes = computed(() => {
  const localAddresses = localIpAddresses(props.row)
  const localStatus = props.row.localIpv4Status
  const localSummary = localStatus === 'success' && localAddresses.length
    ? `${localAddresses.length} 个地址`
    : probeStatusLabel(localStatus)

  return [
    {
      label: '公网',
      status: props.row.directIpStatus,
      summary: probeStatusLabel(props.row.directIpStatus, props.row.directIp),
      details: [
        `公网出口：${probeStatusLabel(props.row.directIpStatus, props.row.directIp)}`,
        props.row.directIpReason ? probeReasonLabel(props.row.directIpReason) : '',
      ].filter(Boolean).join(' · '),
    },
    {
      label: '内网',
      status: localStatus,
      summary: localSummary,
      details: [
        `本机内网：${localStatus === 'success' && localAddresses.length ? `已采集 ${localAddresses.length} 个地址` : probeStatusLabel(localStatus)}`,
        localIpSourceLabel(props.row.localIpv4Source),
        props.row.localIpv4Reason ? probeReasonLabel(props.row.localIpv4Reason) : '',
        props.row.localIpv4Source === 'webrtc' ? '可能包含虚拟网卡；浏览器可能隐藏部分地址' : '',
      ].filter(Boolean).join(' · '),
    },
  ]
})
</script>

<template>
  <div class="network-status">
    <el-tooltip v-for="probe in probes" :key="probe.label" :content="probe.details" placement="top">
      <span class="probe" :class="{ success: probe.status === 'success' }">
        <span class="label">{{ probe.label }}</span>
        <span>{{ probe.summary }}</span>
      </span>
    </el-tooltip>
  </div>
</template>

<style scoped>
.network-status { display: flex; align-items: center; gap: 8px; white-space: nowrap; font-size: 12px; line-height: 1.4; }
.probe { display: inline-flex; align-items: center; gap: 3px; color: var(--adm-text-2); }
.probe + .probe { padding-left: 8px; border-left: 1px solid var(--el-border-color-lighter); }
.label { color: var(--adm-text-3); }
.success > span:last-child { color: var(--el-color-success); }
</style>
