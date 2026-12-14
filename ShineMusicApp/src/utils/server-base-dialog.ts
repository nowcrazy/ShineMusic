import { currentApiBase, currentApiOrigin, getApiBaseOverride, http, requireHttps, setApiBaseOverride } from '@/services/http'
import { ApiHealthStatusContract } from '@/types/api.validation.generated'

/**
 * 服务器地址编辑弹窗（个人抽屉与登录页共用）。
 * 登录页也提供入口，避免「内置地址不可达 → 无法登录 → 进不了设置改地址」的死锁。
 * 留空确认 = 清除自定义、恢复内置地址；连不通也会保存，便于提前填好新地址。
 */
export function promptServerBase(t: (key: string) => string, onChanged?: (base: string) => void) {
  uni.showModal({
    title: t('drawer.serverAddress'),
    editable: true,
    content: getApiBaseOverride(),
    placeholderText: t(requireHttps ? 'drawer.httpsPlaceholder' : 'drawer.serverPlaceholder'),
    confirmText: t('drawer.serverSaveTest'),
    success: ({ confirm, content }) => {
      if (!confirm) return
      const previousOrigin = currentApiOrigin()
      try {
        setApiBaseOverride(content ?? '')
      } catch {
        uni.showToast({ title: t(requireHttps ? 'drawer.httpsInvalidAddress' : 'drawer.serverInvalidAddress'), icon: 'none' })
        return
      }
      const base = currentApiBase()
      onChanged?.(base)
      if (currentApiOrigin() !== previousOrigin) {
        // Dispose every old-server page instance and its form data before the user signs in again.
        uni.reLaunch({ url: '/pages/auth/login' })
      }
      if (!getApiBaseOverride()) {
        uni.showToast({ title: t('drawer.serverRestored'), icon: 'none' })
        return
      }
      uni.showLoading({ title: t('drawer.serverTesting') })
      void http.get('/health', ApiHealthStatusContract, false, 8000)
        .then(health => {
          uni.showToast({ title: health.status === 'ok' ? t('drawer.serverConnected') : t('drawer.serverNotConnected'), icon: 'none' })
        })
        .catch(() => {
          uni.showToast({ title: t('drawer.serverNotConnected'), icon: 'none' })
        })
        .finally(() => uni.hideLoading())
    },
  })
}
