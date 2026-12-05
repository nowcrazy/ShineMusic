/**
 * 当前用户头像是私有资源：先携带 Bearer 下载，再给 image 使用本地地址。
 * 资料页、抽屉和首页共用一份结果；换图期间保留旧图，登出/切服时立即清理。
 */
import { computed, ref, watch } from 'vue'
import { currentUser, isAuthenticated } from './session-state'
import { assertApiContextCurrent, captureApiContext, isApiContextCurrent, subscribeApiContextChange, type ApiRequestContext } from './http'
import { downloadApiFile, withApiFetch } from './file-requests'

const source = ref('')
export const currentAvatarSource = computed(() => source.value)
let generation = 0
let loadedKey = ''
let pending: { key: string; promise: Promise<void> } | null = null

function releaseSource(path: string) {
  if (!path) return
  // #ifdef H5
  if (path.startsWith('blob:')) URL.revokeObjectURL(path)
  // #endif
  // #ifdef APP-PLUS
  try { plus.io.resolveLocalFileSystemURL(path, entry => entry.remove(() => {}, () => {}), () => {}) } catch { /* best effort */ }
  // #endif
}

function clearAvatar() {
  generation++
  loadedKey = ''
  pending = null
  const previous = source.value
  source.value = ''
  releaseSource(previous)
}

async function downloadAvatar(context: ApiRequestContext, avatarUrl: string): Promise<string> {
  // #ifdef H5
  const blob = await withApiFetch(avatarUrl, {}, async response => {
    if (!response.ok) throw new Error(`Avatar download failed (${response.status})`)
    return response.blob()
  }, context)
  assertApiContextCurrent(context)
  return URL.createObjectURL(blob)
  // #endif
  // #ifndef H5
  return downloadApiFile(avatarUrl, context)
  // #endif
}

/** 可由上传流程等待新图就绪；相同版本的并发调用共享下载。 */
export function loadCurrentAvatar(): Promise<void> {
  const context = captureApiContext()
  const avatarUrl = currentUser.value?.avatarUrl
  if (!isAuthenticated.value || !avatarUrl || currentUser.value?.id !== context.userId) {
    clearAvatar()
    return Promise.resolve()
  }
  const key = `${context.revision}|${avatarUrl}`
  if (pending?.key === key) return pending.promise
  if (loadedKey === key) return Promise.resolve()
  const version = ++generation
  const promise = (async () => {
    try {
      const downloaded = await downloadAvatar(context, avatarUrl)
      if (version !== generation || currentUser.value?.avatarUrl !== avatarUrl || !isApiContextCurrent(context)) {
        releaseSource(downloaded)
        return
      }
      const previous = source.value
      source.value = downloaded
      loadedKey = key
      releaseSource(previous)
    } catch {
      // 下载失败时保留当前头像（首次加载显示昵称首字母），不阻断会话或资料编辑。
    } finally {
      if (pending?.key === key) pending = null
    }
  })()
  pending = { key, promise }
  return promise
}

subscribeApiContextChange(clearAvatar)
watch(() => [isAuthenticated.value, currentUser.value?.id, currentUser.value?.avatarUrl], () => { void loadCurrentAvatar() }, { immediate: true, flush: 'sync' })
