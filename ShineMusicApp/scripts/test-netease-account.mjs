/** App account behavior: node --test scripts/test-netease-account.mjs (no backend or storage). */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import { compileScript, compileTemplate, parse } from '@vue/compiler-sfc'
import * as Vue from 'vue'
import { apiContracts, successEnvelope } from './api-contract-fixtures.mjs'

const read = file => fs.readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8')
const transpile = (source, fileName) => ts.transpileModule(source, {
  fileName, compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
}).outputText
const serviceCode = transpile(read('services/admin-source-download.ts'), 'admin-source-download.ts')
const filename = 'pages/admin/source-download.vue'
const { descriptor } = parse(read(filename), { filename })
const script = compileScript(descriptor, { id: 'netease-account-test' })
const template = compileTemplate({
  source: descriptor.template.content, filename, id: 'netease-account-test',
  compilerOptions: { bindingMetadata: script.bindings },
})
assert.equal(template.errors.length, 0, template.errors.join('\n'))
const pageCode = transpile(`${script.content}\n${template.code}`, `${filename}.ts`)

function execute(code, dependencies = {}, globals = {}) {
  const module = { exports: {} }
  const forbiddenStorage = new Proxy({}, { get() { throw new Error('Account/QR data must stay out of storage') } })
  vm.runInNewContext(`(function(require,module,exports){${code}\n})`, {
    console, URLSearchParams, localStorage: forbiddenStorage, sessionStorage: forbiddenStorage, ...globals,
  }, { filename })(name => {
    assert.ok(Object.hasOwn(dependencies, name), `Unexpected dependency: ${name}`)
    return dependencies[name]
  }, module, module.exports)
  return module.exports
}

const { sourceDownloadMessages } = execute(transpile(read('locale/messages/sourceDownload.ts'), 'sourceDownload.ts'))
const serviceContracts = execute(transpile(read('services/api-contracts.ts'), 'api-contracts.ts'), {
  '@/types/api.validation.generated': apiContracts,
})
const translate = key => sourceDownloadMessages['zh-CN'].sourceDownload[key.split('.').at(-1)] ?? key
const plain = value => JSON.parse(JSON.stringify(value))
const flush = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); await Vue.nextTick() }
const deferred = () => {
  let resolve, reject
  const promise = new Promise((yes, no) => { resolve = yes; reject = no })
  return { promise, resolve, reject }
}
const account = (overrides = {}) => ({
  configured: false, authenticated: false, userId: null, nickname: null, avatarUrl: null, message: null, ...overrides,
})
const savedAccount = (authenticated = false) => account({
  configured: true, authenticated, userId: 'test-user', nickname: 'Saved account',
  avatarUrl: 'https://example.test/avatar.png', message: 'Saved account status',
})
const qr = { key: 'qr/key?test', qrImage: 'data:image/png;base64,AQID', qrUrl: 'https://music.163.com/login' }
const providerPath = '/api/v1/admin/source-providers'
const accountPath = `${providerPath}/netease/account`
const qrPath = `${providerPath}/netease/login/qr`
const ability = { implemented: true, enabled: false, status: 'disabled' }
const disabledProvider = { provider: 'netease', enabled: false, priority: 1, metadataFields: [], metadata: ability, search: ability, download: ability }

function clock() {
  let next = 0
  const timeouts = new Map(), intervals = new Map()
  return {
    timeouts, intervals,
    setTimeout(fn) { const id = ++next; timeouts.set(id, fn); return id },
    clearTimeout(id) { timeouts.delete(id) },
    setInterval(fn) { const id = ++next; intervals.set(id, fn); return id },
    clearInterval(id) { intervals.delete(id) },
    async poll() {
      assert.equal(timeouts.size, 1, 'only one QR poll may be scheduled')
      const [id, fn] = timeouts.entries().next().value
      timeouts.delete(id)
      fn()
      await flush()
    },
  }
}

function* nodes(node) {
  if (Array.isArray(node)) { for (const child of node) yield* nodes(child) }
  else if (node && typeof node === 'object') {
    yield node
    yield* nodes(node.children)
    if (node.children?.default) yield* nodes(node.children.default())
  }
}

