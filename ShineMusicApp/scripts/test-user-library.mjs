/** Paginated library loading against the real TypeScript service. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import ts from 'typescript'

const filename = fileURLToPath(new URL('../src/services/user-library.ts', import.meta.url))
const { outputText } = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
  fileName: filename,
  compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
})
const deferred = () => { let resolve, reject; const promise = new Promise((yes, no) => { resolve = yes; reject = no }); return { promise, resolve, reject } }
const item = id => ({ trackId: String(id), title: String(id) })
const page = (items, number = 1, total = items.length) => ({ items, page: number, pageSize: 200, total })
const settle = async () => { for (let index = 0; index < 5; index++) await Promise.resolve() }

function harness(responder) {
  const requests = []
  let scope = 'first'
  const dependencies = {
    vue: { ref: value => ({ value }) },
    './http': {
      API_PREFIX: '/api/v1', captureApiContext: () => ({ scope }),
      invalidApiResponse: status => { assert.equal(status, 200); return new Error('invalid_response') },
      assertApiContextCurrent(context) { if (context.scope !== scope) throw new Error('context_changed') },
      http: { get(url) { requests.push(url); return responder(url) } },
    },
    './file-requests': {}, '@/locale': { t: key => key },
    './api-contracts': { ApiPageResultContract() {} },
  }
  const module = { exports: {} }
  vm.runInNewContext(outputText, {
    module, exports: module.exports,
    require(name) { assert.ok(dependencies[name], name); return dependencies[name] },
  }, { filename })
  return { api: module.exports, requests, invalidate() { scope = 'second'; module.exports.resetMyLibrary() } }
}

for (const count of [0, 200, 201, 450]) {
  test(`loads all ${count} library tracks in server order`, async () => {
    const rows = Array.from({ length: count }, (_, index) => item(index))
    const h = harness(async url => {
      const number = Number(new URL(url, 'https://test').searchParams.get('page') ?? 1)
      return page(rows.slice((number - 1) * 200, number * 200), number, count)
    })
    await h.api.loadMyLibrary()
    assert.deepEqual(Array.from(h.api.myLibraryItems.value, row => row.trackId), rows.map(row => row.trackId))
    assert.equal(h.requests.length, Math.max(1, Math.ceil(count / 200)))
    await h.api.loadMyLibrary()
    assert.equal(h.requests.length, Math.max(1, Math.ceil(count / 200)), 'completed loads are cached')
    assert.equal(h.api.myLibraryLoading.value, false)
  })
}

test('later page failure preserves the last complete list and remains retryable', async () => {
  let failing = false
  const h = harness(async url => {
    const number = Number(new URL(url, 'https://test').searchParams.get('page') ?? 1)
    if (!failing) return page([item('saved')])
    if (number === 2) throw new Error('network failed')
    return page(Array.from({ length: 200 }, (_, index) => item(index)), 1, 201)
  })
  await h.api.loadMyLibrary()
  failing = true
  await assert.rejects(h.api.loadMyLibrary(true), /network failed/)
  assert.deepEqual(Array.from(h.api.myLibraryItems.value, row => row.trackId), ['saved'])
  assert.equal(h.api.myLibraryLoading.value, false)
})

test('reset between pages discards the entire previous identity list', async () => {
  const second = deferred()
  const h = harness(async url => {
    const number = Number(new URL(url, 'https://test').searchParams.get('page') ?? 1)
    return number === 1 ? page(Array.from({ length: 200 }, (_, index) => item(index)), 1, 201) : second.promise
  })
  const loading = h.api.loadMyLibrary()
  await settle()
  assert.equal(h.requests.length, 2)
  assert.equal(h.api.myLibraryItems.value.length, 0, 'a partial list is never published')
  h.invalidate()
  second.resolve(page([item('private')], 2, 201))
  await assert.rejects(loading, /context_changed/)
  assert.equal(h.api.myLibraryItems.value.length, 0)
  assert.equal(h.api.myLibraryLoading.value, false)
})

test('an older forced load cannot replace the latest complete result or clear its loading state', async () => {
  const first = deferred(), second = deferred()
  let count = 0
  const h = harness(() => [first.promise, second.promise][count++])
  const oldLoad = h.api.loadMyLibrary()
  const newLoad = h.api.loadMyLibrary(true)
  first.resolve(page([item('old')]))
  await oldLoad
  assert.equal(h.api.myLibraryLoading.value, true)
  second.resolve(page([item('new')]))
  await newLoad
  assert.deepEqual(Array.from(h.api.myLibraryItems.value, row => row.trackId), ['new'])
})

test('a repeated server page fails rather than issuing unbounded requests', async () => {
  const h = harness(async () => page(Array.from({ length: 200 }, (_, index) => item(index)), 1, 450))
  await assert.rejects(h.api.loadMyLibrary(), /invalid_response/)
  assert.equal(h.requests.length, 2)
  assert.equal(h.api.myLibraryItems.value.length, 0)
  assert.equal(h.api.myLibraryLoading.value, false)
})

test('overlapping rows from a changed library appear only once', async () => {
  const h = harness(async url => {
    const number = Number(new URL(url, 'https://test').searchParams.get('page') ?? 1)
    return number === 1
      ? page(Array.from({ length: 200 }, (_, index) => item(index)), 1, 202)
      : page([item(199), item(200)], 2, 202)
  })
  await h.api.loadMyLibrary()
  assert.equal(h.api.myLibraryItems.value.length, 201)
  assert.equal(new Set(h.api.myLibraryItems.value.map(row => row.trackId)).size, 201)
})
