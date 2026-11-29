/** 可获取时记录局域网 IPv4；浏览器隐藏地址、平台不支持时保持为空。 */
const DETECT_TIMEOUT_MS = 500
const SUCCESS_CACHE_MS = 30_000
const FAILURE_CACHE_MS = 5_000

let cached: string | null = null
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

export function invalidateLocalIpv4(): void {
  networkRevision++
  cached = null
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
function androidLocalIpv4(): string | null {
  try {
    if (typeof plus === 'undefined' || plus.os.name !== 'Android' || !plus.android) return null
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
        if (ipv4) return ipv4
      }
    }
  } catch { /* 不支持 NativeJS、平台拒绝或接口枚举失败时不影响登录。 */ }
  return null
}

/** H5 只收集 host 候选；无 STUN、媒体权限或 mDNS 反查。 */
function browserLocalIpv4(): { promise: Promise<string | null>; cancel: () => void } {
  let cancel = () => {}
  const promise = new Promise<string | null>(resolve => {
    if (typeof RTCPeerConnection === 'undefined') { resolve(null); return }
    let peer: RTCPeerConnection | null = null
    let done = false
    let timer: ReturnType<typeof setTimeout> | undefined
    const finish = (address: string | null) => {
      if (done) return
      done = true
      if (timer !== undefined) clearTimeout(timer)
      if (peer) {
        peer.onicecandidate = null
        peer.onicegatheringstatechange = null
        try { peer.close() } catch { /* 已完成结果仍可使用。 */ }
      }
      resolve(address)
    }
    cancel = () => finish(null)
    try {
      peer = new RTCPeerConnection({ iceServers: [] })
      peer.onicecandidate = event => {
        const candidate = event.candidate
        if (!candidate) { finish(null); return }
        const fields = candidate.candidate.trim().split(/\s+/)
        if ((candidate.type && candidate.type !== 'host') || fields[7] !== 'host') return
        const address = normalizeLocalIpv4(candidate.address || fields[4])
        if (address) finish(address)
      }
      peer.onicegatheringstatechange = () => {
        if (peer?.iceGatheringState === 'complete') finish(null)
      }
      timer = setTimeout(() => finish(null), DETECT_TIMEOUT_MS)
      peer.createDataChannel('local-address')
      const activePeer = peer
      void activePeer.createOffer().then(offer => {
        if (!done) return activePeer.setLocalDescription(offer)
      }).catch(() => finish(null))
    } catch { finish(null) }
  })
  return { promise, cancel: () => cancel() }
}

/** 与公网探测并行、按需触发；缺少地址时不猜测、不阻断业务请求。 */
export function detectLocalIpv4(): Promise<string | null> {
  watchNetwork()
  if (Date.now() < expiresAt) return Promise.resolve(cached)
  if (pending?.revision === networkRevision) return pending.promise
  const revision = networkRevision
  let probe: { promise: Promise<string | null>; cancel: () => void }
  // #ifdef H5
  probe = browserLocalIpv4()
  // #endif
  // #ifndef H5
  probe = { promise: Promise.resolve(androidLocalIpv4()), cancel: () => {} }
  // #endif
  const promise = probe.promise.then(address => {
    if (revision !== networkRevision) return null
    cached = address
    expiresAt = Date.now() + (address ? SUCCESS_CACHE_MS : FAILURE_CACHE_MS)
    return address
  }).finally(() => {
    if (pending?.revision === revision) pending = null
  })
  pending = { revision, promise, cancel: probe.cancel }
  return promise
}
