<script setup lang="ts">
import { CloudOff, Music2, RefreshCw } from 'lucide-vue-next'
import { useI18n } from 'vue-i18n'

const props = withDefaults(defineProps<{
  title: string
  description?: string
  busy?: boolean
  compact?: boolean
  mode?: 'error' | 'empty' | 'loading'
}>(), { description: '', busy: false, compact: false, mode: 'error' })
const emit = defineEmits<{ retry: [] }>()
const { t } = useI18n()
function retry() { if (!props.busy) emit('retry') }
</script>

<template>
  <view class="content-state" :class="[{ compact }, mode]" role="status" aria-live="polite" :aria-busy="busy || mode === 'loading'">
    <template v-if="mode === 'loading'">
      <view class="skeleton" aria-hidden="true"><view class="skeleton-cover" /><view class="skeleton-copy"><view /><view /><view /></view></view>
      <text class="loading-label">{{ title }}</text>
    </template>
    <template v-else>
      <view class="state-icon" aria-hidden="true"><CloudOff v-if="mode === 'error'" :size="compact ? 22 : 30" :stroke-width="1.5" /><Music2 v-else :size="30" :stroke-width="1.5" /></view>
      <view class="state-copy"><text class="state-title">{{ title }}</text><text v-if="description" class="state-description">{{ description }}</text></view>
      <button v-if="mode === 'error'" class="state-action" :disabled="busy" :aria-disabled="busy" @tap="retry"><RefreshCw :size="15" /><text>{{ t(busy ? 'contentState.retrying' : 'contentState.retry') }}</text></button>
    </template>
  </view>
</template>

<style scoped lang="scss">
.content-state { display:flex; flex-direction:column; align-items:center; padding:54px 16px 48px; text-align:center; color:var(--sm-text); }
.state-icon { display:flex; align-items:center; justify-content:center; width:64px; height:64px; border-radius:50%; background:var(--sm-surface); color:var(--sm-text-2); margin-bottom:22px; flex:none; }
.state-title { display:block; font-size:18px; font-weight:600; line-height:1.5; overflow-wrap:anywhere; }
.state-description { display:block; max-width:32ch; margin:9px auto 0; color:var(--sm-text-2); font-size:13px; line-height:1.8; overflow-wrap:anywhere; }
.state-action { display:flex; align-items:center; justify-content:center; gap:8px; min-height:44px; min-width:112px; box-sizing:border-box; margin:24px 0 0; padding:10px 20px; border:1px solid var(--sm-accent); border-radius:24px; background:transparent; color:var(--sm-accent); font-size:14px; line-height:1.5; }
.state-action::after { border:0; }
.state-action:focus-visible { outline:2px solid var(--sm-accent); outline-offset:4px; }
.state-action[disabled] { opacity:.6; }
.compact { flex-direction:row; flex-wrap:wrap; gap:12px; padding:20px 16px; margin:12px 0; border:1px solid var(--sm-divider); border-radius:12px; text-align:left; }
.compact .state-icon { width:36px; height:36px; margin:0; background:transparent; }
.compact .state-copy { flex:1; min-width:140px; }
.compact .state-title { font-size:14px; }
.compact .state-description { max-width:none; margin:5px 0 0; font-size:12px; }
.compact .state-action { margin:0 0 0 auto; min-width:72px; padding:9px 12px; border-color:transparent; font-size:13px; }
.skeleton { display:flex; align-items:center; gap:16px; width:100%; }
.skeleton-cover { width:72px; height:72px; border-radius:10px; background:var(--sm-surface); flex:none; }
.skeleton-copy { flex:1; }.skeleton-copy view { height:10px; margin:12px 0; background:var(--sm-surface); border-radius:4px; }.skeleton-copy view:nth-child(2) { width:75%; }.skeleton-copy view:nth-child(3) { width:45%; }
.loading-label { margin-top:20px; font-size:13px; color:var(--sm-text-2); }
.loading { padding:28px 0; }
</style>
