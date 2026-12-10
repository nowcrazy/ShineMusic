/** Authenticated avatar downloads, refresh, replacement races, and resource cleanup. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import { computed, reactive, ref, watch } from 'vue'
import { apiContracts, errorEnvelope } from './api-contract-fixtures.mjs'

const deferred = () => {
  let resolve
  const promise = new Promise(yes => { resolve = yes })
  return { promise, resolve }
}
const image = (name, status = 200) => ({ status, ok: status === 200, blob: async () => ({ name }), text: async () => JSON.stringify(errorEnvelope('image_failed')) })

function harness(platform = 'H5') {
  const state = reactive({ user: { id: 'A', avatarUrl: '/api/v1/me/avatar?v=1' }, authenticated: true })
  const currentUser = computed(() => state.user)
  const isAuthenticated = computed(() => state.authenticated)
  let revision = 1
  let token = 'access-old'
  let refreshes = 0
  let respond = async () => image('first')
  const requests = []
  const released = []
  const listeners = new Set()
  const activeRequests = new Set()
  class ContextChangedError extends Error {}
  class ApiError extends Error {
    constructor(status, code, message) { super(message); this.status = status; this.code = code }
  }
  const contextIsCurrent = context => context.revision === revision
  const assertCurrent = context => { if (!contextIsCurrent(context)) throw new ContextChangedError() }
  const http = {
    captureApiContext: () => ({ revision, userId: state.user?.id, origin: 'https://avatar.test' }),
    resolveUrl: value => new URL(value, 'https://avatar.test').href,
    assertApiRequestOrigin: (context, url) => {
      assertCurrent(context)
      assert.equal(new URL(url).origin, context.origin)
    },
    assertApiContextCurrent: assertCurrent,
    isApiContextCurrent: contextIsCurrent,
    ApiContextChangedError: ContextChangedError,
    ApiError,
    invalidApiResponse: status => new ApiError(status, 'invalid_response', 'services.invalidResponse'),
    apiErrorFromResponse(status, raw) {
      try {
        const detail = apiContracts.parseApiErrorResponse(raw, apiContracts.ApiErrorDetailContract)
        return new ApiError(status, detail.code, detail.message)
      } catch { return new ApiError(status, 'invalid_response', 'services.invalidResponse') }
    },
    trackApiRequest: (context, abort) => {
      assertCurrent(context)
      activeRequests.add(abort)
      return () => activeRequests.delete(abort)
    },
    subscribeApiContextChange: callback => listeners.add(callback),
    refreshAccessToken: async () => { refreshes++; token = 'access-new'; return true },
  }
  const modules = {
    '@/locale': { t: key => key },
    vue: { computed, ref, watch },
    './session-state': { currentUser, isAuthenticated },
    './tokens': { getAccessToken: () => token },
    './client-info': { clientInfoHeaders: () => ({ 'X-Client-Platform': 'test' }) },
    './http': http,
  }
  function preprocess(source) {
    const included = []
    let enabled = true
    const conditions = []
    for (const line of source.split('\n')) {
      const match = line.match(/\/\/\s*#(ifdef|ifndef|endif)(?:\s+(\S+))?/)
      if (match?.[1] === 'endif') { enabled = conditions.pop(); continue }
      if (match) {
        conditions.push(enabled)
        enabled = enabled && (match[1] === 'ifdef' ? match[2] === platform : match[2] !== platform)
        continue
      }
      if (enabled) included.push(line)
    }
    return included.join('\n')
  }
  let blobId = 0
  const context = vm.createContext({
    AbortController, Headers, setTimeout, clearTimeout, console,
    URL: { createObjectURL: blob => `blob:${blob.name}-${++blobId}`, revokeObjectURL: url => released.push(url) },
    fetch: async (url, options) => {
      // Present browser and native headers in the same shape to the responders.
      const headers = Object.fromEntries(new Headers(options.headers))
      headers.Authorization = new Headers(options.headers).get('Authorization')
      const request = { url, ...options, headers }
      requests.push(request)
      return respond(request)
    },
    uni: {
      downloadFile: options => {
        const request = { url: options.url, headers: options.header, aborted: false }
        requests.push(request)
        Promise.resolve().then(() => respond(request)).then(result => {
          options.success({ statusCode: result.status, tempFilePath: result.path ?? `/tmp/${result.status}.jpg` })
        }, error => options.fail(error))
        return { abort: () => { request.aborted = true } }
      },
    },
    plus: { io: { resolveLocalFileSystemURL: (path, success) => success({ remove: success => { released.push(path); success() } }) } },
  })
  function load(name) {
    if (Object.hasOwn(modules, name)) return modules[name]
    assert.ok(['./avatar', './file-requests'].includes(name), `Unexpected dependency ${name}`)
    const loaded = { exports: {} }
    modules[name] = loaded.exports
    const source = fs.readFileSync(new URL(`../src/services/${name.slice(2)}.ts`, import.meta.url), 'utf8')
    const compiled = ts.transpileModule(preprocess(source), {
      compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
    })
    vm.runInContext(`(function(require,module,exports){${compiled.outputText}\n})`, context)(load, loaded, loaded.exports)
    return loaded.exports
  }
  const api = load('./avatar')
  return {
    state, api, requests, released,
    setRespond: value => { respond = value },
    get refreshes() { return refreshes },
    reset() {
      revision++
      for (const abort of [...activeRequests]) abort()
      for (const callback of listeners) callback()
      state.authenticated = false
      state.user = null
    },
  }
}

test('H5 downloads the private avatar with Bearer auth and retries an expired token once', async () => {
  const h = harness()
  await h.api.loadCurrentAvatar()
  assert.match(h.api.currentAvatarSource.value, /^blob:first-/)
  assert.equal(h.requests[0].headers.Authorization, 'Bearer access-old')
  h.setRespond(async request => request.headers.Authorization === 'Bearer access-old' ? image('', 401) : image('updated'))
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  await h.api.loadCurrentAvatar()
  assert.equal(h.refreshes, 1)
  assert.match(h.api.currentAvatarSource.value, /^blob:updated-/)
  assert.equal(h.requests.at(-1).headers.Authorization, 'Bearer access-new')
  assert.equal(h.requests.some(request => request.url.includes('access-')), false)
  assert.equal(h.released.length, 1)
  h.reset()
})

test('avatar replacements retain the old image and ignore an earlier version arriving late', async () => {
  const h = harness()
  await h.api.loadCurrentAvatar()
  const original = h.api.currentAvatarSource.value
  const earlier = deferred()
  const latest = deferred()
  h.setRespond(request => request.url.endsWith('v=2') ? earlier.promise : latest.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const oldLoading = h.api.loadCurrentAvatar()
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=3'
  const newLoading = h.api.loadCurrentAvatar()
  assert.equal(h.api.currentAvatarSource.value, original)
  latest.resolve(image('latest'))
  await newLoading
  const updated = h.api.currentAvatarSource.value
  assert.match(updated, /^blob:latest-/)
  earlier.resolve(image('stale'))
  await oldLoading
  assert.equal(h.api.currentAvatarSource.value, updated)
  assert.equal(h.released.includes(original), true)
  assert.equal(h.released.some(url => url.startsWith('blob:stale-')), true)
  h.reset()
  assert.equal(h.api.currentAvatarSource.value, '')
  assert.equal(h.released.includes(updated), true)
})

test('a failed replacement preserves the current image and deleting it clears the resource', async () => {
  const h = harness()
  await h.api.loadCurrentAvatar()
  const original = h.api.currentAvatarSource.value
  h.setRespond(async () => image('', 503))
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  await h.api.loadCurrentAvatar()
  assert.equal(h.api.currentAvatarSource.value, original)
  h.state.user.avatarUrl = null
  await h.api.loadCurrentAvatar()
  assert.equal(h.api.currentAvatarSource.value, '')
  assert.equal(h.released.includes(original), true)
  h.reset()
})

test('a late download cannot restore an avatar after logout or switching servers', async () => {
  const h = harness()
  await h.api.loadCurrentAvatar()
  const downloading = deferred()
  h.setRespond(() => downloading.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const loading = h.api.loadCurrentAvatar()
  h.reset()
  downloading.resolve(image('stale'))
  await loading
  assert.equal(h.api.currentAvatarSource.value, '')
  assert.equal(h.released.length, 1)
})

test('App downloads with auth, refreshes 401, and removes temporary files on deletion', async () => {
  const h = harness('APP-PLUS')
  await h.api.loadCurrentAvatar()
  const original = h.api.currentAvatarSource.value
  h.setRespond(async request => request.headers.Authorization === 'Bearer access-old'
    ? { status: 401, path: '/tmp/unauthorized.jpg' }
    : { status: 200, path: '/tmp/updated.jpg' })
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  await h.api.loadCurrentAvatar()
  assert.equal(h.api.currentAvatarSource.value, '/tmp/updated.jpg')
  assert.equal(h.refreshes, 1)
  assert.equal(h.released.includes('/tmp/unauthorized.jpg'), true)
  assert.equal(h.released.includes(original), true)
  h.state.user.avatarUrl = null
  await h.api.loadCurrentAvatar()
  assert.equal(h.released.includes('/tmp/updated.jpg'), true)
  h.reset()
})

test('App cleans up a file delivered after an aborted download', async () => {
  const h = harness('APP-PLUS')
  await h.api.loadCurrentAvatar()
  const downloading = deferred()
  h.setRespond(() => downloading.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const loading = h.api.loadCurrentAvatar()
  await Promise.resolve()
  h.reset()
  downloading.resolve({ status: 200, path: '/tmp/stale.jpg' })
  await loading
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(h.api.currentAvatarSource.value, '')
  assert.equal(h.released.includes('/tmp/stale.jpg'), true)
})

test('App cleans up a completed file if the account changes before the await resumes', async () => {
  const h = harness('APP-PLUS')
  await h.api.loadCurrentAvatar()
  h.setRespond(async () => ({
    get status() { queueMicrotask(() => h.reset()); return 200 },
    path: '/tmp/just-finished.jpg',
  }))
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  await h.api.loadCurrentAvatar()
  assert.equal(h.api.currentAvatarSource.value, '')
  assert.equal(h.released.includes('/tmp/just-finished.jpg'), true)
})
