/** Real catalog page regressions: node --test scripts/test-catalog-editor.mjs */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import * as Vue from 'vue'

const plain = value => JSON.parse(JSON.stringify(value))
const flush = async () => { for (let i = 0; i < 10; ++i) await Promise.resolve(); await Vue.nextTick() }
const deferred = () => {
  let resolve, reject
  const promise = new Promise((yes, no) => { resolve = yes; reject = no })
  return { promise, resolve, reject }
}
const track = (id, overrides = {}) => ({
  id, title: `Title ${id}`, artists: [{ id: `artist-${id}`, name: `Artist ${id}` }],
  genres: [], extensionMetadata: {}, ...overrides,
})
const lyric = id => ({ id: `lyric-${id}`, content: `Lyrics ${id}`, format: 'plain', role: 'original', isDefault: true })

function page(overrides = {}, confirm = async () => {}) {
  const calls = { patch: [], remove: [], updateLyric: [], createLyric: [], messages: [] }
  const service = {
    getAdminTracks: async () => ({ items: [], total: 0 }),
    getTrackLyrics: async () => [],
    updateAdminTrack: async (id, update) => {
      calls.patch.push({ id, update: plain(update) })
      return track(id, { ...update, ...(update.artists ? { artists: update.artists.map((name, index) => ({ id: `saved-${index}`, name })) } : {}) })
    },
    deleteLyric: async id => { calls.remove.push(id) },
    updateLyric: async (id, body) => { calls.updateLyric.push({ id, body: plain(body) }) },
    createTrackLyric: async (id, body) => { calls.createLyric.push({ id, body: plain(body) }) },
    ...overrides,
  }
  let reader
  let unmount
  const dependencies = {
    vue: { ...Vue, onMounted() {}, onBeforeUnmount(fn) { unmount = fn } },
    'vue-i18n': { useI18n: () => ({ t: key => key }) },
    'element-plus': { ElMessage: Object.fromEntries(['success', 'error', 'warning'].map(kind => [kind, text => calls.messages.push({ kind, text })])), ElMessageBox: { confirm } },
    '@/services/admin-catalog': service,
    '@/services/admin-artwork': { uploadArtwork: overrides.uploadArtwork ?? (async () => ({ id: 'cover', artworkUrl: '/cover' })) },
    '@/services/http': { resolveUrl: value => value },
    '@/services/errors': { describeError: (error, fallback) => error?.message || fallback },
    '@/services/original-audio': {},
    '@/utils/format': {},
    '@/services/catalog': { mapTrack: value => value },
    '@/services/player': { usePlayer: () => ({ state: {}, removeFromQueue() {} }) },
  }
  const filename = new URL('../src/pages/admin/catalog.vue', import.meta.url)
  let source = fs.readFileSync(filename, 'utf8').match(/<script setup lang="ts">([\s\S]*?)<\/script>/)[1]
  source += '\nexport const subject = { openEditor, editing, drawerOpen, form, saving, saveTrack, handleCoverUpload, coverUploading, loadTracks, loading, tracks, total, query, lyrics, lyricsLoading, loadLyrics, openLyricDialog, lyricDialogOpen, lyricForm, lyricSaving, saveLyric, removeLyric, importLyricFile, previewMetadataMaintenance, metadataPreview, metadataWorking }'
  const code = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS } }).outputText
  const module = { exports: {} }
  const scope = Vue.effectScope()
  scope.run(() => vm.runInNewContext(`(function(require,module,exports){${code}\n})`, {
    console,
    FileReader: class { constructor() { reader = this } readAsText() {} },
  }, { filename: filename.pathname })(name => {
    if (name in dependencies) return dependencies[name]
    if (name.endsWith('.vue') || name === '@element-plus/icons-vue') return {}
    throw new Error(`Unexpected dependency ${name}`)
  }, module, module.exports))
  return { x: module.exports.subject, calls, reader: () => reader, dispose() { unmount?.(); scope.stop() } }
}