async function page(t, options = {}) {
  const timer = clock(), calls = [], listeners = new Set()
  const hooks = { show: [], hide: [], unload: [], unmount: [] }
  const defaults = {
    providers: [disabledProvider], tasks: { items: [], total: 0, page: 1, pageSize: 20 }, account: account(), qr,
    poll: { status: 'waiting', message: null }, disconnect: undefined,
  }
  const count = operation => calls.filter(call => call.operation === operation).length
  async function request(method, path, schema, args) {
    const operation = method === 'GET' && path === providerPath ? 'providers'
      : method === 'GET' && path.startsWith('/api/v1/admin/source-downloads/tasks?') ? 'tasks'
      : method === 'GET' && path === accountPath ? 'account'
      : method === 'POST' && path === qrPath ? 'qr'
      : method === 'GET' && path.startsWith(`${qrPath}/`) ? 'poll'
      : method === 'DELETE' && path === accountPath ? 'disconnect' : null
    assert.ok(operation, `Unexpected request: ${method} ${path}`)
    calls.push({ operation, method, path, args })
    const payload = await (options[operation] ? options[operation](count(operation)) : defaults[operation])
    if (operation === 'disconnect') { schema.check(undefined); return undefined }
    return apiContracts.parseApiResponse(successEnvelope(payload), schema)
  }
  // Execute the real service; only its HTTP boundary is replaced.
  const service = execute(serviceCode, {
    './api-contracts': serviceContracts,
    './http': {
      API_PREFIX: '/api/v1',
      http: Object.fromEntries(['get', 'post', 'delete'].map(method => [method, (path, schema, ...args) => request(method.toUpperCase(), path, schema, args)])),
    },
  })
  const isAdmin = Vue.ref(true)
  const runtime = {
    ...Vue, onUnmounted: fn => hooks.unmount.push(fn),
    // Render real template VNodes without mounting native uni-app components/directives.
    resolveComponent: name => name, withDirectives: vnode => vnode,
  }
  const scope = Vue.effectScope()
  const component = execute(pageCode, {
    vue: runtime,
    '@dcloudio/uni-app': { onShow: fn => hooks.show.push(fn), onHide: fn => hooks.hide.push(fn), onUnload: fn => hooks.unload.push(fn) },
    'vue-i18n': { useI18n: () => ({ t: translate }) },
    'lucide-vue-next': new Proxy({}, { get: (_target, name) => name }),
    '@/services/admin-source-download': service,
    '@/services/session': { isAdmin },
    '@/services/errors': { describeError: (error, fallback) => error?.message || fallback },
    '@/services/http': { subscribeApiContextChange: fn => { listeners.add(fn); return () => listeners.delete(fn) } },
  }, {
    ...timer,
    uni: new Proxy({ redirectTo() {}, showToast() {} }, {
      get(target, key) {
        assert.ok(Object.hasOwn(target, key), `Unexpected uni API (including storage): ${String(key)}`)
        return target[key]
      },
    }),
  })
  const x = scope.run(() => component.default.setup({}, { expose() {} }))
  const button = kind => [...nodes(component.render({ $t: translate }, [], {}, Vue.proxyRefs(x), {}, {}))]
    .find(node => node.type === 'button' && node.props?.class?.split(' ').includes('netease-account-button') && node.props.class.split(' ').includes(kind))
  let disposed = false
  const dispose = () => {
    if (disposed) return
    disposed = true
    hooks.unload.forEach(fn => fn())
    hooks.unmount.forEach(fn => fn())
    scope.stop()
    assert.equal(timer.timeouts.size, 0)
    assert.equal(timer.intervals.size, 0)
    assert.equal(listeners.size, 0)
  }
  t.after(dispose)
  const show = async () => { hooks.show.forEach(fn => fn()); await flush() }
  const hide = () => hooks.hide.forEach(fn => fn())
  const changeContext = async () => { listeners.forEach(fn => fn()); await flush() }
  await show()
  return { x, calls, count, button, timer, show, hide, changeContext, isAdmin }
}

