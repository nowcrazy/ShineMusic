import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import ts from 'typescript'
import { apiContracts, okContract, successEnvelope } from './api-test-contracts.mjs'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../src')
const flush = async () => { for (let i = 0; i < 15; i++) await Promise.resolve() }

function harness() {
  let now = 1_000_000
  let timerId = 0
  const timers = new Map()
  const listeners = new Map()
  const probes = []
  const requests = []
  const modules = new Map()
  const context = vm.createContext({
    console, URL, Headers, Response, AbortController,
    Date: class extends Date { static now() { return now } },
    __SM_API_BASE__: '',
    location: { origin: 'https://music.test' },
    window: { addEventListener: (name, fn) => listeners.set(name, fn) },
    setTimeout(fn, ms) { const id = ++timerId; timers.set(id, { fn, ms, time: now + ms }); return id },
    clearTimeout: id => timers.delete(id),
    fetch(url, options) {
      return new Promise((resolve, reject) => probes.push({ url, options, resolve, reject }))
    },
    uni: {
      getStorageSync: () => '',
      request(options) { requests.push(options); options.success({ statusCode: 200, data: successEnvelope({ ok: true }) }) },
    },
  })
  function load(relative) {
    const file = path.resolve(root, relative.endsWith('.ts') ? relative : `${relative}.ts`)
    if (modules.has(file)) return modules.get(file).exports
    const module = { exports: {} }
    modules.set(file, module)
    const code = ts.transpileModule(fs.readFileSync(file, 'utf8').replaceAll('import.meta.env', '({})'), {
      compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
    }).outputText
    const require = name => {
      if (name === '@/locale') return { t: key => key }
      if (name === '@/types/api.validation.generated') return apiContracts
      if (name === './tokens') return { getAccessToken: () => 'private-token', getRefreshToken: () => '' }
      if (name.startsWith('.')) return load(path.relative(root, path.resolve(path.dirname(file), name)))
      throw new Error(`Unexpected dependency ${name}`)
    }
    vm.runInContext(`(function(require,module,exports){${code}\n})`, context, { filename: file })(require, module, module.exports)
    return module.exports
  }
  const helper = load('services/client-public-ip')
  return {
    helper, load, probes, requests, timers, listeners, context,
    advance(ms) {
      now += ms
      for (const [id, timer] of [...timers]) {
        if (timer.time <= now) { timers.delete(id); timer.fn() }
      }
    },
    respond(index = 0, body = '117.185.162.50\n', status = 200) {
      probes[index].resolve(new Response(body, { status }))
    },
  }
}

test('only canonical public IPv4 is accepted; IPv6, shared and private addresses are not converted', () => {
  const { normalizePublicIpv4 } = harness().helper
  assert.equal(normalizePublicIpv4('117.185.162.50\n'), '117.185.162.50')
  for (const invalid of [null, {}, '::ffff:117.185.162.50', '2409:8a1e::1', '192.168.1.113',
    '100.110.31.122', '127.0.0.1', '169.254.1.1', '10.0.0.1', '172.31.0.1', '0.0.0.0',
    '192.0.2.1', '198.18.1.1', '198.51.100.1', '203.0.113.1', '224.0.0.1', '255.255.255.255',
    '117.185.162.050', '117.185.162.256', '117.185.162', '117.185.162.50, 8.8.8.8', '<html>error</html>']) {
    assert.equal(normalizePublicIpv4(invalid), null, String(invalid))
  }
})

test('concurrent probes share one IPv4-only request without credentials and expire after a minute', async () => {
  const h = harness()
  const first = h.helper.detectPublicIpv4()
  const second = h.helper.detectPublicIpv4()
  assert.equal(h.probes.length, 1)
  assert.equal(h.probes[0].url, 'https://ipv4.icanhazip.com')
  assert.equal(h.probes[0].options.credentials, 'omit')
  assert.equal(h.probes[0].options.cache, 'no-store')
  assert.equal(h.probes[0].options.referrerPolicy, 'no-referrer')
  assert.equal(h.probes[0].options.headers, undefined)
  h.respond()
  assert.equal(await first, '117.185.162.50')
  assert.equal(await second, '117.185.162.50')
  assert.equal(await h.helper.detectPublicIpv4(), '117.185.162.50')
  assert.equal(h.probes.length, 1)
  h.advance(60_001)
  assert.equal(h.helper.cachedPublicIpv4(), null)
  const third = h.helper.detectPublicIpv4()
  assert.equal(h.probes.length, 2)
  h.respond(1, '8.8.8.8')
  assert.equal(await third, '8.8.8.8')
})

