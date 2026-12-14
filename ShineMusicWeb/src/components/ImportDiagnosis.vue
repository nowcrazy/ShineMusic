<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import type { ApiImportDiagnosis } from '@/types/api.generated'

const props = defineProps<{ diagnosis?: ApiImportDiagnosis | null; error?: string | null }>()
const { t } = useI18n()
const expanded = ref(false)

function label(group: string, code: string) {
  const valueGroup = group === 'local' ? 'localReason' : group === 'audio' ? 'audioStatus' : 'actionValue'
  const key = `importReview.diagnosis.${valueGroup}.${code}`
  const value = t(key)
  return value === key ? code : value
}
</script>

<template>
  <section v-if="diagnosis || error" class="diagnosis-card">
    <div v-if="diagnosis" class="diagnosis-lines">
      <strong>{{ t('importReview.diagnosis.title') }}</strong>
      <span>{{ t('importReview.diagnosis.local') }} · {{ label('local', diagnosis.localReason) }}</span>
      <span>{{ t('importReview.diagnosis.audio') }} · {{ label('audio', diagnosis.audioStatus) }}</span>
      <span>{{ t('importReview.diagnosis.action') }} · {{ label('action', diagnosis.action) }}</span>
      <span>{{ t('importReview.diagnosis.score') }} {{ diagnosis.beforeScore ?? '—' }} → {{ diagnosis.afterScore ?? '—' }}</span>
      <span v-if="diagnosis.filled.length">{{ t('importReview.diagnosis.filled') }} · {{ diagnosis.filled.join('、') }}</span>
      <span v-if="diagnosis.missing.length">{{ t('importReview.diagnosis.missing') }} · {{ diagnosis.missing.join('、') }}</span>
      <span v-if="diagnosis.skipped.length">{{ t('importReview.diagnosis.skipped') }} · {{ diagnosis.skipped.join('、') }}</span>
      <button v-if="diagnosis.sources.length || diagnosis.candidates.length" class="evidence-toggle" type="button" @click="expanded = !expanded">
        {{ expanded ? '−' : '+' }} {{ t('importReview.diagnosis.evidence') }}
      </button>
      <div v-if="expanded" class="diagnosis-evidence">
        <span v-if="diagnosis.sources.length">{{ t('importReview.diagnosis.sources') }} · {{ diagnosis.sources.join('、') }}</span>
        <span v-if="diagnosis.candidates.length">{{ t('importReview.diagnosis.candidates') }} · {{ diagnosis.candidates.join('、') }}</span>
      </div>
    </div>
    <div v-if="error" class="diagnosis-error">
      <button class="evidence-toggle" type="button" @click="expanded = !expanded">{{ t('importReview.diagnosis.error') }} {{ expanded ? '−' : '+' }}</button>
      <code v-if="expanded">{{ error }}</code>
    </div>
  </section>
</template>

<style scoped>
.diagnosis-card { display: flex; flex-direction: column; gap: 8px; margin: 8px 0; padding: 12px; border: 1px solid var(--el-border-color, var(--sm-border)); border-radius: 8px; background: var(--el-fill-color-light, var(--sm-surface-2)); color: var(--el-text-color-regular, var(--sm-text-2)); font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }
.diagnosis-lines, .diagnosis-evidence, .diagnosis-error { display: flex; flex-direction: column; gap: 4px; }
.evidence-toggle { align-self: flex-start; padding: 2px 0; border: 0; background: transparent; color: var(--el-color-primary, var(--sm-accent)); cursor: pointer; font: inherit; }
.diagnosis-error { color: var(--el-color-danger, var(--sm-danger)); }
.diagnosis-error code { white-space: pre-wrap; overflow-wrap: anywhere; }
</style>