test('first account can create a QR explicitly; refresh keeps it and polling is serial', async t => {
  const creating = deferred(), polling = deferred()
  const h = await page(t, { qr: () => creating.promise, poll: () => polling.promise })
  assert.deepEqual(plain(h.x.neteaseAccount.value), account())
  assert.equal(h.x.neteaseAccountStatus.value, '未连接账号')
  assert.equal(h.count('qr'), 0, 'opening the page must never create a QR')
  assert.equal(h.button('primary').props.disabled, false)
  assert.equal(h.button('danger'), undefined)
  const pending = h.button('primary').props.onTap()
  assert.equal(h.button('primary').props.disabled, true)
  await h.x.startNeteaseLogin()
  assert.equal(h.count('qr'), 1, 'busy guard prevents duplicate creation')
  creating.resolve(qr)
  await pending
  assert.deepEqual(plain(h.x.neteaseQr.value), qr)
  await h.x.loadNeteaseAccount()
  assert.deepEqual(plain(h.x.neteaseQr.value), qr, 'no saved credentials does not invalidate this QR')
  await h.timer.poll()
  assert.equal(h.count('poll'), 1)
  assert.equal(h.timer.timeouts.size, 0, 'next check waits for the in-flight check')
  await flush()
  assert.equal(h.count('poll'), 1)
  polling.resolve({ status: 'pending', message: 'Confirm sign-in' })
  await flush()
  assert.equal(h.x.neteaseQrStatus.value, 'pending')
  assert.equal(h.timer.timeouts.size, 1)
  assert.equal(h.calls.find(call => call.operation === 'poll').path, `${qrPath}/qr%2Fkey%3Ftest`)
  assert.deepEqual(h.calls.find(call => call.operation === 'qr').args, [])
  assert.equal(h.x.canSearch.value, false, 'sign-in must not enable disabled source abilities')
  assert.equal(h.x.canDownload.value, false)
  assert.equal(h.x.providerCatalog.value[0].enabled, false)
})

for (const authenticated of [false, true]) {
  test(`${authenticated ? 'authenticated' : 'expired saved'} account can disconnect into a complete empty state`, async t => {
    const before = savedAccount(authenticated), deleting = deferred()
    const h = await page(t, { account: () => before, disconnect: () => deleting.promise })
    if (!authenticated) await h.button('primary').props.onTap()
    assert.equal(h.button('danger').props.disabled, false)
    const pending = h.button('danger').props.onTap()
    assert.equal(h.button('danger').props.disabled, true)
    assert.deepEqual(plain(h.x.neteaseAccount.value), before, 'preserve state until DELETE succeeds')
    deleting.resolve()
    await pending
    assert.deepEqual(plain(h.x.neteaseAccount.value), account())
    assert.equal(h.x.neteaseQr.value, null)
    assert.equal(h.x.neteaseQrStatus.value, null)
    assert.equal(h.timer.timeouts.size, 0)
    assert.equal(h.button('danger'), undefined)
    assert.equal(h.button('primary').props.disabled, false)
    assert.equal(h.x.neteaseAccountStatus.value, '未连接账号')
    assert.deepEqual(h.calls.find(call => call.operation === 'disconnect'), {
      operation: 'disconnect', method: 'DELETE', path: accountPath, args: [],
    })
  })
}

test('failed disconnect preserves saved state and offers a working retry', async t => {
  const before = savedAccount()
  let fail = true
  const h = await page(t, {
    account: () => before,
    disconnect: () => { if (fail) throw new Error('offline'); return undefined },
  })
  await h.button('danger').props.onTap()
  assert.deepEqual(plain(h.x.neteaseAccount.value), before)
  assert.equal(h.x.neteaseError.value, 'offline')
  assert.equal(h.x.neteaseDisconnecting.value, false)
  assert.equal(h.button('danger').props.disabled, false)
  fail = false
  await h.button('danger').props.onTap()
  assert.deepEqual(plain(h.x.neteaseAccount.value), account())
  assert.equal(h.x.neteaseError.value, '')
})

