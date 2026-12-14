<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Refresh } from '@element-plus/icons-vue'
import { clearSourcePlaybackCache, getSourcePlaybackStatus, type SourcePlaybackStatus } from '@/services/admin-source-playback'
import { isAdmin, sessionGeneration } from '@/services/session'

const { t, locale } = useI18n()
const status = ref<SourcePlaybackStatus | null>(null)
const loading = ref(false)
const clearing = ref(false)
const errorKey = ref('')
const messageKey = ref('')
let generation = 0
const busy = computed(() => loading.value || clearing.value)
const usedPercent = computed(() => status.value && status.value.cache.maxBytes > 0
  ? Math.min(100, Math.max(0, status.value.cache.bytes / status.value.cache.maxBytes * 100)) : 0)
const statusKey = computed(() => status.value
  ? status.value.enabled ? 'sourcePlayback.enabled' : 'sourcePlayback.disabled'
  : 'sourcePlayback.unknown')

function bytes(value: number) {
  const mb = Math.max(0, value) / (1024 * 1024)
  return `${new Intl.NumberFormat(locale.value, { maximumFractionDigits: 1 }).format(mb)} MiB`
}

function sourceName(source: string) {
  return source === 'migu' || source === 'kugou' ? t(`sourcePlayback.${source}`) : source
}

async function load(clear = false) {
  if (busy.value || !isAdmin.value) return
  const attempt = ++generation
  const session = sessionGeneration.value
  if (clear) clearing.value = true
  else loading.value = true
  errorKey.value = ''
  messageKey.value = ''
  try {
    const result = await (clear ? clearSourcePlaybackCache() : getSourcePlaybackStatus())
    if (attempt !== generation || session !== sessionGeneration.value || !isAdmin.value) return
    status.value = result
    if (clear) messageKey.value = 'sourcePlayback.cleared'
  } catch {
    if (attempt !== generation || session !== sessionGeneration.value || !isAdmin.value) return
    errorKey.value = clear ? 'sourcePlayback.clearFailed' : 'sourcePlayback.loadFailed'
  } finally {
    if (attempt === generation) loading.value = clearing.value = false
  }
}

watch(sessionGeneration, () => {
  generation++
  status.value = null
  errorKey.value = messageKey.value = ''
  loading.value = clearing.value = false
})
onMounted(() => { void load() })
onBeforeUnmount(() => { generation++ })
</script>

<template>
  <section class="playback-cache-panel" aria-labelledby="source-playback-cache-title" :aria-busy="busy">
    <div class="cache-heading">
      <div>
        <div class="cache-title">
          <h2 id="source-playback-cache-title">{{ t('sourcePlayback.title') }}</h2>
          <el-tag :type="status?.enabled ? 'success' : 'info'" size="small">{{ t(statusKey) }}</el-tag>
        </div>
        <p>{{ t('sourcePlayback.description') }}</p>
      </div>
      <div class="cache-actions">
        <el-button :icon="Refresh" :loading="loading" :disabled="clearing || !isAdmin" @click="load()">{{ t('sourcePlayback.refresh') }}</el-button>
        <el-button :loading="clearing" :disabled="busy || !isAdmin || !status || status.cache.entries === 0" @click="load(true)">{{ t('sourcePlayback.clear') }}</el-button>
      </div>
    </div>
    <div v-if="status" class="cache-details">
      <div class="cache-sources">
        <span class="detail-label">{{ t('sourcePlayback.sources') }}</span>
        <span>{{ status.sources.length ? status.sources.map(sourceName).join(' / ') : t('sourcePlayback.noSources') }}</span>
      </div>
      <div class="cache-storage">
        <div class="cache-storage-label">
          <span class="detail-label">{{ t('sourcePlayback.usage') }}</span>
          <span>{{ bytes(status.cache.bytes) }} / {{ bytes(status.cache.maxBytes) }}</span>
          <span class="detail-label">{{ t('sourcePlayback.entries', { count: status.cache.entries }) }}</span>
        </div>
        <div class="cache-meter" aria-hidden="true"><span :style="{ width: `${usedPercent}%` }" /></div>
      </div>
    </div>
    <p v-else-if="loading" role="status">{{ t('sourcePlayback.loading') }}</p>
    <p class="cache-note">{{ t('sourcePlayback.statusNote') }}</p>
    <p v-if="errorKey" class="cache-error" role="alert">{{ t(errorKey) }}</p>
    <p v-if="messageKey" role="status">{{ t(messageKey) }}</p>
  </section>
</template>

<style scoped>
.playback-cache-panel {
  padding: 20px;
  border: 1px solid var(--sm-border);
  border-radius: var(--el-border-radius-base);
  background: var(--sm-surface);
  color: var(--sm-text);
}
.cache-heading, .cache-title, .cache-actions, .cache-details, .cache-storage-label, .cache-sources {
  display: flex;
  align-items: center;
  gap: 12px;
}
.cache-heading { justify-content: space-between; align-items: flex-start; flex-wrap: wrap; }
.cache-title { flex-wrap: wrap; }
h2 { margin: 0; font-size: 15px; font-weight: 600; }
p { margin: 8px 0 0; color: var(--sm-text-2); font-size: 12px; line-height: 1.6; }
.cache-actions { flex-wrap: wrap; gap: 8px; }
.cache-actions :deep(.el-button + .el-button) { margin-left: 0; }
.cache-details { justify-content: space-between; flex-wrap: wrap; margin-top: 16px; font-size: 13px; }
.cache-sources { flex-wrap: wrap; }
.detail-label { color: var(--sm-text-2); }
.cache-storage { min-width: 240px; max-width: 100%; }
.cache-storage-label { flex-wrap: wrap; gap: 8px; }
.cache-meter { height: 4px; margin-top: 8px; background: var(--sm-border); border-radius: 2px; overflow: hidden; }
.cache-meter span { display: block; height: 100%; background: var(--sm-accent); }
.cache-note { margin-top: 12px; }
.cache-error { color: var(--el-color-danger); }
@media (max-width: 640px) {
  .playback-cache-panel { padding: 16px; }
  .cache-storage { width: 100%; min-width: 0; }
}
</style>
