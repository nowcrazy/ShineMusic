import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'

const source = fs.readFileSync(new URL('../src/services/import-upload-batches.ts', import.meta.url), 'utf8')
const exports = {}
vm.runInNewContext(ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } }).outputText, { exports })
const { planImportUploadBatches: plan, sendImportUploadBatches: send } = exports
const mib = 1024 * 1024
const audio = (index, size = 70 * mib) => ({ name: `歌手 - 歌曲${index}.flac`, size })
const lyric = index => ({ name: `歌手 - 歌曲${index}.lrc`, size: 2000 })

test('20 songs of 70 MiB and reversed lyrics become two intact batches', () => {
  const files = [...Array.from({ length: 20 }, (_, i) => lyric(19 - i)), ...Array.from({ length: 20 }, (_, i) => audio(i))]
  const batches = plan(files)
  assert.equal(batches.length, 2)
  for (const batch of batches) {
    assert.equal(batch.length, 20)
    assert.equal(batch.filter(file => file.name.endsWith('.flac')).length, 10)
    for (const file of batch.filter(file => file.name.endsWith('.flac')))
      assert.ok(batch.some(candidate => candidate.name === file.name.replace('.flac', '.lrc')))
  }
})

test('byte limit splits before count limit and reserves multipart space', () => {
  const files = Array.from({ length: 5 }, (_, i) => audio(i, 250 * mib))
  const batches = plan(files)
  assert.equal(batches.length, 2)
  assert.equal(batches[0].length, 4)
  assert.equal(batches[1].length, 1)
  const tight = plan([audio(1, 40), lyric(1), audio(2, 40)], { maxFilesPerBatch: 10, maxFileSizeBytes: 10000, maxBatchSizeBytes: mib + 2050 })
  assert.equal(tight.length, 2)
})

test('validation rejects oversized, empty, orphan and ambiguous selections before any upload', () => {
  for (const files of [[audio(1, 251 * mib)], [audio(1, 0)], [lyric(1)], [audio(1), { ...lyric(1), size: NaN }], [audio(1), { ...lyric(1), size: -1 }], [audio(1), audio(1), lyric(1)], [audio(1), lyric(1), { ...lyric(1), name: '歌手 - 歌曲1.txt' }]])
    assert.throws(() => plan(files))
})

test('first failed batch stops sending and preserves only unconfirmed files', async () => {
  const batches = plan(Array.from({ length: 21 }, (_, i) => audio(i)))
  let calls = 0
  const failure = new Error('network unavailable')
  const result = await send(batches, async () => { if (++calls === 2) throw failure; return { id: 'accepted' } })
  assert.equal(calls, 2)
  assert.equal(result.completed.length, 1)
  assert.equal(result.remaining.length, 11)
  assert.equal(result.remaining[0], batches[1][0])
  assert.equal(result.error, failure)
})

test('complete upload reports progress and leaves no remaining files', async () => {
  const progress = []
  const result = await send([[audio(1)], [audio(2)]], async files => files[0].name, (done, total) => progress.push([done, total]))
  assert.equal(result.completed.length, 2)
  assert.equal(result.remaining.length, 0)
  assert.deepEqual(progress, [[0, 2], [1, 2], [2, 2]])
})
