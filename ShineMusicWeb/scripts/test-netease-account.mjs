/** Web 网易账号连接行为：node --test scripts/test-netease-account.mjs */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import * as Vue from 'vue'
import { apiContracts, wireBody } from './api-test-contracts.mjs'

const flush = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); await Vue.nextTick() }
const deferred = () => {
  let resolve, reject
  const promise = new Promise((yes, no) => { resolve = yes; reject = no })
  return { promise, resolve, reject }
}
const account = (overrides = {}) => ({ configured: false, authenticated: false, userId: null, nickname: null, avatarUrl: null, message: null, ...overrides })
const qr = { key: 'qr/key?test', qrImage: 'data:image/png;base64,AQID', qrUrl: 'https://music.163.com/login' }
const ability = { implemented: true, enabled: false, status: 'disabled' }
const netease = { provider: 'netease', enabled: false, priority: 1, metadataFields: [], metadata: ability, search: ability, download: ability }

function clock() {
  let now = 0, nextId = 0
  const timers = new Map()
  return {
    timers,
    Date: class extends Date { static now() { return now } },
    setTimeout(fn, delay) { const id = ++nextId; timers.set(id, { fn, due: now + delay }); return id },
    clearTimeout(id) { timers.delete(id) },
    async advance(ms) {
      const end = now + ms
      for (;;) {
        const entry = [...timers].sort((a, b) => a[1].due - b[1].due)[0]
        if (!entry || entry[1].due > end) break
        now = entry[1].due
        timers.delete(entry[0])
        entry[1].fn()
        await flush()
      }
      now = end
      await flush()
    },
  }
}

function execute(file, dependencies, globals = {}, expose = []) {
  let source = fs.readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8')
  if (file.endsWith('.vue')) source = source.match(/<script setup lang="ts">([\s\S]*?)<\/script>/)[1]
  if (expose.length) source += `\nexport const subject = { ${expose.join(', ')} }\n`
  const code = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS } }).outputText
  const module = { exports: {} }
  const forbiddenStorage = new Proxy({}, { get() { throw new Error('QR/account data must never use browser storage') } })
  vm.runInNewContext(`(function(require,module,exports){${code}\n})`, {
    console, URLSearchParams, AbortController, setTimeout, clearTimeout,
    localStorage: forbiddenStorage, sessionStorage: forbiddenStorage, ...globals,
  }, { filename: file })(name => {
    if (name in dependencies) return dependencies[name]
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name.endsWith('.vue') || name === '@element-plus/icons-vue') return {}
    throw new Error(`Unexpected dependency ${name}`)
  }, module, module.exports)
  return module.exports
}

function service(responder, timer = clock()) {
  const calls = []
  const api = execute('services/admin-source-download.ts', {
    './http': {
      API_PREFIX: '/api/v1', captureSessionRevision: () => 23,
      resolveUrl: path => `https://backend.test${path}`,
      async fetchWithSession(url, options, revision) {
        calls.push({ url, options, revision })
        return responder(calls.at(-1))
      },
      async readJsonResponse(response, valueContract, revision) {
        assert.equal(revision, 23)
        if (response.status === 204) { valueContract.check(undefined); return undefined }
        const body = await response.json()
        try {
          if (!response.ok) throw { status: response.status, ...apiContracts.parseApiErrorResponse(body, apiContracts.ApiErrorDetailContract) }
          return apiContracts.parseApiResponse(body, valueContract)
        } catch (error) {
          if (error.code) throw error
          throw { status: response.status, code: 'invalid_response', message: '服务器响应格式异常，请稍后重试' }
        }
      },
    },
  }, timer)
  return { api, calls, timer }
}

