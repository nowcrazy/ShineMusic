/** Exercise real WebRTC metadata and HTTP boundaries with deterministic browser mocks. */
import assert from 'node:assert/strict'
import { EventEmitter, once } from 'node:events'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import ts from 'typescript'
import { apiContracts, okContract, successEnvelope } from './api-test-contracts.mjs'

const services = fileURLToPath(new URL('../src/services/', import.meta.url))
const localIp = '192.168.1.113'
const publicIp = '117.185.162.50'
const probeUrl = 'https://ipv4.icanhazip.com'
const flush = async () => { for (let i = 0; i < 12; i++) await Promise.resolve() }

function harness({ unsupported = false, failAt, brokenClose = false, directUrl = '' } = {}) {
  let now = 1000
  let timerId = 0
  const peers = []
  const timers = new Map()
  const listeners = new Map()
  const modules = new Map()
  const requests = []
  const fetches = []
  const sent = new EventEmitter()
  async function waitForCall(calls, event, index) {
    const signal = AbortSignal.timeout(2000)
    while (!calls[index]) await once(sent, event, { signal })
    return calls[index]
  }
  let token = 'private-token'
  class Peer {
    constructor(configuration) {
      if (failAt === 'constructor') throw new Error('WebRTC blocked')
      this.configuration = configuration
      this.iceGatheringState = 'gathering'
      this.closed = 0
      this.channelClosed = 0
      this.descriptions = []
      peers.push(this)
    }
    createDataChannel() {
      if (failAt === 'channel') throw new Error('channel blocked')
      return { close: () => { this.channelClosed++; if (brokenClose) throw new Error('already closed') } }
    }
    createOffer() {
      if (failAt === 'offer-sync') throw new Error('offer blocked')
      if (failAt === 'offer') return Promise.reject(new Error('offer blocked'))
      return Promise.resolve({ type: 'offer', sdp: 'test-offer' })
    }
    setLocalDescription(value) {
      this.descriptions.push(value)
      return failAt === 'description' ? Promise.reject(new Error('description blocked')) : Promise.resolve()
    }
    close() { this.closed++; if (brokenClose) throw new Error('already closed') }
    candidate(address = localIp, type = 'host', properties = true) {
      const candidate = { candidate: `candidate:1 1 udp 2122260223 ${address} 50000 typ ${type}` }
      if (properties) Object.assign(candidate, { address, type })
      this.onicecandidate?.({ candidate })
    }
    end() { this.onicecandidate?.({ candidate: null }) }
    complete() { this.iceGatheringState = 'complete'; this.onicegatheringstatechange?.() }
  }
  const context = vm.createContext({
    URL, Headers, Response, AbortController, console,
    Date: class extends Date { static now() { return now } },
    __SM_API_BASE__: 'https://music.test',
    location: { origin: 'https://music.test' },
    window: {
      addEventListener(name, fn) { const callbacks = listeners.get(name) ?? []; callbacks.push(fn); listeners.set(name, callbacks) },
    },
    ...(unsupported ? {} : { RTCPeerConnection: Peer }),
    setTimeout(callback, delay) { const id = ++timerId; timers.set(id, { callback, time: now + delay }); return id },
    clearTimeout(id) { timers.delete(id) },
    uni: {
      getStorageSync: () => '', setStorageSync() {}, removeStorageSync() {},
      request(options) { requests.push(options); sent.emit('request'); return { abort() {} } },
    },
    fetch(url, options) {
      return new Promise((resolve, reject) => {
        fetches.push({ url, options, resolve, reject })
        sent.emit('fetch')
      })
    },
  })
  function load(name) {
    if (name === '@/locale') return { t: value => value }
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name === './tokens') return { getAccessToken: () => token, getRefreshToken: () => '' }
    const file = path.resolve(services, name.endsWith('.ts') ? name : `${name}.ts`)
    if (modules.has(file)) return modules.get(file).exports
    const module = { exports: {} }
    modules.set(file, module)
    const code = ts.transpileModule(fs.readFileSync(file, 'utf8').replaceAll('import.meta.env', JSON.stringify({ VITE_DIRECT_IP_PROBE_URL: directUrl })), {
      compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
    }).outputText
    vm.runInContext(`(function(require,module,exports){${code}\n})`, context, { filename: file })(load, module, module.exports)
    return module.exports
  }
  function advance(ms) {
    now += ms
    for (const [id, timer] of [...timers]) {
      if (timer.time <= now) { timers.delete(id); timer.callback() }
    }
  }
  return {
    load, peers, timers, requests, fetches, advance,
    waitForRequest: index => waitForCall(requests, 'request', index),
    waitForFetch: index => waitForCall(fetches, 'fetch', index),
    networkChange(name = 'online') { for (const fn of listeners.get(name) ?? []) fn() },
    changeToken(value) { token = value },
    answerPublic(value = publicIp) {
      const probe = fetches.find(item => item.url === probeUrl)
      assert.ok(probe)
      probe.resolve(new Response(`${value}\n`))
    },
  }
}

