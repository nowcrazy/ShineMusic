/** 可获取时记录本机内网 IPv4 候选；浏览器候选可能包含虚拟网卡。 */
const DETECT_TIMEOUT_MS = 500
const SUCCESS_CACHE_MS = 30_000
const FAILURE_CACHE_MS = 5_000

export interface LocalIpProbe {
  status: string
  checkedAt: string | null
  reason: string | null
  source: string | null
}

interface LocalResult extends LocalIpProbe { address: string | null; addresses: string[] }
const emptyProbe = (): LocalIpProbe => ({ status: 'not_detected', checkedAt: null, reason: null, source: null })
const result = (status: string, reason: string | null, source: string, address: string | null = null, addresses = address ? [address] : []): LocalResult =>
  ({ status, reason, source, address, addresses, checkedAt: new Date(Date.now()).toISOString() })
let cachedProbe = emptyProbe()

let cached: string | null = null
let cachedAddresses: string[] = []
const MAX_ADDRESSES = 16
let expiresAt = 0
let networkRevision = 0
let watchingNetwork = false
let pending: { revision: number; promise: Promise<string | null>; cancel: () => void } | null = null

/** 仅接受规范 RFC1918 地址，不解析 mDNS 名称、不采集其他设备标识。 */
export function normalizeLocalIpv4(value: unknown): string | null {
  if (typeof value !== 'string') return null
  const address = value.trim()
  if (!/^(?:0|[1-9]\d{0,2})(?:\.(?:0|[1-9]\d{0,2})){3}$/.test(address)) return null
  const bytes = address.split('.').map(Number)
  if (bytes.some(part => part > 255)) return null
  const [a, b] = bytes
  return a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) ? address : null
}

export function cachedLocalIpv4(): string | null {
  return Date.now() < expiresAt ? cached : null
}

export function cachedLocalIpv4s(): string[] {
  return Date.now() < expiresAt ? [...cachedAddresses] : []
}

export function cachedLocalIpProbe(): LocalIpProbe {
  return Date.now() < expiresAt ? { ...cachedProbe } : emptyProbe()
}

export function invalidateLocalIpv4(): void {
  networkRevision++
  cached = null
  cachedAddresses = []
  cachedProbe = emptyProbe()
  expiresAt = 0
  const previous = pending
  pending = null
  previous?.cancel()
}

function watchNetwork(): void {
  if (watchingNetwork) return
  watchingNetwork = true
  try {
    if (typeof uni !== 'undefined' && typeof uni.onNetworkStatusChange === 'function') {
      uni.onNetworkStatusChange(invalidateLocalIpv4)
    }
  } catch { /* 缺少事件 API 时使用短缓存。 */ }
  // #ifdef H5
  if (typeof window !== 'undefined') {
    window.addEventListener('online', invalidateLocalIpv4)
    window.addEventListener('offline', invalidateLocalIpv4)
  }
  // #endif
}

/** Android NativeJS 仅枚举已启用的 Wi-Fi/以太网接口，过滤 VPN/虚拟网卡。 */
function androidLocalIpv4(): LocalResult {
  try {
    if (typeof plus === 'undefined' || plus.os.name !== 'Android') {
      return result('unsupported', 'api_unavailable', 'unsupported')
    }
    if (!plus.android || typeof plus.android.importClass !== 'function' || typeof plus.android.invoke !== 'function') {
      return result('unsupported', 'api_unavailable', 'android_interface')
    }
    const android = plus.android as any
    const NetworkInterface = android.importClass('java.net.NetworkInterface')
    const interfaces = android.invoke(NetworkInterface, 'getNetworkInterfaces')
    for (let count = 0; interfaces && count < 64 && android.invoke(interfaces, 'hasMoreElements'); count++) {
      const network = android.invoke(interfaces, 'nextElement')
      const name = String(android.invoke(network, 'getName'))
      if (!/^(?:wlan|wifi|eth|en)[a-z0-9_.-]*$/i.test(name) ||
          !android.invoke(network, 'isUp') || android.invoke(network, 'isLoopback') || android.invoke(network, 'isVirtual')) continue
      const addresses = android.invoke(network, 'getInetAddresses')
      for (let index = 0; addresses && index < 32 && android.invoke(addresses, 'hasMoreElements'); index++) {
        const address = android.invoke(addresses, 'nextElement')
        const ipv4 = normalizeLocalIpv4(String(android.invoke(address, 'getHostAddress')))
        if (ipv4) return result('success', null, 'android_interface', ipv4)
      }
    }
  } catch { return result('failed', 'probe_error', 'android_interface') }
  return result('unavailable', 'no_candidate', 'android_interface')
}

