import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import { createRequire } from 'node:module'
import ts from 'typescript'
const require = createRequire(import.meta.url)
const vue = require('vue')
const source = new URL('../src/services/player.ts', import.meta.url)
const track = id => ({ id, title: id, artist: 'Artist', album: '', cover: '', duration: 120, genres: [], mood: '', audioUrl: `/api/v1/tracks/${id}/stream` })
const deferred = () => { let resolve, reject; const promise = new Promise((a, b) => { resolve = a; reject = b }); return { promise, resolve, reject } }
const flush = async () => { for (let i = 0; i < 12; i++) await new Promise(resolve => setImmediate(resolve)) }
function harness() {
  const requests = [], elements = [], created = [], revoked = []
  let revision = 1
  let responder = async () => new Response('music', { headers: { 'Content-Type': 'audio/mp4' } })
  let playResult = () => Promise.resolve()
  class BrowserURL extends URL {
    static createObjectURL(blob) { created.push(blob); return `blob:audio-${created.length}` }
    static revokeObjectURL(url) { revoked.push(url) }
  }
  class Audio {
    currentTime = 0
    duration = 120
    paused = true
    constructor() { elements.push(this) }
    async play() { await playResult(); this.paused = false; this.onplaying?.() }
    pause() { this.paused = true; this.onpause?.() }
    removeAttribute() { this.src = '' }
    load() {}
  }
  const http = {
    captureSessionRevision: () => revision,
    assertSessionRevisionCurrent: expected => { if (revision !== expected) throw new Error('session changed') },
    fetchWithSession: (url, options, expected) => { requests.push({ url, options, revision: expected }); return responder(url, options) },
  }
  const context = vm.createContext({ console, URL: BrowserURL, Audio, AbortController, Error, Number, Math, window: { location: { origin: 'https://music.test' } } })
  function execute(text, deps) {
    const module = { exports: {} }
    const js = ts.transpileModule(text, { compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS } }).outputText
    vm.runInContext(`(function(require,module,exports){${js}\n})`, context)(name => {
      if (!(name in deps)) throw new Error(`Unexpected dependency ${name}`)
      return deps[name]
    }, module, module.exports)
    return module.exports
  }
  const player = execute(fs.readFileSync(source, 'utf8'), { vue, './http': http })
  const playlist = execute(fs.readFileSync(new URL('../src/services/playlist-playback.ts', import.meta.url), 'utf8'), {
    './catalog': { mapTrack: item => track(item.id) }, './player': player,
  })
  const state = player.usePlayer().state
  const session = { isAuthenticated: vue.ref(true), sessionGeneration: vue.ref(1) }
  const app = fs.readFileSync(new URL('../src/App.vue', import.meta.url), 'utf8').match(/<script setup lang="ts">([\s\S]*?)<\/script>/)[1]
  const scope = vue.effectScope()
  scope.run(() => execute(app, { vue, '@/services/player': player, '@/services/session': session }))
  return { player, playlist, state, requests, elements, created, revoked, session, scope,
    respond(fn) { responder = fn }, playWith(fn) { playResult = fn }, invalidate() { revision++ },
  }
}
test('authenticated audio load uses the compatible format and plays a Blob URL', async () => {
  const h = harness()
  assert.equal(h.elements.length, 0)
  h.player.playTrack(track('a'))
  assert.equal(h.state.isLoading, true)
  assert.equal(h.state.isPlaying, false)
  await flush()
  assert.equal(new URL(h.requests[0].url).searchParams.get('format'), 'aac')
  assert.doesNotMatch(h.requests[0].url, /token|Bearer/)
  assert.equal(h.requests[0].options.redirect, 'error')
  assert.equal(h.elements[0].src, 'blob:audio-1')
  assert.equal(h.state.isPlaying, true)
  h.player.clearPlayer(); h.scope.stop()
})
test('browser play rejection exposes retry and a successful retry clears the error', async () => {
  const h = harness()
  h.playWith(() => Promise.reject(new Error('Playback blocked')))
  h.player.playTrack(track('a')); await flush()
  assert.equal(h.state.isPlaying, false)
  assert.equal(h.state.audioError, true)
  assert.equal(h.state.errorMessage, 'Playback blocked')
  h.playWith(() => Promise.resolve())
  h.player.togglePlayback(); await flush()
  assert.equal(h.state.isPlaying, true)
  assert.equal(h.state.audioError, false)
  assert.deepEqual(h.revoked, ['blob:audio-1'])
  h.player.clearPlayer(); h.scope.stop()
})
test('HTTP errors, non-audio and empty audio never show playing', async () => {
  for (const response of [new Response('missing', { status: 404 }), new Response('<html>'), new Response('', { headers: { 'Content-Type': 'audio/mp4' } })]) {
    const h = harness(); h.respond(async () => response)
    h.player.playTrack(track('a')); await flush()
    assert.equal(h.state.audioError, true); assert.equal(h.state.isPlaying, false); assert.equal(h.state.isLoading, false)
    assert.equal(h.elements.length, 0)
    h.player.clearPlayer(); h.scope.stop()
  }
})
test('late response from an old track cannot replace the current track', async () => {
  const h = harness(), pending = deferred()
  h.respond(url => url.includes('/a/') ? pending.promise : Promise.resolve(new Response('b', { headers: { 'Content-Type': 'audio/mp4' } })))
  h.player.playTrack(track('a'))
  h.player.playTrack(track('b')); await flush()
  assert.equal(h.requests[0].options.signal.aborted, true)
  pending.resolve(new Response('a', { headers: { 'Content-Type': 'audio/mp4' } })); await flush()
  assert.equal(h.state.currentTrack.id, 'b'); assert.equal(h.elements.length, 1)
  assert.equal(h.state.isPlaying, true)
  h.player.clearPlayer(); h.scope.stop()
})
test('pause while downloading remains paused when the audio arrives', async () => {
  const h = harness(), pending = deferred(); h.respond(() => pending.promise)
  h.player.playTrack(track('a')); h.player.togglePlayback()
  pending.resolve(new Response('a', { headers: { 'Content-Type': 'audio/mp4' } })); await flush()
  assert.equal(h.state.isPlaying, false); assert.equal(h.state.isLoading, false)
  assert.equal(h.elements[0].paused, true)
  h.player.togglePlayback(); await flush(); assert.equal(h.state.isPlaying, true)
  h.player.clearPlayer(); h.scope.stop()
})
test('stale play rejection and stale audio events cannot affect a newer track', async () => {
  const h = harness(), pending = deferred()
  h.playWith(() => pending.promise)
  h.player.playTrack(track('a')); await flush()
  const staleError = h.elements[0].onerror
  h.playWith(() => Promise.resolve()); h.player.playTrack(track('b')); await flush()
  pending.reject(new Error('old failure')); staleError(); await flush()
  assert.equal(h.state.currentTrack.id, 'b'); assert.equal(h.state.audioError, false); assert.equal(h.state.isPlaying, true)
  h.player.clearPlayer(); h.scope.stop()
})
test('queue snapshots are stable and order ends on the last track', async () => {
  const h = harness(), queue = [track('a'), track('b')]
  h.player.playQueue(queue); queue.pop(); await flush()
  assert.equal(h.state.queue.length, 2)
  h.elements[0].onended(); await flush(); assert.equal(h.state.currentTrack.id, 'b')
  h.elements[1].onended(); await flush(); assert.equal(h.state.isPlaying, false)
  assert.equal(h.requests.length, 2)
  h.player.clearPlayer(); h.scope.stop()
})
test('single repeat reuses loaded audio, shuffle chooses another track and seek clamps', async () => {
  const h = harness()
  h.player.playQueue([track('a'), track('b')]); await flush()
  h.player.seek(999); assert.equal(h.state.currentTime, 120)
  h.player.seek(-1); assert.equal(h.state.currentTime, 0)
  h.player.seek(NaN); assert.equal(h.state.currentTime, 0)
  h.player.cyclePlayMode(); assert.equal(h.state.playMode, 'shuffle')
  h.elements[0].onended(); await flush(); assert.equal(h.state.currentTrack.id, 'b')
  h.player.cyclePlayMode(); assert.equal(h.state.playMode, 'one')
  h.elements[1].onended(); await flush(); assert.equal(h.state.currentTrack.id, 'b'); assert.equal(h.state.isPlaying, true)
  assert.equal(h.requests.length, 2)
  h.player.clearPlayer(); h.scope.stop()
})
test('delete removes queued tracks and deleting the active track stops its audio', async () => {
  const h = harness()
  h.player.playQueue([track('a'), track('b'), track('c')]); await flush()
  h.player.removeFromQueue('b'); assert.equal(h.state.queue.length, 2)
  h.player.removeFromQueue('a'); assert.equal(h.state.currentTrack, null); assert.equal(h.elements[0].paused, true)
  assert.equal(h.state.queue.length, 1); assert.deepEqual(h.revoked, ['blob:audio-1'])
  h.player.clearPlayer(); h.scope.stop()
})
test('App session watcher clears active audio on logout and account generation changes', async () => {
  for (const change of [h => { h.session.isAuthenticated.value = false }, h => { h.session.sessionGeneration.value++ }]) {
    const h = harness(); h.player.playTrack(track('a')); await flush()
    change(h)
    assert.equal(h.state.currentTrack, null); assert.equal(h.state.queue.length, 0)
    assert.equal(h.elements[0].paused, true); assert.deepEqual(h.revoked, ['blob:audio-1'])
    h.scope.stop()
  }
})
test('session change during download discards the body and creates no audio', async () => {
  const h = harness(), pending = deferred(); h.respond(() => pending.promise)
  h.player.playTrack(track('a')); h.invalidate(); h.session.sessionGeneration.value++
  pending.resolve(new Response('a', { headers: { 'Content-Type': 'audio/mp4' } })); await flush()
  assert.equal(h.state.currentTrack, null); assert.equal(h.state.audioError, false); assert.equal(h.elements.length, 0)
  assert.equal(h.requests[0].options.signal.aborted, true)
  h.scope.stop()
})
test('a rejected play promise from before pause cannot fail a newer resume', async () => {
  const h = harness(), pending = deferred()
  h.playWith(() => pending.promise)
  h.player.playTrack(track('a')); await flush()
  h.player.togglePlayback()
  h.playWith(() => Promise.resolve()); h.player.togglePlayback(); await flush()
  pending.reject(new Error('old abort')); await flush()
  assert.equal(h.state.isPlaying, true); assert.equal(h.state.audioError, false)
  h.player.clearPlayer(); h.scope.stop()
})
test('native browser pause clears buffering state and can resume', async () => {
  const h = harness()
  h.player.playTrack(track('a')); await flush()
  h.elements[0].onwaiting(); assert.equal(h.state.isLoading, true)
  h.elements[0].pause(); assert.equal(h.state.isPlaying, false); assert.equal(h.state.isLoading, false)
  h.player.togglePlayback(); await flush(); assert.equal(h.state.isPlaying, true)
  h.player.clearPlayer(); h.scope.stop()
})