test('accepts only canonical RFC 1918 IPv4 literals', () => {
  const normalize = harness().load('./client-local-ip').normalizeLocalIpv4
  for (const address of [localIp, '10.0.0.1', '172.16.0.1', '172.31.255.254']) assert.equal(normalize(address), address)
  for (const value of [null, undefined, {}, '', ' 192.168.1.1', '192.168.1.1\n', '192.168.001.1', '10.1',
    '10.0.0.256', '192.168.1.1:80', '192.168.1.1, 10.0.0.1', '100.110.31.122', '127.0.0.1',
    '169.254.1.1', '172.15.255.255', '172.32.0.1', publicIp, '2409:8a1e::1', '::ffff:192.168.1.1',
    'private.local', '224.0.0.1']) assert.equal(normalize(value), null, String(value))
})

test('uses host-only ICE with no servers or media and closes all resources after a result', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const first = local.detectLocalIpv4()
  assert.equal(local.detectLocalIpv4(), first)
  const peer = h.peers[0]
  assert.equal(JSON.stringify(peer.configuration), JSON.stringify({ iceServers: [], iceCandidatePoolSize: 0 }))
  await flush()
  assert.equal(peer.descriptions.length, 1)
  peer.candidate(localIp)
  assert.equal(peer.closed, 0, 'a valid candidate does not end gathering')
  peer.end()
  assert.equal(await first, localIp)
  assert.equal(local.cachedLocalIpv4(), localIp)
  assert.equal(peer.closed, 1)
  assert.equal(peer.channelClosed, 1)
  assert.equal(peer.onicecandidate, null)
  assert.equal(peer.onicegatheringstatechange, null)
  assert.equal(h.timers.size, 0)
  assert.equal(await local.detectLocalIpv4(), localIp)
  assert.equal(h.peers.length, 1)
  h.advance(60_000)
  assert.equal(local.cachedLocalIpv4(), null)
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
  const next = local.detectLocalIpv4()
  h.peers[1].candidate('10.0.0.5', 'host', false)
  h.peers[1].end()
  assert.equal(await next, '10.0.0.5')
})

test('ignores mDNS, IPv6, shared addresses and non-host ICE candidates', async () => {
  const h = harness()
  const result = h.load('./client-local-ip').detectLocalIpv4()
  const peer = h.peers[0]
  for (const address of ['private.local', '2409:8a1e::1', '100.110.31.122', '127.0.0.1', publicIp]) peer.candidate(address)
  peer.candidate(localIp, 'srflx')
  peer.candidate(localIp, 'relay')
  peer.candidate(localIp, 'prflx')
  assert.equal(peer.closed, 0)
  peer.end()
  assert.equal(await result, null)
  assert.equal(peer.closed, 1)
  assert.equal(h.timers.size, 0)
})

test('a browser that only exposes mDNS returns unknown on gathering completion', async () => {
  const h = harness()
  const result = h.load('./client-local-ip').detectLocalIpv4()
  h.peers[0].candidate('private.local')
  h.peers[0].complete()
  assert.equal(await result, null)
  assert.equal(h.peers[0].closed, 1)
})

for (const failAt of ['constructor', 'channel', 'offer-sync', 'offer', 'description']) {
  test(`WebRTC failure at ${failAt} returns null without leaking resources`, async () => {
    const h = harness({ failAt })
    assert.equal(await h.load('./client-local-ip').detectLocalIpv4(), null)
    if (h.peers.length) assert.equal(h.peers[0].closed, 1)
    assert.equal(h.timers.size, 0)
  })
}

