/** Exercise real App file transports in both H5 and native conditional branches. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import ts from 'typescript'
import { apiContracts, successEnvelope, errorEnvelope } from './api-contract-fixtures.mjs'

const okContract = apiContracts.contract.object({ ok: { contract: apiContracts.contract.boolean } })
const batchContract = apiContracts.contract.object({ id: { contract: apiContracts.contract.string } })
const json = data => JSON.stringify(successEnvelope(data))
const unauthorized = () => JSON.stringify(errorEnvelope('authentication_required'))

const source = fileURLToPath(new URL('../src/services/', import.meta.url))
const observe = promise => promise.then(value => ({ value }), error => ({ error }))
const deferred = () => { let resolve; const promise = new Promise(done => { resolve = done }); return { promise, resolve } }
async function until(check) {
  for (let i = 0; i < 100; i++) { if (check()) return; await new Promise(setImmediate) }
  throw new Error('Expected request did not start')
}

function harness({ browser = false } = {}) {
  const modules = new Map(), calls = [], discarded = [], timers = new Map()
  const created = [], revoked = []
  class BrowserURL extends URL {
    static createObjectURL(blob) { created.push(blob); return `blob:test-${created.length}` }
    static revokeObjectURL(url) { revoked.push(url) }
  }
  const token = { access: 'A' }
  let response = () => ({ statusCode: 200, data: json({ ok: true }) })
  let fetchResponse = async () => new Response(json({ ok: true }))
  let timerId = 0
  const uni = {
    getStorageSync: () => '',
    setStorageSync: () => {}, removeStorageSync: () => {},
  }
  for (const kind of ['uploadFile', 'downloadFile']) uni[kind] = options => {
    const request = { kind, options, aborted: false }
    calls.push(request)
    queueMicrotask(() => {
      const result = response(request)
      if (result !== undefined) options.success(result)
    })
    return { abort() { request.aborted = true; options.fail({ errMsg: 'abort' }) } }
  }
  const context = vm.createContext({
    console, URL: BrowserURL, Headers, Blob, FormData, Response, AbortController,
    document: browser ? {} : undefined,
    location: { origin: 'https://app.test' }, __SM_API_BASE__: 'https://app.test', uni,
    plus: { io: { resolveLocalFileSystemURL(file, done) { discarded.push(file); done({ remove(success) { success() } }) } } },
    setTimeout(fn) { const id = ++timerId; timers.set(id, fn); return id },
    clearTimeout(id) { timers.delete(id) },
    fetch: async (url, options) => {
      const request = { kind: 'fetch', url, options }
      calls.push(request)
      return fetchResponse(request)
    },
  })
  function preprocess(text) {
    const enabled = [true]
    return text.split('\n').filter(line => {
      const start = line.match(/^\s*\/\/ #(ifdef|ifndef) (H5|APP-PLUS)/)
      if (start) {
        const matches = start[2] === 'H5' ? browser : !browser
        enabled.push(enabled.at(-1) && (start[1] === 'ifdef' ? matches : !matches))
        return false
      }
      if (/^\s*\/\/ #endif/.test(line)) { enabled.pop(); return false }
      return enabled.at(-1)
    }).join('\n')
  }
  function load(name) {
    if (modules.has(name)) return modules.get(name).exports
    const module = { exports: {} }
    modules.set(name, module)
    const compiled = ts.transpileModule(preprocess(fs.readFileSync(path.join(source, `${name}.ts`), 'utf8')).replaceAll('import.meta.env', '({})'), {
      compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
    }).outputText
    const require = dependency => {
      if (dependency === '@/locale') return { t: key => key }
      if (dependency === '@/types/api.validation.generated') return apiContracts
      if (dependency === 'vue') return { ref: value => ({ value }), computed: get => ({ get value() { return get() } }), watch: () => {} }
      if (dependency === './session-state') return { currentUser: { value: { id: 'user-A', avatarUrl: '/api/v1/me/avatar' } }, isAuthenticated: { value: true } }
      if (dependency === './theme') return { MAX_MASK_OPACITY: 1, currentTheme: { value: 'default' } }
      if (dependency === './tokens') return { getAccessToken: () => token.access, getRefreshToken: () => 'refresh', clearTokens: () => { token.access = '' } }
      if (dependency === './client-info') return { clientInfoHeaders: () => ({ 'X-Client': 'app' }) }
      if (dependency === './client-public-ip') return { detectPublicIpv4: async () => {} }
      if (dependency === './client-local-ip') return { detectLocalIpv4: async () => {} }
      if (dependency === './client-direct-ip') return { detectDirectIp: async () => {} }
      if (dependency.startsWith('./')) return load(dependency.slice(2))
      throw new Error(`Unexpected import: ${dependency}`)
    }
    vm.runInContext(`(function(require,module,exports){${compiled}\n})`, context)(require, module, module.exports)
    return module.exports
  }
  const http = load('http')
  http.setApiUserId('user-A')
  http.setAuthRequestGuard(() => true)
  return {
    api: load('file-requests'), http, calls, discarded, token, timers, load, created, revoked,
    respond(fn) { response = fn },
    fetchRespond(fn) { fetchResponse = fn },
  }
}

test('native multipart retries 401 once with fresh headers, preserving files and fields', async () => {
  const h = harness()
  let refreshed = 0
  h.http.setRefreshHandler(async () => { refreshed++; h.token.access = 'B'; return true })
  h.respond(() => h.calls.length === 1 ? { statusCode: 401, data: unauthorized() } : { statusCode: 200, data: json({ id: 'batch' }) })
  const result = await h.api.uploadApiFile('/api/v1/files', batchContract, { name: 'files', files: [{ name: 'song.flac', uri: '/local/audio' }], formData: { review: 'false' } })
  assert.equal(result.id, 'batch')
  assert.equal(refreshed, 1)
  assert.deepEqual(h.calls.map(call => call.options.header.Authorization), ['Bearer A', 'Bearer B'])
  assert.equal(h.calls[1].options.files[0].uri, '/local/audio')
  assert.equal(h.calls[1].options.formData.review, 'false')
  h.http.invalidateApiSession()
  assert.ok(h.calls.every(call => !call.aborted), 'settled tasks must unregister cancellation')
})

test('replayed native 401 stops after one refresh', async () => {
  const h = harness()
  let refreshed = 0
  h.http.setRefreshHandler(async () => { refreshed++; return true })
  h.respond(() => ({ statusCode: 401, data: unauthorized() }))
  await assert.rejects(h.api.uploadApiFile('/api/v1/files', okContract, { name: 'file', filePath: '/local' }), error => error.status === 401)
  assert.equal(h.calls.length, 2)
  assert.equal(refreshed, 1)
})

test('account changes while native refresh is pending prevent replay with the new account', async () => {
  const h = harness(), refresh = deferred()
  h.http.setRefreshHandler(() => refresh.promise)
  h.respond(() => ({ statusCode: 401, data: unauthorized() }))
  const pending = observe(h.api.uploadApiFile('/api/v1/files', okContract, { name: 'file' }))
  await until(() => h.calls.length === 1)
  h.http.setApiUserId('user-B')
  h.token.access = 'B'
  refresh.resolve(true)
  assert.equal((await pending).error.code, 'api_context_changed')
  assert.equal(h.calls.length, 1)
})

test('native upload cancellation settles immediately and ignores a late success', async () => {
  const h = harness()
  h.respond(() => undefined)
  const pending = observe(h.api.uploadApiFile('/api/v1/files', okContract, { name: 'file' }))
  h.http.invalidateApiSession()
  assert.equal((await pending).error.code, 'api_context_changed')
  assert.equal(h.calls[0].aborted, true)
  h.calls[0].options.success({ statusCode: 200, data: json({ ok: true }) })
})

test('native downloads delete both expired-401 and failed-result temporary files', async () => {
  const h = harness()
  h.http.setRefreshHandler(async () => true)
  h.respond(() => ({ statusCode: h.calls.length === 1 ? 401 : 500, tempFilePath: `/tmp/${h.calls.length}` }))
  await assert.rejects(h.api.downloadApiFile('/api/v1/private'), error => error.status === 500)
  assert.deepEqual(h.discarded, ['/tmp/1', '/tmp/2'])
})

test('native cancelled downloads clean a late file and never return its path', async () => {
  const h = harness()
  h.respond(() => undefined)
  const pending = observe(h.api.downloadApiFile('/api/v1/private'))
  h.http.invalidateApiSession()
  assert.equal((await pending).error.code, 'api_context_changed')
  h.calls[0].options.success({ statusCode: 200, tempFilePath: '/tmp/late' })
  assert.deepEqual(h.discarded, ['/tmp/late'])
})

test('download completing just before a context change cleans its returned file', async () => {
  const h = harness()
  h.respond(request => {
    request.options.success({ statusCode: 200, tempFilePath: '/tmp/completed' })
    h.http.invalidateApiSession()
  })
  await assert.rejects(h.api.downloadApiFile('/api/v1/private'), error => error.code === 'api_context_changed')
  assert.deepEqual(h.discarded, ['/tmp/completed'])
})

test('malformed success uploads and structured 413 errors retain useful diagnostics', async () => {
  const h = harness()
  h.respond(() => ({ statusCode: 200, data: 'not json' }))
  await assert.rejects(h.api.uploadApiFile('/api/v1/files', okContract, { name: 'file' }), error => error.code === 'invalid_response' && error.message === 'services.invalidResponse')
  h.respond(() => ({ statusCode: 413, data: JSON.stringify(errorEnvelope('upload_too_large', 'Too large', 'trace')) }))
  await assert.rejects(h.api.uploadApiFile('/api/v1/files', okContract, { name: 'file' }), error => error.status === 413 && error.code === 'upload_too_large' && error.traceId === 'trace')
  h.http.invalidateApiSession()
  assert.ok(h.calls.every(call => !call.aborted))
})

test('user-library retains response-shape validation after transport extraction', async () => {
  const h = harness(), library = h.load('user-library')
  h.respond(() => ({ statusCode: 200, data: '{}' }))
  await assert.rejects(library.uploadFiles([{ name: 'song', path: '/local' }]), error => error.code === 'invalid_response')
})

for (const browser of [false, true]) test(`${browser ? 'H5' : 'native'} cross-origin requests fail before credentials are sent`, async () => {
  const h = harness({ browser })
  const request = browser
    ? h.api.withApiFetch('https://other.test/private', {}, response => response.text())
    : h.api.uploadApiFile('https://other.test/files', okContract, { name: 'file' })
  await assert.rejects(request, error => error.code === 'untrusted_origin')
  assert.equal(h.calls.length, 0)
})

test('H5 multipart retries a replayable form with refreshed credentials and no manual boundary', async () => {
  const h = harness({ browser: true }), form = new FormData()
  form.append('audio', new Blob(['audio']), 'song.flac')
  h.http.setRefreshHandler(async () => { h.token.access = 'B'; return true })
  h.fetchRespond(async () => new Response(h.calls.length === 1 ? unauthorized() : json({ ok: true }), { status: h.calls.length === 1 ? 401 : 200 }))
  assert.equal((await h.api.uploadApiForm('/api/v1/files', okContract, form)).ok, true)
  assert.deepEqual(h.calls.map(call => call.options.headers.get('Authorization')), ['Bearer A', 'Bearer B'])
  assert.ok(h.calls.every(call => call.options.body === form && !call.options.headers.has('Content-Type')))
  assert.equal(h.timers.size, 0)
})

test('H5 context invalidation during body consumption aborts and rejects stale data', async () => {
  const h = harness({ browser: true })
  h.fetchRespond(async () => ({ status: 200, ok: true, text: async () => { h.http.invalidateApiSession(); return 'old-account' } }))
  await assert.rejects(h.api.withApiFetch('/api/v1/private', {}, response => response.text()), error => error.code === 'api_context_changed')
  assert.equal(h.calls[0].options.signal.aborted, true)
  assert.equal(h.timers.size, 0)
})

test('H5 pre-aborted signal prevents network dispatch', async () => {
  const h = harness({ browser: true }), controller = new AbortController()
  controller.abort()
  await assert.rejects(h.api.withApiFetch('/api/v1/private', { signal: controller.signal }, response => response.text()), error => error.name === 'AbortError')
  assert.equal(h.calls.length, 0)
  assert.equal(h.timers.size, 0)
})

test('H5 caller cancellation during refresh prevents a retry', async () => {
  const h = harness({ browser: true }), refresh = deferred(), controller = new AbortController()
  h.http.setRefreshHandler(() => refresh.promise)
  h.fetchRespond(async () => new Response(unauthorized(), { status: 401 }))
  const pending = observe(h.api.withApiFetch('/api/v1/private', { signal: controller.signal }, response => response.text()))
  await until(() => h.calls.length === 1)
  controller.abort()
  refresh.resolve(true)
  assert.equal((await pending).error.name, 'AbortError')
  assert.equal(h.calls.length, 1)
})

test('H5 local-image read belongs to the original context and sends no auth to the source URL', async () => {
  const h = harness({ browser: true })
  h.fetchRespond(async () => ({ blob: async () => { h.http.invalidateApiSession(); return new Blob(['old image']) } }))
  await assert.rejects(h.api.uploadApiImage('/api/v1/avatar', okContract, 'blob:local', 'avatar', 'avatar.jpg'), error => error.code === 'api_context_changed')
  assert.equal(h.calls.length, 1)
  assert.equal(h.calls[0].options.headers, undefined)
  assert.equal(h.calls[0].options.signal.aborted, true)
  assert.equal(h.timers.size, 0)
})

test('native image upload keeps filesystem paths and the original multipart field', async () => {
  const h = harness()
  assert.equal((await h.api.uploadApiImage('/api/v1/avatar', okContract, '_doc/avatar.jpg', 'avatar', 'avatar.jpg')).ok, true)
  assert.equal(h.calls[0].kind, 'uploadFile')
  assert.equal(h.calls[0].options.name, 'avatar')
  assert.equal(h.calls[0].options.filePath, '_doc/avatar.jpg')
})

for (const resource of ['avatar', 'wallpaper']) test(`H5 ${resource} creates no object URL when context changes as body consumption completes`, async () => {
  const h = harness({ browser: true })
  h.fetchRespond(async () => ({ status: 200, ok: true, blob: () => ({
    then(resolve) {
      resolve(new Blob(['old image']))
      queueMicrotask(() => h.http.invalidateApiSession())
    },
  }) }))
  if (resource === 'avatar') {
    const avatar = h.load('avatar')
    await avatar.loadCurrentAvatar()
    assert.equal(avatar.currentAvatarSource.value, '')
  } else {
    assert.equal(await h.load('user-theme').fetchWallpaperObjectUrl(), null)
  }
  assert.equal(h.created.length, 0)
  assert.equal(h.timers.size, 0)
})

for (const resource of ['avatar', 'wallpaper']) test(`H5 ${resource} still exposes a valid object URL in the current context`, async () => {
  const h = harness({ browser: true })
  h.fetchRespond(async () => new Response('image', { headers: { 'Content-Type': 'image/png' } }))
  if (resource === 'avatar') {
    const avatar = h.load('avatar')
    await avatar.loadCurrentAvatar()
    assert.equal(avatar.currentAvatarSource.value, 'blob:test-1')
    h.http.invalidateApiSession()
    assert.deepEqual(h.revoked, ['blob:test-1'])
  } else {
    assert.equal(await h.load('user-theme').fetchWallpaperObjectUrl(), 'blob:test-1')
  }
  assert.equal(h.created.length, 1)
  assert.equal(h.timers.size, 0)
})

for (const browser of [false, true]) test(`${browser ? 'H5' : 'native'} uploads reject malformed envelopes and invalid nested payloads`, async () => {
  const h = harness({ browser })
  const schema = apiContracts.contract.object({ items: { contract: apiContracts.contract.array(batchContract) } })
  const send = () => browser
    ? h.api.uploadApiForm('/api/v1/files', schema, new FormData())
    : h.api.uploadApiFile('/api/v1/files', schema, { name: 'file' })
  for (const body of [
    { items: [] }, { data: { items: [] } },
    successEnvelope({ items: [{ id: 7 }] }),
    { data: { items: [] }, error: { code: 'failed' } },
  ]) {
    if (browser) h.fetchRespond(async () => new Response(JSON.stringify(body)))
    else h.respond(() => ({ statusCode: 200, data: JSON.stringify(body) }))
    await assert.rejects(send(), error => error.status === 200 && error.code === 'invalid_response')
  }
  const valid = json({ items: [{ id: 'batch' }] })
  if (browser) h.fetchRespond(async () => new Response(valid))
  else h.respond(() => ({ statusCode: 201, data: valid }))
  assert.equal((await send()).items[0].id, 'batch')
})

test('malformed 401 upload errors do not trigger refresh', async () => {
  const h = harness()
  let refreshes = 0
  h.http.setRefreshHandler(async () => { refreshes++; return true })
  h.respond(() => ({ statusCode: 401, data: '<html>secret</html>' }))
  await assert.rejects(h.api.uploadApiFile('/api/v1/files', okContract, { name: 'file' }), error =>
    error.code === 'invalid_response' && error.message === 'services.invalidResponse')
  assert.equal(refreshes, 0)
})

test('successful ranged media remains binary through the shared fetch transport', async () => {
  const h = harness({ browser: true })
  h.fetchRespond(async () => new Response(new Uint8Array([2, 4, 6]), { status: 206, headers: {
    'Content-Type': 'audio/flac', 'Content-Range': 'bytes 3-5/6',
  } }))
  const bytes = await h.api.withApiFetch('/api/v1/tracks/track/stream', { headers: { Range: 'bytes=3-5' } }, response => {
    assert.equal(response.status, 206)
    assert.equal(response.headers.get('Content-Range'), 'bytes 3-5/6')
    return response.arrayBuffer()
  })
  assert.deepEqual([...new Uint8Array(bytes)], [2, 4, 6])
  assert.equal(h.calls[0].options.headers.get('Range'), 'bytes=3-5')
})
