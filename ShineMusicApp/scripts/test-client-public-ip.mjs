/** Run the real probe and HTTP modules with a fake network; no external service is required. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import ts from 'typescript'
import { apiContracts, successEnvelope } from './api-contract-fixtures.mjs'

const okContract = apiContracts.contract.object({ ok: { contract: apiContracts.contract.boolean } })
const savedContract = apiContracts.contract.object({ id: { contract: apiContracts.contract.string } })

const services = fileURLToPath(new URL('../src/services/', import.meta.url))
const origin = 'https://music.test'
const ipv4 = '117.185.162.50'
const probeUrl = 'https://ipv4.icanhazip.com'

function harness() {
  let now = 1_000
  const requests = []
  const timers = new Map()
  const cache = new Map()
  let nextTimer = 0
  let onNetworkChange
  const context = vm.createContext({
    URL, console,
    Date: class extends Date { static now() { return now } },
    setTimeout(callback, delay) { const id = ++nextTimer; timers.set(id, { callback, time: now + delay }); return id },
    clearTimeout(id) { timers.delete(id) },
    __SM_API_BASE__: origin,
    location: { origin },
    uni: {
      getStorageSync() { return '' },
      setStorageSync() {},
      removeStorageSync() {},
      getSystemInfoSync() { return { osName: 'Android', model: 'test' } },
      onNetworkStatusChange(callback) { onNetworkChange = callback },
      request(options) {
        const request = { ...options, aborted: false }
        requests.push(request)
        return { abort() { request.aborted = true } }
      },
    },
  })
  function load(name) {
    if (name === '@/locale') return { t: value => value }
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name === './tokens') return { clearTokens() {}, getAccessToken: () => 'private-token', getRefreshToken: () => '' }
    const file = path.resolve(services, name.endsWith('.ts') ? name : `${name}.ts`)
    if (cache.has(file)) return cache.get(file).exports
    const module = { exports: {} }
    cache.set(file, module)
    // Exercise native declarations rather than leaving both uni conditional branches active.
    const active = []
    const source = fs.readFileSync(file, 'utf8').split(/\r?\n/).filter(line => {
      if (/^\s*\/\/ #ifdef H5\s*$/.test(line)) { active.push(false); return false }
      if (/^\s*\/\/ #ifndef H5\s*$/.test(line)) { active.push(true); return false }
      if (/^\s*\/\/ #endif\s*$/.test(line) && active.length) { active.pop(); return false }
      return active.every(Boolean)
    }).join('\n').replaceAll('import.meta.env', '({})')
    const code = ts.transpileModule(source, {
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
  return { load, requests, advance, networkChange() { onNetworkChange?.({ isConnected: true, networkType: 'wifi' }) } }
}

async function flush() { for (let turn = 0; turn < 5; turn++) await Promise.resolve() }

test('accepts only canonical public IPv4 addresses', () => {
  const normalize = harness().load('./client-public-ip').normalizePublicIpv4
  assert.equal(normalize(` ${ipv4}\n`), ipv4)
  for (const value of [undefined, {}, '2409:8a1e::1', '::ffff:117.185.162.50', '1.2.3', '01.2.3.4',
    '256.1.2.3', '1.2.3.4, 5.6.7.8', '1.2.3.4\r\ninjected', '0.1.2.3', '10.1.2.3', '100.110.31.122',
    '127.0.0.1', '169.254.1.1', '172.16.1.1', '172.31.1.1', '192.168.1.113', '192.0.0.1',
    '192.0.2.1', '192.88.99.1', '198.18.0.1', '198.19.255.254', '198.51.100.1', '203.0.113.1',
    '224.0.0.1', '255.255.255.255']) assert.equal(normalize(value), null, String(value))
})

test('merges probes, omits credentials, caches for at most 60 seconds, and renews', async () => {
  const h = harness()
  const probe = h.load('./client-public-ip')
  const first = probe.detectPublicIpv4()
  const second = probe.detectPublicIpv4()
  assert.equal(first, second)
  assert.equal(h.requests.length, 1)
  const request = h.requests[0]
  assert.equal(request.url, probeUrl)
  assert.equal(request.method, 'GET')
  assert.equal(request.withCredentials, false)
  assert.equal(request.header.Authorization, undefined)
  assert.equal(request.timeout, 10_000)
  request.success({ statusCode: 200, data: `${ipv4}\n` })
  assert.equal(await first, ipv4)
  assert.equal(await probe.detectPublicIpv4(), ipv4)
  assert.equal(h.requests.length, 1)
  h.advance(60_000)
  assert.equal(probe.cachedPublicIpv4(), null)
  const renewed = probe.detectPublicIpv4()
  h.requests[1].success({ statusCode: 200, data: '8.8.8.8' })
  assert.equal(await renewed, '8.8.8.8')
})

test('a slow public IP response still reaches the login audit headers', async () => {
  const h = harness()
  const write = h.load('./http').http.post('/api/v1/auth/login', okContract, {}, false)
  h.advance(5_000)
  await flush()
  assert.equal(h.requests[0].aborted, false)
  assert.equal(h.requests.length, 1)
  h.requests[0].success({ statusCode: 200, data: ipv4 })
  await flush()
  assert.equal(h.requests[1].header['X-Client-Direct-IP'], ipv4)
  assert.equal(h.requests[1].header['X-Client-Direct-IP-Status'], 'success')
  h.requests[1].success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  assert.equal((await write).ok, true)
})

test('times out independently, briefly caches failures, and rejects invalid service data', async () => {
  const h = harness()
  const probe = h.load('./client-public-ip')
  const first = probe.detectPublicIpv4()
  h.advance(9_999)
  assert.equal(h.requests[0].aborted, false)
  h.advance(1)
  assert.equal(await first, null)
  assert.equal(h.requests[0].aborted, true)
  h.requests[0].success({ statusCode: 200, data: ipv4 })
  assert.equal(probe.cachedPublicIpv4(), null, 'a late response cannot overwrite the timed-out result')
  assert.equal(await probe.detectPublicIpv4(), null)
  assert.equal(h.requests.length, 1)
  h.advance(5000)
  const retry = probe.detectPublicIpv4()
  h.requests[1].success({ statusCode: 200, data: '100.110.31.122' })
  assert.equal(await retry, null)
})

test('a network change discards cache and in-flight results from the previous network', async () => {
  const h = harness()
  const probe = h.load('./client-public-ip')
  const old = probe.detectPublicIpv4()
  h.networkChange()
  const current = probe.detectPublicIpv4()
  h.requests[0].success({ statusCode: 200, data: ipv4 })
  assert.equal(await old, null)
  h.requests[1].success({ statusCode: 200, data: '8.8.8.8' })
  assert.equal(await current, '8.8.8.8')
  h.networkChange()
  assert.equal(probe.cachedPublicIpv4(), null)
})

test('ordinary reads do not probe; writes attach IPv4 while retaining API credentials only on the API', async () => {
  const h = harness()
  const http = h.load('./http')
  const read = http.http.get('/api/v1/me', apiContracts.ApiCurrentUserContract)
  assert.equal(h.requests.length, 1)
  assert.equal(h.requests[0].url, `${origin}/api/v1/me`)
  h.requests[0].success({ statusCode: 200, data: successEnvelope({ id: 'user', email: 'test@example.test', displayName: 'Test', roles: ['user'] }) })
  await read
  const write = http.http.post('/api/v1/tracks', savedContract, { title: 'test' })
  assert.equal(h.requests[1].url, probeUrl)
  assert.equal(h.requests[1].header.Authorization, undefined)
  h.requests[1].success({ statusCode: 200, data: ipv4 })
  await flush()
  const api = h.requests[2]
  assert.equal(api.url, `${origin}/api/v1/tracks`)
  assert.equal(api.header['X-Client-Public-IPv4'], ipv4)
  assert.equal(api.header['X-Client-Direct-IP'], ipv4)
  assert.equal(api.header['X-Client-Direct-IP-Status'], 'success')
  assert.equal(api.header.Authorization, 'Bearer private-token')
  api.success({ statusCode: 200, data: successEnvelope({ id: 'saved' }) })
  assert.equal((await write).id, 'saved')
})

test('probe failure still sends the original write without a fabricated IP', async () => {
  const h = harness()
  const http = h.load('./http')
  const write = http.http.post('/api/v1/auth/login', okContract, {}, false)
  h.requests[0].fail({ errMsg: 'blocked by CORS or offline' })
  await flush()
  assert.equal(h.requests[1].header['X-Client-Public-IPv4'], undefined)
  h.requests[1].success({ statusCode: 200, data: successEnvelope({ ok: true }) })
  assert.equal((await write).ok, true)
})

test('an API context change during probing rejects the pending write before dispatch', async () => {
  const h = harness()
  const http = h.load('./http')
  const write = http.http.post('/api/v1/auth/login', okContract, {}, false)
  const rejected = assert.rejects(write, error => error.code === 'api_context_changed')
  http.setApiBaseOverride('https://another.test')
  h.requests[0].success({ statusCode: 200, data: ipv4 })
  await rejected
  assert.equal(h.requests.length, 1)
})

test('invalid or untrusted write destinations are rejected before any probe is dispatched', async () => {
  const h = harness()
  const http = h.load('./http')
  await assert.rejects(http.http.post('https://another.test/api/v1/tracks', savedContract, {}), error => error.code === 'untrusted_origin')
  await assert.rejects(http.http.post('https://[invalid', savedContract, {}), error => error.code === 'invalid_url')
  assert.equal(h.requests.length, 0)
})
