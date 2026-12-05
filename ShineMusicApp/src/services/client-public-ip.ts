/** 公网 IPv4 探测结果仅供日志展示，不替代服务端看到的请求来源地址。 */
const PROBE_URL = 'https://ipv4.icanhazip.com'
const PROBE_TIMEOUT_MS = 10_000
const SUCCESS_CACHE_MS = 60_000
const FAILURE_CACHE_MS = 5_000

export interface PublicIpv4Probe {
  address: string | null
  status: string
  checkedAt: string | null
  reason: string | null
}
const emptyProbe = (): PublicIpv4Probe => ({ address: null, status: 'not_detected', checkedAt: null, reason: null })
let metadata = emptyProbe()
let cached: string | null = null
let expiresAt = 0
let networkRevision = 0
let watchingNetwork = false
let pending: { revision: number; promise: Promise<string | null> } | null = null
/** 只接受规范的点分十进制公网 IPv4；拒绝 IPv6、列表及本地/保留网段。 */
export function normalizePublicIpv4(value: unknown): string | null {
  if (typeof value !== 'string') return null
  const address = value.trim()
  if (!/^(?:0|[1-9]\d{0,2})(?:\.(?:0|[1-9]\d{0,2})){3}$/.test(address)) return null
  const [a, b, c] = address.split('.').map(Number)
  if (address.split('.').some(part => Number(part) > 255)) return null
  if (a === 0 || a === 10 || a === 127 || a >= 224 ||
      (a === 100 && b >= 64 && b <= 127) ||
      (a === 169 && b === 254) || (a === 172 && b >= 16 && b <= 31) ||
      (a === 192 && (b === 168 || (b === 0 && (c === 0 || c === 2)) || (b === 88 && c === 99))) ||
      (a === 198 && (b === 18 || b === 19 || (b === 51 && c === 100))) ||
      (a === 203 && b === 0 && c === 113)) return null
  return address
}

export function invalidatePublicIpv4(): void {
  networkRevision++
  cached = null
  metadata = emptyProbe()
  expiresAt = 0
  pending = null
}

/** 上传等同步请求通道可以复用未过期结果，但不额外阻塞文件请求。 */
export function cachedPublicIpv4(): string | null {
  return Date.now() < expiresAt ? cached : null
}

export function cachedPublicIpv4Probe(): PublicIpv4Probe {
  return Date.now() < expiresAt ? { ...metadata } : emptyProbe()
}

function watchNetwork(): void {
  if (watchingNetwork) return
  watchingNetwork = true
  try {
    if (typeof uni !== 'undefined' && typeof uni.onNetworkStatusChange === 'function') {
      uni.onNetworkStatusChange(invalidatePublicIpv4)
    }
  } catch { /* 平台不支持网络事件时依靠短缓存过期。 */ }
  // #ifdef H5
  if (typeof window !== 'undefined') {
    window.addEventListener('online', invalidatePublicIpv4)
    window.addEventListener('offline', invalidatePublicIpv4)
  }
  // #endif
}

/** 使用当前系统网络路由查询公网 IPv4；不携带登录凭据，失败不阻断业务。 */
export function detectPublicIpv4(): Promise<string | null> {
  watchNetwork()
  if (Date.now() < expiresAt) return Promise.resolve(cached)
  if (pending?.revision === networkRevision) return pending.promise
  const revision = networkRevision
  const probe = new Promise<string | null>(resolve => {
    let done = false
    let task: ReturnType<typeof uni.request> | undefined
    const finish = (address: string | null, status: string, reason: string | null) => {
      if (done) return
      done = true
      clearTimeout(timer)
      if (revision !== networkRevision) { resolve(null); return }
      cached = address
      metadata = { address, status, checkedAt: new Date(Date.now()).toISOString(), reason }
      expiresAt = Date.now() + (address ? SUCCESS_CACHE_MS : FAILURE_CACHE_MS)
      resolve(address)
    }
    // 原生平台的超时回调也可能延迟；独立上限保证登录不被探测挂起。
    const timer = setTimeout(() => {
      finish(null, 'timeout', 'timeout')
      try { task?.abort?.() } catch { /* 超时结果已完成。 */ }
    }, PROBE_TIMEOUT_MS)
    try {
      task = uni.request({
        url: PROBE_URL,
        method: 'GET',
        header: {},
        dataType: 'text',
        responseType: 'text',
        withCredentials: false,
        timeout: PROBE_TIMEOUT_MS,
        success: response => {
          if (response.statusCode !== 200) { finish(null, 'failed', 'http_error'); return }
          const address = normalizePublicIpv4(response.data)
          finish(address, address ? 'success' : 'failed', address ? null : 'invalid_ip')
        },
        fail: () => finish(null, 'failed', 'network_error'),
      })
    } catch { finish(null, 'failed', 'network_error') }
  })
  const promise = probe.finally(() => {
    if (pending?.revision === revision) pending = null
  })
  pending = { revision, promise }
  return promise
}