test('enqueue preserves a paused track and its position while appending unique snapshots', async () => {
  const h = harness()
  h.player.playQueue([track('a'), track('b')]); await flush()
  h.player.seek(37); h.player.togglePlayback()
  const activeAudio = h.elements[0]
  const source = [track('b'), track('c'), track('c')]
  assert.equal(h.player.enqueueTracks(source), 1)
  source.length = 0
  assert.deepEqual(Array.from(h.state.queue, item => item.id), ['a', 'b', 'c'])
  assert.equal(h.state.currentTrack.id, 'a'); assert.equal(h.state.currentTime, 37)
  assert.equal(h.state.isPlaying, false); assert.equal(activeAudio.paused, true)
  assert.equal(h.elements.length, 1); assert.equal(h.requests.length, 1)
  assert.deepEqual(h.revoked, [])
  h.player.clearPlayer(); h.scope.stop()
})

test('enqueue does not cancel or restart an in-flight audio load', async () => {
  const h = harness(), pending = deferred(); h.respond(() => pending.promise)
  h.player.playQueue([track('a')])
  const originalRequest = h.requests[0]
  assert.equal(h.player.enqueueTracks([track('b')]), 1)
  assert.equal(h.requests.length, 1); assert.equal(originalRequest.options.signal.aborted, false)
  assert.equal(h.state.currentTrack.id, 'a')
  pending.resolve(new Response('a', { headers: { 'Content-Type': 'audio/mp4' } })); await flush()
  assert.equal(h.state.currentTrack.id, 'a'); assert.equal(h.state.isPlaying, true)
  assert.equal(h.elements.length, 1)
  assert.deepEqual(Array.from(h.state.queue, item => item.id), ['a', 'b'])
  h.player.clearPlayer(); h.scope.stop()
})