test('a slow public IP response still reaches the login audit headers', async () => {
  const h = harness()
  const work = h.load('services/http').http.post('/api/v1/auth/login', okContract, {}, false)
  h.advance(5_000)
  await flush()
  assert.equal(h.probes[0].options.signal.aborted, false)
  assert.equal(h.requests.length, 0)
  h.respond()
  await work
  assert.equal(h.requests[0].header['X-Client-Direct-IP'], '117.185.162.50')
  assert.equal(h.requests[0].header['X-Client-Direct-IP-Status'], 'success')
})

test('timeout releases the caller and temporarily caches failure; late responses cannot replace it', async () => {
  const h = harness()
  const pending = h.helper.detectPublicIpv4()
  const timer = [...h.timers.values()][0]
  assert.equal(timer.ms, 10_000)
  h.advance(9_999)
  assert.equal(h.probes[0].options.signal.aborted, false)
  h.advance(1)
  assert.equal(await pending, null)
  assert.equal(h.probes[0].options.signal.aborted, true)
  h.respond()
  await flush()
  assert.equal(h.helper.cachedPublicIpv4(), null)
  assert.equal(await h.helper.detectPublicIpv4(), null)
  assert.equal(h.probes.length, 1)
  h.advance(5001)
  const retry = h.helper.detectPublicIpv4()
  h.respond(1)
  assert.equal(await retry, '117.185.162.50')
})

test('a network change discards in-flight data and stale cache', async () => {
  const h = harness()
  const old = h.helper.detectPublicIpv4()
  h.listeners.get('online')()
  const current = h.helper.detectPublicIpv4()
  h.respond(0, '8.8.8.8')
  assert.equal(await old, null)
  h.respond(1)
  assert.equal(await current, '117.185.162.50')
  assert.equal(h.helper.cachedPublicIpv4(), '117.185.162.50')
})

test('login waits for IPv4 detection, includes it, and does not send login credentials to the probe', async () => {
  const h = harness()
  const http = h.load('services/http').http
  const work = http.post('/api/v1/auth/login', okContract, { login: 'admin', password: 'test-only' }, false)
  assert.equal(h.requests.length, 0)
  h.respond()
  await work
  assert.equal(h.requests[0].header['X-Client-Public-IPv4'], '117.185.162.50')
  assert.equal(h.requests[0].header['X-Client-Direct-IP'], '117.185.162.50')
  assert.equal(h.requests[0].header['X-Client-Direct-IP-Status'], 'success')
  assert.equal(h.requests[0].header.Authorization, undefined)
  assert.equal(h.probes[0].options.body, undefined)
})

test('detection failures do not block login and reads do not start a probe', async () => {
  const h = harness()
  const http = h.load('services/http').http
  await http.get('/health', okContract, false)
  assert.equal(h.probes.length, 0)
  const work = http.post('/api/v1/auth/login', okContract, {}, false)
  h.probes[0].reject(new Error('offline'))
  await work
  assert.equal(h.requests.length, 2)
  assert.equal(h.requests[1].header['X-Client-Public-IPv4'], undefined)
})

test('switching sessions during detection cancels the old write before it reaches the backend', async () => {
  const h = harness()
  const http = h.load('services/http')
  const work = http.http.post('/api/v1/auth/login', okContract, {}, false)
  http.invalidateSessionRequests()
  h.respond()
  await assert.rejects(work, error => error.code === 'session_changed')
  assert.equal(h.requests.length, 0)
})

test('switching servers during detection cancels the original write', async () => {
  const h = harness()
  const http = h.load('services/http')
  const work = http.http.post('/api/v1/auth/login', okContract, {}, false)
  http.setApiBaseOverride('https://other-server.test')
  h.respond()
  await assert.rejects(work, error => error.code === 'session_changed')
  assert.equal(h.requests.length, 0)
})

test('synchronous fetch failures also leave the business request available', async () => {
  const h = harness()
  h.context.fetch = () => { throw new Error('fetch unavailable') }
  await h.load('services/http').http.post('/api/v1/auth/login', okContract, {}, false)
  assert.equal(h.requests.length, 1)
  assert.equal(h.requests[0].header['X-Client-Public-IPv4'], undefined)
})