test('old save cannot retarget another editor or clear its pending save', async t => {
  const a = deferred(), b = deferred()
  const requests = []
  const h = page({ updateAdminTrack(id, update) { requests.push({ id, update: plain(update) }); return id === 'A' ? a.promise : b.promise } })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  const saveA = h.x.saveTrack()
  h.x.drawerOpen.value = false
  h.x.openEditor(track('B'))
  const saveB = h.x.saveTrack()
  assert.deepEqual(requests.map(item => item.id), ['A', 'B'])
  a.resolve(track('A', { artworkUrl: '/a' }))
  await saveA
  assert.equal(h.x.editing.value.id, 'B')
  assert.equal(h.x.saving.value, true)
  assert.equal(h.x.form.title, 'Title B')
  b.resolve(track('B'))
  await saveB
  assert.equal(h.x.saving.value, false)
})

test('closing and reopening the same track invalidates old save and error responses', async t => {
  const pending = deferred()
  const h = page({ updateAdminTrack: () => pending.promise })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  const saving = h.x.saveTrack()
  h.x.drawerOpen.value = false
  h.x.openEditor(track('A', { title: 'Fresh A' }))
  pending.reject(new Error('old save failed'))
  await saving
  assert.equal(h.x.form.title, 'Fresh A')
  assert.equal(h.calls.messages.length, 0)
})

test('cover upload finishing after editor change cannot update the new form or patch an old track', async t => {
  const pending = deferred()
  const h = page({ uploadArtwork: () => pending.promise })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  const upload = h.x.handleCoverUpload({ file: {} })
  h.x.openEditor(track('B', { artworkUrl: '/b' }))
  pending.resolve({ id: 'cover-a', artworkUrl: '/a' })
  await upload
  assert.equal(h.x.form.artworkUrl, '/b')
  assert.equal(h.calls.patch.length, 0)
})

test('cover patch finishing after a new cover starts cannot clear its busy state', async t => {
  const patch = deferred(), uploadB = deferred()
  let uploads = 0
  const h = page({
    uploadArtwork: () => ++uploads === 1 ? Promise.resolve({ id: 'cover-a', artworkUrl: '/a' }) : uploadB.promise,
    updateAdminTrack: () => patch.promise,
  })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  const uploadA = h.x.handleCoverUpload({ file: {} })
  await flush()
  h.x.openEditor(track('B', { artworkUrl: '/b' }))
  const second = h.x.handleCoverUpload({ file: {} })
  patch.resolve(track('A'))
  await uploadA
  assert.equal(h.x.editing.value.id, 'B')
  assert.equal(h.x.coverUploading.value, true)
  uploadB.reject(new Error('cancel B'))
  await second
})

test('list requests accept only the newest result and keep its busy state', async t => {
  const a = deferred(), b = deferred()
  let requests = 0
  const h = page({ getAdminTracks: () => ++requests === 1 ? a.promise : b.promise })
  t.after(() => h.dispose())
  h.x.query.value = 'A'
  const first = h.x.loadTracks()
  h.x.query.value = 'B'
  const second = h.x.loadTracks()
  a.resolve({ items: [track('A')], total: 1 })
  await first
  assert.equal(h.x.loading.value, true)
  assert.equal(h.x.tracks.value.length, 0)
  b.resolve({ items: [track('B')], total: 1 })
  await second
  assert.equal(h.x.tracks.value[0].id, 'B')
  assert.equal(h.x.loading.value, false)
})

test('switching editor clears lyrics and ignores older lyric results', async t => {
  const a = deferred(), b = deferred()
  const h = page({ getTrackLyrics: id => id === 'A' ? a.promise : b.promise })
  t.after(() => h.dispose())
  h.x.lyrics.value = [lyric('previous')]
  h.x.openEditor(track('A'))
  assert.equal(h.x.lyrics.value.length, 0)
  h.x.openEditor(track('B'))
  b.resolve([lyric('B')])
  await flush()
  a.resolve([lyric('A')])
  await flush()
  assert.deepEqual(h.x.lyrics.value.map(item => item.id), ['lyric-B'])
})

test('old lyric fetch cannot clear loading while new lyrics are still pending', async t => {
  const a = deferred(), b = deferred()
  const h = page({ getTrackLyrics: id => id === 'A' ? a.promise : b.promise })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  h.x.openEditor(track('B'))
  a.reject(new Error('old lyric failure'))
  await flush()
  assert.equal(h.x.lyricsLoading.value, true)
  b.resolve([lyric('B')])
  await flush()
})

