import { currentApiBase, getApiBaseOverride, request, setApiBaseOverride } from '@/services/http'
import { ApiHealthStatusContract, contract } from '@/types/api.validation.generated'

const healthContract = contract.object<{ status: 'ok' }>({
  status: { contract: { check(value, path) {
    ApiHealthStatusContract.check({ status: value }, path)
    if (value !== 'ok') throw new Error('Invalid health status')
  } } },
})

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
    placeholderText: t('drawer.serverPlaceholder'),
    confirmText: t('drawer.serverSaveTest'),
    success: ({ confirm, content }) => {
      if (!confirm) return
      try {
        setApiBaseOverride(content ?? '')
      } catch {
        uni.showToast({ title: t('drawer.serverInvalidAddress'), icon: 'none' })
        return
      }
      const base = currentApiBase()
      onChanged?.(base)
      if (!getApiBaseOverride()) {
        uni.showToast({ title: t('drawer.serverRestored'), icon: 'none' })
        return
      }
      uni.showLoading({ title: t('drawer.serverTesting') })
      void request('GET', `${base}/health`, healthContract, undefined, { withAuth: false, timeoutMs: 8000 })
        .then(() => uni.showToast({ title: t('drawer.serverConnected'), icon: 'none' }))
        .catch(() => uni.showToast({ title: t('drawer.serverNotConnected'), icon: 'none' }))
        .finally(() => uni.hideLoading())
    },
  })
}
