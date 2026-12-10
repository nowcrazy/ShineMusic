/** Best-effort local address detection using real TS modules and simulated browser/NativeJS APIs. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import ts from 'typescript'
import { apiContracts, successEnvelope } from './api-contract-fixtures.mjs'

const okContract = apiContracts.contract.object({ ok: { contract: apiContracts.contract.boolean } })

const services = fileURLToPath(new URL('../src/services/', import.meta.url))
const origin = 'https://music.test'
const lan = '192.168.1.113'
const ipv4 = '117.185.162.50'
const candidate = (address, type = 'host') => ({ candidate: `candidate:1 1 UDP 123 ${address} 1234 typ ${type}`, address, type })

function enumeration(items) {
  let index = 0
  return { hasMoreElements: () => index < items.length, nextElement: () => items[index++] }
}

function network(name, addresses, { up = true, loopback = false, virtual = false } = {}) {
  return {
    getName: () => name,
    isUp: () => up,
    isLoopback: () => loopback,
    isVirtual: () => virtual,
    getInetAddresses: () => enumeration(addresses.map(value => ({ getHostAddress: () => value }))),
  }
}

function harness({ h5 = true, available = true, constructionThrows = false, offerFails = false, interfaces = [], os = 'Android', endpoint } = {}) {
  let now = 1000
  const requests = []
  const peers = []
  const timers = new Map()
  const networkListeners = []
  const cache = new Map()
  let nextTimer = 0
  class Peer {
    constructor(options) {
      if (constructionThrows) throw new Error('disabled by browser policy')
      this.options = options
      this.closed = 0
      this.iceGatheringState = 'new'
      peers.push(this)
    }
    createDataChannel(name) { this.channelName = name; this.channel = { closed: 0, close() { this.closed++ } }; return this.channel }
    createOffer() { return offerFails ? Promise.reject(new Error('not supported')) : Promise.resolve({ type: 'offer', sdp: '' }) }
    setLocalDescription() { this.descriptionSet = true; return Promise.resolve() }
    close() { this.closed++ }
  }
  const android = {
    importClass(name) { assert.equal(name, 'java.net.NetworkInterface'); return { getNetworkInterfaces: () => enumeration(interfaces) } },
    invoke(target, method, ...args) { return target[method](...args) },
  }
  const context = vm.createContext({
    URL, console,
    Date: class extends Date { static now() { return now } },
    setTimeout(callback, delay) { const id = ++nextTimer; timers.set(id, { callback, at: now + delay }); return id },
    clearTimeout(id) { timers.delete(id) },
    ...(available ? { RTCPeerConnection: Peer } : {}),
    plus: { os: { name: os }, android },
    __SM_API_BASE__: origin,
    location: { origin },
    uni: {
      getStorageSync: () => '', setStorageSync() {}, removeStorageSync() {},
      getSystemInfoSync: () => ({ platform: 'android' }),
      onNetworkStatusChange(callback) { networkListeners.push(callback) },
      request(options) { requests.push(options); return { abort() {} } },
    },
  })
  function load(name) {
    if (name === '@/locale') return { t: value => value }
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name === './tokens') return { clearTokens() {}, getAccessToken: () => 'token', getRefreshToken: () => '' }
    const file = path.resolve(services, name.endsWith('.ts') ? name : `${name}.ts`)
    if (cache.has(file)) return cache.get(file).exports
    const module = { exports: {} }
    cache.set(file, module)
    const active = []
    const source = fs.readFileSync(file, 'utf8').split(/\r?\n/).filter(line => {
      if (/^\s*\/\/ #ifdef H5\s*$/.test(line)) { active.push(h5); return false }
      if (/^\s*\/\/ #ifndef H5\s*$/.test(line)) { active.push(!h5); return false }
      if (/^\s*\/\/ #endif\s*$/.test(line) && active.length) { active.pop(); return false }
      return active.every(Boolean)
    }).join('\n').replaceAll('import.meta.env', `(${JSON.stringify({ VITE_DIRECT_IP_PROBE_URL: endpoint })})`)
    const code = ts.transpileModule(source, {
      compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
    }).outputText
    vm.runInContext(`(function(require,module,exports){${code}\n})`, context, { filename: file })(load, module, module.exports)
    return module.exports
  }
  function advance(ms) {
    now += ms
    for (const [id, timer] of [...timers]) {
      if (timer.at <= now) { timers.delete(id); timer.callback() }
    }
  }
  return {
    load, requests, peers, timers, advance, android,
    networkChange() { for (const listener of networkListeners) listener({ isConnected: true, networkType: 'wifi' }) },
  }
}

async function flush() { for (let turn = 0; turn < 8; turn++) await Promise.resolve() }

test('only canonical RFC1918 literal addresses are accepted', () => {
  const normalize = harness().load('./client-local-ip').normalizeLocalIpv4
  for (const value of [lan, '10.1.2.3', '172.16.0.1', '172.31.255.254']) assert.equal(normalize(value), value)
  for (const value of [undefined, {}, 'abc.local', '2409:8a1e::1', '::ffff:192.168.1.113', '100.110.31.122', '127.0.0.1',
    '169.254.1.1', '117.185.162.50', '172.15.1.1', '172.32.1.1', '192.168.01.2', '192.168.1.256', '10.0.0.1, 10.0.0.2']) {
    assert.equal(normalize(value), null, String(value))
  }
})

test('host-only browser gathering merges requests, ignores mDNS/IPv6/reflexive candidates, and closes on success', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const first = local.detectLocalIpv4()
  assert.equal(first, local.detectLocalIpv4())
  const peer = h.peers[0]
  assert.equal(peer.options.iceServers.length, 0)
  for (const entry of [candidate('abc.local'), candidate('fd7a::1'), candidate('100.110.31.122'), candidate(lan, 'srflx')]) {
    peer.onicecandidate({ candidate: entry })
    assert.equal(peer.closed, 0)
  }
  peer.onicecandidate({ candidate: candidate(lan) })
  assert.equal(peer.closed, 0, 'a valid candidate does not end gathering')
  peer.onicecandidate({ candidate: null })
  assert.equal(await first, lan)
  assert.equal(peer.closed, 1)
  assert.equal(peer.onicecandidate, null)
  assert.equal(h.timers.size, 0)
  assert.equal(await local.detectLocalIpv4(), lan)
  assert.equal(h.peers.length, 1)
  h.advance(30_000)
  const refreshed = local.detectLocalIpv4()
  h.peers[1].onicecandidate({ candidate: null })
  assert.equal(await refreshed, null)
})

test('unavailable WebRTC and constructor errors return null without affecting requests', async () => {
  for (const options of [{ available: false }, { constructionThrows: true }]) {
    const h = harness(options)
    assert.equal(await h.load('./client-local-ip').detectLocalIpv4(), null)
    assert.equal(h.timers.size, 0)
    assert.equal(h.requests.length, 0)
  }
})

test('browser errors and the 500ms timeout clean up peers, including hidden host addresses', async () => {
  const failed = harness({ offerFails: true })
  assert.equal(await failed.load('./client-local-ip').detectLocalIpv4(), null)
  assert.equal(failed.peers[0].closed, 1)
  assert.equal(failed.timers.size, 0)

  const h = harness()
  const local = h.load('./client-local-ip')
  const result = local.detectLocalIpv4()
  h.peers[0].onicecandidate({ candidate: candidate('browser-hidden.local') })
  h.advance(500)
  assert.equal(await result, null)
  assert.equal(h.peers[0].closed, 1)
  assert.equal(await local.detectLocalIpv4(), null)
  assert.equal(h.peers.length, 1, 'failures are briefly cached')
  h.advance(5000)
  const retry = local.detectLocalIpv4()
  h.peers[1].onicecandidate({ candidate: candidate(lan) })
  h.peers[1].onicecandidate({ candidate: null })
  assert.equal(await retry, lan)
})

test('network changes close old probes and discard old cache', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const old = local.detectLocalIpv4()
  const oldCallback = h.peers[0].onicecandidate
  h.peers[0].onicecandidate({ candidate: candidate('172.25.112.1') })
  h.networkChange()
  assert.equal(await old, null)
  assert.equal(h.peers[0].closed, 1)
  const current = local.detectLocalIpv4()
  oldCallback({ candidate: candidate('192.168.99.1') })
  h.peers[1].onicecandidate({ candidate: candidate(lan) })
  h.peers[1].onicecandidate({ candidate: null })
  assert.equal(await current, lan)
  h.networkChange()
  assert.equal(local.cachedLocalIpv4(), null)
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
})

test('Android uses only up physical Wi-Fi/ethernet RFC1918 interfaces', async () => {
  const interfaces = [
    network('tun0', ['10.10.10.1']), network('rmnet0', ['10.20.20.1']),
    network('eth0', ['192.168.2.1'], { up: false }), network('en0', ['192.168.3.1'], { loopback: true }),
    network('eth1', ['192.168.4.1'], { virtual: true }), network('wlan0', ['2409::1', '100.110.31.122', lan]),
  ]
  const h = harness({ h5: false, interfaces })
  const local = h.load('./client-local-ip')
  assert.equal(await local.detectLocalIpv4(), lan)
  assert.equal(h.peers.length, 0)
  assert.equal(h.requests.length, 0)
  assert.equal(h.load('./client-info').clientInfoHeaders()['X-Client-Local-IPv4'], lan)
  assert.equal(h.load('./client-info').clientInfoHeaders()['X-Client-Local-IPv4s'], lan)
})

test('iOS and Android bridge failures leave LAN unknown', async () => {
  const ios = harness({ h5: false, os: 'iOS' })
  assert.equal(await ios.load('./client-local-ip').detectLocalIpv4(), null)
  const android = harness({ h5: false })
  android.android.importClass = () => { throw new Error('restricted') }
  assert.equal(await android.load('./client-local-ip').detectLocalIpv4(), null)
})

test('write probes run in parallel and carry separate public and LAN headers', async () => {
  const h = harness()
  const http = h.load('./http')
  const write = http.http.post('/api/v1/auth/login', okContract, {}, false)
  assert.equal(h.requests.length, 1, 'public probe is in flight')
  assert.equal(h.peers.length, 1, 'LAN probe starts without waiting for the public probe')
  h.peers[0].onicecandidate({ candidate: candidate('172.25.112.1') })
  h.peers[0].onicecandidate({ candidate: candidate('192.168.3.27') })
  h.peers[0].onicecandidate({ candidate: candidate('172.25.112.1') })
  h.peers[0].onicecandidate({ candidate: null })
  h.requests[0].success({ statusCode: 200, data: ipv4 })
  await flush()
  assert.equal(h.requests[1].header['X-Client-Public-IPv4'], ipv4)
  assert.equal(h.requests[1].header['X-Client-Local-IPv4'], '172.25.112.1')
  assert.equal(h.requests[1].header['X-Client-Local-IPv4s'], '172.25.112.1,192.168.3.27')
  h.requests[1].success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  assert.equal((await write).ok, true)
})

test('unavailable local addresses never block login or add an invented LAN header', async () => {
  const h = harness({ available: false })
  const write = h.load('./http').http.post('/api/v1/auth/login', okContract, {}, false)
  h.requests[0].fail({ errMsg: 'offline' })
  await flush()
  assert.equal(h.requests[1].header['X-Client-Local-IPv4'], undefined)
  assert.equal(h.requests[1].header['X-Client-Local-IPv4s'], undefined)
  h.requests[1].success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  assert.equal((await write).ok, true)
})

test('a server change while LAN gathering is pending prevents the original write', async () => {
  const h = harness()
  const http = h.load('./http')
  const write = http.http.post('/api/v1/auth/login', okContract, {}, false)
  const rejected = assert.rejects(write, error => error.code === 'api_context_changed')
  h.requests[0].success({ statusCode: 200, data: ipv4 })
  await flush()
  assert.equal(h.requests.length, 1, 'the original write waits for both probes')
  http.setApiBaseOverride('https://other.test')
  h.advance(500)
  await rejected
  assert.equal(h.requests.length, 1)
  assert.equal(h.peers[0].closed, 1)
})

test('LAN metadata reports exact browser failure states and only attributes observed mDNS hiding', async () => {
  for (const [options, status, reason] of [
    [{ available: false }, 'unsupported', 'api_unavailable'],
    [{ constructionThrows: true }, 'failed', 'probe_error'],
    [{ offerFails: true }, 'failed', 'probe_error'],
  ]) {
    const h = harness(options)
    const local = h.load('./client-local-ip')
    await local.detectLocalIpv4()
    const value = local.cachedLocalIpProbe()
    assert.equal(value.status, status)
    assert.equal(value.reason, reason)
    assert.equal(value.source, 'webrtc')
    assert.equal(value.checkedAt, new Date(1000).toISOString())
  }
  for (const mdns of [false, true]) {
    const h = harness()
    const local = h.load('./client-local-ip')
    const pending = local.detectLocalIpv4()
    if (mdns) h.peers[0].onicecandidate({ candidate: candidate('observed.local') })
    h.peers[0].onicecandidate({ candidate: null })
    await pending
    assert.equal(local.cachedLocalIpProbe().status, 'unavailable')
    assert.equal(local.cachedLocalIpProbe().reason, mdns ? 'address_not_exposed' : 'no_candidate')
    assert.equal(h.peers[0].channel.closed, 1)
    assert.equal(h.timers.size, 0)
  }
  const h = harness()
  const local = h.load('./client-local-ip')
  const pending = local.detectLocalIpv4()
  h.peers[0].onicecandidate({ candidate: candidate('observed.local') })
  h.advance(500)
  await pending
  assert.equal(local.cachedLocalIpProbe().status, 'timeout')
  assert.equal(local.cachedLocalIpProbe().reason, 'timeout')
  assert.equal(h.peers[0].channel.closed, 1)
})

test('LAN sample timestamps survive cache reuse and stale metadata never crosses a network change', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const pending = local.detectLocalIpv4()
  h.advance(20)
  h.peers[0].onicecandidate({ candidate: candidate(lan) })
  h.peers[0].onicecandidate({ candidate: null })
  await pending
  const sampled = local.cachedLocalIpProbe()
  assert.equal(sampled.status, 'success')
  assert.equal(sampled.reason, null)
  assert.equal(sampled.checkedAt, new Date(1020).toISOString())
  h.advance(29_999)
  await local.detectLocalIpv4()
  assert.equal(local.cachedLocalIpProbe().checkedAt, sampled.checkedAt)
  h.advance(1)
  assert.equal(local.cachedLocalIpProbe().status, 'not_detected')
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
  assert.equal(local.cachedLocalIpProbe().checkedAt, null)
  const stale = local.detectLocalIpv4()
  h.peers[1].onicecandidate({ candidate: candidate(lan) })
  h.networkChange()
  assert.equal(await stale, null)
  assert.equal(local.cachedLocalIpv4(), null)
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
  assert.equal(local.cachedLocalIpProbe().checkedAt, null)
})

test('native metadata distinguishes unsupported platforms, missing candidates, and bridge errors', async () => {
  for (const [options, status, reason, source] of [
    [{ h5: false, os: 'iOS' }, 'unsupported', 'api_unavailable', 'unsupported'],
    [{ h5: false }, 'unavailable', 'no_candidate', 'android_interface'],
    [{ h5: false, interfaces: [network('wlan0', [lan])] }, 'success', null, 'android_interface'],
  ]) {
    const h = harness(options)
    const local = h.load('./client-local-ip')
    await local.detectLocalIpv4()
    assert.equal(local.cachedLocalIpProbe().status, status)
    assert.equal(local.cachedLocalIpProbe().reason, reason)
    assert.equal(local.cachedLocalIpProbe().source, source)
  }
  const h = harness({ h5: false })
  h.android.importClass = () => { throw new Error('restricted') }
  const local = h.load('./client-local-ip')
  await local.detectLocalIpv4()
  assert.equal(local.cachedLocalIpProbe().status, 'failed')
  assert.equal(local.cachedLocalIpProbe().reason, 'probe_error')
})

test('H5 and native writes reuse one public IPv4 sample and keep independent LAN metadata', async () => {
  for (const h5 of [true, false]) {
    const h = harness({ h5, interfaces: [network('wlan0', [lan])] })
    const write = h.load('./http').http.post('/api/v1/auth/login', okContract, {}, false)
    assert.equal(h.requests.length, 1)
    if (h5) {
      h.peers[0].onicecandidate({ candidate: candidate(lan) })
      h.peers[0].onicecandidate({ candidate: null })
    }
    h.requests[0].success({ statusCode: 200, data: ipv4 })
    await flush()
    const apiRequest = h.requests[1]
    assert.equal(apiRequest.header['X-Client-Public-IPv4'], ipv4)
    assert.equal(apiRequest.header['X-Client-Direct-IP'], ipv4)
    assert.equal(apiRequest.header['X-Client-Direct-IP-Token'], undefined)
    assert.equal(apiRequest.header['X-Client-Direct-IP-Status'], 'success')
    assert.equal(apiRequest.header['X-Client-Direct-IP-Checked-At'], new Date(1000).toISOString())
    assert.equal(apiRequest.header['X-Client-Direct-IP-Reason'], undefined)
    assert.equal(apiRequest.header['X-Client-Local-IPv4'], lan)
    assert.equal(apiRequest.header['X-Client-Local-IPv4s'], lan)
    assert.equal(apiRequest.header['X-Client-Local-IP-Status'], 'success')
    assert.equal(apiRequest.header['X-Client-Local-IP-Source'], h5 ? 'webrtc' : 'android_interface')
    assert.equal(apiRequest.header['X-Client-Local-IP-Checked-At'], new Date(1000).toISOString())
    assert.equal(apiRequest.header['X-Client-Local-IP-Reason'], undefined)
    apiRequest.success({ statusCode: 200, data: successEnvelope({ ok: true }) })
    assert.equal((await write).ok, true)
  }
})

test('headers expose bounded failure metadata without a fabricated address', async () => {
  const h = harness({ available: false })
  const headers = h.load('./client-info').clientInfoHeaders
  const initial = headers()
  assert.equal(initial['X-Client-Direct-IP-Status'], 'not_detected')
  assert.equal(initial['X-Client-Direct-IP'], undefined)
  assert.equal(initial['X-Client-Direct-IP-Checked-At'], undefined)
  assert.equal(initial['X-Client-Direct-IP-Reason'], undefined)
  assert.equal(initial['X-Client-Local-IP-Status'], 'not_detected')
  assert.equal(initial['X-Client-Local-IP-Checked-At'], undefined)
  assert.equal(initial['X-Client-Local-IP-Source'], undefined)
  await h.load('./client-local-ip').detectLocalIpv4()
  assert.equal(headers()['X-Client-Local-IP-Status'], 'unsupported')
  assert.equal(headers()['X-Client-Local-IP-Reason'], 'api_unavailable')
  assert.equal(headers()['X-Client-Local-IPv4'], undefined)
  assert.equal(headers()['X-Client-Local-IPv4s'], undefined)

  const failedProbe = harness()
  const direct = failedProbe.load('./client-direct-ip')
  const pending = direct.detectDirectIp()
  failedProbe.requests[0].fail({ errMsg: 'offline' })
  await pending
  const failed = failedProbe.load('./client-info').clientInfoHeaders()
  assert.equal(failed['X-Client-Direct-IP-Status'], 'failed')
  assert.equal(failed['X-Client-Direct-IP-Reason'], 'network_error')
  assert.equal(failed['X-Client-Direct-IP'], undefined)
})

for (const finish of ['null candidate', 'gathering complete']) {
  test(`collects ordered unique LAN addresses until ${finish} and returns cache copies`, async () => {
    const h = harness()
    const local = h.load('./client-local-ip')
    const result = local.detectLocalIpv4()
    let settled = false
    result.then(() => { settled = true })
    const peer = h.peers[0]
    peer.onicecandidate({ candidate: candidate('172.25.112.1') })
    await flush()
    assert.equal(settled, false)
    assert.equal(peer.closed, 0)
    peer.onicecandidate({ candidate: candidate('192.168.3.27') })
    peer.onicecandidate({ candidate: candidate('172.25.112.1') })
    await flush()
    assert.equal(settled, false)
    if (finish === 'null candidate') peer.onicecandidate({ candidate: null })
    else { peer.iceGatheringState = 'complete'; peer.onicegatheringstatechange() }
    assert.equal(await result, '172.25.112.1')
    const addresses = local.cachedLocalIpv4s()
    assert.deepEqual(Array.from(addresses), ['172.25.112.1', '192.168.3.27'])
    addresses[0] = '10.0.0.99'
    addresses.push('10.0.0.100')
    assert.deepEqual(Array.from(local.cachedLocalIpv4s()), ['172.25.112.1', '192.168.3.27'])
    assert.equal(local.cachedLocalIpv4(), '172.25.112.1')
    assert.deepEqual(Object.keys(local.cachedLocalIpProbe()).sort(), ['checkedAt', 'reason', 'source', 'status'])
    h.networkChange()
    assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
    assert.equal(local.cachedLocalIpv4(), null)
    assert.equal(local.cachedLocalIpProbe().status, 'not_detected')
  })
}

test('caps unique LAN addresses at 16 without ending gathering early', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const result = local.detectLocalIpv4()
  const expected = Array.from({ length: 16 }, (_, index) => `10.0.0.${index + 1}`)
  for (let index = 1; index <= 20; index++) {
    h.peers[0].onicecandidate({ candidate: candidate(`10.0.0.${index}`) })
    h.peers[0].onicecandidate({ candidate: candidate(`10.0.0.${index}`) })
  }
  await flush()
  assert.equal(h.peers[0].closed, 0)
  h.peers[0].onicecandidate({ candidate: null })
  assert.equal(await result, expected[0])
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), expected)
})

test('the 500ms deadline preserves collected addresses as a successful probe', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const result = local.detectLocalIpv4()
  const lateCandidate = h.peers[0].onicecandidate
  h.peers[0].onicecandidate({ candidate: candidate('172.25.112.1') })
  h.advance(499)
  assert.equal(h.peers[0].closed, 0)
  h.peers[0].onicecandidate({ candidate: candidate('192.168.3.27') })
  h.advance(1)
  assert.equal(await result, '172.25.112.1')
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), ['172.25.112.1', '192.168.3.27'])
  assert.equal(local.cachedLocalIpProbe().status, 'success')
  assert.equal(local.cachedLocalIpProbe().reason, null)
  assert.equal(h.peers[0].closed, 1)
  assert.equal(h.timers.size, 0)
  lateCandidate({ candidate: candidate('10.0.0.9') })
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), ['172.25.112.1', '192.168.3.27'])
  assert.equal(await local.detectLocalIpv4(), '172.25.112.1')
  assert.equal(h.peers.length, 1)
})
