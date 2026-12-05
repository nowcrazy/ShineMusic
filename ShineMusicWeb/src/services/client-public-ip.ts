/** 单独检测客户端的公网 IPv4，供日志展示；请求来源仍由后端独立记录。 */
const PROBE_URL = 'https://ipv4.icanhazip.com'
const TIMEOUT_MS = 10_000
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

/** 拒绝非规范写法和私网、共享、链路本地、文档及保留地址。 */
export function normalizePublicIpv4(value: unknown): string | null {
  if (typeof value !== 'string') return null
  const address = value.trim()
  if (!/^(?:0|[1-9]\d{0,2})(?:\.(?:0|[1-9]\d{0,2})){3}$/.test(address)) return null
  const octets = address.split('.').map(Number)
  const [a, b, c] = octets
  if (octets.some(part => part > 255) || a === 0 || a === 10 || a === 127 || a >= 224 ||
      (a === 100 && b >= 64 && b <= 127) || (a === 169 && b === 254) ||
      (a === 172 && b >= 16 && b <= 31) ||
      (a === 192 && (b === 168 || (b === 0 && (c === 0 || c === 2)) || (b === 88 && c === 99))) ||
      (a === 198 && (b === 18 || b === 19 || (b === 51 && c === 100))) ||
      (a === 203 && b === 0 && c === 113)) return null
  return address
}

export function cachedPublicIpv4(): string | null {
  return Date.now() < expiresAt ? cached : null
}

export function cachedPublicIpv4Probe(): PublicIpv4Probe {
  return Date.now() < expiresAt ? { ...metadata } : emptyProbe()
}

export function invalidatePublicIpv4(): void {
  networkRevision++
  cached = null
  metadata = emptyProbe()
  expiresAt = 0
  pending = null
}

/** IPv4-only HTTPS出口检测，遵循客户端当前网络路由，不携带登录信息；最多等待 10 秒。 */
export function detectPublicIpv4(): Promise<string | null> {
  if (!watchingNetwork && typeof window !== 'undefined') {
    watchingNetwork = true
    window.addEventListener('online', invalidatePublicIpv4)
    window.addEventListener('offline', invalidatePublicIpv4)
  }
  if (Date.now() < expiresAt) return Promise.resolve(cached)
  if (pending?.revision === networkRevision) return pending.promise
  if (typeof fetch !== 'function') {
    metadata = { address: null, status: 'unsupported', checkedAt: new Date().toISOString(), reason: 'api_unavailable' }
    expiresAt = Date.now() + 5_000
    return Promise.resolve(null)
  }
  const revision = networkRevision
  const probe = new Promise<string | null>(resolve => {
    let controller: AbortController | undefined
    let done = false
    const finish = (value: string | null, status: string, reason: string | null) => {
      if (done) return
      done = true
      clearTimeout(timer)
      if (revision !== networkRevision) { resolve(null); return }
      cached = value
      metadata = { address: value, status, checkedAt: new Date(Date.now()).toISOString(), reason }
      expiresAt = Date.now() + (value ? 60_000 : 5_000)
      resolve(value)
    }
    const timer = setTimeout(() => { finish(null, 'timeout', 'timeout'); controller?.abort() }, TIMEOUT_MS)
    try {
      controller = new AbortController()
      void fetch(PROBE_URL, {
        signal: controller.signal, credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer',
      }).then(async response => {
        if (!response.ok) { finish(null, 'failed', 'http_error'); return }
        const address = normalizePublicIpv4(await response.text())
        finish(address, address ? 'success' : 'failed', address ? null : 'invalid_ip')
      }).catch(() => finish(null, 'failed', 'network_error'))
    } catch { finish(null, 'failed', 'network_error') }
  })
  const promise = probe.finally(() => {
    if (pending?.revision === revision) pending = null
  })
  pending = { revision, promise }
  return promise
}
