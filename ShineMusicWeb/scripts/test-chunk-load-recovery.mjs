import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'

const source = fs.readFileSync(new URL('../src/services/chunk-load-recovery.ts', import.meta.url), 'utf8')
const code = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS } }).outputText
const error = () => new TypeError('Failed to fetch dynamically imported module: https://music.test/assets/source-download-old.js')
const flush = async () => { for (let i = 0; i < 10; i++) await Promise.resolve() }

function setup({ answer = false, storage = new Map(), online = true, brokenStorage = false } = {}) {
  const dialogs = [], notifications = [], navigations = [], listeners = new Map(), timers = []
  const router = {
    onError(fn) { this.error = fn; return () => { this.error = null } },
    afterEach(fn) { this.after = fn; return () => { this.after = null } },
  }
  const window = {
    location: { origin: 'https://music.test', pathname: '/playlist-import', search: '?filter=pending', hash: '#tracks', assign(path) { navigations.push(path) } },
    navigator: { onLine: online },
    sessionStorage: {
      getItem(key) { if (brokenStorage) throw Error('blocked'); return storage.get(key) ?? null },
      setItem(key, value) { if (brokenStorage) throw Error('blocked'); storage.set(key, value) },
      removeItem(key) { storage.delete(key) },
    },
    addEventListener(name, fn) { listeners.set(name, fn) },
    removeEventListener(name) { listeners.delete(name) },
    setTimeout(fn) { timers.push(fn) },
  }
  const module = { exports: {} }
  vm.runInNewContext(`(function(module,exports){${code}\n})`, { window, URL, Date })(module, module.exports)
  const dispose = module.exports.installChunkLoadRecovery(router, {
    async confirmRefresh(message) { dialogs.push(message); return typeof answer === 'function' ? answer() : answer },
    showError(message) { notifications.push(message) },
  })
  return { ...module.exports, router, window, dialogs, notifications, navigations, listeners, timers, storage, dispose }
}

test('a failed lazy menu route offers recovery without silently refreshing parsed work', async () => {
  const x = setup()
  x.router.error(error(), { fullPath: '/source-download?tab=queued#tasks' })
  await flush()
  assert.equal(x.dialogs.length, 1)
  assert.match(x.dialogs[0], /歌单解析结果和勾选/)
  assert.deepEqual(x.navigations, [])
  assert.equal(x.storage.size, 0)
})

test('explicit confirmation reloads the intended route, preserving query and hash', async () => {
  const x = setup({ answer: true })
  x.router.error(error(), { fullPath: '/source-download?tab=queued#tasks' })
  await flush()
  assert.deepEqual(x.navigations, ['/source-download?tab=queued#tasks'])
  assert.equal(x.storage.size, 1)
})

test('Vite and router errors for one request share a single confirmation with the intended destination', async () => {
  let answer
  const x = setup({ answer: () => new Promise(resolve => { answer = resolve }) })
  const failure = error()
  x.listeners.get('vite:preloadError')({ payload: failure, preventDefault() { assert.fail('must preserve router rejection') } })
  x.router.error(failure, { fullPath: '/source-download' })
  x.timers.forEach(fn => fn())
  await flush()
  assert.equal(x.dialogs.length, 1)
  answer(true)
  await flush()
  assert.deepEqual(x.navigations, ['/source-download'])
})

test('a Vite failure outside navigation can recover the current route without losing its query', async () => {
  const x = setup({ answer: true })
  x.listeners.get('vite:preloadError')({ payload: error() })
  x.timers.forEach(fn => fn())
  await flush()
  assert.deepEqual(x.navigations, ['/playlist-import?filter=pending#tracks'])
})

test('a repeated failure after document reload stops and reports the publishing issue', async () => {
  const first = setup({ answer: true })
  first.router.error(error(), { fullPath: '/source-download' })
  await flush()
  const second = setup({ answer: true, storage: first.storage })
  second.router.error(error(), { fullPath: '/source-download' })
  await flush()
  assert.equal(second.dialogs.length, 0)
  assert.equal(second.navigations.length, 0)
  assert.match(second.notifications[0], /仍未加载成功/)
})

test('successful navigation clears its recovery marker, aborted navigation does not', async () => {
  const x = setup({ answer: true })
  x.router.error(error(), { fullPath: '/source-download' })
  await flush()
  x.router.after({ fullPath: '/source-download' }, {}, { type: 'aborted' })
  assert.equal(x.storage.size, 1)
  x.router.after({ fullPath: '/source-download' }, {}, undefined)
  assert.equal(x.storage.size, 0)
})

test('ordinary errors and API fetch failures never trigger document refresh', async () => {
  const x = setup({ answer: true })
  for (const message of ['Failed to fetch', 'Unauthorized', 'Cannot read properties of undefined', 'Network Error']) {
    x.router.error(new Error(message), { fullPath: '/source-download' })
  }
  await flush()
  assert.equal(x.dialogs.length, 0)
  assert.equal(x.navigations.length, 0)
})

test('offline state gives feedback without asking to discard current work', async () => {
  const x = setup({ answer: true, online: false })
  x.router.error(error(), { fullPath: '/source-download' })
  await flush()
  assert.equal(x.dialogs.length, 0)
  assert.equal(x.navigations.length, 0)
  assert.match(x.notifications[0], /网络已断开/)
})

test('restricted storage fails safely without a reload loop', async () => {
  const x = setup({ answer: true, brokenStorage: true })
  x.router.error(error(), { fullPath: '/source-download' })
  await flush()
  assert.equal(x.navigations.length, 0)
  assert.match(x.notifications[0], /手动刷新/)
})

test('recovery never follows an external destination and disposal removes hooks', async () => {
  const x = setup({ answer: true })
  x.router.error(error(), { fullPath: '//evil.test/steal' })
  await flush()
  assert.deepEqual(x.navigations, ['/playlist-import?filter=pending#tracks'])
  x.dispose()
  assert.equal(x.router.error, null)
  assert.equal(x.router.after, null)
  assert.equal(x.listeners.size, 0)
})

test('known browser and CSS chunk error messages are recognized', () => {
  const x = setup()
  for (const message of ['error loading dynamically imported module: /assets/page.js', 'Importing a module script failed.', 'Loading chunk 12 failed.', 'Loading CSS chunk page failed.', 'Unable to preload CSS for /assets/page.css']) {
    assert.equal(x.isChunkLoadError(new Error(message)), true, message)
  }
})
