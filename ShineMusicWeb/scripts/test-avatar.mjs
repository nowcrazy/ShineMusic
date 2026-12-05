/** Private avatar rendering, replacement races and Blob URL lifecycle. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import { createRequire } from 'node:module'
import ts from 'typescript'

const require = createRequire(import.meta.url)
const vue = require('vue')
const deferred = () => {
  let resolve
  const promise = new Promise(yes => { resolve = yes })
  return { promise, resolve }
}
const image = (name, status = 200) => new Response(name, {
  status,
  headers: { 'Content-Type': 'image/png' },
})
const flush = async () => {
  for (let i = 0; i < 3; i++) await new Promise(resolve => setImmediate(resolve))
}

function harness({ respond = async () => image('initial') } = {}) {
  let revision = 1
  let responder = respond
  const state = vue.reactive({ user: { id: 'A', avatarUrl: '/api/v1/me/avatar?v=1' }, authenticated: true })
  const sessionGeneration = vue.ref(revision)
  const requests = []
  const created = []
  const revoked = []
  class BrowserURL extends URL {
    static createObjectURL(blob) {
      const url = `blob:avatar-${created.length + 1}`
      created.push({ url, blob })
      return url
    }
    static revokeObjectURL(url) { revoked.push(url) }
  }
  const http = {
    captureSessionRevision: () => revision,
    isSessionRevisionCurrent: expected => expected === revision,
    resolveUrl: value => new URL(value, 'https://music.test').href,
    fetchWithSession: (url, options, expected) => {
      requests.push({ url, options, revision: expected })
      return responder(url, options, expected)
    },
  }
  const dependencies = {
    vue,
    './session': {
      currentUser: vue.computed(() => state.user),
      isAuthenticated: vue.computed(() => state.authenticated),
      sessionGeneration,
    },
    './http': http,
  }
  const module = { exports: {} }
  const source = fs.readFileSync(new URL('../src/services/avatar.ts', import.meta.url), 'utf8')
  const compiled = ts.transpileModule(source, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText
  const context = vm.createContext({
    console, URL: BrowserURL, Headers, Response, Blob, AbortController,
    window: { location: { origin: 'https://music.test' } },
    location: { origin: 'https://music.test' },
  })
  vm.runInContext(`(function(require,module,exports){${compiled}\n})`, context)(name => {
    assert.ok(name in dependencies, `Unexpected dependency ${name}`)
    return dependencies[name]
  }, module, module.exports)
  const scope = vue.effectScope()
  const api = scope.run(() => module.exports.useCurrentAvatar())
  return {
    state, api, scope, requests, created, revoked,
    respond(fn) { responder = fn },
    logout() {
      revision++
      sessionGeneration.value = revision
      state.authenticated = false
      state.user = null
    },
    switchUser(id, avatarUrl = '/api/v1/me/avatar?v=other') {
      revision++
      sessionGeneration.value = revision
      state.user = { id, avatarUrl }
    },
  }
}

test('the initial private avatar download shares pending and completed loads', async t => {
  const pending = deferred()
  const h = harness({ respond: () => pending.promise })
  t.after(() => h.scope.stop())
  const first = h.api.loadCurrentAvatar()
  const second = h.api.loadCurrentAvatar()
  await flush()
  assert.equal(h.requests.length, 1)
  assert.equal(h.requests[0].url, 'https://music.test/api/v1/me/avatar?v=1')
  assert.equal(h.requests[0].revision, 1)
  assert.doesNotMatch(h.requests[0].url, /token|Bearer/)
  pending.resolve(image('initial'))
  await Promise.all([first, second])
  assert.equal(h.api.avatarSrc.value, h.created[0].url)
  assert.equal(await h.created[0].blob.text(), 'initial')
  await h.api.loadCurrentAvatar()
  assert.equal(h.requests.length, 1)
})

test('a late replacement cannot overwrite the latest image and temporary URLs are released', async t => {
  const h = harness()
  t.after(() => h.scope.stop())
  await h.api.loadCurrentAvatar()
  const original = h.api.avatarSrc.value
  const earlier = deferred()
  const latest = deferred()
  h.respond(url => url.endsWith('v=2') ? earlier.promise : latest.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const earlierLoading = h.api.loadCurrentAvatar()
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=3'
  const latestLoading = h.api.loadCurrentAvatar()
  assert.equal(h.api.avatarSrc.value, original)
  latest.resolve(image('latest'))
  await latestLoading
  const updated = h.api.avatarSrc.value
  assert.notEqual(updated, original)
  assert.equal(await h.created.find(item => item.url === updated).blob.text(), 'latest')
  earlier.resolve(image('stale'))
  await earlierLoading
  assert.equal(h.api.avatarSrc.value, updated)
  assert.ok(h.revoked.includes(original))
  for (const item of h.created) {
    if (item.url !== updated) assert.ok(h.revoked.includes(item.url), `Leaked ${item.url}`)
  }
})

test('a failed replacement preserves the current image and the same version can be retried', async t => {
  const h = harness()
  t.after(() => h.scope.stop())
  await h.api.loadCurrentAvatar()
  const original = h.api.avatarSrc.value
  h.respond(async () => image('unavailable', 503))
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  await h.api.loadCurrentAvatar()
  assert.equal(h.api.avatarSrc.value, original)
  assert.equal(h.revoked.includes(original), false)
  h.respond(async () => image('retried'))
  await h.api.loadCurrentAvatar()
  assert.notEqual(h.api.avatarSrc.value, original)
  assert.ok(h.revoked.includes(original))
  assert.equal(await h.created.at(-1).blob.text(), 'retried')
})

test('deleting the avatar clears it immediately and ignores a pending replacement', async t => {
  const h = harness()
  t.after(() => h.scope.stop())
  await h.api.loadCurrentAvatar()
  const original = h.api.avatarSrc.value
  const pending = deferred()
  h.respond(() => pending.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const loading = h.api.loadCurrentAvatar()
  h.state.user.avatarUrl = null
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.revoked.includes(original))
  pending.resolve(image('stale'))
  await loading
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.created.every(item => h.revoked.includes(item.url)))
})

test('logout clears the avatar and a late response cannot restore it', async t => {
  const h = harness()
  t.after(() => h.scope.stop())
  await h.api.loadCurrentAvatar()
  const original = h.api.avatarSrc.value
  const pending = deferred()
  h.respond(() => pending.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const loading = h.api.loadCurrentAvatar()
  h.logout()
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.revoked.includes(original))
  pending.resolve(image('stale'))
  await loading
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.created.every(item => h.revoked.includes(item.url)))
})

test('switching accounts clears the previous image while the new account loads', async t => {
  const h = harness()
  t.after(() => h.scope.stop())
  await h.api.loadCurrentAvatar()
  const original = h.api.avatarSrc.value
  const earlier = deferred()
  const latest = deferred()
  h.respond(url => url.endsWith('v=other') ? latest.promise : earlier.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const earlierLoading = h.api.loadCurrentAvatar()
  h.switchUser('B')
  const latestLoading = h.api.loadCurrentAvatar()
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.revoked.includes(original))
  latest.resolve(image('account-B'))
  await latestLoading
  const updated = h.api.avatarSrc.value
  assert.ok(updated)
  assert.equal(await h.created.find(item => item.url === updated).blob.text(), 'account-B')
  assert.equal(h.requests.find(request => request.url.endsWith('v=other')).revision, 2)
  earlier.resolve(image('account-A-stale'))
  await earlierLoading
  assert.equal(h.api.avatarSrc.value, updated)
  for (const item of h.created) {
    if (item.url !== updated) assert.ok(h.revoked.includes(item.url), `Leaked ${item.url}`)
  }
})

test('stopping the component scope releases the image and ignores pending work', async () => {
  const h = harness()
  await h.api.loadCurrentAvatar()
  const original = h.api.avatarSrc.value
  const pending = deferred()
  h.respond(() => pending.promise)
  h.state.user.avatarUrl = '/api/v1/me/avatar?v=2'
  const loading = h.api.loadCurrentAvatar()
  h.scope.stop()
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.revoked.includes(original))
  pending.resolve(image('stale'))
  await loading
  assert.equal(h.api.avatarSrc.value, '')
  assert.ok(h.created.every(item => h.revoked.includes(item.url)))
})

test('a successful non-image response is rejected and can be retried as an image', async t => {
  const h = harness({ respond: async () => new Response('{"error":"not an image"}', {
    headers: { 'Content-Type': 'application/json' },
  }) })
  t.after(() => h.scope.stop())
  await h.api.loadCurrentAvatar()
  assert.equal(h.api.avatarSrc.value, '')
  assert.equal(h.created.length, 0)
  h.respond(async () => image('valid'))
  await h.api.loadCurrentAvatar()
  assert.ok(h.api.avatarSrc.value)
  assert.equal(await h.created.at(-1).blob.text(), 'valid')
})
