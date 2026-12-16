/** Source search playback behavior: node --test scripts/test-source-provider-playback.mjs */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import * as Vue from 'vue'
import { apiContracts } from './api-test-contracts.mjs'

const flush = async () => { for (let i = 0; i < 15; i++) await Promise.resolve(); await Vue.nextTick() }
const deferred = () => {
  let resolve, reject
  const promise = new Promise((yes, no) => { resolve = yes; reject = no })
  return { promise, resolve, reject }
}
const audioBlob = () => new Blob([new Uint8Array([1, 2, 3])], { type: 'audio/mpeg' })
const track = (id, provider = 'netease') => ({
  provider, providerTrackId: id, title: `Song ${id}`, artists: ['Artist'], genres: [],
  quality: 'standard', isLosslessAvailable: false,
})
const ability = enabled => ({ implemented: true, enabled, status: enabled ? 'enabled' : 'disabled' })
const catalog = ['netease', 'search-only'].map(provider => ({
  provider, enabled: true, priority: 1, metadataFields: [],
  metadata: ability(true), search: ability(true), download: ability(provider === 'netease'),
}))

function execute(file, dependencies, expose = [], globals = {}) {
  let source = fs.readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8')
  if (file.endsWith('.vue')) source = source.match(/<script setup lang="ts">([\s\S]*?)<\/script>/)[1]
  if (expose.length) source += `\nexport const subject = { ${expose.join(', ')} }\n`
  const code = ts.transpileModule(source, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText
  const module = { exports: {} }
  vm.runInNewContext(`(function(require,module,exports){${code}\n})`, {
    console, URLSearchParams, AbortController, Blob, ...globals,
  }, { filename: file })(name => {
    if (name in dependencies) return dependencies[name]
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name.endsWith('.vue') || name === '@element-plus/icons-vue') return {}
    throw new Error(`Unexpected dependency ${name}`)
  }, module, module.exports)
  return module.exports
}

async function page(t, options = {}) {
  const requests = [], posts = [], audios = [], urls = [], revoked = [], enter = [], exit = []
  const isAdmin = Vue.ref(true)
  const sessionGeneration = Vue.ref(1)
  const sharedState = Vue.reactive({ isPlaying: !!options.sharedPlaying, isLoading: !!options.sharedLoading, currentTime: options.sharedTime ?? 0 })
  const shared = {
    state: sharedState, pauses: 0, stops: 0,
    togglePlayback() { this.pauses++; sharedState.isPlaying = false; sharedState.isLoading = false },
    stopPlayback() { this.stops++; sharedState.isPlaying = false; sharedState.isLoading = false; sharedState.currentTime = 0 },
  }
  const http = {
    async get(path) {
      if (path.endsWith('/source-providers')) return catalog
      if (path.includes('/source-downloads/search?')) return { results: [track('one'), track('two')], providerErrors: [] }
      if (path.includes('/source-downloads/tasks?')) return { items: [], total: 0 }
      throw new Error(`Unexpected GET ${path}`)
    },
    async post(path, valueContract, body) { assert.equal(typeof valueContract.check, 'function'); posts.push({ path, body }); return { created: [{ id: 'download-task' }], skippedDuplicates: [] } },
  }
  const service = execute('services/admin-source-download.ts', {
    './http': {
      API_PREFIX: '/api/v1', captureSessionRevision: () => sessionGeneration.value,
      downloadBlob(path, revision, signal) {
        const result = deferred()
        requests.push({ ...result, path, revision, signal })
        return result.promise
      },
      http,
      request(method, path) { assert.equal(method, 'GET'); return http.get(path) },
    },
  })
  const controls = Vue.markRaw({
    children: [],
    replaceChildren(audio) {
      this.children.forEach(child => { child.parentNode = null })
      this.children = audio ? [audio] : []
      if (audio) audio.parentNode = this
    },
    removeChild(audio) {
      this.children = this.children.filter(child => child !== audio)
      audio.parentNode = null
    },
  })
  class Audio {
    constructor() {
      this.index = audios.length
      this.paused = true
      this.ended = false
      this.src = ''
      this.currentTime = 0
      this.volume = 1
      this.controls = false
      this.attributes = new Map()
      this.parentNode = null
      this.playCalls = 0
      this.pauseCalls = 0
      this.loadCalls = 0
      audios.push(this)
    }
    play() {
      this.playCalls++
      this.paused = false
      this.onplay?.()
      return options.play?.(this.index, this.playCalls) ?? Promise.resolve()
    }
    pause() { this.pauseCalls++; this.paused = true; this.onpause?.() }
    setAttribute(name, value) { this.attributes.set(name, value) }
    removeAttribute(name) { if (name === 'src') this.src = '' }
    load() { this.loadCalls++ }
    remove() { this.parentNode?.removeChild(this) }
    fire(name) {
      if (name === 'ended') { this.ended = true; this.paused = true }
      this[`on${name}`]?.()
    }
  }
  const scope = Vue.effectScope()
  const x = scope.run(() => execute('pages/admin/source-download.vue', {
    vue: { ...Vue, onMounted: fn => enter.push(fn), onBeforeUnmount: fn => exit.push(fn) },
    'vue-i18n': { useI18n: () => ({ t: key => key }) },
    'element-plus': { ElMessage: { success() {}, warning() {}, error() {}, info() {} } },
    '@/services/admin-source-download': service,
    '@/services/errors': { describeError: (error, fallback) => error?.message || fallback },
    '@/services/player': { usePlayer: () => shared },
    '@/services/session': { isAdmin, sessionGeneration },
    '@/utils/format': { formatTime: String, formatDateTime: String },
  }, [
    'playSource', 'stopSourcePlayback', 'canPlaySource', 'sourcePlaybackKey', 'sourcePlaybackLoading',
    'sourcePlaybackPlaying', 'sourcePlaybackError', 'onSelectionChange', 'selected', 'downloadSelected',
    'searchForm', 'runSearch',
    'sourcePlaybackContainer', 'sourcePlaybackReady',
  ], {
    Audio,
    URL: {
      createObjectURL(blob) { const url = `blob:test-${urls.length}`; urls.push({ url, blob }); return url },
      revokeObjectURL(url) { revoked.push(url) },
    },
  }).subject)
  x.sourcePlaybackContainer.value = controls
  let disposed = false
  const unmount = () => {
    if (disposed) return
    disposed = true
    exit.forEach(fn => fn())
    scope.stop()
  }
  t.after(unmount)
  enter.forEach(fn => fn())
  await flush()
  return { x, requests, posts, audios, urls, revoked, controls, isAdmin, sessionGeneration, shared, unmount }
}