for (const event of ['hide', 'context']) {
  test(`old account response cannot repopulate state after ${event}`, async t => {
    const old = deferred(), fresh = deferred(), current = savedAccount(true)
    const h = await page(t, { account: n => n === 1 ? old.promise : fresh.promise })
    if (event === 'hide') { h.hide(); await h.show() }
    else await h.changeContext()
    assert.equal(h.count('account'), 1, 'account refreshes remain serial')
    old.resolve(savedAccount())
    await flush()
    assert.equal(h.x.neteaseAccount.value, null, 'discard old result while the current refresh is pending')
    assert.equal(h.count('account'), 2)
    fresh.resolve(current)
    await flush()
    assert.deepEqual(plain(h.x.neteaseAccount.value), current)
    assert.equal(h.x.neteaseError.value, '')
  })

  test(`QR creation response is discarded after ${event}`, async t => {
    const old = deferred(), current = savedAccount(true)
    const h = await page(t, { qr: () => old.promise, account: n => n === 1 ? account() : current })
    const pending = h.button('primary').props.onTap()
    if (event === 'hide') h.hide()
    else await h.changeContext()
    old.resolve(qr)
    await pending
    await flush()
    assert.equal(h.x.neteaseQr.value, null)
    assert.equal(h.x.neteaseQrStatus.value, null)
    assert.equal(h.timer.timeouts.size, 0)
    assert.equal(h.count('poll'), 0)
    assert.deepEqual(plain(h.x.neteaseAccount.value), event === 'hide' ? null : current)
  })
}

for (const rejected of [false, true]) {
  test(`old DELETE ${rejected ? 'failure' : 'success'} cannot alter the new API context`, async t => {
    const old = deferred(), fresh = deferred(), current = savedAccount(true)
    const h = await page(t, { account: n => n === 1 ? savedAccount() : fresh.promise, disconnect: () => old.promise })
    const pending = h.button('danger').props.onTap()
    await h.changeContext()
    if (rejected) old.reject(new Error('old context error'))
    else old.resolve()
    await pending
    await flush()
    assert.equal(h.x.neteaseAccount.value, null)
    assert.equal(h.x.neteaseError.value, '')
    fresh.resolve(current)
    await flush()
    assert.deepEqual(plain(h.x.neteaseAccount.value), current)
    assert.equal(h.x.neteaseError.value, '')
  })
}

for (const event of ['hide', 'context', 'replace']) {
  test(`late authorized poll cannot overwrite account or a newer QR after ${event}`, async t => {
    const old = deferred()
    const h = await page(t, {
      qr: n => ({ ...qr, key: `qr-${n}` }),
      poll: n => n === 1 ? old.promise : { status: 'waiting', message: null },
    })
    await h.button('primary').props.onTap()
    await h.timer.poll()
    if (event === 'hide') h.hide()
    else {
      if (event === 'context') await h.changeContext()
      await h.button('primary').props.onTap()
      await h.timer.poll()
      assert.equal(h.count('poll'), 1, 'replacement QR waits for the old check to settle')
    }
    old.resolve({ status: 'authorized', message: 'Old authorization' })
    await flush()
    assert.equal(h.x.neteaseError.value, '')
    assert.equal(h.count('account'), event === 'context' ? 2 : 1, 'old authorization must not refresh the current account')
    if (event === 'hide') {
      assert.equal(h.x.neteaseAccount.value, null)
      assert.equal(h.x.neteaseQr.value, null)
      assert.equal(h.x.neteaseQrStatus.value, null)
      assert.equal(h.timer.timeouts.size, 0)
    } else {
      assert.deepEqual(plain(h.x.neteaseAccount.value), account())
      assert.equal(h.x.neteaseQr.value.key, 'qr-2')
      assert.equal(h.x.neteaseQrStatus.value, 'waiting')
      await h.timer.poll()
      assert.equal(h.count('poll'), 2)
      assert.equal(h.calls.filter(call => call.operation === 'poll')[1].path, `${qrPath}/qr-2`)
    }
  })
}
