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

function playerHarness() {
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
    uni: { removeStorageSync() {}, setStorageSync() {}, createInnerAudioContext: () => audio },
  }, { filename: playerFilename })
  return {
    api: module.exports, state: module.exports.usePlayer().state, requests,
    changeIdentity() { scope = 'server-2:user-2'; identityChanged() },
  }
}

const track = id => ({ id, title: id, artist: 'Artist', album: '', duration: 100, cover: '', audioUrl: `https://music.test/api/v1/tracks/${id}/stream` })
const settleLyrics = async () => { await Promise.resolve(); await Promise.resolve() }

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
function playerViewHarness() {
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
  const labels = {
    'player.translationShort': '译', 'player.hideTranslation': '隐藏中文翻译',
    'player.showTranslation': '显示中文翻译', 'player.translationUnsynced': '中文翻译（未同步部分请对照阅读）',
  }
  const module = { exports: {} }
  const deps = {
    vue,
    'vue-i18n': { useI18n: () => ({ t: key => labels[key] ?? key }) },
    'lucide-vue-next': new Proxy({}, { get: () => () => null }),
    '@/services/player': { usePlayer: () => ({ state, setEqPreset() {} }), playerExpanded: vue.ref(true) },
    '@/services/eq-presets': { EQ_PRESETS: [] },
    '@/services/library': { favoriteIds: vue.ref(new Set()) },
    '@/services/feedback': {}, '@/services/session': {},
    '@/utils/format': { formatTime: seconds => String(seconds) },
    '@/utils/lyrics': { selectPlaybackLyrics, parseLyricLines, buildBilingualLyricLines },
    './CoverArt.vue': { default: () => null },
  }
  const query = { select() { return query }, boundingClientRect() { return query }, exec(callback) { callback?.([]) } }
  vm.runInNewContext(source, {
    module, exports: module.exports,
    require: name => { assert.ok(deps[name], `Unexpected SFC dependency: ${name}`); return deps[name] },
    uni: { getStorageSync() {}, getSystemInfoSync: () => ({ windowWidth: 390, windowHeight: 844 }), createSelectorQuery: () => query },
    setTimeout, clearTimeout,
  }, { filename })
  const node = (type, text = '') => ({ type, text, children: [], props: {}, parent: null })
  const renderer = vue.createRenderer({
    createElement: type => node(type), createText: text => node('#text', text), createComment: text => node('#comment', text),
    setText: (node, text) => { node.text = text },
    setElementText: (node, text) => { node.text = text; node.children = [] },
    patchProp: (node, key, previous, value) => { node.props[key] = value },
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
  app.mount(root)
  const nodes = () => {
    const result = []
    const visit = node => { result.push(node); node.children.forEach(visit) }
    visit(root)
    return result
  }
  return { state, app, nodes, text: () => nodes().filter(node => node.type !== '#comment').map(node => node.text).join('\n') }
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