test('audio service encodes path segments, forwards session cancellation and rejects invalid audio', async () => {
  const calls = []
  let blob = audioBlob(), failure
  const service = execute('services/admin-source-download.ts', {
    './http': {
      API_PREFIX: '/api/v1', captureSessionRevision: () => 17,
      async downloadBlob(path, revision, signal) {
        calls.push({ path, revision, signal })
        if (failure) throw failure
        return blob
      },
    },
  })
  const controller = new AbortController()
  assert.equal(await service.fetchSourceProviderAudio('custom/source', 'track/a?b#c', controller.signal), blob)
  assert.equal(calls[0].path, '/api/v1/admin/source-providers/custom%2Fsource/tracks/track%2Fa%3Fb%23c/stream')
  assert.equal(calls[0].revision, 17)
  assert.equal(calls[0].signal, controller.signal)
  assert.doesNotMatch(calls[0].path, /access_token|authorization|cookie|\?/i)
  blob = new Blob(['upstream error'], { type: 'text/html' })
  await assert.rejects(service.fetchSourceProviderAudio('netease', 'one'), /可播放的音频/)
  blob = new Blob([], { type: 'audio/mpeg' })
  await assert.rejects(service.fetchSourceProviderAudio('netease', 'one'), /为空/)
  failure = new Error('API error response')
  await assert.rejects(service.fetchSourceProviderAudio('netease', 'one'), error => error === failure)
  failure = undefined
  blob = audioBlob()
  controller.abort()
  await assert.rejects(service.fetchSourceProviderAudio('netease', 'one', controller.signal), error => error.name === 'AbortError')
})

test('search result playback pauses shared audio, releases media on completion and preserves download selection', async t => {
  const h = await page(t, { sharedPlaying: true })
  const row = track('one')
  h.x.onSelectionChange([row])
  const playing = h.x.playSource(row)
  assert.equal(h.shared.pauses, 1)
  assert.equal(h.x.sourcePlaybackLoading.value, true)
  assert.equal(h.posts.length, 0, 'playing never queues a download')
  h.requests[0].resolve(audioBlob())
  await playing
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
  assert.equal(h.audios[0].src, h.urls[0].url, 'the media element receives only a Blob URL')
  assert.equal(h.audios[0].controls, true)
  assert.match(h.audios[0].attributes.get('aria-label'), /Song one/)
  assert.equal(h.controls.children[0], h.audios[0], 'the native audio controls are attached to the page container')
  h.audios[0].fire('waiting')
  assert.equal(h.x.sourcePlaybackLoading.value, true)
  h.audios[0].fire('playing')
  assert.equal(h.x.sourcePlaybackLoading.value, false)
  h.audios[0].fire('ended')
  assert.equal(h.x.sourcePlaybackKey.value, '')
  assert.equal(h.audios[0].src, '')
  assert.ok(h.audios[0].pauseCalls > 0)
  assert.ok(h.audios[0].loadCalls > 0)
  assert.deepEqual(h.revoked, [h.urls[0].url])
  assert.equal(h.controls.children.length, 0)
  assert.equal(h.x.selected.value.length, 1)
  await h.x.downloadSelected()
  assert.equal(h.posts.length, 1)
  assert.equal(h.posts[0].path, '/api/v1/admin/source-downloads/tasks')
  assert.deepEqual(Array.from(h.posts[0].body.providerTrackIds), ['one'])
})

