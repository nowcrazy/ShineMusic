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
  const notices = []
  let uploaded = null
  let uploadResult
  const services = {
    ImportItemStatus: {
      Published: 'published', Rejected: 'rejected', IdentityRejected: 'identity_rejected',
      ProcessingFailed: 'processing_failed', PendingPublication: 'pending_publication', ReadyToPublish: 'ready_to_publish',
    },
    getPreviewUrl: () => '',
    uploadLyricsFile: async () => uploadResult,
    updateImportItem: async (id, update) => {
      requests.push({ id, update: JSON.parse(JSON.stringify(update)) })
      return { ...originalItem(id), metadata: { ...originalItem(id).metadata, ...update } }
    },
  }
  const deps = {
    vue: { ...vue, onMounted() {}, onUnmounted() {} },
    '@dcloudio/uni-app': { onLoad() {}, onShow() {} },
    'vue-i18n': { useI18n: () => ({ t: key => key }) },
    'lucide-vue-next': {}, '@element-plus/icons-vue': {},
    'element-plus': {
      ElMessage: Object.fromEntries(['success', 'warning', 'error'].map(kind => [kind, value => notices.push(value)])),
      ElMessageBox: {},
    },
    '@/services/admin-import': services,
    '@/constants/region-category': regionCategoryModule.exports,
    '@/services/admin-source-download': {}, '@/components/UnmatchedTracksDialog.vue': { default: {} },
    '@/services/session': { isAdmin: vue.ref(true) },
    '@/services/http': { ApiError: class extends Error {} },
    '@/services/errors': { ErrorCodes: {}, describeError: (_error, fallback) => fallback },
    '@/utils/app-file-picker': {}, '@/utils/format': {},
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
      chooseFile: options => { uploaded = options.success({ tempFiles: [{ path: '/picked/new.lrc' }] }) },
    },
    setTimeout, clearTimeout, setInterval, clearInterval,
  }, { filename })
  const api = module.exports.default.setup({}, { expose() {} })
  const item = originalItem()
  if (web) api.openReview(item)
  else { api.batches.value = [{ items: [item] }]; api.selectItem(item) }
  return {
    api, requests, notices,
    async uploadOriginal(result) { uploadResult = result; api.handleUploadLyrics(); await uploaded },
  }
}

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
