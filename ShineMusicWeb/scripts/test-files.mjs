/** Exercise the real Web file transport, session isolation and API credential boundary. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import test from 'node:test'
import { File } from 'node:buffer'
import ts from 'typescript'
import { fileURLToPath } from 'node:url'
import { apiContracts, idContract, okContract, successEnvelope, errorEnvelope, wireBody } from './api-test-contracts.mjs'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../src')
const json = (body = { ok: true }, status = 200) => new Response(JSON.stringify(wireBody(body, status)), {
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
    uni: { getStorageSync: () => '', setStorageSync() {}, removeStorageSync() {},
      request(options) {
        requests.push({ url: options.url, options })
        void Promise.resolve().then(async () => {
          const response = await responder(options.url, options)
          let data = await response.text()
          try { data = JSON.parse(data) } catch { /* mimic the Web uni transport */ }
          options.success({ statusCode: response.status, data })
        }).catch(error => options.fail({ errMsg: error.message }))
      },
    },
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
  return { http, load, files: load('services/files'), platform: load('platform/files'), requests,
    respond(fn) { responder = fn }, rotate() { token = 'token-B' },
    get unavailable() { return unavailable }, get unauthorized() { return unauthorized },
  }
}

test('multipart preserves all files, filenames and fields and adds credentials only to the API', async () => {
  const h = harness()
  h.platform.browserFileRegistry.set('picked-a', new File(['audio'], 'a.flac'))
  h.respond(async url => url === 'blob:lyrics' ? new Response('lyrics') : json({ id: 'batch' }))
  const result = await h.files.uploadMultipart('/api/v1/imports', idContract, [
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
  await h.files.uploadMultipart('/api/v1/upload', okContract, [{ field: 'file', source: new Blob(['data']) }])
  assert.equal(refreshes, 1)
  assert.deepEqual(h.requests.map(r => new Headers(r.options.headers).get('Authorization')), ['Bearer token-A', 'Bearer token-B'])
  assert.equal(h.requests[0].options.body, h.requests[1].options.body)
})

test('a second 401 terminates without a third send', async () => {
  const h = harness()
  let refreshes = 0
  h.http.setRefreshHandler(async () => { refreshes++; return true })
  h.respond(async () => json({}, 401))
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, []), e => e.status === 401)
  assert.equal(h.requests.length, 2)
  assert.equal(refreshes, 1)
  assert.equal(h.unauthorized, 1)
})

test('HTTP failures preserve backend code, message and trace ID', async () => {
  const h = harness()
  h.respond(async () => json({ error: { code: 'too_large', message: 'Too large', traceId: 'trace-A' } }, 413))
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, []), e =>
    e.status === 413 && e.code === 'too_large' && e.message === 'Too large' && e.traceId === 'trace-A')
})

test('malformed successful upload JSON is reported as invalid response', async () => {
  const h = harness()
  h.respond(async () => new Response('<html>proxy</html>'))
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, []), e => e.code === 'invalid_response')
})

test('logout or switching server while a local file loads prevents the upload', async () => {
  for (const change of [h => h.http.invalidateSessionRequests(), h => h.http.setApiBaseOverride('https://other.test')]) {
    const h = harness()
    h.respond(async () => { change(h); return new Response('local bytes') })
    await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, [{ field: 'file', source: 'blob:local' }]), e => e.code === 'session_changed')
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
    await assert.rejects(h.http.http.get(url, okContract), e => e.code === 'untrusted_origin')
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
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, []), e => e.code === 'network_error' && e.status === 0)
  assert.equal(h.unavailable, 1)
})

test('cancelling local file resolution prevents the upload without suspending the session', async () => {
  const h = harness()
  const controller = new AbortController()
  h.respond(async (url, options) => {
    controller.abort()
    throw options.signal.reason
  })
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, [
    { field: 'file', source: 'blob:local' },
  ], {}, h.http.captureSessionRevision(), controller.signal), e => e.name === 'AbortError')
  assert.equal(h.requests.length, 1)
  assert.equal(h.requests[0].options.headers, undefined)
  assert.equal(h.unavailable, 0)
})