test('enqueue into an idle player deduplicates and starts the first queued track', async () => {
  const h = harness()
  assert.equal(h.player.enqueueTracks([]), 0); assert.equal(h.requests.length, 0)
  assert.equal(h.player.enqueueTracks([track('a'), track('a'), track('b')]), 2); await flush()
  assert.equal(h.state.currentTrack.id, 'a'); assert.equal(h.state.queueIndex, 0)
  assert.equal(h.state.isPlaying, true); assert.equal(h.requests.length, 1)
  assert.deepEqual(Array.from(h.state.queue, item => item.id), ['a', 'b'])
  assert.equal(h.player.enqueueTracks([track('a'), track('b')]), 0)
  assert.equal(h.requests.length, 1)
  h.player.clearPlayer(); h.scope.stop()
})

test('explicit play mode selection is idempotent and does not reload current audio', async () => {
  const h = harness()
  h.player.playQueue([track('a'), track('b')]); await flush(); h.player.seek(28)
  for (const mode of ['shuffle', 'shuffle', 'one', 'order']) {
    h.player.setPlayMode(mode); assert.equal(h.state.playMode, mode)
  }
  assert.equal(h.state.currentTime, 28); assert.equal(h.elements.length, 1)
  assert.equal(h.requests.length, 1)
  h.player.clearPlayer(); h.scope.stop()
})