/** H5 只收集 host 候选；无 STUN、媒体权限或 mDNS 反查。 */
function browserLocalIpv4(): { promise: Promise<LocalResult>; cancel: () => void } {
  let cancel = () => {}
  const promise = new Promise<LocalResult>(resolve => {
    if (typeof RTCPeerConnection === 'undefined') { resolve(result('unsupported', 'api_unavailable', 'webrtc')); return }
    let peer: RTCPeerConnection | null = null
    let channel: RTCDataChannel | undefined
    let sawMdns = false
    let done = false
    const addresses = new Set<string>()
    let timer: ReturnType<typeof setTimeout> | undefined
    const finish = (value: LocalResult) => {
      if (done) return
      done = true
      if (addresses.size) {
        const collected = [...addresses]
        value = result('success', null, 'webrtc', collected[0], collected)
      }
      if (timer !== undefined) clearTimeout(timer)
      if (peer) {
        peer.onicecandidate = null
        peer.onicegatheringstatechange = null
        try { channel?.close() } catch { /* 清理数据通道不影响结果。 */ }
        try { peer.close() } catch { /* 已完成结果仍可使用。 */ }
      }
      resolve(value)
    }
    const noCandidate = () => finish(result('unavailable', sawMdns ? 'address_not_exposed' : 'no_candidate', 'webrtc'))
    cancel = () => finish(result('failed', 'probe_error', 'webrtc'))
    try {
      peer = new RTCPeerConnection({ iceServers: [] })
      peer.onicecandidate = event => {
        const candidate = event.candidate
        if (!candidate) { noCandidate(); return }
        const fields = candidate.candidate.trim().split(/\s+/)
        if ((candidate.type && candidate.type !== 'host') || fields[7] !== 'host') return
        const literal = candidate.address || fields[4]
        if (typeof literal === 'string' && /\.local\.?$/i.test(literal)) sawMdns = true
        const address = normalizeLocalIpv4(literal)
        if (address && addresses.size < MAX_ADDRESSES) addresses.add(address)
      }
      peer.onicegatheringstatechange = () => {
        if (peer?.iceGatheringState === 'complete') noCandidate()
      }
      timer = setTimeout(() => finish(result('timeout', 'timeout', 'webrtc')), DETECT_TIMEOUT_MS)
      channel = peer.createDataChannel('local-address')
      const activePeer = peer
      void activePeer.createOffer().then(offer => {
        if (!done) return activePeer.setLocalDescription(offer)
      }).catch(() => finish(result('failed', 'probe_error', 'webrtc')))
    } catch { finish(result('failed', 'probe_error', 'webrtc')) }
  })
  return { promise, cancel: () => cancel() }
}

/** 与公网探测并行、按需触发；缺少地址时不猜测、不阻断业务请求。 */
export function detectLocalIpv4(): Promise<string | null> {
  watchNetwork()
  if (Date.now() < expiresAt) return Promise.resolve(cached)
  if (pending?.revision === networkRevision) return pending.promise
  const revision = networkRevision
  let probe: { promise: Promise<LocalResult>; cancel: () => void }
  // #ifdef H5
  probe = browserLocalIpv4()
  // #endif
  // #ifndef H5
  probe = { promise: Promise.resolve(androidLocalIpv4()), cancel: () => {} }
  // #endif
  const promise = probe.promise.then(value => {
    if (revision !== networkRevision) return null
    const { address, addresses, ...metadata } = value
    cachedAddresses = addresses
    cached = address
    cachedProbe = metadata
    expiresAt = Date.now() + (address ? SUCCESS_CACHE_MS : FAILURE_CACHE_MS)
    return address
  }).finally(() => {
    if (pending?.revision === revision) pending = null
  })
  pending = { revision, promise, cancel: probe.cancel }
  return promise
}
