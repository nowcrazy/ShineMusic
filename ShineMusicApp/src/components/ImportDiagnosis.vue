<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import type { ApiImportDiagnosis } from '@/types/api.generated'

defineProps<{ diagnosis?: ApiImportDiagnosis | null; error?: string | null }>()
const expanded = ref(false)
const { t } = useI18n()

function label(group: string, code: string) {
  const valueGroup = group === 'local' ? 'localReason' : group === 'audio' ? 'audioStatus' : 'actionValue'
  const key = `importReview.diagnosis.${valueGroup}.${code}`
  const value = t(key)
  return value === key ? code : value
}
</script>

<template>
  <view v-if="diagnosis || error" class="diagnosis-card">
    <template v-if="diagnosis">
      <text class="diagnosis-title">{{ t('importReview.diagnosis.title') }}</text>
      <text>{{ t('importReview.diagnosis.local') }} · {{ label('local', diagnosis.localReason) }}</text>
      <text>{{ t('importReview.diagnosis.audio') }} · {{ label('audio', diagnosis.audioStatus) }}</text>
      <text>{{ t('importReview.diagnosis.action') }} · {{ label('action', diagnosis.action) }}</text>
      <text>{{ t('importReview.diagnosis.score') }} {{ diagnosis.beforeScore ?? '—' }} → {{ diagnosis.afterScore ?? '—' }}</text>
      <text v-if="diagnosis.filled.length">{{ t('importReview.diagnosis.filled') }} · {{ diagnosis.filled.join('、') }}</text>
      <text v-if="diagnosis.missing.length">{{ t('importReview.diagnosis.missing') }} · {{ diagnosis.missing.join('、') }}</text>
      <text v-if="diagnosis.skipped.length">{{ t('importReview.diagnosis.skipped') }} · {{ diagnosis.skipped.join('、') }}</text>
      <view v-if="diagnosis.sources.length || diagnosis.candidates.length" class="diagnosis-expand" @tap="expanded = !expanded">
        {{ expanded ? '−' : '+' }} {{ t('importReview.diagnosis.evidence') }}
      </view>
      <view v-if="expanded" class="diagnosis-evidence">
        <text v-if="diagnosis.sources.length">{{ t('importReview.diagnosis.sources') }} · {{ diagnosis.sources.join('、') }}</text>
        <text v-if="diagnosis.candidates.length">{{ t('importReview.diagnosis.candidates') }} · {{ diagnosis.candidates.join('、') }}</text>
      </view>
    </template>
    <template v-if="error">
      <view class="diagnosis-expand error" @tap="expanded = !expanded">{{ t('importReview.diagnosis.error') }} {{ expanded ? '−' : '+' }}</view>
      <text v-if="expanded" class="diagnosis-error">{{ error }}</text>
    </template>
  </view>
</template>

<style scoped>
.diagnosis-card { display: flex; flex-direction: column; gap: 8rpx; margin: 12rpx 0; padding: 16rpx; border: 1rpx solid var(--sm-border); border-radius: 12rpx; background: var(--sm-surface-2); color: var(--sm-text-2); font-size: 14rpx; line-height: 1.55; overflow-wrap: anywhere; }
.diagnosis-title { color: var(--sm-text); font-weight: 800; }
.diagnosis-expand { align-self: flex-start; color: var(--sm-accent); }
.diagnosis-error, .diagnosis-expand.error { color: var(--sm-danger); overflow-wrap: anywhere; }
.diagnosis-evidence { display: flex; flex-direction: column; gap: 6rpx; }
</style>