test('unsupported WebRTC and throwing resource cleanup cannot reject the probe', async () => {
  const unsupported = harness({ unsupported: true })
  assert.equal(await unsupported.load('./client-local-ip').detectLocalIpv4(), null)
  assert.equal(unsupported.timers.size, 0)
  const h = harness({ brokenClose: true })
  const result = h.load('./client-local-ip').detectLocalIpv4()
  h.peers[0].candidate()
  h.peers[0].end()
  assert.equal(await result, localIp)
  assert.equal(h.peers[0].closed, 1)
  assert.equal(h.timers.size, 0)
})

test('times out at 500ms, caches failures briefly, and prevents late candidate writes', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const first = local.detectLocalIpv4()
  const lateCandidate = h.peers[0].onicecandidate
  h.advance(499)
  assert.equal(h.peers[0].closed, 0)
  h.advance(1)
  assert.equal(await first, null)
  assert.equal(h.peers[0].closed, 1)
  lateCandidate({ candidate: { address: localIp, type: 'host', candidate: '' } })
  assert.equal(local.cachedLocalIpv4(), null)
  assert.equal(await local.detectLocalIpv4(), null)
  assert.equal(h.peers.length, 1)
  h.advance(5000)
  const retry = local.detectLocalIpv4()
  h.peers[1].candidate()
  h.peers[1].end()
  assert.equal(await retry, localIp)
})

test('network changes cancel and close old probes and discard their results', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const old = local.detectLocalIpv4()
  const lateCandidate = h.peers[0].onicecandidate
  h.peers[0].candidate('172.25.112.1')
  h.networkChange('offline')
  assert.equal(await old, null)
  assert.equal(h.peers[0].closed, 1)
  const current = local.detectLocalIpv4()
  lateCandidate({ candidate: { address: localIp, type: 'host', candidate: '' } })
  assert.equal(local.cachedLocalIpv4(), null)
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
  h.peers[1].candidate('10.0.0.3')
  h.peers[1].end()
  assert.equal(await current, '10.0.0.3')
  h.networkChange('online')
  assert.equal(local.cachedLocalIpv4(), null)
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), [])
})

test('JSON writes start public and local probes in parallel and attach cached results', async () => {
  const h = harness()
  const http = h.load('./http')
  const read = http.http.get('/api/v1/me', okContract)
  assert.equal(h.peers.length, 0)
  assert.equal(h.fetches.length, 0)
  h.requests[0].success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  await read
  const write = http.http.post('/api/v1/auth/login', okContract, {}, false)
  assert.equal(h.peers.length, 1)
  assert.equal(h.fetches.length, 1)
  assert.equal(h.requests.length, 1)
  h.peers[0].candidate('172.25.112.1')
  h.peers[0].candidate('192.168.3.27')
  h.peers[0].candidate('172.25.112.1')
  h.peers[0].end()
  h.answerPublic()
  const request = await h.waitForRequest(1)
  assert.equal(request.header['X-Client-Local-IPv4'], '172.25.112.1')
  assert.equal(request.header['X-Client-Local-IPv4s'], '172.25.112.1,192.168.3.27')
  assert.equal(request.header['X-Client-Public-IPv4'], publicIp)
  assert.equal(request.header.Authorization, undefined)
  request.success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  assert.equal((await write).ok, true)
  const headers = h.load('./client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Local-IPv4'], '172.25.112.1')
  assert.equal(headers['X-Client-Local-IPv4s'], '172.25.112.1,192.168.3.27')
  h.advance(60_000)
  assert.equal(h.load('./client-info').clientInfoHeaders()['X-Client-Local-IPv4'], undefined)
  assert.equal(h.load('./client-info').clientInfoHeaders()['X-Client-Local-IPv4s'], undefined)
})

test('local probe failure does not block the original login or invent an address', async () => {
  const h = harness()
  const write = h.load('./http').http.post('/api/v1/auth/login', okContract, {}, false)
  h.answerPublic()
  h.advance(500)
  await h.waitForRequest(0)
  assert.equal(h.requests[0].header['X-Client-Local-IPv4'], undefined)
  assert.equal(h.requests[0].header['X-Client-Local-IPv4s'], undefined)
  assert.equal(h.requests[0].header['X-Client-Public-IPv4'], publicIp)
  h.requests[0].success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  await write
})

