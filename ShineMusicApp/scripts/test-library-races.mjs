/** Favorites reads and optimistic writes against the real TypeScript service. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import ts from 'typescript'

const filename = process.env.SM_LIBRARY_TEST_SOURCE || fileURLToPath(new URL('../src/services/library.ts', import.meta.url))
const { outputText } = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
  fileName: filename,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
})
const deferred = () => { let resolve, reject; const promise = new Promise((yes, no) => { resolve = yes; reject = no }); return { promise, resolve, reject } }
const track = id => ({ id, title: id })
const page = ids => ({ items: ids.map(track), total: ids.length })
const settle = async () => { for (let i = 0; i < 12; i++) await Promise.resolve() }

function harness(respond = async () => page([])) {
  const requests = []
  const dependencies = {
    vue: { ref: value => ({ value }), computed: fn => ({ get value() { return fn() } }) },
    './http': { API_PREFIX: '/api/v1', http: Object.fromEntries(['get', 'put', 'delete'].map(method => [method,
      url => { requests.push({ method, url }); return respond(method, url) }])) },
    './catalog': { mapTrack: value => value },
    './api-contracts': { ApiPageResultContract() {}, contract: {} },
  }
  const module = { exports: {} }
  vm.runInNewContext(outputText, { module, exports: module.exports,
    require(name) { assert.ok(dependencies[name], name); return dependencies[name] },
  }, { filename })
  return { api: module.exports, requests, ids: () => [...module.exports.favoriteIds.value] }
}

test('a read started before an add retries and includes both existing and newly liked tracks', async () => {
  const old = deferred()
  let reads = 0
  const h = harness(async method => method === 'get' ? (++reads === 1 ? old.promise : page(['existing', 'added'])) : undefined)
  const loading = h.api.loadFavorites()
  await h.api.toggleFavorite(track('added'))
  old.resolve(page(['existing']))
  await loading
  assert.deepEqual(h.ids(), ['existing', 'added'])
  assert.equal(h.api.favoritesTotal.value, 2)
  assert.equal(reads, 2)
  await h.api.loadFavorites()
  assert.equal(reads, 2, 'the complete current list remains cached')
})

test('a read waits for pending writes before asking the server for the complete list', async () => {
  const writing = deferred()
  const h = harness(async method => method === 'put' ? writing.promise : page(['added']))
  const adding = h.api.toggleFavorite(track('added'))
  const loading = h.api.loadFavorites()
  await settle()
  assert.equal(h.requests.filter(row => row.method === 'get').length, 0)
  writing.resolve()
  await Promise.all([adding, loading])
  assert.deepEqual(h.ids(), ['added'])
})

test('a read also waits for a second write added while the first write is settling', async () => {
  const first = deferred(), second = deferred()
  const saved = new Set()
  const h = harness(async (method, url) => {
    if (method === 'get') return page([...saved])
    const id = url.endsWith('/first') ? 'first' : 'second'
    await (id === 'first' ? first.promise : second.promise)
    saved.add(id)
  })
  const firstWrite = h.api.toggleFavorite(track('first'))
  const loading = h.api.loadFavorites()
  const secondWrite = h.api.toggleFavorite(track('second'))
  first.resolve()
  await settle()
  const readsBeforeSecondCommit = h.requests.filter(row => row.method === 'get').length
  second.resolve()
  await Promise.all([firstWrite, secondWrite, loading])
  assert.equal(readsBeforeSecondCommit, 0, 'a read must wait for writes added after its first wait began')
  assert.deepEqual(h.ids(), ['first', 'second'])
  assert.equal(h.api.favoritesTotal.value, 2)
})

test('a late read cannot resurrect a removed favorite', async () => {
  const old = deferred()
  let reads = 0
  const h = harness(async method => method === 'get' ? (++reads === 1 ? page(['remove']) : reads === 2 ? old.promise : page([])) : undefined)
  await h.api.loadFavorites()
  const loading = h.api.loadFavorites(true)
  await h.api.toggleFavorite(track('remove'))
  old.resolve(page(['remove']))
  await loading
  assert.deepEqual(h.ids(), [])
  assert.equal(h.api.favoritesTotal.value, 0)
})

test('a read invalidated between pages restarts the complete list', async () => {
  const second = deferred()
  let reads = 0
  const first = Array.from({ length: 100 }, (_, i) => track(String(i)))
  const h = harness(async method => {
    if (method !== 'get') return
    reads++
    return reads === 1 ? { items: first, total: 101 } : reads === 2 ? second.promise : page(['new-current'])
  })
  const loading = h.api.loadFavorites()
  await settle()
  await h.api.toggleFavorite(track('new-current'))
  second.resolve(page(['stale-last-page']))
  await loading
  assert.deepEqual(h.ids(), ['new-current'])
  assert.equal(reads, 3)
})

test('same-track toggles preserve server order and never dispatch a delete before an add finishes', async () => {
  const first = deferred()
  const h = harness(async method => method === 'put' ? first.promise : undefined)
  const adding = h.api.toggleFavorite(track('same'))
  const removing = h.api.toggleFavorite(track('same'))
  await settle()
  assert.deepEqual(h.requests.map(row => row.method), ['put'])
  first.resolve()
  assert.deepEqual(await Promise.all([adding, removing]), [true, false])
  assert.deepEqual(h.requests.map(row => row.method), ['put', 'delete'])
  assert.deepEqual(h.ids(), [])
  assert.equal(h.api.favoritesTotal.value, 0)
})

test('a failed write rolls back only its own track while another write succeeds', async () => {
  const first = deferred(), second = deferred()
  const h = harness(async (_method, url) => url.endsWith('/failed') ? first.promise : second.promise)
  const failing = h.api.toggleFavorite(track('failed'))
  const observed = assert.rejects(failing, /write failed/)
  const passing = h.api.toggleFavorite(track('kept'))
  second.resolve()
  await passing
  first.reject(new Error('write failed'))
  await observed
  assert.deepEqual(h.ids(), ['kept'])
  assert.equal(h.api.favoritesTotal.value, 1)
})

test('failed writes release the queue so a later toggle can succeed', async () => {
  let count = 0
  const h = harness(async () => { if (++count === 1) throw new Error('write failed') })
  await assert.rejects(h.api.toggleFavorite(track('retry')), /write failed/)
  assert.equal(await h.api.toggleFavorite(track('retry')), true)
  assert.deepEqual(h.ids(), ['retry'])
  assert.equal(h.api.favoritesTotal.value, 1)
})

test('reset discards old reads and prevents queued old-account writes from reaching the new account', async () => {
  const oldRead = deferred(), oldWrite = deferred()
  let reads = 0
  const h = harness(async method => method === 'get' ? (++reads === 1 ? oldRead.promise : page(['new-account'])) : oldWrite.promise)
  const loading = h.api.loadFavorites()
  const first = h.api.toggleFavorite(track('old-track'))
  const queued = h.api.toggleFavorite(track('old-track'))
  h.api.resetLibrary()
  await h.api.loadFavorites()
  oldRead.resolve(page(['private-old']))
  oldWrite.resolve()
  await Promise.all([loading, first, queued])
  assert.deepEqual(h.ids(), ['new-account'])
  assert.equal(h.requests.filter(row => row.method !== 'get').length, 1)
})

test('an old failed write cannot roll back the next account', async () => {
  const old = deferred()
  let writes = 0
  const h = harness(async () => ++writes === 1 ? old.promise : undefined)
  const first = assert.rejects(h.api.toggleFavorite(track('shared-id')), /old failure/)
  h.api.resetLibrary()
  await h.api.toggleFavorite(track('shared-id'))
  old.reject(new Error('old failure'))
  await first
  assert.deepEqual(h.ids(), ['shared-id'])
  assert.equal(h.api.favoritesTotal.value, 1)
})