const rawJson = (body, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const validTrack = () => ({ id: 'track-A', title: 'Song', artists: [{ id: 'artist-A', name: 'Artist' }], genres: ['Pop'] })

test('JSON transport unwraps before returning and retains 201/202 payloads', async () => {
  const h = harness()
  for (const status of [200, 201, 202]) {
    h.respond(async () => json({ ok: true }, status))
    assert.equal((await h.http.http.get('/api/v1/test', okContract)).ok, true)
    assert.equal((await h.files.uploadMultipart('/api/v1/upload', okContract, [])).ok, true)
  }
})

test('JSON and multipart reject malformed success envelopes and payloads without exposing data', async () => {
  const bodies = [
    { ok: true }, {}, null, [], { data: { ok: true } }, { error: null },
    { data: { ok: true }, error: {} }, { data: { ok: true }, error: false },
    successEnvelope({ ok: 'private-secret' }), successEnvelope({}), successEnvelope(null),
  ]
  for (const body of bodies) {
    const h = harness()
    h.respond(async () => rawJson(body))
    for (const call of [() => h.http.http.get('/api/v1/test', okContract), () => h.files.uploadMultipart('/api/v1/upload', okContract, [])]) {
      await assert.rejects(call(), error => error instanceof h.http.ApiError && error.status === 200 && error.code === 'invalid_response'
        && !/private-secret|\$\.data|expected/.test(error.message))
    }
  }
})

test('generated endpoint contracts validate nested artists and required fields through the transport', async () => {
  const h = harness()
  h.respond(async () => json(validTrack()))
  assert.equal((await h.http.http.get('/api/v1/tracks/track-A', apiContracts.ApiTrackContract)).artists[0].name, 'Artist')
  for (const track of [{ ...validTrack(), artists: [{ id: 'artist-A' }] }, { ...validTrack(), genres: [12] }, { title: 'Song' }]) {
    h.respond(async () => json(track))
    await assert.rejects(h.http.http.get('/api/v1/tracks/track-A', apiContracts.ApiTrackContract), error => error.code === 'invalid_response')
  }
})

test('valid backend errors retain status and trace while malformed error envelopes fail closed', async () => {
  const h = harness()
  h.respond(async () => rawJson(errorEnvelope('denied', 'Access denied', 'trace-403'), 403))
  await assert.rejects(h.http.http.get('/api/v1/test', okContract), error => error.status === 403
    && error.code === 'denied' && error.message === 'Access denied' && error.traceId === 'trace-403')
  for (const body of [
    { error: { code: 'denied', message: 'secret', traceId: 'trace' } },
    { data: {}, error: { code: 'denied', message: 'secret', traceId: 'trace' } },
    { data: null, error: null }, { data: null, error: { code: 4, message: 'secret', traceId: 'trace' } },
    { data: null, error: { code: 'denied', message: {}, traceId: 'trace' } },
    { data: null, error: { code: 'denied', message: 'secret', traceId: 4 } },
  ]) {
    h.respond(async () => rawJson(body, 403))
    await assert.rejects(h.http.http.get('/api/v1/test', okContract), error => error.status === 403 && error.code === 'invalid_response' && !error.message.includes('secret'))
    await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, []), error => error.status === 403 && error.code === 'invalid_response')
  }
})

test('204 is accepted only by an endpoint with an empty response contract', async () => {
  const h = harness()
  h.respond(async () => new Response(null, { status: 204 }))
  assert.equal(await h.http.http.delete('/api/v1/test', apiContracts.contract.empty), undefined)
  assert.equal(await h.files.uploadMultipart('/api/v1/upload', apiContracts.contract.empty, []), undefined)
  await assert.rejects(h.http.http.get('/api/v1/test', okContract), error => error.code === 'invalid_response')
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', okContract, []), error => error.code === 'invalid_response')
  assert.throws(() => h.http.parseResponse(204, { ok: true }, apiContracts.contract.empty), error => error.code === 'invalid_response')
  h.respond(async () => json(null))
  await assert.rejects(h.http.http.delete('/api/v1/test', apiContracts.contract.empty), error => error.code === 'invalid_response')
  await assert.rejects(h.files.uploadMultipart('/api/v1/upload', apiContracts.contract.empty, []), error => error.code === 'invalid_response')
})

test('file and Range responses keep binary bytes without JSON unwrapping', async () => {
  const h = harness()
  const bytes = new Uint8Array([0, 255, 127])
  for (const status of [200, 206]) {
    h.respond(async () => new Response(bytes, { status, headers: { 'Content-Type': 'audio/mpeg', 'Content-Range': 'bytes 0-2/3' } }))
    const blob = await h.http.downloadBlob('/api/v1/stream')
    assert.deepEqual([...new Uint8Array(await blob.arrayBuffer())], [...bytes])
    assert.equal(blob.type, 'audio/mpeg')
  }
})

test('void business services validate the JSON fields actually returned by their endpoints', async () => {
  const h = harness()
  const users = h.load('services/admin-users')
  h.respond(async () => json({ id: 'user-A', role: 'admin', tempAdminUntilUtc: null }))
  assert.equal(await users.setUserRole('user-A', 'admin'), undefined)
  h.respond(async () => json({ id: 'user-A' }))
  await assert.rejects(users.setUserRole('user-A', 'admin'), error => error.code === 'invalid_response')
  const queue = h.load('services/admin-mq')
  h.respond(async () => json({ outboxId: 'outbox-A', status: 'pending' }, 202))
  assert.equal(await queue.replayMessageDeadLetter('dead-A'), undefined)
  h.respond(async () => json({ status: 'pending' }, 202))
  await assert.rejects(queue.replayMessageDeadLetter('dead-A'), error => error.code === 'invalid_response')
})

test('inherited envelope fields cannot pass the response boundary', () => {
  const h = harness()
  assert.throws(() => h.http.parseResponse(200, Object.create(successEnvelope({ ok: true })), okContract), error => error.code === 'invalid_response')
})

test('health JSON uses the generated schema and rejects a missing status', async () => {
  const h = harness()
  h.respond(async () => json({ status: 'ok' }))
  assert.equal((await h.http.http.get('/health', apiContracts.ApiHealthStatusContract, false)).status, 'ok')
  h.respond(async () => json({}))
  await assert.rejects(h.http.http.get('/health', apiContracts.ApiHealthStatusContract, false), error => error.code === 'invalid_response')
})