for (const change of ['account', 'server']) {
  test(`a ${change} change while probing rejects the old JSON write before sending`, async () => {
    const h = harness()
    const http = h.load('./http')
    const write = http.http.post('/api/v1/auth/login', okContract, {}, false)
    const rejected = assert.rejects(write, error => error.code === 'session_changed')
    if (change === 'account') { h.changeToken('new-account-token'); http.invalidateSessionRequests() }
    else http.setApiBaseOverride('https://another.test')
    h.peers[0].candidate()
    h.peers[0].end()
    h.answerPublic()
    await rejected
    assert.equal(h.requests.length, 0)
  })
}

test('fetch writes probe in parallel, attach both IPs, and retain caller headers', async () => {
  const h = harness()
  const work = h.load('./http').fetchWithSession('https://music.test/api/v1/artwork', {
    method: 'POST', body: 'test', headers: { 'X-Caller': 'retained' },
  })
  assert.equal(h.peers.length, 1)
  assert.equal(h.fetches.length, 1)
  h.peers[0].candidate('172.25.112.1')
  h.peers[0].candidate('192.168.3.27')
  h.peers[0].complete()
  h.answerPublic()
  const request = await h.waitForFetch(1)
  assert.equal(request.options.headers.get('X-Client-Local-IPv4'), '172.25.112.1')
  assert.equal(request.options.headers.get('X-Client-Local-IPv4s'), '172.25.112.1,192.168.3.27')
  assert.equal(request.options.headers.get('X-Client-Public-IPv4'), publicIp)
  assert.equal(request.options.headers.get('X-Caller'), 'retained')
  assert.equal(request.options.headers.get('Authorization'), 'Bearer private-token')
  request.resolve(new Response('{}'))
  assert.equal((await work).status, 200)
})

for (const change of ['account', 'server']) {
  test(`a ${change} change while probing rejects an old fetch write`, async () => {
    const h = harness()
    const http = h.load('./http')
    const work = http.fetchWithSession('https://music.test/api/v1/artwork', { method: 'POST' })
    const rejected = assert.rejects(work, error => error.code === 'session_changed')
    if (change === 'account') http.invalidateSessionRequests()
    else http.setApiBaseOverride('https://another.test')
    h.peers[0].candidate()
    h.peers[0].end()
    h.answerPublic()
    await rejected
    assert.equal(h.fetches.length, 1, 'only the anonymous public probe was sent')
  })
}

test('local probe preserves its actual sample time and sends metadata to login', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const probe = local.detectLocalIpv4()
  h.peers[0].candidate()
  h.peers[0].end()
  await probe
  const first = local.cachedLocalIpProbe()
  assert.equal(first.status, 'success')
  assert.equal(first.source, 'webrtc')
  assert.equal(first.reason, null)
  h.advance(1000)
  await local.detectLocalIpv4()
  assert.equal(local.cachedLocalIpProbe().checkedAt, first.checkedAt)
  const headers = h.load('./client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Local-IP-Status'], 'success')
  assert.equal(headers['X-Client-Local-IP-Checked-At'], first.checkedAt)
  assert.equal(headers['X-Client-Local-IP-Source'], 'webrtc')
  assert.equal(headers['X-Client-Direct-IP-Status'], 'not_detected')
  assert.equal(headers['X-Client-Direct-IP'], undefined)
})

test('local probe distinguishes unsupported, no candidate, hidden address, error and timeout', async () => {
  const unsupported = harness({ unsupported: true }).load('./client-local-ip')
  assert.equal(unsupported.cachedLocalIpProbe().status, 'not_detected')
  await unsupported.detectLocalIpv4()
  assert.equal(unsupported.cachedLocalIpProbe().status, 'unsupported')
  for (const [event, status, reason] of [
    ['end', 'unavailable', 'no_candidate'], ['hidden', 'unavailable', 'address_not_exposed'],
    ['timeout', 'timeout', 'timeout'],
  ]) {
    const h = harness()
    const local = h.load('./client-local-ip')
    const probe = local.detectLocalIpv4()
    if (event === 'hidden') { h.peers[0].candidate('private.local'); h.peers[0].end() }
    else if (event === 'timeout') h.advance(500)
    else h.peers[0].end()
    await probe
    assert.equal(local.cachedLocalIpProbe().status, status)
    assert.equal(local.cachedLocalIpProbe().reason, reason)
    h.networkChange()
    assert.equal(local.cachedLocalIpProbe().status, 'not_detected')
  }
  const error = harness({ failAt: 'constructor' }).load('./client-local-ip')
  await error.detectLocalIpv4()
  assert.equal(error.cachedLocalIpProbe().status, 'failed')
  assert.equal(error.cachedLocalIpProbe().reason, 'probe_error')
})

