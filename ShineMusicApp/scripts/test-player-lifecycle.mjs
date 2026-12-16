/** Deferred existence checks must respect the latest playback intent. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import ts from 'typescript'

const filename = fileURLToPath(new URL('../src/services/player.ts', import.meta.url))
const { outputText } = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
  fileName: filename,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
})
const track = id => ({ id, title: id, artist: 'Artist', album: '', duration: 100, cover: '', audioUrl: `https://music.test/api/v1/tracks/${id}/stream` })
const settle = async () => { for (let index = 0; index < 5; index++) await Promise.resolve() }

function harness({ native = false } = {}) {
  const checks = [], events = {}, timers = new Map(), played = []
  let scope = 'server:user', identityChanged, timerId = 0
  const audio = { currentTime: 0, duration: 100, play() { played.push(this.src) }, pause() {}, seek() {}, stop() {} }
  for (const event of ['TimeUpdate', 'Ended', 'Error', 'Play', 'Pause', 'Stop', 'Prev', 'Next'])
    audio[`on${event}`] = callback => { events[event] = callback }
  const dependencies = {
    vue: { reactive: value => value, readonly: value => value, ref: value => ({ value }) },
    './catalog': {
      getTrackLyrics: async () => [],
      checkTrackExists: id => new Promise(resolve => checks.push({ id, resolve })),
    },
    '@/utils/lyrics': { selectPlaybackLyrics: () => ({ original: null, translation: null }) },
    './http': {
      captureApiContext: () => ({ scope }), isApiContextCurrent: context => context.scope === scope,
      currentApiBase: () => 'https://music.test', subscribeApiContextChange: callback => { identityChanged = callback },
    },
    './tokens': { getAccessToken: () => null },
    './feedback': { reportPlayEvent() {} },
    './eq-presets': { EQ_PRESETS: [{ id: 'flat', bands: [] }], findEqPreset: () => ({ bands: [] }) },
    './music-notification': {
      initMusicNotification() {}, resetMusicNotification() {}, syncMusicNotificationProgress() {},
      updateMusicNotification() {}, updateMusicNotificationState() {},
    },
  }
  const module = { exports: {} }
  vm.runInNewContext(outputText, {
    module, exports: module.exports, URL,
    require(name) { assert.ok(dependencies[name], name); return dependencies[name] },
    plus: native ? {} : undefined,
    setTimeout(callback) { const id = ++timerId; timers.set(id, callback); return id },
    clearTimeout(id) { timers.delete(id) },
    uni: {
      removeStorageSync() {}, setStorageSync() {}, getStorageSync() {},
      createInnerAudioContext: () => audio, getBackgroundAudioManager: () => audio,
    },
  }, { filename })
  const api = module.exports, state = api.usePlayer().state
  api.playQueue([track('first'), track('second')])
  return {
    api, state, checks, events, timers, played,
    invalidate() { scope = 'next:user'; identityChanged() },
  }
}

test('a missing current track advances the queue while the original playback is still active', async () => {
  const h = harness()
  h.events.Error({})
  h.checks[0].resolve(false)
  await settle()
  assert.equal(h.state.currentTrack.id, 'second')
  assert.equal(h.state.isPlaying, true)
})

for (const action of ['stop', 'pause', 'switch', 'identity', 'native-stop', 'native-pause']) {
  test(`a delayed missing-track result cannot change playback after ${action}`, async () => {
    const h = harness({ native: action.startsWith('native-') })
    h.events.Error({})
    if (action === 'stop') h.api.stopPlayback()
    if (action === 'pause') h.api.togglePlayback()
    if (action === 'switch') h.api.nextTrack()
    if (action === 'identity') h.invalidate()
    if (action === 'native-stop') h.events.Stop()
    if (action === 'native-pause') h.events.Pause()
    const expectedTrack = h.state.currentTrack?.id, expectedPlaying = h.state.isPlaying
    const expectedQueue = h.state.queue.map(item => item.id).join(',')
    h.checks[0].resolve(false)
    await settle()
    assert.equal(h.state.currentTrack?.id, expectedTrack)
    assert.equal(h.state.isPlaying, expectedPlaying)
    assert.equal(h.state.queue.map(item => item.id).join(','), expectedQueue)
  })
}

test('stop cancels queued retry and a replay can start a fresh existence check', async () => {
  const h = harness()
  h.events.Error({})
  h.checks[0].resolve(true)
  await settle()
  assert.equal(h.timers.size, 1)
  h.api.stopPlayback()
  assert.equal(h.timers.size, 0)
  h.api.togglePlayback()
  h.events.Error({})
  assert.equal(h.checks.length, 2)
  h.checks[1].resolve(false)
  await settle()
  assert.equal(h.state.currentTrack.id, 'second')
})

test('stop and resume on the same track reject the old check without blocking a new one', async () => {
  const h = harness()
  h.events.Error({})
  h.api.stopPlayback()
  h.api.togglePlayback()
  h.events.Error({})
  assert.equal(h.checks.length, 2)
  h.checks[0].resolve(false)
  await settle()
  assert.equal(h.state.currentTrack.id, 'first')
  h.checks[1].resolve(true)
  await settle()
  assert.equal(h.state.currentTrack.id, 'first')
})
