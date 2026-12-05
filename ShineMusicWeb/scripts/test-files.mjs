/** Exercise the real Web file transport, session isolation and API credential boundary. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { File } from 'node:buffer'
import ts from 'typescript'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../src')
const json = (body = { ok: true }, status = 200) => new Response(JSON.stringify(body), {
  status, headers: { 'Content-Type': 'application/json' },
})
function harness() {
  const modules = new Map()
  const requests = []
  let responder = async () => json()
  let token = 'token-A'
  let unavailable = 0
  let unauthorized = 0
  const context = vm.createContext({
    console, URL, Headers, Response, Blob, File, FormData, AbortController,
    location: { origin: 'https://music.test' }, __SM_API_BASE__: '',
    uni: { getStorageSync: () => '', setStorageSync() {}, removeStorageSync() {} },
    fetch: async (url, options = {}) => {
      requests.push({ url, options })
      return responder(url, options)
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
      if (name === './tokens') return { getAccessToken: () => token, getRefreshToken: () => 'refresh-A' }
      if (name === './client-info') return { clientInfoHeaders: () => ({ 'X-Client-Platform': 'web' }) }
      if (name === './client-public-ip') return { detectPublicIpv4: async () => null }
      if (name === './client-local-ip') return { detectLocalIpv4: async () => null }
      if (name === './client-direct-ip') return { detectDirectIp: async () => null }
      if (name.startsWith('@/')) return load(name.slice(2))
      if (name.startsWith('.')) return load(path.relative(root, path.resolve(path.dirname(file), name)))
      throw new Error(`Unexpected dependency ${name}`)
    }
    vm.runInContext(`(function(require,module,exports){${code}\n})`, context, { filename: file })(require, module, module.exports)
    return module.exports
  }
  const http = load('services/http')
  http.setSessionRequestGuard(() => true, () => unauthorized++, () => unavailable++)
  return { http, files: load('services/files'), platform: load('platform/files'), requests,
    respond(fn) { responder = fn }, rotate() { token = 'token-B' },
    get unavailable() { return unavailable }, get unauthorized() { return unauthorized },
  }
}

test('multipart preserves all files, filenames and fields and adds credentials only to the API', async () => {
  const h = harness()
  h.platform.browserFileRegistry.set('picked-a', new File(['audio'], 'a.flac'))
  h.respond(async url => url === 'blob:lyrics' ? new Response('lyrics') : json({ id: 'batch' }))
  const result = await h.files.uploadMultipart('/api/v1/imports', [
    { field: 'files', source: 'picked-a' },
    { field: 'files', source: 'blob:lyrics', filename: 'a.lrc' },
  ], { songRequestId: 'request-A' })
  assert.equal(result.id, 'batch')
  assert.equal(h.requests.length, 2)
  assert.equal(h.requests[0].options.headers, undefined)
  const request = h.requests[1]
  assert.equal(new Headers(request.options.headers).get('Authorization'), 'Bearer token-A')
  assert.equal(new Headers(request.options.headers).get('Content-Type'), null)
  assert.equal(request.options.body.get('songRequestId'), 'request-A')
  assert.deepEqual(request.options.body.getAll('files').map(file => file.name), ['a.flac', 'a.lrc'])
})

test('one 401 refresh replays multipart once with the rotated token', async () => {
  const h = harness()
  let refreshes = 0
  h.http.setRefreshHandler(async () => { refreshes++; h.rotate(); return true })
  h.respond(async () => h.requests.length === 1 ? json({}, 401) : json())
  await h.files.uploadMultipart('/api/v1/upload', [{ field: 'file', source: new Blob(['data']) }])
  assert.equal(refreshes, 1)
  assert.deepEqual(h.requests.map(r => new Headers(r.options.headers).get('Authorization')), ['Bearer token-A', 'Bearer token-B'])
  assert.equal(h.requests[0].options.body, h.requests[1].options.body)
})

test('a second 401 terminates without a third send', async () => {
  const h = harness()
  let refreshes = 0
  h.http.setRefreshHandler(async () => { refreshes++; return true })
  h.respond(async () => json({}, 401))
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', []), e => e.status === 401)
  assert.equal(h.requests.length, 2)
  assert.equal(refreshes, 1)
  assert.equal(h.unauthorized, 1)
})

test('HTTP failures preserve backend code, message and trace ID', async () => {
  const h = harness()
  h.respond(async () => json({ error: { code: 'too_large', message: 'Too large', traceId: 'trace-A' } }, 413))
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', []), e =>
    e.status === 413 && e.code === 'too_large' && e.message === 'Too large' && e.traceId === 'trace-A')
})

test('malformed successful upload JSON is reported as invalid response', async () => {
  const h = harness()
  h.respond(async () => new Response('<html>proxy</html>'))
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', []), e => e.code === 'invalid_response')
})

test('logout or switching server while a local file loads prevents the upload', async () => {
  for (const change of [h => h.http.invalidateSessionRequests(), h => h.http.setApiBaseOverride('https://other.test')]) {
    const h = harness()
    h.respond(async () => { change(h); return new Response('local bytes') })
    await assert.rejects(h.files.uploadMultipart('/api/v1/upload', [{ field: 'file', source: 'blob:local' }]), e => e.code === 'session_changed')
    assert.equal(h.requests.length, 1)
    assert.equal(h.requests[0].options.headers, undefined)
  }
})

test('server change during binary consumption rejects the old result', async () => {
  const h = harness()
  h.respond(async () => {
    const response = new Response('image')
    response.blob = async () => { h.http.setApiBaseOverride('https://other.test'); return new Blob(['image']) }
    return response
  })
  await assert.rejects(h.http.downloadBlob('/api/v1/image'), e => e.code === 'session_changed')
})

test('an obsolete absolute target and external API targets never receive a token', async () => {
  const h = harness()
  for (const url of ['https://evil.test/file', '//evil.test/file']) {
    await assert.rejects(h.http.fetchWithSession(url), e => e.code === 'untrusted_origin')
    await assert.rejects(h.http.http.get(url), e => e.code === 'untrusted_origin')
  }
  h.http.setApiBaseOverride('https://other.test')
  await assert.rejects(h.http.fetchWithSession('https://music.test/file'), e => e.code === 'untrusted_origin')
  assert.equal(h.requests.length, 0)
})

test('local file resolver rejects remote HTTP sources without requesting them', async () => {
  const h = harness()
  await assert.rejects(h.platform.resolveBrowserFile('https://evil.test/file'))
  assert.equal(h.requests.length, 0)
})

test('caller cancellation does not mark the session unavailable', async () => {
  const h = harness()
  const controller = new AbortController()
  controller.abort()
  await assert.rejects(h.http.fetchWithSession('/api/v1/file', { signal: controller.signal }), e => e.name === 'AbortError')
  assert.equal(h.requests.length, 0)
  assert.equal(h.unavailable, 0)
})

test('network failures are normalized and suspend the session once', async () => {
  const h = harness()
  h.respond(async () => { throw new TypeError('offline') })
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', []), e => e.code === 'network_error' && e.status === 0)
  assert.equal(h.unavailable, 1)
})

test('cancelling local file resolution prevents the upload without suspending the session', async () => {
  const h = harness()
  const controller = new AbortController()
  h.respond(async (url, options) => {
    controller.abort()
    throw options.signal.reason
  })
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', [
    { field: 'file', source: 'blob:local' },
  ], {}, h.http.captureSessionRevision(), controller.signal), e => e.name === 'AbortError')
  assert.equal(h.requests.length, 1)
  assert.equal(h.requests[0].options.headers, undefined)
  assert.equal(h.unavailable, 0)
})
