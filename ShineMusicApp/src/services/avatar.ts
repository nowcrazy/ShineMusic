/**
 * 当前用户头像是私有资源：先携带 Bearer 下载，再给 image 使用本地地址。
 * 资料页、抽屉和首页共用一份结果；换图期间保留旧图，登出/切服时立即清理。
 */
import { computed, ref, watch } from 'vue'
import { currentUser, isAuthenticated } from './session-state'
import { getAccessToken } from './tokens'
import { clientInfoHeaders } from './client-info'
import { ApiContextChangedError, assertApiContextCurrent, assertApiRequestOrigin, captureApiContext, isApiContextCurrent, refreshAccessToken, resolveUrl, subscribeApiContextChange, trackApiRequest, type ApiRequestContext } from './http'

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
  const target = resolveUrl(avatarUrl)
  assertApiRequestOrigin(context, target)
  const headers = () => {
    assertApiRequestOrigin(context, target)
    const header: Record<string, string> = clientInfoHeaders()
    const token = getAccessToken()
    if (token) header.Authorization = `Bearer ${token}`
    return header
  }
  // #ifdef H5
  const controller = new AbortController()
  const unregister = trackApiRequest(context, () => controller.abort())
  try {
    const send = () => fetch(target, { headers: headers(), signal: controller.signal })
    let response = await send()
    assertApiContextCurrent(context)
    if (response.status === 401 && await refreshAccessToken()) {
      assertApiContextCurrent(context)
      response = await send()
    }
    if (!response.ok) throw new Error(`Avatar download failed (${response.status})`)
    const blob = await response.blob()
    assertApiContextCurrent(context)
    return URL.createObjectURL(blob)
  } finally {
    unregister()
  }
  // #endif
  // #ifndef H5
  const sendOnce = () => new Promise<UniApp.DownloadSuccessData>((resolve, reject) => {
    let settled = false
    let unregister = () => {}
    const finish = (result?: UniApp.DownloadSuccessData, error?: unknown) => {
      if (settled) {
        if (result?.tempFilePath) releaseSource(result.tempFilePath)
        return
      }
      settled = true
      unregister()
      if (!isApiContextCurrent(context)) {
        if (result?.tempFilePath) releaseSource(result.tempFilePath)
        reject(new ApiContextChangedError())
      } else if (error) reject(error)
      else resolve(result!)
    }
    const task = uni.downloadFile({
      url: target,
      header: headers(),
      success: result => finish(result),
      fail: error => finish(undefined, error),
    })
    unregister = trackApiRequest(context, () => {
      task.abort()
      finish(undefined, new ApiContextChangedError())
    })
    if (settled) unregister()
  })
  let result = await sendOnce()
  let temporaryPath = result.tempFilePath
  try {
    if (result.statusCode === 401) {
      releaseSource(temporaryPath)
      temporaryPath = ''
      if (await refreshAccessToken()) {
        assertApiContextCurrent(context)
        result = await sendOnce()
        temporaryPath = result.tempFilePath
      }
    }
    assertApiContextCurrent(context)
    if (result.statusCode !== 200 || !temporaryPath) {
      throw new Error(`Avatar download failed (${result.statusCode})`)
    }
    return temporaryPath
  } catch (error) {
    // 成功回调已解除取消监听；若 await 恢复前切换账号，这里仍需释放刚下载的文件。
    releaseSource(temporaryPath)
    throw error
  }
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
