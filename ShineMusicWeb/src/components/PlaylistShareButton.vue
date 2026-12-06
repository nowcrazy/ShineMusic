<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { Share } from '@element-plus/icons-vue'
import { createPlaylistShare, playlistShareLink } from '@/services/playlist-share'
import { describeError } from '@/services/errors'

// Only render with an ID obtained from /me/playlists or a successful import of our own copy.
const props = defineProps<{ playlistId: string }>()
const busy = ref(false)
const open = ref(false)
const link = ref('')
const error = ref('')
let generation = 0
watch(() => props.playlistId, () => {
  generation++
  busy.value = false
  open.value = false
  link.value = ''
  error.value = ''
})
onBeforeUnmount(() => { generation++ })

async function copyLink() {
  try {
    await navigator.clipboard.writeText(link.value)
    ElMessage.success('分享链接已复制')
  } catch {
    ElMessage.info('请选中下方链接手动复制')
  }
}

async function share() {
  if (busy.value || !props.playlistId) return
  const request = ++generation
  busy.value = true
  error.value = ''
  open.value = true
  try {
    const result = await createPlaylistShare(props.playlistId)
    if (request !== generation) return
    link.value = playlistShareLink(result.sharePath)
    await copyLink()
  } catch (cause) {
    if (request === generation) error.value = describeError(cause, '生成分享链接失败')
  } finally {
    if (request === generation) busy.value = false
  }
}
</script>

<template>
  <el-button :loading="busy" :disabled="!playlistId" :icon="Share" @click="share">分享歌单</el-button>
  <el-dialog v-model="open" title="分享我的歌单" width="min(92vw, 520px)" append-to-body>
    <p>其他用户使用本系统账号登录后，即可收听已入库歌曲，或保存自己的独立副本。</p>
    <el-skeleton v-if="busy && !link" :rows="2" animated />
    <el-alert v-if="error" :title="error" type="error" :closable="false" show-icon />
    <el-input v-if="link" :model-value="link" readonly aria-label="歌单分享链接" @focus="(event) => (event.target as HTMLInputElement).select()" />
    <template #footer>
      <el-button @click="open = false">关闭</el-button>
      <el-button v-if="error" type="primary" :loading="busy" @click="share">重试</el-button>
      <el-button v-if="link" type="primary" @click="copyLink">复制链接</el-button>
    </template>
  </el-dialog>
</template>
