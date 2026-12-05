/** Exercise the actual TypeScript parser, following the service test VM pattern. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'

const file = new URL('../src/utils/lyrics.ts', import.meta.url)
const compiled = ts.transpileModule(fs.readFileSync(file, 'utf8'), {
  compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  reportDiagnostics: true,
})
assert.equal(compiled.diagnostics?.length ?? 0, 0, 'parser must transpile without diagnostics')
const module = { exports: {} }
vm.runInNewContext(`(function(module,exports){${compiled.outputText}\n})`, {}, { filename: file.pathname })(module, module.exports)
const { parseLrc, findActiveLyricIndex, isChineseLyric, getBilingualLyricPairs, buildBilingualLyricLines } = module.exports
// Normalize VM objects into this realm for strict structural assertions.
const parse = content => JSON.parse(JSON.stringify(parseLrc(content)))
const plain = value => JSON.parse(JSON.stringify(value))
const originalLyric = (fields = {}) => ({
  id: 'original-1', trackId: 'track-1', language: 'en', format: 'lrc',
  content: '[00:10.00]Hello\n[00:20.00]Goodbye', isDefault: true,
  role: 'original', translationOfLyricId: null, updatedAtUtc: '2026-12-05T00:00:00Z', ...fields,
})
const translatedLyric = (fields = {}) => originalLyric({
  id: 'translation-1', language: 'zh-CN', role: 'translation', isDefault: false,
  translationOfLyricId: 'original-1', content: '[00:10.00]你好\n[00:20.00]再见', ...fields,
})

test('expands multiple timestamps, sorts rows, and reads decimal fractions as seconds', () => {
  assert.deepEqual(parse('[01:02.345][00:03.4]repeat\n[00:01.05]early\n[00:03]whole'), [
    { time: 1.05, text: 'early' },
    { time: 3, text: 'whole' },
    { time: 3.4, text: 'repeat' },
    { time: 62.345, text: 'repeat' },
  ])
})

test('applies the last valid file-wide offset regardless of tag position', () => {
  assert.deepEqual(parse('[offset:999]\n[00:01]first\n[00:04]second\n[offset:-1500]\n[offset:bad]'), [
    { time: 0, text: 'first' },
    { time: 2.5, text: 'second' },
  ])
  assert.deepEqual(parse('[00:00]start\n[OFFSET:+250]'), [{ time: .25, text: 'start' }])
})

test('ignores metadata, untimed text, and malformed timestamps without creating NaN rows', () => {
  const content = '[ar:Artist]\n[ti:Title]\nuntimed\n[00:60]invalid seconds\n[00:xx]bad\n[-1:02]negative\n[00:01.1234]too precise\n[00:02][00:xx]broken prefix\n[00:03]valid'
  assert.deepEqual(parse(content), [{ time: 3, text: 'valid' }])
  assert.deepEqual(parse(''), [])
  assert.deepEqual(parse('plain lyrics only'), [])
})

test('handles BOM, CRLF, lone CR, blank timed rows, and literal HTML without trimming lyric whitespace', () => {
  assert.deepEqual(parse('\uFEFF[00:00]  spaced  \r\n[00:01]\r[00:02]<img src=x onerror=alert(1)>'), [
    { time: 0, text: '  spaced  ' },
    { time: 1, text: '' },
    { time: 2, text: '<img src=x onerror=alert(1)>' },
  ])
})

test('active lookup handles boundaries, duplicate times, pauses, and seeking backwards', () => {
  const lines = parseLrc('[00:02]first\n[00:05]a\n[00:05]b\n[00:10]last')
  for (const [time, expected] of [[0, -1], [2, 0], [4.999, 0], [5, 2], [5, 2], [100, 3], [3, 0], [-1, -1]]) {
    assert.equal(findActiveLyricIndex(lines, time), expected, `at ${time}s`)
  }
  for (const time of [NaN, Infinity, -Infinity]) assert.equal(findActiveLyricIndex(lines, time), -1)
  assert.equal(findActiveLyricIndex([], 10), -1)
})

test('binary search agrees with a reference scan across a long timeline and arbitrary seeks', () => {
  const lines = Array.from({ length: 10000 }, (_, index) => ({ time: Math.floor(index / 3) * .5, text: String(index) }))
  for (const time of [-.1, 0, .25, .5, 12.5, 100.1, 1666.5, 2000, 50, 1]) {
    let expected = -1
    for (let index = 0; index < lines.length && lines[index].time <= time; index++) expected = index
    assert.equal(findActiveLyricIndex(lines, time), expected)
  }
})

test('bilingual versions require explicit case-insensitive links within the same track', () => {
  const original = originalLyric()
  const matching = translatedLyric({ translationOfLyricId: 'ORIGINAL-1', trackId: 'TRACK-1' })
  const candidates = [
    translatedLyric({ id: 'unlinked', translationOfLyricId: null }),
    translatedLyric({ id: 'wrong-original', translationOfLyricId: 'another-original' }),
    translatedLyric({ id: 'wrong-track', trackId: 'track-2' }),
    translatedLyric({ id: 'blank-translation', content: ' \n ' }),
    original, matching,
  ]
  const pairs = getBilingualLyricPairs(candidates)
  assert.equal(pairs.length, 1)
  assert.equal(pairs[0].original, original)
  assert.equal(pairs[0].translation, matching)
  assert.deepEqual(plain(getBilingualLyricPairs([translatedLyric()])), [])
  assert.deepEqual(plain(getBilingualLyricPairs([originalLyric({ content: ' ' }), translatedLyric()])), [])
})

test('bilingual choices prioritize default foreign originals and exclude non-Chinese translations without mutating versions', () => {
  const original = Object.freeze(originalLyric())
  const other = Object.freeze(originalLyric({ id: 'original-2', isDefault: false }))
  const chinese = Object.freeze(translatedLyric())
  const japanese = Object.freeze(translatedLyric({ id: 'japanese', language: 'ja' }))
  const otherChinese = Object.freeze(translatedLyric({ id: 'other-chinese', translationOfLyricId: 'original-2' }))
  const candidates = Object.freeze([otherChinese, japanese, other, chinese, original])
  assert.deepEqual(plain(getBilingualLyricPairs(candidates).map(pair => pair.translation.id)), ['translation-1', 'other-chinese'])
  assert.equal(candidates[0], otherChinese)
  assert.equal(candidates[4], original)
})

test('bilingual playback groups simultaneous lines and pairs effective timestamps after offsets', () => {
  const original = Object.freeze(originalLyric({ content: '[00:10.00]Hello\n[00:10.000]World\n[00:15.00]No translation\n[00:20.00]Goodbye' }))
  const translated = Object.freeze(translatedLyric({ content: '[offset:+100]\n[00:09.90]你好\n[00:09.900]世界\n[00:19.90]再见\n[00:24.90]额外译文' }))
  assert.deepEqual(plain(buildBilingualLyricLines(original, translated)), [
    { time: 10, text: 'Hello\nWorld', translatedText: '你好\n世界', translationTime: 10 },
    { time: 15, text: 'No translation' },
    { time: 20, text: 'Goodbye', translatedText: '再见', translationTime: 20 },
  ])
  assert.ok(original.content.includes('[00:10.000]World'))
  assert.ok(translated.content.includes('[00:24.90]额外译文'))
})

test('missing or wrongly associated translations never remove or overwrite the original timeline', () => {
  const original = originalLyric()
  const expected = [{ time: 10, text: 'Hello' }, { time: 20, text: 'Goodbye' }]
  for (const translation of [null, translatedLyric({ translationOfLyricId: null }), translatedLyric({ translationOfLyricId: 'other' }), translatedLyric({ trackId: 'other' }), translatedLyric({ role: 'original' })]) {
    assert.deepEqual(plain(buildBilingualLyricLines(original, translation)), expected)
  }
  assert.deepEqual(plain(buildBilingualLyricLines(null, translatedLyric())), [])
})

test('unique rounding differences up to 30ms can align but shifted timelines cannot', () => {
  assert.deepEqual(plain(buildBilingualLyricLines(originalLyric(), translatedLyric({ content: '[00:10.030]你好\n[00:22.00]再见' }))), [
    { time: 10, text: 'Hello', translatedText: '你好', translationTime: 10.03 }, { time: 20, text: 'Goodbye' },
  ])
  assert.equal(buildBilingualLyricLines(originalLyric(), translatedLyric({ content: '[00:10.031]太远' }))[0].translatedText, undefined)
})

test('ambiguous rounding never guesses by line order while exact matches remain safe', () => {
  const original = originalLyric({ content: '[00:10.00]First\n[00:10.04]Second' })
  const ambiguous = translatedLyric({ content: '[00:10.02]不确定' })
  assert.equal(buildBilingualLyricLines(original, ambiguous).some(line => line.translatedText), false)
  const multipleCandidates = translatedLyric({ content: '[00:09.98]甲\n[00:10.02]乙' })
  assert.equal(buildBilingualLyricLines(originalLyric(), multipleCandidates).some(line => line.translatedText), false)
  const exact = translatedLyric({ content: '[00:10.00]第一句\n[00:10.04]第二句' })
  assert.deepEqual(plain(buildBilingualLyricLines(original, exact).map(line => line.translatedText)), ['第一句', '第二句'])
})

test('pure text stays unsynchronized and empty timed translations do not create sung text', () => {
  assert.deepEqual(plain(buildBilingualLyricLines(originalLyric({ format: 'plain', content: 'Hello\nGoodbye' }), translatedLyric())), [])
  const original = originalLyric()
  for (const translation of [translatedLyric({ format: 'plain', content: '你好\n再见' }), translatedLyric({ content: '[00:10.00]  \n[00:20.00]' })]) {
    assert.deepEqual(plain(buildBilingualLyricLines(original, translation)), [{ time: 10, text: 'Hello' }, { time: 20, text: 'Goodbye' }])
  }
})

test('matched translation identity preserves repeated unmatched text at nearby timestamps', () => {
  const original = originalLyric({ content: '[00:01.000]Hello' })
  const translated = translatedLyric({ content: '[00:01.000]你好\n[00:01.020]你好' })
  const lines = buildBilingualLyricLines(original, translated)
  assert.deepEqual(plain(lines), [{ time: 1, text: 'Hello', translatedText: '你好', translationTime: 1 }])
  const consumed = new Set(lines.filter(line => line.translationTime !== undefined).map(line => Math.round(line.translationTime * 1000)))
  const unmatched = buildBilingualLyricLines(translated, null).filter(line => !consumed.has(Math.round(line.time * 1000)))
  assert.deepEqual(plain(unmatched), [{ time: 1.02, text: '你好' }])
})

test('Chinese detection trusts explicit Chinese dialects and foreign language tags over text', () => {
  for (const language of ['zh', 'zh-CN', 'zh-Hant', 'ZH_HK', 'cmn', 'cmn-Hans-CN', 'yue-HK', 'wuu', 'nan', 'hak', 'zho', 'chi']) {
    assert.equal(isChineseLyric(originalLyric({ language, content: '[00:01]Hello world' })), true, language)
  }
  for (const language of ['en', 'ja', 'ko', 'fr', 'de', 'es', 'ru', 'ar', 'th']) {
    assert.equal(isChineseLyric(originalLyric({ language, content: '[00:01]月光落在窗前' })), false, language)
  }
})

test('unlabelled Chinese detection uses a majority of sung letters and excludes Japanese, Korean, and LRC metadata', () => {
  for (const language of [null, '', 'und', 'unknown']) {
    assert.equal(isChineseLyric(originalLyric({ language, content: '[00:01]月光落在窗前' })), true)
    assert.equal(isChineseLyric(originalLyric({ language, content: '[00:01]Hello world' })), false)
    assert.equal(isChineseLyric(originalLyric({ language, content: '[ar:中文歌手]\n[ti:月光落在窗前]\n[00:01]Hello' })), false)
    assert.equal(isChineseLyric(originalLyric({ language, content: '[00:01]月光美麗な夜' })), false)
    assert.equal(isChineseLyric(originalLyric({ language, content: '[00:01]月光美麗 사랑' })), false)
  }
  assert.equal(isChineseLyric(originalLyric({ language: '', format: 'plain', content: '月光落在窗前\nhello' })), true)
  assert.equal(isChineseLyric(originalLyric({ language: '', format: 'plain', content: 'Hello 世界' })), false)
  assert.equal(isChineseLyric(originalLyric({ language: '', format: 'plain', content: '123 ♪ …' })), false)
})

test('all foreign originals can pair with Chinese translations while Chinese songs remain monolingual', () => {
  for (const language of ['en', 'ja', 'ko', 'fr', 'de', 'es', 'ru', 'ar', 'th', '', null, 'und']) {
    assert.equal(getBilingualLyricPairs([originalLyric({ language }), translatedLyric()]).length, 1, String(language))
  }
  for (const language of ['zh', 'zh-CN', 'zh-Hant', 'cmn', 'yue-HK', '', null, 'und']) {
    const original = originalLyric({ language, content: '[00:01]月光落在窗前' })
    assert.equal(getBilingualLyricPairs([original, translatedLyric()]).length, 0, String(language))
  }
  assert.equal(getBilingualLyricPairs([originalLyric(), translatedLyric({ language: '', content: '[00:10]你好\n[00:20]再见' })]).length, 1)
  assert.equal(getBilingualLyricPairs([originalLyric(), translatedLyric({ language: 'en', content: '[00:10]你好' })]).length, 0)
})