test('confirming lyric deletion after changing track sends no deletion', async t => {
  const confirmation = deferred()
  const h = page({ getTrackLyrics: async id => [lyric(id)] }, () => confirmation.promise)
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  await flush()
  const removing = h.x.removeLyric(h.x.lyrics.value[0])
  h.x.openEditor(track('B'))
  confirmation.resolve()
  await removing
  assert.deepEqual(h.calls.remove, [])
})

test('lyric dialogs and asynchronous file reads belong to one editor and dialog', async t => {
  const h = page({ getTrackLyrics: async id => [lyric(id)] })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  await flush()
  h.x.openLyricDialog(h.x.lyrics.value[0])
  h.x.importLyricFile({ target: { files: [{}], value: 'file' } })
  const reader = h.reader()
  h.x.openEditor(track('B'))
  assert.equal(h.x.lyricDialogOpen.value, false)
  h.x.openLyricDialog()
  h.x.lyricForm.content = 'New B'
  reader.result = 'Old A file'
  reader.onload()
  assert.equal(h.x.lyricForm.content, 'New B')
  await h.x.saveLyric()
  assert.equal(h.calls.updateLyric.length, 0)
  assert.deepEqual(h.calls.createLyric.map(item => item.id), ['B'])
})

test('old lyric save cannot close a new lyric dialog', async t => {
  const pending = deferred()
  const h = page({ createTrackLyric: () => pending.promise })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  h.x.openLyricDialog()
  h.x.lyricForm.content = 'A'
  const saving = h.x.saveLyric()
  h.x.openEditor(track('B'))
  h.x.openLyricDialog()
  h.x.lyricForm.content = 'B'
  pending.resolve(lyric('A'))
  await saving
  assert.equal(h.x.lyricDialogOpen.value, true)
  assert.equal(h.x.lyricForm.content, 'B')
})

test('title-only changes preserve artist identities and punctuation by omitting artist updates', async t => {
  const h = page()
  t.after(() => h.dispose())
  const artists = ['Tyler, The Creator', '甲，乙', '丙、丁', 'Same', 'Same'].map((name, index) => ({ id: `artist-${index}`, name }))
  h.x.openEditor(track('A', { artists }))
  h.x.form.title = 'New title'
  await h.x.saveTrack()
  assert.equal(h.calls.patch[0].update.title, 'New title')
  assert.equal('artists' in h.calls.patch[0].update, false)
})

test('metadata edits distinguish unchanged fields, explicit clears, and new values', async t => {
  const h = page()
  t.after(() => h.dispose())
  h.x.openEditor(track('A', { trackNumber: 4, discNumber: 2, releaseYear: 2001, regionCategory: '欧美' }))
  h.x.form.title = 'Only title'
  await h.x.saveTrack()
  for (const field of ['trackNumber', 'discNumber', 'releaseYear', 'regionCategory']) {
    assert.equal(Object.hasOwn(h.calls.patch[0].update, field), false, `${field} is omitted when unchanged`)
  }
  h.x.openEditor(track('A', { trackNumber: 4, discNumber: 2, releaseYear: 2001, regionCategory: '欧美' }))
  h.x.form.trackNumber = ''
  h.x.form.discNumber = '3'
  h.x.form.releaseYear = ''
  h.x.form.regionCategory = ''
  await h.x.saveTrack()
  const update = h.calls.patch[1].update
  assert.equal(update.clearTrackNumber, true)
  assert.equal(Object.hasOwn(update, 'trackNumber'), false)
  assert.equal(update.discNumber, 3)
  assert.equal(update.clearReleaseYear, true)
  assert.equal(Object.hasOwn(update, 'releaseYear'), false)
  assert.equal(update.regionCategory, '')
})

for (const [field, value] of [['trackNumber', '-5'], ['discNumber', '1.5'], ['releaseYear', '1799'], ['releaseYear', '2201'], ['trackNumber', '2147483648'], ['discNumber', 'not a number']]) {
  test(`invalid ${field} ${value} is rejected before saving`, async t => {
    const h = page()
    t.after(() => h.dispose())
    h.x.openEditor(track('A'))
    h.x.form[field] = value
    await h.x.saveTrack()
    assert.equal(h.calls.patch.length, 0)
    assert.equal(h.calls.messages.at(-1)?.kind, 'warning')
    assert.equal(h.x.saving.value, false)
  })
}

