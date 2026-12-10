/** Platform/device metadata: real TS helpers and HTTP channels, no browser or backend needed. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import ts from 'typescript'
import { apiContracts, okContract, successEnvelope } from './api-test-contracts.mjs'

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const android = { brand: 'Xiaomi', model: '14', osName: 'Android', osVersion: '14', platform: 'android', appVersion: '1.2.3' }

function compileForPlatform(source, h5) {
  const active = []
  return source.split(/\r?\n/).filter(line => {
    if (/^\s*\/\/ #ifdef H5\s*$/.test(line)) { active.push(h5); return false }
    if (/^\s*\/\/ #ifndef H5\s*$/.test(line)) { active.push(!h5); return false }
    if (/^\s*\/\/ #endif\s*$/.test(line) && active.length) { active.pop(); return false }
    return active.every(Boolean)
  }).join('\n')
}

function harness(project, { h5 = true, info = android, failSystemInfo = false } = {}) {
  const requests = []
  const fetches = []
  const cache = new Map()
  const context = vm.createContext({
    URL, Headers, Response, console,
    __SM_API_BASE__: 'https://metadata.test',
    location: { origin: 'https://metadata.test' },
    uni: {
      getStorageSync: () => '',
      getSystemInfoSync() { if (failSystemInfo) throw new Error('unavailable'); return info },
      request(options) { requests.push(options); options.success({ statusCode: 200, data: successEnvelope({ ok: true }) }); return { abort() {} } },
    },
    fetch: async (url, options) => { fetches.push({ url, headers: new Headers(options.headers) }); return new Response('{}', { status: 200 }) },
  })
  function load(relative) {
    const file = path.resolve(repo, project, 'src', relative.endsWith('.ts') ? relative : `${relative}.ts`)
    if (cache.has(file)) return cache.get(file).exports
    const module = { exports: {} }
    cache.set(file, module)
    const code = ts.transpileModule(compileForPlatform(fs.readFileSync(file, 'utf8'), h5).replaceAll('import.meta.env', '({})'), {
      compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
    }).outputText
    const require = name => {
      if (name === '@/locale') return { t: value => value }
      if (name === '@/types/api.validation.generated') return apiContracts
      if (name === './tokens') return { getAccessToken: () => '', getRefreshToken: () => '', clearTokens() {} }
      if (name.startsWith('.')) return load(path.relative(path.join(repo, project, 'src'), path.resolve(path.dirname(file), name)))
      throw new Error(`Unexpected dependency: ${name}`)
    }
    vm.runInContext(`(function(require,module,exports){${code}\n})`, context, { filename: file })(require, module, module.exports)
    return module.exports
  }
  return { load, requests, fetches }
}

test('Web identifies the platform without guessing the device from its entrance', () => {
  const headers = harness('ShineMusicWeb').load('services/client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Type'], 'web-admin')
  assert.equal(headers['X-Client-Platform'], 'web')
  assert.equal(headers['X-Device-Info'], undefined)
})

test('H5 remains Web on an Android device and lets the server read browser details', () => {
  const headers = harness('ShineMusicApp', { info: android }).load('services/client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Type'], 'web-app')
  assert.equal(headers['X-Client-Platform'], 'web')
  assert.equal(headers['X-Device-Info'], undefined)
  assert.equal(headers['X-App-Version'], undefined)
})

test('native Android reports its model, system and available app version', () => {
  const headers = harness('ShineMusicApp', { h5: false }).load('services/client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Type'], 'app')
  assert.equal(headers['X-Client-Platform'], 'android')
  assert.equal(headers['X-Device-Info'], 'Xiaomi 14 - Android 14')
  assert.equal(headers['X-App-Version'], '1.2.3')
})

test('native iOS is distinct from Web and Android', () => {
  const headers = harness('ShineMusicApp', { h5: false, info: { brand: 'Apple', model: 'iPhone', platform: 'ios', system: 'iOS 18.3' } }).load('services/client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Platform'], 'ios')
  assert.equal(headers['X-Device-Info'], 'Apple iPhone - iOS 18.3')
  assert.equal(headers['X-App-Version'], undefined)
})

test('missing system data does not prevent a request or invent a platform', () => {
  const headers = harness('ShineMusicApp', { h5: false, failSystemInfo: true }).load('services/client-info').clientInfoHeaders()
  assert.equal(headers['X-Client-Type'], 'app')
  assert.equal(headers['X-Client-Platform'], 'unknown')
  assert.equal(headers['X-Device-Info'], undefined)
})

test('native metadata headers are printable ASCII and bounded', () => {
  const info = { ...android, brand: '小米\r\nbrand', model: '\u0000' + 'A'.repeat(400), appVersion: '1.2.3\r\ninjected\u0000' }
  const headers = harness('ShineMusicApp', { h5: false, info }).load('services/client-info').clientInfoHeaders()
  for (const value of Object.values(headers)) assert.match(value, /^[\x20-\x7e]*$/)
  assert.ok(headers['X-Device-Info'].length <= 250)
  assert.ok(headers['X-App-Version'].length <= 40)
})

for (const project of ['ShineMusicWeb', 'ShineMusicApp']) {
  test(`${project} JSON HTTP requests carry the same automatic platform headers`, async () => {
    const h = harness(project, { h5: project === 'ShineMusicWeb' })
    const http = h.load('services/http').http
    await http.get('/api/v1/system/capabilities', okContract, false)
    assert.equal(h.requests.length, 1)
    assert.equal(h.requests[0].header['X-Client-Platform'], project === 'ShineMusicWeb' ? 'web' : 'android')
  })
}

test('Web file/fetch requests carry automatic platform headers and retain caller headers', async () => {
  const h = harness('ShineMusicWeb')
  await h.load('services/http').fetchWithSession('https://metadata.test/api/v1/attachment', { headers: { Range: 'bytes=0-9', 'X-Client-Platform': 'ios' } })
  assert.equal(h.fetches[0].headers.get('X-Client-Platform'), 'web')
  assert.equal(h.fetches[0].headers.get('X-Client-Type'), 'web-admin')
  assert.equal(h.fetches[0].headers.get('Range'), 'bytes=0-9')
})

test('platform rendering supports new and historical data without treating phone browsers as apps', () => {
  const label = harness('ShineMusicWeb').load('utils/client-platform').clientPlatformLabel
  assert.equal(label({ clientPlatform: 'web', deviceInfo: 'iPhone · iOS' }), 'Web')
  assert.equal(label({ clientPlatform: 'android' }), 'Android')
  assert.equal(label({ clientPlatform: 'ios' }), 'iOS')
  assert.equal(label({ clientType: 'web-admin' }), 'Web')
  assert.equal(label({ clientType: 'web-app', deviceInfo: 'Android 14' }), 'Web')
  assert.equal(label({ clientType: 'app', deviceInfo: 'Xiaomi - Android 14' }), 'Android')
  assert.equal(label({ clientType: 'app', deviceInfo: 'iPhone · iOS 18' }), 'iOS')
  assert.equal(label({ clientType: 'app' }), '未知')
  assert.equal(label({ clientPlatform: 'unknown', clientType: 'app', deviceInfo: 'Android' }), '未知')
  assert.equal(label({}, true), '系统')
})
