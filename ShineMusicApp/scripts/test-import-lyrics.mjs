/** Execute the real review forms with mocked file/network boundaries. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import ts from 'typescript'
import { compileScript, parse } from '@vue/compiler-sfc'
import * as vue from 'vue'

const regionCategoryModule = { exports: {} }
const regionCategoryPath = fileURLToPath(new URL('../src/constants/region-category.ts', import.meta.url))
const regionCategoryCode = ts.transpileModule(fs.readFileSync(regionCategoryPath, 'utf8'), {
  fileName: regionCategoryPath,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
}).outputText
vm.runInNewContext(regionCategoryCode, {
  module: regionCategoryModule, exports: regionCategoryModule.exports,
}, { filename: regionCategoryPath })

function h5Source(source) {
  const include = [true]
  return source.split('\n').filter(line => {
    const condition = line.match(/^\s*\/\/ #(ifdef|ifndef) ([\w-]+)/)
    if (condition) {
      const matches = condition[2] === 'H5'
      include.push(include.at(-1) && (condition[1] === 'ifdef' ? matches : !matches))
      return false
    }
    if (/^\s*\/\/ #endif/.test(line)) { include.pop(); return false }
    return include.at(-1)
  }).join('\n')
}

const batchModule = { exports: {} }
vm.runInNewContext(ts.transpileModule(fs.readFileSync(new URL('../src/utils/import-upload-batches.ts', import.meta.url), 'utf8'), {
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
}).outputText, { module: batchModule, exports: batchModule.exports })

const originalItem = (id = 'item-1') => ({
  id, status: 'pending_review', metadata: {
    title: 'Song', artists: ['Artist'], albumTitle: null, trackNumber: null,
    discNumber: null, releaseYear: null, genres: [], durationMs: 30000,
    lyrics: '[00:10]Old original', translatedLyrics: '[00:10]旧译文', translationSource: 'manual',
  },
})

function formHarness(web = false) {
  const filename = fileURLToPath(new URL(web
    ? '../../ShineMusicWeb/src/pages/admin/import.vue'
    : '../src/pages/admin/import.vue', import.meta.url))
  const { descriptor } = parse(h5Source(fs.readFileSync(filename, 'utf8')), { filename })
  const compiled = compileScript(descriptor, { id: web ? 'web-import-test' : 'app-import-test' })
  const code = ts.transpileModule(compiled.content, {
    fileName: filename + '.ts',
    compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
  }).outputText
  const requests = []
  const uploadedBatches = []
  const notices = []
  const enrichCalls = []
  let enrichResult = null
  let uploaded = null
  let uploadResult
  let failBatch = 0
  let batchCalls = 0
  let contextRevision = 0
  let switchAfterBatch = 0
  const services = {
    ImportItemStatus: {
      Published: 'published', Rejected: 'rejected', IdentityRejected: 'identity_rejected',
      ProcessingFailed: 'processing_failed', PendingPublication: 'pending_publication', ReadyToPublish: 'ready_to_publish',
    },
    getPreviewUrl: () => '',
    getImportBatches: async () => ({ items: [] }),
    uploadImportFiles: async files => {
      batchCalls++
      if (batchCalls === failBatch) throw new Error('connection interrupted')
      uploadedBatches.push(files.map(file => ({ ...file })))
      if (batchCalls === switchAfterBatch) contextRevision++
      return { items: files.filter(file => !/\.(lrc|txt)$/i.test(file.name)).map(() => originalItem()) }
    },
    uploadLyricsFile: async () => uploadResult,
    updateImportItem: async (id, update) => {
      requests.push({ id, update: JSON.parse(JSON.stringify(update)) })
      return { ...originalItem(id), metadata: { ...originalItem(id).metadata, ...update } }
    },
    enrichImportItem: async id => {
      enrichCalls.push(id)
      return enrichResult ?? { item: originalItem(id), filled: [], diagnosis: null }
    },
    rematchPublishImportItems: async () => ({ total: 1, success: 0, items: [{
      itemId: 'item-1', displayName: 'Song.flac', published: false, error: 'score_below_threshold', diagnosis: null,
    }] }),
  }
  const deps = {
    vue: { ...vue, onMounted() {}, onUnmounted() {} },
    '@dcloudio/uni-app': { onLoad() {}, onShow() {} },
    'vue-i18n': { useI18n: () => ({ t: key => key }) },
    'lucide-vue-next': {}, '@element-plus/icons-vue': {},
    'element-plus': {
      ElMessage: Object.fromEntries(['success', 'warning', 'error'].map(kind => [kind, value => notices.push(value)])),
      ElMessageBox: { confirm: async () => true },
    },
    '@/services/admin-import': services,
    '@/constants/region-category': regionCategoryModule.exports,
    '@/services/admin-source-download': {}, '@/components/UnmatchedTracksDialog.vue': { default: {} },
    '@/services/session': { isAdmin: vue.ref(true) },
    '@/services/http': {
      ApiError: class extends Error {}, captureApiContext: () => ({ revision: contextRevision }),
      assertApiContextCurrent(context) { if (context.revision !== contextRevision) throw new Error('context changed') },
    },
    '@/services/errors': { ErrorCodes: {}, describeError: (_error, fallback) => fallback },
    '@/utils/import-upload-batches': batchModule.exports, '@/utils/app-file-picker': {}, '@/utils/format': {},
  }
  const module = { exports: {} }
  vm.runInNewContext(code, {
    module, exports: module.exports,
    require: name => {
      // This harness executes form logic without rendering child components.
      // Resolve real component files so UI extraction does not break these
      // tests, while missing files and unmocked services still fail explicitly.
      if (name.startsWith('@/components/') && name.endsWith('.vue')) {
        const sourceRoot = new URL(web ? '../../ShineMusicWeb/src/' : '../src/', import.meta.url)
        assert.ok(fs.existsSync(new URL(name.slice(2), sourceRoot)), `Missing component: ${name}`)
        return { default: {} }
      }
      assert.ok(deps[name], `Unexpected dependency: ${name}`)
      return deps[name]
    },
    uni: {
      showToast: ({ title }) => notices.push(title),
      showModal: options => options.success({ confirm: true }),
      chooseFile: options => { uploaded = options.success({ tempFiles: [{ path: '/picked/new.lrc' }] }) },
    },
    File: class File {},
    setTimeout, clearTimeout, setInterval, clearInterval,
  }, { filename })
  const api = module.exports.default.setup({}, { expose() {} })
  const item = originalItem()
  if (web) api.openReview(item)
  else { api.batches.value = [{ items: [item] }]; api.selectItem(item) }
  return {
    api, requests, notices, uploadedBatches,
    root: module.exports,
    enrichCalls,
    setEnrichResult(result) { enrichResult = result },
    failBatch(number) { failBatch = number },
    switchAfterBatch(number) { switchAfterBatch = number },
    async uploadOriginal(result) { uploadResult = result; api.handleUploadLyrics(); await uploaded },
  }
}

for (const web of [false, true]) {
  test(`${web ? 'Web' : 'App'} enrichment surfaces per-item diagnosis without auto-publishing`, async () => {
    const h = formHarness(web)
    const item = originalItem()
    const diagnosis = {
      localReason: 'ambiguous', audioStatus: 'playable', filled: ['album'], missing: ['artwork'],
      skipped: ['lyrics_manual_lock'], sources: ['iTunes'], candidates: ['track-a'],
      beforeScore: 42, afterScore: 59, action: 'pending_review',
    }
    h.setEnrichResult({ item, filled: ['album'], diagnosis })
    if (web) h.api.openReview(item)
    else { h.api.batches.value = [{ items: [item] }]; h.api.selectItem(item) }

    if (web) await h.api.enrich()
    else await h.api.handleEnrich()

    const result = h.api.currentDiagnosis.value ?? (web ? h.api.current?.diagnosis : h.api.selectedItem?.diagnosis)
    assert.deepEqual(h.enrichCalls, ['item-1'])
    assert.deepEqual(JSON.parse(JSON.stringify(result)), diagnosis)
    assert.equal(h.requests.length, 0)
    const stored = web ? h.api.current.value : h.api.selectedItem.value
    assert.equal(stored.id, 'item-1')
  })

  test(`${web ? 'Web' : 'App'} rematch report keeps diagnosis visible`, async () => {
    const h = formHarness(web)
    if (web) await h.api.handleRematchPublish()
    else {
      await h.api.handleRematchPublish()
      await new Promise(resolve => setTimeout(resolve, 0))
    }
    const result = h.api.rematchResult.value
    assert.equal(result.total, 1)
    assert.equal(result.items[0].diagnosis, null)
    assert.equal(result.items[0].error, 'score_below_threshold')
    assert.equal(h.requests.length, 0)
  })
}

test('native admin upload keeps audio and same-name lyrics together in one batch', async () => {
  const h = formHarness()
  const files = [
    { name: '刘诗诗 - 等你的季节.flac', path: '/cache/audio-1', size: 70000000 },
    { name: '刘诗诗 - 等你的季节.lrc', path: '/cache/lyrics-1', size: 2000 },
    { name: '郁可唯 - 茶汤.flac', path: '/cache/audio-2', size: 70000000 },
    { name: '郁可唯 - 茶汤.txt', path: '/cache/lyrics-2', size: 2000 },
  ]
  await h.api.doUpload(files)
  assert.deepEqual(JSON.parse(JSON.stringify(h.uploadedBatches)), [files])
  assert.equal(h.api.uploading.value, false)
})

test('20 large songs split into ten-song requests and retry excludes successful batches', async () => {
  const h = formHarness()
  const files = Array.from({ length: 20 }, (_, index) => [
    { name: `Artist - Song ${index}.flac`, path: `/cache/${index}.flac`, size: 70 * 1024 ** 2 },
    { name: `Artist - Song ${index}.lrc`, path: `/cache/${index}.lrc`, size: 2000 },
  ]).flat()
  h.failBatch(2)
  await h.api.doUpload(files)
  assert.equal(h.uploadedBatches.length, 1)
  assert.equal(h.uploadedBatches[0].length, 20)
  assert.equal(h.api.retryUploadFiles.value.length, 20)
  await h.api.doUpload(h.api.retryUploadFiles.value)
  assert.equal(h.uploadedBatches.length, 2)
  assert.equal(h.uploadedBatches[1][0].name, 'Artist - Song 10.flac')
  assert.equal(h.api.retryUploadFiles.value.length, 0)
})

test('planner enforces bytes and rejects ambiguous, oversized and orphan sidecars', () => {
  const { planImportUploadBatches: plan, IMPORT_BATCH_MAX_BYTES: max } = batchModule.exports
  const files = Array.from({ length: 6 }, (_, index) => ({ name: `song${index}.flac`, size: 200 * 1024 ** 2 }))
  assert.equal(plan(files).length, 2)
  assert.throws(() => plan([{ name: 'a.flac', size: 1 }, { name: 'A.mp3', size: 1 }]), /uploadBatchAmbiguous/)
  assert.throws(() => plan([{ name: 'a.flac', size: 1 }, { name: 'a.lrc', size: 1 }, { name: 'a.txt', size: 1 }]), /uploadBatchAmbiguous/)
  assert.throws(() => plan([{ name: 'a.flac', size: max }, { name: 'a.lrc', size: 1 }]), /uploadBatchTooLarge/)
  assert.throws(() => plan([{ name: 'a.lrc', size: 1 }]), /uploadBatchUnmatchedLyrics/)
  assert.throws(() => plan([{ name: 'a.flac', size: 250 * 1024 ** 2 + 1 }]), /uploadBatchTooLarge/)
  assert.throws(() => plan([{ name: 'a.flac', size: 1 }, { name: 'a.lrc', size: 512 * 1024 + 1 }]), /uploadBatchTooLarge/)
  assert.throws(() => plan([{ name: 'a.flac', size: 0 }]), /uploadBatchInvalidSize/)
  assert.equal(plan([{ name: ' a.flac', size: 1 }, { name: 'A.lrc', size: 1 }])[0].length, 2)
})

test('account change stops remaining requests and clears old-account retry files', async () => {
  const h = formHarness()
  h.switchAfterBatch(1)
  await h.api.doUpload(Array.from({ length: 20 }, (_, index) => ({ name: `song${index}.flac`, path: `/cache/${index}`, size: 1 })))
  assert.equal(h.uploadedBatches.length, 1)
  assert.equal(h.api.retryUploadFiles.value.length, 0)
  assert.equal(h.api.uploadProgress.value, '')
})

test('Android cache isolation preserves matching multipart filenames', () => {
  const filename = fileURLToPath(new URL('../src/utils/app-file-picker.ts', import.meta.url))
  const code = ts.transpileModule(fs.readFileSync(filename, 'utf8')
    + '\nexport const testCopyUriToCache = copyUriToCache\n', {
    compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
  }).outputText
  class JavaFile { constructor(path) { this.path = path } }
  class JavaOutput { constructor(path) { this.path = path } }
  const module = { exports: {} }
  const android = {
    runtimeMainActivity: () => ({}),
    importClass: name => name === 'java.io.File' ? JavaFile : name === 'java.io.FileOutputStream' ? JavaOutput : {},
    invoke: (_target, method) => {
      if (method === 'getExternalCacheDir') return {}
      if (method === 'getAbsolutePath') return '/cache'
      if (method === 'mkdirs') return true
      if (method === 'openInputStream') return {}
    },
  }
  vm.runInNewContext(code, { module, exports: module.exports, plus: { android }, setTimeout }, { filename })
  const copy = module.exports.testCopyUriToCache
  const audio = copy({}, {}, '刘诗诗 - 等你的季节.flac')
  const lyrics = copy({}, {}, '刘诗诗 - 等你的季节.lrc')
  assert.equal(audio.split('/').at(-1), '刘诗诗 - 等你的季节.flac')
  assert.equal(lyrics.split('/').at(-1), '刘诗诗 - 等你的季节.lrc')
  assert.notEqual(audio.slice(0, audio.lastIndexOf('/')), lyrics.slice(0, lyrics.lastIndexOf('/')))
})

test('uploading a changed original clears stale translation and preserves other draft metadata', async () => {
  const h = formHarness()
  h.api.artists.value = 'Unsaved artist'
  h.api.lyrics.value = ''
  h.api.translationConfirmed.value = true
  const changed = originalItem()
  changed.metadata.lyrics = '[00:10]New original'
  changed.metadata.translatedLyrics = null
  changed.metadata.translationSource = null
  await h.uploadOriginal(changed)
  assert.equal(h.api.lyrics.value, '[00:10]New original')
  assert.equal(h.api.translatedLyrics.value, '')
  assert.equal(h.api.translationConfirmed.value, false)
  assert.equal(h.api.artists.value, 'Unsaved artist')
  await h.api.saveMetadata()
  assert.equal(Object.hasOwn(h.requests[0].update, 'translatedLyrics'), false)
  assert.equal(Object.hasOwn(h.requests[0].update, 'lyrics'), false)
})

test('late original uploads cannot overwrite another selected item draft', () => {
  const h = formHarness()
  const other = originalItem('item-2')
  h.api.batches.value[0].items.push(other)
  h.api.selectItem(other)
  h.api.lyrics.value = 'Unsaved other original'
  h.api.translatedLyrics.value = '另一首歌的未保存译文'
  const changed = originalItem()
  changed.metadata.translatedLyrics = null
  h.api.syncUploadedLyrics(changed)
  assert.equal(h.api.lyrics.value, 'Unsaved other original')
  assert.equal(h.api.translatedLyrics.value, '另一首歌的未保存译文')
})

for (const web of [false, true]) {
  test(`${web ? 'Web' : 'App'} saves a retained translation only after explicit confirmation`, async () => {
    const h = formHarness(web)
    if (web) h.api.form.lyrics = '[00:10]Updated original'
    else h.api.lyrics.value = '[00:10]Updated original'
    await vue.nextTick()
    await h.api.saveMetadata()
    assert.equal(Object.hasOwn(h.requests[0].update, 'translatedLyrics'), false)
    if (web) h.api.openReview(originalItem())
    else h.api.selectItem(originalItem())
    if (web) h.api.form.lyrics = '[00:10]Updated original'
    else h.api.lyrics.value = '[00:10]Updated original'
    await vue.nextTick()
    h.api.translationConfirmed.value = true
    await h.api.saveMetadata()
    assert.equal(h.requests[1].update.translatedLyrics, '[00:10]旧译文')
  })

  test(`${web ? 'Web' : 'App'} sends an empty string when a translation is cleared`, async () => {
    const h = formHarness(web)
    if (web) h.api.form.translatedLyrics = ''
    else h.api.translatedLyrics.value = ''
    await h.api.saveMetadata()
    assert.equal(h.requests[0].update.translatedLyrics, '')
  })

  test(`${web ? 'Web' : 'App'} rejects oversized imported translation before replacing draft text`, async () => {
    const h = formHarness(web)
    const input = { files: [{ name: 'translation.lrc', size: 20001, text: async () => 'a'.repeat(20001) }], value: 'file' }
    if (web) await h.api.importTranslationFile({ target: input })
    else await h.api.onTranslationFilePicked({ target: input })
    assert.equal(web ? h.api.form.translatedLyrics : h.api.translatedLyrics.value, '[00:10]旧译文')
    assert.ok(h.notices.some(value => web ? value.includes('20,000') : value === 'importReview.translationTextTooLong'))
  })
}