test('a playlist row toggles the same track only when the full queue context matches', async () => {
  const h = harness()
  const a = { id: 'a' }, b = { id: 'b' }, c = { id: 'c' }
  h.playlist.playPlaylist([a, b]); await flush(); h.player.seek(23)
  h.playlist.playPlaylistTrack(a, [a, b]); await flush()
  assert.equal(h.state.isPlaying, false); assert.equal(h.state.currentTime, 23)
  assert.equal(h.requests.length, 1)
  h.playlist.playPlaylistTrack(a, [a, b]); await flush()
  assert.equal(h.state.isPlaying, true); assert.equal(h.requests.length, 1)
  h.playlist.playPlaylistTrack(a, [a, c]); await flush()
  assert.equal(h.state.isPlaying, true); assert.equal(h.requests.length, 2)
  assert.equal(h.state.currentTime, 0)
  assert.deepEqual(Array.from(h.state.queue, item => item.id), ['a', 'c'])
  h.player.nextTrack(); await flush(); assert.equal(h.state.currentTrack.id, 'c')
  h.player.clearPlayer(); h.scope.stop()
})

test('playlist playback sets its requested mode and empty playlists preserve current playback', async () => {
  const h = harness(), songs = [{ id: 'a' }, { id: 'b' }]
  h.player.setPlayMode('one'); h.playlist.playPlaylist(songs); await flush()
  assert.equal(h.state.playMode, 'order'); assert.equal(h.state.currentTrack.id, 'a')
  h.playlist.playPlaylist(songs, 'shuffle'); await flush()
  assert.equal(h.state.playMode, 'shuffle')
  assert.deepEqual(Array.from(h.state.queue, item => item.id), ['a', 'b'])
  const requestCount = h.requests.length, activeId = h.state.currentTrack.id
  h.playlist.playPlaylist([]); await flush()
  assert.equal(h.requests.length, requestCount); assert.equal(h.state.currentTrack.id, activeId)
  assert.equal(h.state.playMode, 'shuffle')
  h.player.clearPlayer(); h.scope.stop()
})
