import type { Router } from 'vue-router'

const RELOAD_KEY = 'shine.web.chunkReload'
const RELOAD_COOLDOWN_MS = 60_000

export function isChunkLoadError(error: unknown): boolean {
  const message = typeof error === 'string' ? error
    : error && typeof error === 'object' && 'message' in error ? String(error.message) : ''
  return /Failed to fetch dynamically imported module|error loading dynamically imported module|Importing a module script failed|Loading (?:CSS )?chunk .+ failed|Unable to preload CSS for/i.test(message)
}

interface RecoveryOptions {
  confirmRefresh: (message: string) => Promise<boolean>
  showError: (message: string) => void
}

/** Failed lazy routes must remain visible to the user without discarding their current work. */
export function installChunkLoadRecovery(router: Pick<Router, 'onError' | 'afterEach'>, options: RecoveryOptions): () => void {
  let prompting = false
  let lastMessage = ''
  let lastReportedAt = 0

  function targetPath(value?: string): string {
    const current = `${window.location.pathname}${window.location.search}${window.location.hash}`
    if (!value?.startsWith('/') || value.startsWith('//') || /[\\\u0000-\u0020]/.test(value)) return current
    const url = new URL(value, window.location.origin)
    return url.origin === window.location.origin ? `${url.pathname}${url.search}${url.hash}` : current
  }

  function recentlyReloaded(target: string): boolean {
    try {
      const previous = JSON.parse(window.sessionStorage.getItem(RELOAD_KEY) || 'null')
      const age = Date.now() - Number(previous?.at)
      return previous?.target === target && age >= 0 && age < RELOAD_COOLDOWN_MS
    } catch {
      return false
    }
  }

  async function recover(error: unknown, path?: string) {
    if (!isChunkLoadError(error) || prompting) return
    const message = typeof error === 'string' ? error : String((error as Error).message)
    if (message === lastMessage && Date.now() - lastReportedAt < 1500) return
    lastMessage = message
    lastReportedAt = Date.now()
    if (window.navigator.onLine === false) {
      options.showError('页面文件加载失败：当前网络已断开，请恢复网络后重新点击菜单。')
      return
    }
    const target = targetPath(path)
    if (recentlyReloaded(target)) {
      options.showError('刷新后页面文件仍未加载成功，请稍后重试或联系管理员检查发布文件。当前页面不会继续自动刷新。')
      return
    }
    prompting = true
    try {
      const confirmed = await options.confirmRefresh('目标页面的文件加载失败，可能是网站刚刚更新或网络异常。是否刷新网站并打开目标页面？刷新会丢失当前页面尚未保存的内容、歌单解析结果和勾选，请先确认是否需要保留。')
      if (!confirmed) return
      try {
        window.sessionStorage.setItem(RELOAD_KEY, JSON.stringify({ target, at: Date.now() }))
      } catch {
        options.showError('浏览器无法记录恢复状态，请先保留当前内容，再手动刷新网站。')
        return
      }
      window.location.assign(target)
    } catch {
      options.showError('页面恢复未完成，请先保留当前内容，再手动刷新网站。')
    } finally {
      prompting = false
    }
  }

  const removeErrorHandler = router.onError((error, to) => { void recover(error, to.fullPath) })
  const removeAfterEach = router.afterEach((to, _from, failure) => {
    if (failure) return
    try {
      const previous = JSON.parse(window.sessionStorage.getItem(RELOAD_KEY) || 'null')
      if (previous?.target === to.fullPath) window.sessionStorage.removeItem(RELOAD_KEY)
    } catch { /* Recovery feedback still works when storage is unavailable. */ }
  })
  const onPreloadError = (event: Event) => {
    const error = (event as Event & { payload?: unknown }).payload
    // Let Vue Router receive the original rejection and retain the intended destination.
    // The deferred fallback also covers lazy modules that were loaded outside the router.
    if (isChunkLoadError(error)) window.setTimeout(() => { void recover(error) }, 0)
  }
  window.addEventListener('vite:preloadError', onPreloadError)
  return () => {
    removeErrorHandler()
    removeAfterEach()
    window.removeEventListener('vite:preloadError', onPreloadError)
  }
}
