<script setup lang="ts">
import { ref, watch } from 'vue'
import { captureSessionRevision, fetchWithSession, isSessionRevisionCurrent, resolveUrl } from '@/services/http'

const props = withDefaults(defineProps<{ src?: string | null; alt?: string }>(), { src: null, alt: '' })
const displayUrl = ref('')
const failed = ref(false)

// Draft covers require the administrator's session; keep bearer tokens out of image URLs.
watch(() => props.src, async (src, _, onCleanup) => {
  let active = true
  let objectUrl = ''
  const revision = captureSessionRevision()
  const controller = new AbortController()
  onCleanup(() => {
    active = false
    controller.abort()
    if (objectUrl) URL.revokeObjectURL(objectUrl)
  })
  displayUrl.value = ''
  failed.value = false
  if (!src) return
  if (!src.startsWith('/api/v1/admin/')) {
    displayUrl.value = src.startsWith('blob:') ? src : resolveUrl(src)
    return
  }
  try {
    const response = await fetchWithSession(resolveUrl(src), { signal: controller.signal })
    if (!response.ok || !response.headers.get('Content-Type')?.startsWith('image/')) return
    const blob = await response.blob()
    if (!active || !isSessionRevisionCurrent(revision)) return
    objectUrl = URL.createObjectURL(blob)
    displayUrl.value = objectUrl
  } catch {
    if (active) failed.value = true
  }
}, { immediate: true })
</script>

<template>
  <img v-if="displayUrl && !failed" :src="displayUrl" :alt="alt" @error="failed = true" />
  <span v-else aria-hidden="true">♪</span>
</template>

<style scoped>
img { width: 100%; height: 100%; object-fit: cover; }
</style>
