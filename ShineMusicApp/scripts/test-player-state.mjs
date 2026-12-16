/** Playback state regressions against the real player service, with controlled audio/storage. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import ts from 'typescript'
import * as vue from 'vue'

const filename = process.env.SM_PLAYER_SOURCE || fileURLToPath(new URL('../src/services/player.ts', import.meta.url))
const source = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
  fileName: filename,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
}).outputText
const track = id => ({ id, title: id, artist: 'Artist', album: '', duration: 100, cover: '', audioUrl: `https://music.test/api/v1/tracks/${id}/stream` })
const stateKey = 'sm-player-state:server%3Auser'
const plain = value => JSON.parse(JSON.stringify(value))
const settle = async () => { for (let index = 0; index < 5; index++) await Promise.resolve() }

function harness({ native = false, storage = new Map() } = {}) {
  const events = {}, lyrics = [], writes = [], timers = new Map()
  let scope = 'server:user', identityChanged, timerId = 0, now = 10000
  const audio = { src: '', currentTime: 0, duration: 100, paused: false, play() {}, pause() {}, seek() {}, stop() {} }
  for (const event of ['TimeUpdate', 'Ended', 'Error', 'Play', 'Pause', 'Stop', 'Prev', 'Next'])
    audio[`on${event}`] = callback => { events[event] = callback }
  const dependencies = {
    vue,
    './catalog': {
      getTrackLyrics: id => new Promise(resolve => lyrics.push({ id, resolve })),
      checkTrackExists: async () => true,
    },
    '@/utils/lyrics': { selectPlaybackLyrics: values => ({ original: values[0] || null, translation: values[1] || null }) },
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
  vm.runInNewContext(source, {
    module, exports: module.exports, URL, Number,
    Date: class extends Date { static now() { return now } },
    require(name) { assert.ok(dependencies[name], name); return dependencies[name] },
    plus: native ? {} : undefined,
    setTimeout(callback) { const id = ++timerId; timers.set(id, callback); return id },
    clearTimeout(id) { timers.delete(id) },
    uni: {
      removeStorageSync: key => storage.delete(key),
      setStorageSync(key, value) { writes.push({ key, value }); storage.set(key, value) },
      getStorageSync: key => storage.get(key),
      createInnerAudioContext: () => audio, getBackgroundAudioManager: () => audio,
    },
  }, { filename })
  const api = module.exports, state = api.usePlayer().state
  return { api, state, events, audio, lyrics, storage, writes,
    tick(time) { now += 2100; audio.currentTime = time; events.TimeUpdate() },
    invalidate() { scope = 'next:user'; identityChanged() },
  }
}

for (const native of [false, true]) {
  test(`pending lyrics survive ${native ? 'native' : 'app'} pause and resume`, async () => {
    const h = harness({ native })
    h.api.playTrack(track('first'))
    if (native) h.events.Pause()
    else h.api.togglePlayback()
    h.lyrics[0].resolve([{ id: 'original' }, { id: 'translation' }])
    await settle()
    assert.equal(h.state.isPlaying, false)
    assert.equal(h.state.currentLyric?.id, 'original')
    assert.equal(h.state.currentTranslation?.id, 'translation')
    h.api.togglePlayback()
    assert.equal(h.state.currentLyric?.id, 'original')
  })
}

test('old lyrics cannot overwrite a later request for the same track or another identity', async () => {
  const h = harness()
  h.api.playTrack(track('first'))
  h.api.playTrack(track('second'))
  h.api.playTrack(track('first'))
  h.lyrics[2].resolve([{ id: 'latest' }])
  await settle()
  h.lyrics[0].resolve([{ id: 'stale-first' }])
  h.lyrics[1].resolve([{ id: 'stale-second' }])
  await settle()
  assert.equal(h.state.currentLyric.id, 'latest')
  h.api.playTrack(track('first'))
  h.invalidate()
  h.lyrics[3].resolve([{ id: 'private' }])
  await settle()
  assert.equal(h.state.currentLyric, null)
})

test('native switching to a paused track at zero clears the previous position and restores zero', async () => {
  const h = harness({ native: true })
  h.api.restorePlayerForIdentity()
  h.api.playQueue([track('first'), track('second')])
  h.tick(73)
  h.audio.src = track('second').audioUrl
  h.audio.currentTime = 0
  h.audio.duration = 0
  h.audio.paused = true
  h.api.syncFromBackgroundAudio()
  assert.equal(h.state.currentTrack.id, 'second')
  assert.equal(h.state.queueIndex, 1)
  assert.equal(h.state.currentTime, 0)
  assert.equal(h.state.duration, 100)
  assert.equal(h.state.isPlaying, false)
  const restored = harness({ storage: h.storage })
  restored.api.restorePlayerForIdentity()
  assert.equal(restored.state.currentTrack.id, 'second')
  assert.equal(restored.state.currentTime, 0)
})

test('missing native position resets a switched track while retaining the same track position', () => {
  const h = harness({ native: true })
  h.api.restorePlayerForIdentity()
  h.api.playQueue([track('first'), track('second')])
  h.tick(73)
  h.audio.currentTime = undefined
  h.api.syncFromBackgroundAudio()
  assert.equal(h.state.currentTime, 73)
  h.audio.src = track('second').audioUrl
  h.api.syncFromBackgroundAudio()
  assert.equal(h.state.currentTime, 0)
})

test('playing a track outside the queue creates a correctly selected single track queue', () => {
  const h = harness()
  h.api.playQueue([track('first'), track('second'), track('third')])
  h.api.playTrack(track('detail'))
  assert.deepEqual(plain(h.state.queue.map(item => item.id)), ['detail'])
  assert.equal(h.state.queueIndex, 0)
  h.api.nextTrack()
  assert.equal(h.state.currentTrack.id, 'detail')
})

test('an explicit queue missing the requested track still selects the requested track', () => {
  const h = harness()
  h.api.playTrack(track('detail'), [track('first'), track('second')])
  assert.equal(h.state.queue[h.state.queueIndex]?.id, 'detail')
})

test('playing a queued track retains queue ordering and selects its existing index', () => {
  const h = harness()
  h.api.playQueue([track('first'), track('second'), track('third')])
  h.api.playTrack(track('second'))
  assert.deepEqual(plain(h.state.queue.map(item => item.id)), ['first', 'second', 'third'])
  assert.equal(h.state.queueIndex, 1)
})

test('progress writes have bounded size with 5000 tracks and restore the latest position', () => {
  const h = harness()
  let queueReads = 0
  const queue = Array.from({ length: 5000 }, (_, index) => {
    const value = track(String(index)), audioUrl = value.audioUrl
    Object.defineProperty(value, 'audioUrl', { enumerable: true, get() { queueReads++; return audioUrl } })
    return value
  })
  h.api.playQueue(queue)
  queueReads = 0
  h.writes.length = 0
  for (let index = 1; index <= 11; index++) h.tick(index)
  assert.equal(h.writes.length, 11)
  assert.equal(queueReads, 0, 'progress saves must not inspect track fields in the queue')
  assert.ok(h.writes.every(write => write.value.length < 300), 'time updates must not serialize any track or queue')
  h.api.flushPlayerState()
  assert.ok(h.writes.at(-1).value.length < 300, 'background flush must also write only progress')
  const restored = harness({ storage: h.storage })
  restored.api.restorePlayerForIdentity()
  assert.equal(restored.state.queue.length, 5000)
  assert.equal(restored.state.currentTime, 11)
})

test('legacy scoped snapshots restore and migrate on the next save', () => {
  const first = track('first'), second = track('second')
  const h = harness({ storage: new Map([[stateKey, JSON.stringify({ track: second, queue: [first, second], queueIndex: 1, currentTime: 27, playMode: 'shuffle' })]]) })
  h.api.restorePlayerForIdentity()
  assert.equal(h.state.currentTrack.id, 'second')
  assert.equal(h.state.currentTime, 27)
  assert.equal(h.state.playMode, 'shuffle')
  h.api.seek(42)
  const restored = harness({ storage: h.storage })
  restored.api.restorePlayerForIdentity()
  assert.equal(restored.state.currentTime, 42)
  assert.equal(restored.state.queueIndex, 1)
  assert.equal(restored.state.playMode, 'shuffle')
})

test('progress from another snapshot is ignored after a queue replacement', () => {
  const h = harness()
  h.api.playTrack(track('first'))
  h.tick(73)
  const oldProgress = h.storage.get(`${stateKey}:progress`)
  h.api.playTrack(track('second'))
  h.storage.set(`${stateKey}:progress`, oldProgress)
  const restored = harness({ storage: h.storage })
  restored.api.restorePlayerForIdentity()
  assert.equal(restored.state.currentTrack.id, 'second')
  assert.equal(restored.state.currentTime, 0)
})