test('numeric metadata accepts inclusive year boundaries and positive Int32 values', async t => {
  const h = page()
  t.after(() => h.dispose())
  for (const releaseYear of [1800, 2200]) {
    h.x.openEditor(track('A'))
    h.x.form.trackNumber = '1'
    h.x.form.discNumber = '2147483647'
    h.x.form.releaseYear = String(releaseYear)
    await h.x.saveTrack()
    assert.equal(h.calls.patch.at(-1).update.trackNumber, 1)
    assert.equal(h.calls.patch.at(-1).update.discNumber, 2147483647)
    assert.equal(h.calls.patch.at(-1).update.releaseYear, releaseYear)
  }
})

test('editing an individual artist preserves punctuation within each name', async t => {
  const h = page()
  t.after(() => h.dispose())
  h.x.openEditor(track('A', { artists: [{ id: 'one', name: 'Tyler, The Creator' }, { id: 'two', name: 'Other' }] }))
  assert.deepEqual(plain(h.x.form.artists), [{ id: 'one', name: 'Tyler, The Creator' }, { id: 'two', name: 'Other' }])
  h.x.form.artists[1].name = '甲，乙、丙'
  await h.x.saveTrack()
  assert.deepEqual(h.calls.patch[0].update.artists, ['Tyler, The Creator', '甲，乙、丙'])
})

test('metadata preview for a prior opening of the same track cannot replace a new preview', async t => {
  const old = deferred(), fresh = deferred()
  let count = 0
  const h = page({ previewCatalogMetadata: () => ++count === 1 ? old.promise : fresh.promise })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  const first = h.x.previewMetadataMaintenance()
  h.x.drawerOpen.value = false
  h.x.openEditor(track('A'))
  const second = h.x.previewMetadataMaintenance()
  old.resolve({ items: [{ trackId: 'A', version: 'old' }] })
  await first
  assert.equal(h.x.metadataPreview.value, null)
  assert.equal(h.x.metadataWorking.value, true)
  fresh.resolve({ items: [{ trackId: 'A', version: 'new' }] })
  await second
  assert.equal(h.x.metadataPreview.value.version, 'new')
})

test('an unchanged artist form is never resubmitted after a server refresh or a previous save', async t => {
  const h = page()
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  h.x.editing.value = track('A', { artists: [{ id: 'refreshed', name: 'Refreshed elsewhere' }] })
  h.x.form.title = 'Title change only'
  await h.x.saveTrack()
  assert.equal('artists' in h.calls.patch[0].update, false)
  h.x.form.artists[0].name = '  New, Artist  '
  await h.x.saveTrack()
  assert.deepEqual(h.calls.patch[1].update.artists, ['New, Artist'])
  h.x.form.title = 'Another title change'
  await h.x.saveTrack()
  assert.equal('artists' in h.calls.patch[2].update, false)
})

test('current lyric create, update and delete requests still target the selected track and lyric', async t => {
  const h = page({ getTrackLyrics: async id => [lyric(id)] })
  t.after(() => h.dispose())
  h.x.openEditor(track('A'))
  await flush()
  h.x.openLyricDialog(h.x.lyrics.value[0])
  h.x.lyricForm.content = 'Updated A'
  await h.x.saveLyric()
  assert.deepEqual(h.calls.updateLyric.map(item => [item.id, item.body.content]), [['lyric-A', 'Updated A']])
  assert.equal(h.x.lyricDialogOpen.value, false)
  assert.equal(h.x.lyricSaving.value, false)
  h.x.openLyricDialog()
  h.x.lyricForm.content = 'New A'
  await h.x.saveLyric()
  assert.deepEqual(h.calls.createLyric.map(item => [item.id, item.body.content]), [['A', 'New A']])
  await h.x.removeLyric(h.x.lyrics.value[0])
  assert.deepEqual(h.calls.remove, ['lyric-A'])
})