async function page(t, options = {}) {
  const timer = clock(), enter = [], exit = [], messages = [], calls = { account: [], qr: [], poll: [], disconnect: [] }
  const isAdmin = Vue.ref(true), sessionGeneration = Vue.ref(1)
  const mockService = {
    SourceProviderLabel: {},
    async getSourceProviders() { return options.catalog ?? [netease] },
    async getDownloadTasks() { return { items: [], total: 0 } },
    getNeteaseAccount(signal) {
      calls.account.push({ signal })
      return options.account?.(calls.account.length, signal) ?? Promise.resolve(account())
    },
    createNeteaseQrLogin(signal) {
      calls.qr.push({ signal })
      return options.create?.(calls.qr.length, signal) ?? Promise.resolve(qr)
    },
    getNeteaseQrLoginStatus(key, signal) {
      const result = deferred()
      calls.poll.push({ key, signal, ...result })
      return result.promise
    },
    disconnectNeteaseAccount(signal) {
      calls.disconnect.push({ signal })
      return options.disconnect?.(signal) ?? Promise.resolve()
    },
    isNeteaseLoginRequired: error => [301, 403].includes(Number(error?.status)) || ['301', '403'].includes(String(error?.code)),
  }
  const scope = Vue.effectScope()
  const x = scope.run(() => execute('pages/admin/source-download.vue', {
    vue: { ...Vue, onMounted: fn => enter.push(fn), onBeforeUnmount: fn => exit.push(fn) },
    'vue-i18n': { useI18n: () => ({ t: key => key }) },
    'element-plus': { ElMessage: Object.fromEntries(['success', 'error', 'warning', 'info'].map(type => [type, message => messages.push({ type, message })])) },
    '@/services/admin-source-download': mockService,
    '@/services/errors': { describeError: (error, fallback) => error?.message || fallback },
    '@/services/player': { usePlayer: () => ({ state: Vue.reactive({ isPlaying: false, isLoading: false }) }) },
    '@/services/session': { isAdmin, sessionGeneration },
    '@/utils/format': { formatTime: String, formatDateTime: String },
  }, timer, [
    'showNeteaseAccount', 'neteaseAccount', 'neteaseAccountLabel', 'neteaseAccountError', 'neteaseAccountLoading',
    'neteaseQr', 'neteaseLoginStatus', 'neteaseLoginMessage', 'neteaseLoginActive', 'neteaseDisconnecting',
    'startNeteaseLogin', 'cancelNeteaseLogin', 'refreshNeteaseAccount', 'disconnectNetease', 'searchForm', 'providerCatalog',
  ]).subject)
  let disposed = false
  const unmount = () => { if (!disposed) { disposed = true; exit.forEach(fn => fn()); scope.stop() } }
  t.after(unmount)
  enter.forEach(fn => fn())
  await flush()
  return { x, calls, messages, timer, isAdmin, sessionGeneration, unmount }
}

const json = (value, status = 200) => new Response(JSON.stringify(wireBody(value, status)), { status })

test('service uses four backend routes, validated envelopes, encoded keys and empty DELETE success', async () => {
  const h = service(({ options, url }) => options.method === 'DELETE' ? new Response(null, { status: 204 })
    : json(options.method === 'POST' ? qr : url.includes('/login/qr/') ? { status: 'waiting', message: null } : account({ configured: true })))
  assert.equal((await h.api.getNeteaseAccount()).configured, true)
  assert.equal((await h.api.createNeteaseQrLogin()).qrImage, qr.qrImage)
  assert.equal((await h.api.getNeteaseQrLoginStatus(qr.key)).status, 'waiting')
  assert.equal(await h.api.disconnectNeteaseAccount(), undefined)
  assert.deepEqual(h.calls.map(call => `${call.options.method} ${call.url}`), [
    'GET https://backend.test/api/v1/admin/source-providers/netease/account',
    'POST https://backend.test/api/v1/admin/source-providers/netease/login/qr',
    'GET https://backend.test/api/v1/admin/source-providers/netease/login/qr/qr%2Fkey%3Ftest',
    'DELETE https://backend.test/api/v1/admin/source-providers/netease/account',
  ])
  for (const call of h.calls) {
    assert.equal(call.revision, 23)
    assert.equal(call.options.cache, 'no-store')
    assert.equal(call.options.body, undefined)
    assert.equal(call.options.headers, undefined, 'no platform cookies or extra credentials are submitted')
    assert.equal(call.options.signal.aborted, false)
  }
  assert.equal(h.timer.timers.size, 0)
})