test('switching tracks cancels the old request and ignores its late failure', async t => {
  const h = await page(t)
  const first = h.x.playSource(track('one'))
  const second = h.x.playSource(track('two'))
  assert.equal(h.requests[0].signal.aborted, true)
  h.requests[1].resolve(audioBlob())
  await second
  h.requests[0].reject(new Error('late upstream failure'))
  await first
  assert.equal(h.x.sourcePlaybackKey.value, 'netease:two')
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
  assert.equal(h.x.sourcePlaybackError.value, '')
  assert.equal(h.audios.length, 1)
})

for (const [name, invalidate] of [
  ['stop', h => h.x.stopSourcePlayback()],
  ['new search', h => { h.x.searchForm.query = 'another song'; return h.x.runSearch() }],
  ['session change', h => { h.sessionGeneration.value++ }],
  ['admin access removed', h => { h.isAdmin.value = false }],
  ['leave page', h => h.unmount()],
]) {
  test(`${name} cancels pending playback and releases active audio`, async t => {
    for (const phase of ['loading', 'playing', 'paused']) {
      const h = await page(t)
      const pending = h.x.playSource(track('one'))
      if (phase !== 'loading') { h.requests[0].resolve(audioBlob()); await pending }
      if (phase === 'paused') h.audios[0].pause()
      await invalidate(h)
      assert.equal(h.requests[0].signal.aborted, true)
      if (phase === 'loading') { h.requests[0].resolve(audioBlob()); await pending }
      assert.equal(h.x.sourcePlaybackKey.value, '')
      assert.equal(h.x.sourcePlaybackPlaying.value, false)
      assert.equal(h.x.sourcePlaybackLoading.value, false)
      assert.equal(h.x.sourcePlaybackError.value, '')
      assert.equal(h.x.sourcePlaybackReady.value, false)
      assert.equal(h.controls.children.length, 0)
      if (phase === 'loading') assert.equal(h.audios.length, 0, 'late data cannot restart playback')
      else {
        assert.equal(h.audios[0].src, '')
        assert.equal(h.audios[0].onended, null)
        assert.deepEqual(h.revoked, [h.urls[0].url])
      }
    }
  })
}

test('switching a paused track ignores its late media events and rejected play promise', async t => {
  const delayedPlay = deferred()
  const h = await page(t, { play: index => index === 0 ? delayedPlay.promise : Promise.resolve() })
  const first = h.x.playSource(track('one'))
  h.requests[0].resolve(audioBlob())
  await flush()
  const oldPlaying = h.audios[0].onplaying
  const oldError = h.audios[0].onerror
  h.audios[0].pause()
  const second = h.x.playSource(track('two'))
  h.requests[1].resolve(audioBlob())
  await second
  oldPlaying()
  oldError()
  delayedPlay.reject(new Error('old play rejected'))
  await first
  assert.equal(h.x.sourcePlaybackKey.value, 'netease:two')
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
  assert.equal(h.x.sourcePlaybackError.value, '')
  assert.deepEqual(h.revoked, [h.urls[0].url])
  assert.equal(h.audios[0].src, '')
  assert.equal(h.controls.children.length, 1)
  assert.equal(h.controls.children[0], h.audios[1])
})

test('load and browser playback errors expose retry and successful retry recovers', async t => {
  const h = await page(t, { play: index => index === 0 ? Promise.reject(new Error('browser rejected playback')) : Promise.resolve() })
  const row = track('one')
  const loading = h.x.playSource(row)
  h.requests[0].reject(new Error('upstream unavailable'))
  await loading
  assert.match(h.x.sourcePlaybackError.value, /重试播放/)
  assert.equal(h.x.sourcePlaybackLoading.value, false)
  const blocked = h.x.playSource(row)
  h.requests[1].resolve(audioBlob())
  await blocked
  assert.equal(h.x.sourcePlaybackPlaying.value, false)
  assert.match(h.x.sourcePlaybackError.value, /重试播放/)
  assert.deepEqual(h.revoked, [h.urls[0].url])
  const retry = h.x.playSource(row)
  h.requests[2].resolve(audioBlob())
  await retry
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
  assert.equal(h.x.sourcePlaybackError.value, '')
  h.audios[1].fire('error')
  assert.equal(h.x.sourcePlaybackPlaying.value, false)
  assert.match(h.x.sourcePlaybackError.value, /重试播放/)
  assert.deepEqual(h.revoked, h.urls.map(item => item.url))
  assert.equal(h.controls.children.length, 0)
})