test('login reuses the public IPv4 probe for direct-IP metadata and retains local metadata', async () => {
  const h = harness()
  const write = h.load('./http').http.post('/api/v1/auth/login', okContract, {}, false)
  assert.equal(h.fetches.length, 1)
  assert.equal(h.fetches[0].url, probeUrl)
  assert.equal(h.fetches[0].options.credentials, 'omit')
  assert.equal(h.peers.length, 1)
  h.answerPublic()
  h.peers[0].candidate()
  h.peers[0].end()
  const request = await h.waitForRequest(0)
  assert.equal(request.header['X-Client-Public-IPv4'], publicIp)
  assert.equal(request.header['X-Client-Direct-IP'], publicIp)
  assert.equal(request.header['X-Client-Direct-IP-Status'], 'success')
  assert.equal(request.header['X-Client-Direct-IP-Checked-At'], new Date(1000).toISOString())
  assert.equal(request.header['X-Client-Direct-IP-Token'], undefined)
  assert.equal(request.header['X-Client-Local-IP-Status'], 'success')
  request.success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  await write
})

test('a failed public IPv4 probe does not block login or fabricate direct-IP metadata', async () => {
  const h = harness()
  const write = h.load('./http').http.post('/api/v1/auth/login', okContract, {}, false)
  h.fetches[0].reject(new Error('offline'))
  h.peers[0].end()
  const request = await h.waitForRequest(0)
  assert.equal(request.header['X-Client-Direct-IP'], undefined)
  assert.equal(request.header['X-Client-Direct-IP-Status'], 'failed')
  assert.equal(request.header['X-Client-Direct-IP-Reason'], 'network_error')
  assert.equal(request.header['X-Client-Direct-IP-Token'], undefined)
  request.success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  await write
})

for (const finish of ['end', 'complete']) {
  test(`collects ordered unique LAN addresses until ${finish} and returns cache copies`, async () => {
    const h = harness()
    const local = h.load('./client-local-ip')
    const result = local.detectLocalIpv4()
    let settled = false
    result.then(() => { settled = true })
    const peer = h.peers[0]
    peer.candidate('172.25.112.1')
    await flush()
    assert.equal(settled, false)
    assert.equal(peer.closed, 0)
    peer.candidate('192.168.3.27')
    peer.candidate('172.25.112.1')
    await flush()
    assert.equal(settled, false)
    peer[finish]()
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
    h.peers[0].candidate(`10.0.0.${index}`)
    h.peers[0].candidate(`10.0.0.${index}`)
  }
  await flush()
  assert.equal(h.peers[0].closed, 0)
  h.peers[0].end()
  assert.equal(await result, expected[0])
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), expected)
})

test('the 500ms deadline preserves collected addresses as a successful probe', async () => {
  const h = harness()
  const local = h.load('./client-local-ip')
  const result = local.detectLocalIpv4()
  const lateCandidate = h.peers[0].onicecandidate
  h.peers[0].candidate('172.25.112.1')
  h.advance(499)
  assert.equal(h.peers[0].closed, 0)
  h.peers[0].candidate('192.168.3.27')
  h.advance(1)
  assert.equal(await result, '172.25.112.1')
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), ['172.25.112.1', '192.168.3.27'])
  assert.equal(local.cachedLocalIpProbe().status, 'success')
  assert.equal(local.cachedLocalIpProbe().reason, null)
  assert.equal(h.peers[0].closed, 1)
  assert.equal(h.timers.size, 0)
  lateCandidate({ candidate: { address: '10.0.0.9', type: 'host', candidate: '' } })
  assert.deepEqual(Array.from(local.cachedLocalIpv4s()), ['172.25.112.1', '192.168.3.27'])
  assert.equal(await local.detectLocalIpv4(), '172.25.112.1')
  assert.equal(h.peers.length, 1)
})
