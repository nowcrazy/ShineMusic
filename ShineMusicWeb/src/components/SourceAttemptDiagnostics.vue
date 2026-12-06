<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import { SourceProviderLabel, type ExternalDownloadTask, type TaskAttemptError } from '@/services/admin-source-download'
import { formatDateTime } from '@/utils/format'

defineProps<{
  task: Pick<ExternalDownloadTask, 'provider' | 'errorCode' | 'errorMessage' | 'attemptErrors' | 'status' | 'nextRetryAtUtc'>
}>()

const { t } = useI18n()

function providerLabel(provider: string): string {
  const label = SourceProviderLabel[provider] || provider
  return label.startsWith('sourceDownload.') ? t(label) : label
}

function stageLabel(stage?: string | null): string {
  if (!stage) return '未记录'
  const labels: Record<string, string> = {
    provider_access: '访问音源',
    resolve: '解析候选',
    candidate_filter: '音质过滤',
    download: '下载',
    audio_validation: '音频校验',
    import_handoff: '移交导入',
  }
  return labels[stage] ? `${labels[stage]} (${stage})` : stage
}

function reasonLabel(code?: string | null): string {
  const labels: Record<string, string> = {
    resolver_rate_limited: '解析服务限流',
    provider_rate_limited: '音源限流',
    resolver_service_unavailable: '解析服务暂时不可用',
    resolver_http_transient: '解析服务临时错误',
    resolver_timeout: '解析请求超时',
    resolver_transport_failed: '解析连接或读取失败',
    resolver_circuit_open: '解析端点冷却中',
    resolver_access_denied: '解析端点拒绝访问，需核对权限或配置',
    resolver_http_error: '解析端点请求失败',
    resolution_no_candidates: '未解析到候选，原因未知',
  }
  if (!code) return '未记录'
  return labels[code] ? `${labels[code]} (${code})` : code
}

function fallbackDescription(attempt: TaskAttemptError): string {
  const outcome = attempt.fallbackDiscoveryOutcome
  if (!outcome) {
    if (attempt.fallbackDiscoveryAttempted) return '已尝试，结果未记录'
    return attempt.reasonCode ? '未执行' : '未记录'
  }
  const labels: Record<string, string> = {
    started: '已开始，尚无最终结果',
    matched: '找到身份匹配候选（不代表下载或发布成功）',
    insufficient_identity: '歌曲身份信息不足',
    no_untried_download_providers: '无可继续发现的下载音源或候选已达上限',
    search_incomplete: '部分音源搜索异常，未找到匹配候选',
    identity_no_match: '无身份匹配候选',
    search_budget_exhausted: '搜索预算耗尽',
    search_failed: '搜索失败',
  }
  return labels[outcome] ? `${labels[outcome]} (${outcome})` : outcome
}
</script>

<template>
  <div class="attempt-detail">
    <div v-if="task.status === 'queued' && task.nextRetryAtUtc" class="attempt-summary">
      等待自动重试：{{ formatDateTime(task.nextRetryAtUtc) }}（UTC+8）
    </div>
    <div v-else-if="task.status === 'failed'" class="text-faint">本轮尝试已结束，可核对原因后手动重试。</div>
    <div v-if="task.errorMessage || task.errorCode" class="attempt-summary">
      {{ task.errorCode || '' }} {{ task.errorMessage || '' }}
    </div>
    <template v-if="task.attemptErrors?.length">
      <div class="attempt-title">{{ t('sourceDownload.attemptDetailTitle') }}</div>
      <div v-for="(attempt, index) in task.attemptErrors" :key="index" class="attempt-entry">
        <div class="attempt-row">
          <el-tag size="small" type="danger" effect="plain">{{ providerLabel(attempt.provider) }}</el-tag>
          <span class="text-faint">{{ t('sourceDownload.attemptRound', { index: attempt.attemptIndex }) }}</span>
          <span class="attempt-error">{{ attempt.errorCode || '' }} {{ attempt.message || '' }}</span>
        </div>
        <div v-if="!attempt.reasonCode" class="text-faint">旧记录，需重新诊断</div>
        <div>阶段：{{ stageLabel(attempt.stage) }}；原因：{{ reasonLabel(attempt.reasonCode) }}</div>
        <template v-if="attempt.diagnostics">
          <div class="text-faint">
            解析候选 {{ attempt.diagnostics.resolvedCandidates ?? 0 }}；音质过滤 {{ attempt.diagnostics.qualityFilteredCandidates ?? 0 }}；
            下载尝试 {{ attempt.diagnostics.downloadAttempts ?? 0 }}；音频拒绝 {{ attempt.diagnostics.audioRejectedCandidates ?? 0 }}；
            解析异常 {{ attempt.diagnostics.resolutionErrors ?? 0 }}；下载异常 {{ attempt.diagnostics.downloadErrors ?? 0 }}
          </div>
          <div class="attempt-title">安全解析事件</div>
          <div v-for="(event, eventIndex) in attempt.diagnostics.resolution" :key="eventIndex" class="attempt-error">
            {{ stageLabel(event.stage) }} · {{ event.code }}
            <span v-if="event.httpStatus != null"> · HTTP {{ event.httpStatus }}</span>
            <span v-if="event.candidateCount != null"> · 候选 {{ event.candidateCount }}</span>
          </div>
          <div v-if="!attempt.diagnostics.resolution?.length" class="text-faint">未记录解析事件</div>
        </template>
        <div v-else class="text-faint">未记录诊断计数及安全解析事件</div>
        <div>
          跨源发现：{{ fallbackDescription(attempt) }}
          <span v-if="attempt.fallbackDiscoveryAttempted || attempt.fallbackDiscoveryOutcome">；发现候选 {{ attempt.fallbackCandidatesFound ?? 0 }}</span>
        </div>
      </div>
    </template>
    <div v-else class="text-faint">{{ providerLabel(task.provider) }} · 旧记录，需重新诊断</div>
  </div>
</template>

<style scoped>
.attempt-detail {
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-height: 420px;
  overflow-y: auto;
  font-size: 12px;
  color: var(--adm-text-2);
  overflow-wrap: anywhere;
}

.attempt-summary {
  color: var(--adm-text-1);
}

.attempt-title {
  font-weight: 600;
}

.attempt-entry {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.attempt-row {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}

.attempt-error {
  word-break: break-word;
}
</style>
