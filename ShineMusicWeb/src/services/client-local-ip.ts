/** 浏览器允许公开的局域网 IPv4，仅供日志展示；不解析 mDNS 或请求设备权限。 */
const TIMEOUT_MS = 500
let cached: string | null = null
export interface LocalIpProbe { status: string; checkedAt: string | null; reason: string | null; source: string | null }
let metadata: LocalIpProbe | null = null
let expiresAt = 0
let networkRevision = 0
let watchingNetwork = false
let pending: { revision: number; promise: Promise<string | null>; cancel: () => void } | null = null

/** 只接受规范点分十进制 RFC 1918 地址，不接受 Tailscale、IPv6 或 mDNS 名称。 */
export function normalizeLocalIpv4(value: unknown): string | null {
  if (typeof value !== 'string' || !/^(?:0|[1-9]\d{0,2})(?:\.(?:0|[1-9]\d{0,2})){3}$/.test(value)) return null
  const octets = value.split('.').map(Number)
  if (octets.some(part => part > 255)) return null
  const [a, b] = octets
  return a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) ? value : null
}

export function cachedLocalIpv4(): string | null {
  return Date.now() < expiresAt ? cached : null
}

export function cachedLocalIpProbe(): LocalIpProbe {
  return metadata && Date.now() < expiresAt
    ? { ...metadata }
    : { status: 'not_detected', checkedAt: null, reason: null, source: null }
}

export function invalidateLocalIpv4(): void {
  networkRevision++
  cached = null
  metadata = null
  expiresAt = 0
  const previous = pending
  pending = null
  previous?.cancel()
}

/** 仅收集本机 host 候选；无 STUN/TURN、媒体权限、局域网扫描或 mDNS 解析。 */
export function detectLocalIpv4(): Promise<string | null> {
  if (!watchingNetwork && typeof window !== 'undefined') {
    watchingNetwork = true
    try {
      window.addEventListener('online', invalidateLocalIpv4)
      window.addEventListener('offline', invalidateLocalIpv4)
    } catch { /* 平台不支持网络事件时依赖短缓存。 */ }
  }
  if (Date.now() < expiresAt) return Promise.resolve(cached)
  if (pending?.revision === networkRevision) return pending.promise
  const revision = networkRevision
  let cancel = () => {}
  const probe = new Promise<string | null>(resolve => {
    let peer: RTCPeerConnection | undefined
    let channel: RTCDataChannel | undefined
    let done = false
    let hiddenAddress = false
    const finish = (value: string | null, status = 'unavailable', reason: string | null = hiddenAddress ? 'address_not_exposed' : 'no_candidate') => {
      if (done) return
      done = true
      clearTimeout(timer)
      if (peer) {
        peer.onicecandidate = null
        peer.onicegatheringstatechange = null
        try { channel?.close() } catch { /* 已关闭时无需处理。 */ }
        try { peer.close() } catch { /* 探测失败不阻断业务。 */ }
      }
      if (revision !== networkRevision) { resolve(null); return }
      cached = value
      metadata = { status: value ? 'success' : status, reason: value ? null : reason, source: 'webrtc', checkedAt: new Date(Date.now()).toISOString() }
      expiresAt = Date.now() + (value ? 60_000 : 5_000)
      resolve(value)
    }
    cancel = () => finish(null, 'failed', 'network_changed')
    const timer = setTimeout(() => finish(null, 'timeout', 'timeout'), TIMEOUT_MS)
    try {
      if (typeof RTCPeerConnection !== 'function') { finish(null, 'unsupported', 'api_unavailable'); return }
      const connection = new RTCPeerConnection({ iceServers: [], iceCandidatePoolSize: 0 })
      peer = connection
      connection.onicecandidate = event => {
        if (!event.candidate) { finish(null); return }
        const candidate = event.candidate
        const fields = candidate.candidate.trim().split(/\s+/)
        const type = candidate.type || (fields[6] === 'typ' ? fields[7] : '')
        if (type !== 'host') return
        const rawAddress = candidate.address || fields[4]
        if (typeof rawAddress === 'string' && rawAddress.endsWith('.local')) hiddenAddress = true
        const address = normalizeLocalIpv4(rawAddress)
        if (address) finish(address)
      }
      connection.onicegatheringstatechange = () => {
        if (connection.iceGatheringState === 'complete') finish(null)
      }
      channel = connection.createDataChannel('client-local-ip')
      void connection.createOffer().then(offer => {
        if (!done) return connection.setLocalDescription(offer)
      }).catch(() => finish(null, 'failed', 'probe_error'))
    } catch { finish(null, 'failed', 'probe_error') }
  })
  const promise = probe.finally(() => {
    if (pending?.revision === revision) pending = null
  })
  pending = { revision, promise, cancel }
  return promise
}