test('unavailable sources cannot play and starting the shared player cancels local playback', async t => {
  const h = await page(t, { sharedLoading: true })
  await h.x.playSource(track('one', 'search-only'))
  await h.x.playSource(track('one', 'removed-source'))
  assert.equal(h.requests.length, 0)
  const local = h.x.playSource(track('one'))
  assert.equal(h.shared.stops, 1, 'pending shared audio is cancelled before local playback')
  h.requests[0].resolve(audioBlob())
  await local
  h.shared.state.isLoading = true
  assert.equal(h.x.sourcePlaybackKey.value, '')
  assert.equal(h.x.sourcePlaybackPlaying.value, false)
  assert.deepEqual(h.revoked, [h.urls[0].url])
  assert.equal(h.controls.children.length, 0)
})

test('previewing a source pauses shared playback while buffering and preserves its position', async t => {
  const h = await page(t, { sharedPlaying: true, sharedLoading: true, sharedTime: 45 })
  const local = h.x.playSource(track('one'))
  assert.equal(h.shared.pauses, 1)
  assert.equal(h.shared.stops, 0)
  assert.equal(h.shared.state.currentTime, 45)
  h.requests[0].resolve(audioBlob())
  await local
  assert.equal(h.shared.state.currentTime, 45)
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
})

test('native pause retains progress and volume, and row or native resume reuses the visible audio', async t => {
  const h = await page(t)
  const row = track('one')
  const playing = h.x.playSource(row)
  h.requests[0].resolve(audioBlob())
  await playing
  const audio = h.audios[0]
  audio.currentTime = 42
  audio.volume = 0.35
  audio.pause()
  audio.fire('waiting')
  assert.equal(h.x.sourcePlaybackKey.value, 'netease:one')
  assert.equal(h.x.sourcePlaybackPlaying.value, false)
  assert.equal(h.x.sourcePlaybackLoading.value, false)
  assert.equal(h.x.sourcePlaybackReady.value, true)
  assert.equal(h.controls.children[0], audio)
  assert.equal(audio.src, h.urls[0].url)
  assert.equal(h.revoked.length, 0, 'native pause keeps the Blob available')
  assert.equal(h.requests[0].signal.aborted, false)
  await h.x.playSource(row)
  assert.equal(h.requests.length, 1, 'resume does not fetch the full audio again')
  assert.equal(h.audios.length, 1)
  assert.equal(audio.playCalls, 2)
  assert.equal(audio.currentTime, 42)
  assert.equal(audio.volume, 0.35)
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
  audio.pause()
  audio.currentTime = 65
  audio.volume = 0.6
  await audio.play()
  audio.fire('playing')
  assert.equal(h.x.sourcePlaybackPlaying.value, true)
  assert.equal(h.x.sourcePlaybackLoading.value, false)
  assert.equal(audio.currentTime, 65)
  assert.equal(audio.volume, 0.6)
  assert.equal(h.requests.length, 1)
  h.x.stopSourcePlayback()
  assert.equal(h.controls.children.length, 0)
  assert.equal(audio.src, '')
  assert.deepEqual(h.revoked, [h.urls[0].url])
})

test('pausing during a pending play preserves audio and late play settlements cannot override resume', async t => {
  for (const settle of ['resolve', 'reject']) {
    const delayed = deferred()
    const h = await page(t, { play: (_index, call) => call === 1 ? delayed.promise : Promise.resolve() })
    const row = track('one')
    const original = h.x.playSource(row)
    h.requests[0].resolve(audioBlob())
    await flush()
    const audio = h.audios[0]
    audio.currentTime = 23
    audio.pause()
    assert.equal(h.x.sourcePlaybackPlaying.value, false)
    assert.equal(h.x.sourcePlaybackLoading.value, false)
    assert.equal(h.revoked.length, 0)
    if (settle === 'resolve') {
      delayed.resolve()
      await original
      assert.equal(h.x.sourcePlaybackPlaying.value, false, 'the old play promise cannot undo native pause')
      await h.x.playSource(row)
    } else {
      await h.x.playSource(row)
      delayed.reject(new Error('old play was interrupted by pause'))
      await original
    }
    assert.equal(h.x.sourcePlaybackPlaying.value, true)
    assert.equal(h.x.sourcePlaybackError.value, '')
    assert.equal(audio.currentTime, 23)
    assert.equal(h.requests.length, 1)
    assert.equal(h.controls.children[0], audio)
    assert.equal(h.revoked.length, 0)
    h.unmount()
    assert.equal(h.controls.children.length, 0)
    assert.deepEqual(h.revoked, [h.urls[0].url])
  }
})
