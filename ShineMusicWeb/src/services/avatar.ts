/** 当前头像需要 Bearer 鉴权，下载为 Blob 后供账号入口与资料弹窗共用。 */
import { onScopeDispose, readonly, ref, watch } from 'vue'
import { currentUser, isAuthenticated, sessionGeneration } from './session'
import { captureSessionRevision, fetchWithSession, isSessionRevisionCurrent, resolveUrl } from './http'

/** 在布局作用域内缓存头像；删除、退出登录和布局卸载时释放图片。 */
export function useCurrentAvatar() {
  const source = ref('')
  let owner = ''
  let loadedKey = ''
  let generation = 0
  let disposed = false
  let pending: { key: string; promise: Promise<void> } | null = null

  function clearAvatar() {
    generation++
    owner = ''
    loadedKey = ''
    pending = null
    const previous = source.value
    source.value = ''
    if (previous) URL.revokeObjectURL(previous)
  }

  function loadCurrentAvatar(): Promise<void> {
    const revision = captureSessionRevision()
    const user = currentUser.value
    const avatarUrl = user?.avatarUrl
    if (disposed || !isAuthenticated.value || !user || !avatarUrl) {
      clearAvatar()
      return Promise.resolve()
    }

    const nextOwner = `${revision}|${user.id}`
    if (owner !== nextOwner) clearAvatar()
    owner = nextOwner
    const key = `${nextOwner}|${avatarUrl}`
    if (pending?.key === key) return pending.promise
    if (loadedKey === key) return Promise.resolve()

    const version = ++generation
    const promise = (async () => {
      try {
        // fetchWithSession 统一附带凭据，并处理访问令牌过期后的刷新重试。
        const response = await fetchWithSession(resolveUrl(avatarUrl), {}, revision)
        if (!response.ok || !response.headers.get('Content-Type')?.startsWith('image/')) return
        const blob = await response.blob()
        if (disposed || version !== generation || !isSessionRevisionCurrent(revision)
          || !isAuthenticated.value || currentUser.value?.id !== user.id
          || currentUser.value?.avatarUrl !== avatarUrl) return
        const downloaded = URL.createObjectURL(blob)
        const previous = source.value
        source.value = downloaded
        loadedKey = key
        if (previous) URL.revokeObjectURL(previous)
      } catch {
        // 首次失败显示默认图标；更换失败保留当前头像，下次打开弹窗可重试。
      } finally {
        if (pending?.key === key && version === generation) pending = null
      }
    })()
    pending = { key, promise }
    return promise
  }

  watch(sessionGeneration, clearAvatar, { flush: 'sync' })
  watch(
    () => [isAuthenticated.value, currentUser.value?.id, currentUser.value?.avatarUrl],
    () => { void loadCurrentAvatar() },
    { immediate: true, flush: 'sync' },
  )
  onScopeDispose(() => {
    disposed = true
    clearAvatar()
  })

  return { avatarSrc: readonly(source), loadCurrentAvatar }
}