test('QR service accepts raw base64 but rejects remote URLs and SVG', async () => {
  for (const image of ['AQID', 'data:image/png;base64,AQID', 'data:image/jpeg;base64,AQID']) {
    const h = service(() => json({ ...qr, qrImage: image }))
    assert.match((await h.api.createNeteaseQrLogin()).qrImage, /^data:image\/(png|jpeg);base64,AQID$/)
  }
  for (const image of ['', 'https://cdn.test/qr.png', 'data:image/svg+xml;base64,AQID', 'javascript:alert(1)']) {
    const h = service(() => json({ ...qr, qrImage: image }))
    await assert.rejects(h.api.createNeteaseQrLogin(), /二维码无效/)
  }
})

test('service aborts actual in-flight transport, rejects pre-aborted calls and bounds requests at 15 seconds', async () => {
  for (const timedOut of [false, true]) {
    const h = service(({ options }) => new Promise((resolve, reject) => options.signal.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')), { once: true })))
    const controller = new AbortController()
    const pending = h.api.getNeteaseAccount(controller.signal)
    const rejected = assert.rejects(pending, error => timedOut ? /请求超时/.test(error.message) : error.name === 'AbortError')
    if (timedOut) await h.timer.advance(15000)
    else controller.abort()
    await rejected
    assert.equal(h.calls[0].options.signal.aborted, true)
    assert.equal(h.timer.timers.size, 0)
    controller.abort()
    await assert.rejects(h.api.getNeteaseAccount(controller.signal), error => error.name === 'AbortError')
    assert.equal(h.calls.length, 1)
  }
})

test('service preserves API errors and recognizes platform 301/403 status or code', async () => {
  for (const [status, code] of [[403, 'denied'], [400, '301'], [400, '403']]) {
    const h = service(() => json({ error: { code, message: 'safe error' } }, status))
    await assert.rejects(h.api.getNeteaseAccount(), error => h.api.isNeteaseLoginRequired(error))
  }
  const h = service(() => json(account()))
  assert.equal(h.api.isNeteaseLoginRequired({ status: 301 }), true)
  assert.equal(h.api.isNeteaseLoginRequired(new Error('network failure')), false)
  assert.equal(h.api.isNeteaseLoginRequired(null), false)
})

test('disabled catalog entry still shows account panel; configured never means source enabled', async t => {
  const h = await page(t, { account: () => account({ configured: true }) })
  assert.equal(h.x.showNeteaseAccount.value, true)
  assert.equal(h.x.neteaseAccountLabel.value, '需要重新登录')
  assert.equal(h.calls.account.length, 1)
  assert.equal(h.calls.qr.length, 0, 'opening the panel never creates a login QR')
  assert.equal(h.timer.timers.size, 0)
  assert.equal(h.x.providerCatalog.value[0].enabled, false)
})

test('selecting netease shows panel without catalog; unrelated providers do not load account', async t => {
  const h = await page(t, { catalog: [] })
  assert.equal(h.x.showNeteaseAccount.value, false)
  assert.equal(h.calls.account.length, 0)
  h.x.searchForm.provider = 'netease'
  await flush()
  assert.equal(h.x.showNeteaseAccount.value, true)
  assert.equal(h.calls.account.length, 1)
  assert.equal(h.calls.qr.length, 0)
})

test('polling waits at least two seconds, never overlaps slow calls and refreshes account on authorization', async t => {
  const h = await page(t, { account: count => account(count > 1 ? { configured: true, authenticated: true, nickname: 'Listener', userId: '42' } : {}) })
  await h.x.startNeteaseLogin()
  await h.x.startNeteaseLogin()
  assert.equal(h.calls.qr.length, 1)
  await h.timer.advance(1999)
  assert.equal(h.calls.poll.length, 0)
  await h.timer.advance(501)
  assert.equal(h.calls.poll.length, 1)
  await h.timer.advance(10000)
  assert.equal(h.calls.poll.length, 1, 'no timer is queued while a poll is in flight')
  h.calls.poll[0].resolve({ status: 'pending', message: null })
  await flush()
  assert.equal(h.x.neteaseLoginStatus.value, 'pending')
  await h.timer.advance(2499)
  assert.equal(h.calls.poll.length, 1)
  await h.timer.advance(1)
  h.calls.poll[1].resolve({ status: 'authorized', message: null })
  await flush()
  assert.equal(h.x.neteaseLoginStatus.value, 'authorized')
  assert.equal(h.x.neteaseAccount.value.nickname, 'Listener')
  assert.equal(h.x.neteaseAccountLabel.value, '已连接')
  assert.equal(h.x.neteaseQr.value, null)
  assert.equal(h.timer.timers.size, 0)
  await h.timer.advance(10000)
  assert.equal(h.calls.poll.length, 2)
})

for (const mode of ['server', 'local']) {
  test(`${mode} QR expiration stops polling and permits an explicit new login`, async t => {
    const h = await page(t)
    await h.x.startNeteaseLogin()
    if (mode === 'server') {
      await h.timer.advance(2500)
      h.calls.poll[0].resolve({ status: 'expired', message: null })
      await flush()
    } else {
      await h.timer.advance(2500)
      await h.timer.advance(180000)
      h.calls.poll[0].resolve({ status: 'waiting', message: null })
      await flush()
      await h.timer.advance(2500)
    }
    assert.equal(h.x.neteaseLoginStatus.value, 'expired')
    assert.equal(h.x.neteaseQr.value, null)
    assert.equal(h.timer.timers.size, 0)
    await h.x.startNeteaseLogin()
    assert.equal(h.calls.qr.length, 2)
    assert.equal(h.x.neteaseLoginStatus.value, 'waiting')
  })
}

for (const phase of ['create', 'poll', 'scheduled']) {
  test(`cancel during ${phase} clears QR, aborts requests and ignores late replies`, async t => {
    const creation = deferred()
    const h = await page(t, phase === 'create' ? { create: () => creation.promise } : {})
    const pending = h.x.startNeteaseLogin()
    if (phase !== 'create') await pending
    if (phase === 'poll') await h.timer.advance(2500)
    h.x.cancelNeteaseLogin()
    assert.equal(h.calls.qr[0].signal.aborted, true)
    creation.resolve(qr)
    h.calls.poll[0]?.resolve({ status: 'authorized', message: null })
    await pending
    await flush()
    await h.timer.advance(10000)
    assert.equal(h.x.neteaseLoginStatus.value, 'idle')
    assert.equal(h.x.neteaseQr.value, null)
    assert.equal(h.calls.account.length, 1)
    assert.equal(h.timer.timers.size, 0)
  })
}

for (const event of ['unmount', 'session', 'admin', 'hidden']) {
  test(`${event} cancels account refresh and QR polling without late state or error messages`, async t => {
    const refresh = deferred()
    const h = await page(t, { account: count => count === 1 ? account() : refresh.promise })
    const loading = h.x.refreshNeteaseAccount()
    await h.x.startNeteaseLogin()
    await h.timer.advance(2500)
    if (event === 'unmount') h.unmount()
    if (event === 'session') h.sessionGeneration.value++
    if (event === 'admin') h.isAdmin.value = false
    if (event === 'hidden') h.x.providerCatalog.value = []
    assert.equal(h.calls.account[1].signal.aborted, true)
    assert.equal(h.calls.poll[0].signal.aborted, true)
    refresh.resolve(account({ authenticated: true, configured: true }))
    h.calls.poll[0].reject(new Error('late failure'))
    await loading
    await flush()
    assert.equal(h.x.neteaseAccount.value, null)
    assert.equal(h.x.neteaseLoginStatus.value, 'idle')
    assert.equal(h.timer.timers.size, 0)
    assert.equal(h.messages.length, 0)
  })
}

test('refresh prevents duplicates and authorization replaces a stale in-flight status read', async t => {
  const old = deferred()
  const h = await page(t, { account: count => count === 2 ? old.promise : account({ configured: count > 2, authenticated: count > 2 }) })
  const stale = h.x.refreshNeteaseAccount()
  await h.x.refreshNeteaseAccount()
  assert.equal(h.calls.account.length, 2)
  await h.x.startNeteaseLogin()
  await h.timer.advance(2500)
  h.calls.poll[0].resolve({ status: 'authorized', message: null })
  await flush()
  assert.equal(h.calls.account[1].signal.aborted, true)
  old.resolve(account())
  await stale
  assert.equal(h.x.neteaseAccount.value.authenticated, true)
})

test('disconnect aborts login and clears account only on successful DELETE', async t => {
  const deletion = deferred()
  const h = await page(t, { account: () => account({ configured: true, authenticated: true }), disconnect: () => deletion.promise })
  await h.x.startNeteaseLogin()
  await h.timer.advance(2500)
  const pending = h.x.disconnectNetease()
  assert.equal(h.calls.poll[0].signal.aborted, true)
  assert.equal(h.x.neteaseDisconnecting.value, true)
  assert.equal(h.x.neteaseAccount.value.authenticated, true)
  await h.x.disconnectNetease()
  await h.x.startNeteaseLogin()
  assert.equal(h.calls.disconnect.length, 1)
  assert.equal(h.calls.qr.length, 1)
  deletion.resolve()
  await pending
  h.calls.poll[0].resolve({ status: 'authorized', message: null })
  await flush()
  assert.equal(h.x.neteaseAccount.value.configured, false)
  assert.equal(h.x.neteaseAccount.value.authenticated, false)
  assert.equal(h.timer.timers.size, 0)
})

for (const error of [{ status: 301 }, { status: 403 }, { code: '301' }, { code: '403' }]) {
  test(`login error ${JSON.stringify(error)} prompts reauthentication and stops polling`, async t => {
    const h = await page(t, { account: () => account({ configured: true, authenticated: true }) })
    await h.x.startNeteaseLogin()
    await h.timer.advance(2500)
    h.calls.poll[0].reject(error)
    await flush()
    assert.match(h.x.neteaseLoginMessage.value, /重新扫码登录/)
    assert.equal(h.x.neteaseAccount.value.authenticated, false)
    assert.equal(h.x.neteaseLoginStatus.value, 'error')
    assert.equal(h.timer.timers.size, 0)
    assert.equal(h.messages.at(-1).type, 'error')
  })
}

test('failed QR creation, refresh and disconnect use existing messages and can recover', async t => {
  const h = await page(t, {
    create: count => count === 1 ? Promise.reject(new Error('QR unavailable')) : Promise.resolve(qr),
    account: count => count === 2 ? Promise.reject({ status: 403 }) : account({ configured: true, authenticated: true }),
    disconnect: () => Promise.reject(new Error('disconnect unavailable')),
  })
  await h.x.startNeteaseLogin()
  assert.equal(h.x.neteaseLoginStatus.value, 'error')
  await h.x.refreshNeteaseAccount()
  assert.match(h.x.neteaseAccountError.value, /重新扫码登录/)
  await h.x.disconnectNetease()
  assert.equal(h.x.neteaseAccount.value.configured, true, 'failed DELETE must retain server credential state')
  assert.match(h.x.neteaseAccountError.value, /disconnect unavailable/)
  await h.x.startNeteaseLogin()
  assert.equal(h.x.neteaseLoginStatus.value, 'waiting')
  assert.equal(h.messages.filter(message => message.type === 'error').length, 3)
})

test('account and QR services reject incomplete or malformed successful JSON', async () => {
  for (const body of [{ configured: true }, null, [], { ...account(), authenticated: 'yes' }]) {
    const h = service(() => json(body))
    await assert.rejects(h.api.getNeteaseAccount(), error => error.code === 'invalid_response')
  }
  const h = service(() => json({ key: 'key', qrImage: 'AQID' }))
  await assert.rejects(h.api.createNeteaseQrLogin(), error => error.code === 'invalid_response')
  const invalidStatus = service(() => json({ status: 'unknown', message: null }))
  await assert.rejects(invalidStatus.api.getNeteaseQrLoginStatus('key'), error => error.code === 'invalid_response')
})
