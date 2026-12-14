/** Bilingual lyric selection and timing regressions against the real TypeScript utility. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import ts from 'typescript'
import { compileScript, parse } from '@vue/compiler-sfc'
import * as vue from 'vue'

const filename = fileURLToPath(new URL('../src/utils/lyrics.ts', import.meta.url))
const { outputText } = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
  fileName: filename,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
})
const module = { exports: {} }
vm.runInNewContext(outputText, { module, exports: module.exports }, { filename })
const { selectPlaybackLyrics, parseLyricLines, buildBilingualLyricLines } = module.exports
const plain = value => JSON.parse(JSON.stringify(value))
const lyric = (fields = {}) => ({
  id: 'original-1', trackId: 'track-1', language: 'en', role: 'original',
  translationOfLyricId: null, format: 'lrc', content: '[00:10.00]Hello\n[00:20.00]Goodbye',
  isDefault: true, updatedAtUtc: '2026-11-26T00:00:00Z', ...fields,
})
const translation = fields => lyric({
  id: 'translation-1', language: 'zh-CN', role: 'translation',
  translationOfLyricId: 'original-1', isDefault: false,
  content: '[00:10.00]你好\n[00:20.00]再见', ...fields,
})

test('selects the default original and only its explicitly linked Chinese translation', () => {
  const original = lyric()
  const matching = translation({ translationOfLyricId: 'ORIGINAL-1' })
  const result = selectPlaybackLyrics([
    translation({ id: 'wrong-default', isDefault: true, translationOfLyricId: 'other-original' }),
    lyric({ id: 'other-original', isDefault: false }),
    translation({ id: 'unlinked', translationOfLyricId: null }),
    translation({ id: 'wrong-language', language: 'ja' }),
    original, matching,
  ])
  assert.equal(result.original, original)
  assert.equal(result.translation, matching)
})

test('legacy original lyrics remain playable and unrelated Chinese versions are not auto-paired', () => {
  const original = lyric({ role: undefined, translationOfLyricId: undefined })
  assert.equal(selectPlaybackLyrics([original, translation({ translationOfLyricId: null })]).original, original)
  assert.equal(selectPlaybackLyrics([original, translation({ translationOfLyricId: null })]).translation, null)
  assert.deepEqual(plain(selectPlaybackLyrics([translation()])), { original: null, translation: null })
})

test('groups simultaneous lines and repeated LRC tags, respects precision and offsets', () => {
  const content = '[ti:Song][ar:Artist]\n[offset:+250]\n[00:10.1] [00:20.01]First\n[00:10.100]Second\n[00:10.100]First\n[00:21:123]Last\n[00:22.00]'
  assert.deepEqual(plain(parseLyricLines(content, 'lrc')), [
    { time: 10.35, text: 'First\nSecond' },
    { time: 20.26, text: 'First' },
    { time: 21.373, text: 'Last' },
    { time: 22.25, text: '' },
  ])
})

test('negative offsets are applied without negative seek targets or metadata text', () => {
  assert.deepEqual(plain(parseLyricLines('[offset:-1500]\n[ar:Artist]\n[00:01.00]Start\n[00:02.50]Next\n[00:99.00]Bad', 'lrc')), [
    { time: 0, text: 'Start' }, { time: 1, text: 'Next' },
  ])
})

test('pairs by effective time rather than line index, preserving missing and repeated lines', () => {
  const original = lyric({ content: '[00:10.00]A\n[00:10.00]B\n[00:15.00]Missing translation\n[00:20.00]C' })
  const translated = translation({ content: '[offset:+100]\n[00:09.90]甲\n[00:09.90]乙\n[00:19.90]丙' })
  assert.deepEqual(plain(buildBilingualLyricLines(original, translated)), [
    { time: 10, text: 'A\nB', translatedText: '甲\n乙' },
    { time: 15, text: 'Missing translation' },
    { time: 20, text: 'C', translatedText: '丙' },
  ])
})

test('permits tiny unique rounding differences but does not shift an entire wrong timeline', () => {
  const lines = buildBilingualLyricLines(lyric(), translation({ content: '[00:10.02]你好\n[00:22.00]再见' }))
  assert.equal(lines[0].translatedText, '你好')
  assert.equal(lines[1].translatedText, undefined)
})

test('does not guess between nearby timestamps or force pure text into timed lines', () => {
  const original = lyric({ content: '[00:10.00]A\n[00:10.04]B' })
  const ambiguous = translation({ content: '[00:10.02]不确定' })
  assert.equal(buildBilingualLyricLines(original, ambiguous).some(line => line.translatedText), false)
  assert.equal(buildBilingualLyricLines(lyric(), translation({ format: 'plain', content: '你好\n再见' })).some(line => line.translatedText), false)
  assert.deepEqual(plain(parseLyricLines('One\n\nTwo', 'plain')), [{ time: -1, text: 'One' }, { time: -1, text: 'Two' }])
})

const playerFilename = fileURLToPath(new URL('../src/services/player.ts', import.meta.url))
const playerSource = ts.transpileModule(fs.readFileSync(playerFilename, 'utf8'), {
  fileName: playerFilename,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
}).outputText

function playerHarness({ webAudio, snapshot } = {}) {
  let scope = 'server-1:user-1'
  let identityChanged
  const requests = []
  const module = { exports: {} }
  const audio = { onTimeUpdate() {}, onEnded() {}, onError() {}, play() {}, pause() {}, seek() {}, stop() {} }
  const dependencies = {
    vue: { reactive: value => value, readonly: value => value, ref: value => ({ value }) },
    './catalog': {
      getTrackLyrics(trackId) {
        return new Promise(resolve => requests.push({ trackId, resolve }))
      },
      checkTrackExists: async () => true,
    },
    '@/utils/lyrics': { selectPlaybackLyrics },
    './http': {
      captureApiContext: () => ({ scope }), isApiContextCurrent: context => context.scope === scope,
      currentApiBase: () => 'https://music.test',
      subscribeApiContextChange: callback => { identityChanged = callback },
    },
    './tokens': { getAccessToken: () => null },
    './feedback': { reportPlayEvent() {} },
    './eq-presets': { EQ_PRESETS: [{ id: 'flat', bands: [] }], findEqPreset: () => ({ bands: [] }) },
    './music-notification': { resetMusicNotification() {} },
  }
  vm.runInNewContext(playerSource, {
    module, exports: module.exports, require: name => {
      assert.ok(dependencies[name], `Unexpected dependency: ${name}`)
      return dependencies[name]
    },
    URL, setTimeout, clearTimeout,
    window: webAudio ? { AudioContext: class {
      createMediaElementSource() { return { connect() {}, disconnect() {} } }
    } } : undefined,
    Audio: function () { return webAudio },
    uni: {
      removeStorageSync() {}, setStorageSync() {}, getStorageSync: () => JSON.stringify(snapshot),
      createInnerAudioContext: () => audio,
    },
  }, { filename: playerFilename })
  return {
    api: module.exports, state: module.exports.usePlayer().state, requests,
    changeIdentity() { scope = 'server-2:user-2'; identityChanged() },
  }
}

const track = id => ({ id, title: id, artist: 'Artist', album: '', duration: 100, cover: '', audioUrl: `https://music.test/api/v1/tracks/${id}/stream` })
const settleLyrics = async () => { await Promise.resolve(); await Promise.resolve() }

function deferredResume() {
  const first = track('first'), second = track('second')
  const media = Object.assign(new EventTarget(), {
    HAVE_METADATA: 1, readyState: 0, duration: 100, currentTime: 0,
    async play() {}, pause() {}, removeAttribute() {}, load() {},
    metadata() {
      this.readyState = this.HAVE_METADATA
      this.dispatchEvent(new Event('loadedmetadata'))
      this.dispatchEvent(new Event('timeupdate'))
    },
  })
  const { api, state } = playerHarness({
    webAudio: media, snapshot: { track: first, queue: [first, second], queueIndex: 0, currentTime: 27 },
  })
  api.restorePlayerForIdentity()
  api.togglePlayback()
  media.dispatchEvent(new Event('timeupdate'))
  assert.equal(state.currentTime, 27, 'an early empty update must not erase the restored position')
  return { api, state, media }
}

test('H5 cold resume and explicit seeks wait for metadata, with the latest position winning', () => {
  const first = deferredResume()
  first.media.metadata()
  assert.equal(first.media.currentTime, 27)
  const { api, state, media } = deferredResume()
  api.seek(13)
  api.seek(41)
  media.metadata()
  assert.equal(media.currentTime, 41)
  assert.equal(state.currentTime, 41)
  api.playFromQueue(0)
  assert.equal(media.currentTime, 0)
})

test('H5 replay, queue navigation and stop cancel a pending resume', () => {
  for (const action of ['playFromQueue', 'nextTrack', 'previousTrack', 'stopPlayback']) {
    const { api, media, state } = deferredResume()
    api[action](0)
    media.metadata()
    assert.equal(media.currentTime, 0, action)
    assert.equal(state.currentTime, 0, action)
    assert.equal(state.currentTrack.id, action === 'nextTrack' || action === 'previousTrack' ? 'second' : 'first')
  }
})

test('player clears both lyric versions immediately and ignores late results from a previous play', async () => {
  const h = playerHarness()
  h.api.playTrack(track('track-1'))
  h.requests[0].resolve([lyric(), translation()])
  await settleLyrics()
  assert.equal(h.state.currentTranslation.id, 'translation-1')
  h.api.playTrack(track('track-2'))
  assert.equal(h.state.currentLyric, null)
  assert.equal(h.state.currentTranslation, null)
  h.api.playTrack(track('track-1'))
  h.requests[2].resolve([lyric({ id: 'new-original' })])
  await settleLyrics()
  h.requests[1].resolve([lyric({ id: 'late-other' }), translation()])
  await settleLyrics()
  assert.equal(h.state.currentLyric.id, 'new-original')
  assert.equal(h.state.currentTranslation, null)
})

test('late lyric responses cannot restore private text after server/user identity changes', async () => {
  const h = playerHarness()
  h.api.playTrack(track('track-1'))
  h.changeIdentity()
  h.requests[0].resolve([lyric(), translation()])
  await settleLyrics()
  assert.equal(h.state.currentTrack, null)
  assert.equal(h.state.currentLyric, null)
  assert.equal(h.state.currentTranslation, null)
})

/** Render the actual SFC without a browser so its v-if branches and tap handlers are exercised. */
function playerViewHarness({ measureLyrics = false } = {}) {
  let clock = 0
  let timerId = 0
  const timers = new Map()
  const fakeSetTimeout = (callback, delay = 0) => {
    const id = ++timerId
    timers.set(id, { callback, at: clock + delay })
    return id
  }
  const flush = async () => {
    // Centering may wait for both the spacer and scroll-top bindings to render.
    for (let i = 0; i < 20; i++) await vue.nextTick()
  }
  const advance = async milliseconds => {
    const until = clock + milliseconds
    while (true) {
      const next = [...timers].filter(([, timer]) => timer.at <= until).sort((left, right) => left[1].at - right[1].at)[0]
      if (!next) break
      clock = next[1].at
      timers.delete(next[0])
      next[1].callback()
      await flush()
    }
    clock = until
    await flush()
  }
  let actualScrollTop = 0
  let contentTranslation = 0
  let scrollCommands = 0
  let lyricViewportHeight = 240
  const filename = fileURLToPath(new URL('../src/components/PlayerBar.vue', import.meta.url))
  const { descriptor } = parse(fs.readFileSync(filename, 'utf8'), { filename })
  const compiled = compileScript(descriptor, {
    id: 'player-bilingual-test', inlineTemplate: true,
    templateOptions: { compilerOptions: { isCustomElement: tag => ['view', 'text', 'scroll-view'].includes(tag) } },
  })
  const source = ts.transpileModule(compiled.content, {
    fileName: filename + '.ts',
    compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
  }).outputText
  const state = vue.reactive({
    currentTrack: track('track-1'), currentLyric: lyric(), currentTranslation: translation(),
    currentTime: 10, isPlaying: false, eqPreset: 'flat', eqSupported: false,
    queue: [], queueIndex: 0, playMode: 'order',
  })
  const currentTheme = vue.ref('glass')
  const labels = {
    'player.translationShort': '译', 'player.hideTranslation': '隐藏中文翻译',
    'player.showTranslation': '显示中文翻译', 'player.translationUnsynced': '中文翻译（未同步部分请对照阅读）',
  }
  const module = { exports: {} }
  const expanded = vue.ref(true)
  const deps = {
    vue,
    'vue-i18n': { useI18n: () => ({ t: key => labels[key] ?? key }) },
    'lucide-vue-next': new Proxy({}, { get: () => () => null }),
    '@/services/player': {
      usePlayer: () => ({ state, setEqPreset() {} }), playerExpanded: expanded,
      seek: seconds => { state.currentTime = seconds },
    },
    '@/services/eq-presets': { EQ_PRESETS: [] },
    '@/services/theme': { currentTheme },
    '@/services/library': { favoriteIds: vue.ref(new Set()) },
    '@/services/feedback': {}, '@/services/session': {},
    '@/utils/format': { formatTime: seconds => String(seconds) },
    '@/utils/lyrics': { selectPlaybackLyrics, parseLyricLines, buildBilingualLyricLines },
    './CoverArt.vue': { default: () => null },
  }
  const hasClass = (node, name) => String(node.props.class ?? '').split(' ').includes(name)
  const viewport = () => nodes().find(node => hasClass(node, 'lyric-view'))
  const measure = selector => {
    if (!measureLyrics || !viewport()) return null
    if (selector === '.lyric-view') return { top: 100, height: lyricViewportHeight, width: 320, left: 0 }
    const spacer = nodes().find(node => hasClass(node, 'lyric-spacer'))
    const pad = Number.parseFloat(spacer?.props.style?.height ?? '0')
    if (selector === '.lyric-view .lyric-spacer') {
      return { top: 100 - actualScrollTop + contentTranslation, height: pad, width: 320, left: 0 }
    }
    const match = selector.match(/^#lyric-line-(\d+)$/)
    if (!match) return null
    return { top: 100 + pad + Number(match[1]) * 80 - actualScrollTop + contentTranslation, height: 80, width: 320, left: 0 }
  }
  const createQuery = () => {
    let selector
    const requests = []
    const query = {
      select(value) { selector = value; return query },
      boundingClientRect(callback) { requests.push({ selector, callback }); return query },
      scrollOffset(callback) { requests.push({ selector, callback, scrollOffset: true }); return query },
      exec(callback) {
        const results = requests.map(request => {
          const rect = request.scrollOffset ? { scrollTop: actualScrollTop } : measure(request.selector)
          request.callback?.(rect)
          return rect
        })
        callback?.(results)
      },
    }
    return query
  }
  vm.runInNewContext(source, {
    module, exports: module.exports,
    require: name => { assert.ok(deps[name], `Unexpected SFC dependency: ${name}`); return deps[name] },
    uni: { getStorageSync() {}, getSystemInfoSync: () => ({ windowWidth: 390, windowHeight: 844 }), createSelectorQuery: createQuery },
    setTimeout: fakeSetTimeout, clearTimeout: id => timers.delete(id),
  }, { filename })
  const node = (type, text = '') => ({ type, text, children: [], props: {}, parent: null })
  const renderer = vue.createRenderer({
    createElement: type => node(type), createText: text => node('#text', text), createComment: text => node('#comment', text),
    setText: (node, text) => { node.text = text },
    setElementText: (node, text) => { node.text = text; node.children = [] },
    patchProp: (node, key, previous, value) => {
      node.props[key] = value
      if (measureLyrics && key === 'scroll-top' && value !== previous) {
        contentTranslation = 0 // Model the previous animation settling on the new command.
        actualScrollTop = value
        scrollCommands++
        node.props.onScroll?.({ detail: { scrollTop: value } })
      }
    },
    parentNode: node => node.parent,
    nextSibling: node => node.parent?.children[node.parent.children.indexOf(node) + 1] ?? null,
    insert(child, parent, anchor) {
      if (child.parent) child.parent.children.splice(child.parent.children.indexOf(child), 1)
      const index = anchor ? parent.children.indexOf(anchor) : -1
      if (index < 0) parent.children.push(child)
      else parent.children.splice(index, 0, child)
      child.parent = parent
    },
    remove(child) {
      if (child.parent) child.parent.children.splice(child.parent.children.indexOf(child), 1)
      child.parent = null
    },
  })
  const root = node('root')
  const app = renderer.createApp(module.exports.default)
  app.component('scroll-view', {
    setup(props, { attrs, slots }) { return () => vue.h('scroll-view', attrs, slots.default?.()) },
  })
  const nodes = () => {
    const result = []
    const visit = node => { result.push(node); node.children.forEach(visit) }
    visit(root)
    return result
  }
  app.mount(root)
  return {
    state, app, expanded, currentTheme, nodes, viewport, flush, advance, timers,
    get actualScrollTop() { return actualScrollTop },
    get scrollCommands() { return scrollCommands },
    get viewportHeight() { return lyricViewportHeight },
    resizeLyrics(height) { lyricViewportHeight = height },
    lineCenter(index) {
      const rect = measure(`#lyric-line-${index}`)
      return rect.top + rect.height / 2 - 100
    },
    manualScroll(top) {
      actualScrollTop = top
      viewport().props.onScroll({ detail: { scrollTop: top } })
    },
    scrollWithoutEvent(top) { actualScrollTop = top },
    animateContent(translation) { contentTranslation = translation },
    text: () => nodes().filter(node => node.type !== '#comment').map(node => node.text).join('\n'),
  }
}

test('the real player template shows and toggles synchronized and pure-text Chinese translations', async () => {
  const h = playerViewHarness()
  try {
    await vue.nextTick()
    assert.ok(h.text().includes('Hello'))
    assert.ok(h.text().includes('你好'))
    const hide = h.nodes().find(node => node.props['aria-label'] === '隐藏中文翻译')
    assert.equal(hide.type, 'button')
    assert.equal(hide.text, '译')
    hide.props.onTap()
    await vue.nextTick()
    assert.equal(h.text().includes('你好'), false)
    const show = h.nodes().find(node => node.props['aria-label'] === '显示中文翻译')
    show.props.onTap()
    h.state.currentTranslation = translation({ format: 'plain', content: '纯文本译文第一句\n纯文本译文第二句' })
    await vue.nextTick()
    assert.ok(h.text().includes('纯文本译文第一句\n纯文本译文第二句'))
    assert.ok(h.text().includes('中文翻译（未同步部分请对照阅读）'))
    h.nodes().find(node => node.props['aria-label'] === '隐藏中文翻译').props.onTap()
    await vue.nextTick()
    assert.equal(h.text().includes('纯文本译文第一句'), false)
    h.state.currentTranslation = null
    await vue.nextTick()
    assert.equal(h.nodes().some(node => ['显示中文翻译', '隐藏中文翻译'].includes(node.props['aria-label'])), false)
    assert.ok(h.text().includes('Hello'))
  } finally { h.app.unmount() }
})

async function scrollingPlayer() {
  const h = playerViewHarness({ measureLyrics: true })
  h.state.currentTranslation = null
  h.state.currentLyric = lyric({
    content: Array.from({ length: 8 }, (_, index) => `[00:${String(index * 10).padStart(2, '0')}.00]Line ${index}`)
      .join('\n').replace('[00:60.00]', '[01:00.00]').replace('[00:70.00]', '[01:10.00]'),
  })
  h.state.currentTime = 20
  await h.flush()
  return h
}

function assertCentered(h, index) {
  assert.ok(Math.abs(h.lineCenter(index) - h.viewportHeight / 2) <= 1,
    `Line ${index} center ${h.lineCenter(index)} should equal viewport center ${h.viewportHeight / 2}`)
}

test('lyric centering waits for spacer layout and handles first/last lines and resized viewports', async () => {
  const h = await scrollingPlayer()
  try {
    assertCentered(h, 2)
    h.state.currentTime = 0
    await h.flush()
    assertCentered(h, 0)
    h.state.currentTime = 70
    await h.flush()
    assertCentered(h, 7)
    h.resizeLyrics(400)
    // Translation visibility changes trigger a fresh layout measurement in the real view.
    h.state.currentTranslation = translation()
    await h.flush()
    h.nodes().find(node => node.props['aria-label'] === '隐藏中文翻译').props.onTap()
    await h.flush()
    assertCentered(h, 7)
  } finally { h.app.unmount() }
})

test('manual lyric browsing survives line changes and a held touch, then follows the newest line after idle', async () => {
  const h = await scrollingPlayer()
  try {
    h.viewport().props.onTouchstart()
    h.manualScroll(420)
    h.state.currentTime = 30
    await h.flush()
    assert.equal(h.actualScrollTop, 420)
    await h.advance(5_000)
    assert.equal(h.actualScrollTop, 420, 'holding a finger down must not start the return timer')
    h.viewport().props.onTouchend()
    await h.advance(1_500)
    h.manualScroll(460) // Momentum after touchend counts as continued browsing.
    await h.advance(2_999)
    assert.equal(h.actualScrollTop, 460)
    await h.advance(1)
    assertCentered(h, 3)
    assert.equal(h.state.isPlaying, false, 'returning to the lyric also works while paused')
  } finally { h.app.unmount() }
})

test('lyric centering uses the measured scroll offset when scroll events lag behind the rendered position', async () => {
  const h = await scrollingPlayer()
  try {
    assertCentered(h, 2)
    // Browser scroll anchoring and the App rendering bridge can move the viewport
    // before the matching scroll event reaches the component.
    h.scrollWithoutEvent(h.actualScrollTop + 60)
    h.state.currentTime = 30
    await h.flush()
    assertCentered(h, 3)
  } finally { h.app.unmount() }
})

test('centering during an in-flight smooth scroll cancels the shared content translation', async () => {
  const h = await scrollingPlayer()
  try {
    assertCentered(h, 2)
    // uni-scroll-view animates its content with a transform independently of
    // scrollTop. Both the top spacer and the lyric share this temporary shift.
    h.animateContent(-90)
    h.state.currentTime = 30
    await h.flush()
    assertCentered(h, 3)
  } finally { h.app.unmount() }
})

test('wheel browsing resets idle return and restores the same previously bound scroll target', async () => {
  const h = await scrollingPlayer()
  try {
    assertCentered(h, 2)
    const centeredTop = h.actualScrollTop
    h.viewport().props.onWheel()
    h.manualScroll(350)
    await h.advance(1_500)
    h.viewport().props.onWheel()
    h.manualScroll(400)
    await h.advance(2_999)
    assert.equal(h.actualScrollTop, 400)
    await h.advance(1)
    assert.equal(h.actualScrollTop, centeredTop)
    assertCentered(h, 2)
    const commands = h.scrollCommands
    await h.advance(6_000)
    assert.equal(h.scrollCommands, commands, 'programmatic scroll events must not restart a return loop')
  } finally { h.app.unmount() }
})

test('tapping a lyric resumes following immediately and closing or unmounting clears delayed returns', async () => {
  const h = await scrollingPlayer()
  try {
    h.viewport().props.onWheel()
    h.manualScroll(460)
    h.nodes().find(node => node.props.id === 'lyric-line-4').props.onTap()
    await h.flush()
    assert.equal(h.state.currentTime, 40)
    assertCentered(h, 4)
    await h.advance(600) // Let the lyric tap highlight expire.
    h.viewport().props.onWheel()
    h.manualScroll(100)
    h.expanded.value = false
    await h.flush()
    assert.equal(h.timers.size, 0)
    h.expanded.value = true
    await h.flush()
    assertCentered(h, 4)
    h.viewport().props.onTouchstart()
    h.manualScroll(200)
    h.viewport().props.onTouchcancel()
    h.app.unmount()
    assert.equal(h.timers.size, 0)
  } finally {
    if (h.viewport()) h.app.unmount()
  }
})
