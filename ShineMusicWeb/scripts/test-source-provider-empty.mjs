/** Real Web/App page and service behavior: node --test scripts/test-source-provider-empty.mjs */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'
import * as Vue from 'vue'
import { apiContracts } from './api-test-contracts.mjs'

const emptyNotice = '暂无已接入音源，当前仅可查看历史下载任务。'
const flush = async () => { for (let i = 0; i < 15; i++) await Promise.resolve(); await Vue.nextTick() }
const deferred = () => {
  let resolve, reject
  const promise = new Promise((yes, no) => { resolve = yes; reject = no })
  return { promise, resolve, reject }
}
const provider = (name, overrides = {}) => ({
  provider: name, enabled: true, priority: 1, metadataFields: [],
  metadata: { implemented: true, enabled: true, status: 'enabled' },
  search: { implemented: true, enabled: true, status: 'enabled' },
  download: { implemented: true, enabled: true, status: 'enabled' },
  ...overrides,
})
const item = name => ({ provider: name, providerTrackId: `track-${name}`, title: 'Song', artists: ['Artist'], quality: 'standard' })
const history = { ...item('netease'), id: 'historical-task', status: 'failed', importItemId: 'historical-import', errorMessage: 'Old failure' }

function execute(project, file, dependencies, expose = [], globals = {}) {
  let source = fs.readFileSync(new URL(`../../${project}/src/${file}`, import.meta.url), 'utf8')
  if (file.endsWith('.vue')) source = source.match(/<script setup lang="ts">([\s\S]*?)<\/script>/)[1]
  if (expose.length) source += `\nexport const subject = { ${expose.join(', ')} }\n`
  const code = ts.transpileModule(source, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText
  const module = { exports: {} }
  vm.runInNewContext(`(function(require,module,exports){${code}\n})`, { console, URLSearchParams, ...globals }, { filename: `${project}/${file}` })(name => {
    if (name in dependencies) return dependencies[name]
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name === './api-contracts') return execute(project, 'services/api-contracts.ts', {})
    if (name.endsWith('.vue') || name === '@element-plus/icons-vue' || name === 'lucide-vue-next') return {}
    throw new Error(`Unexpected dependency ${name}`)
  }, module, module.exports)
  return module.exports
}

function page(project, initialCatalog) {
  const app = project === 'ShineMusicApp'
  const labels = execute('ShineMusicApp', 'locale/messages/sourceDownload.ts', {}).sourceDownloadMessages['zh-CN'].sourceDownload
  let catalog = initialCatalog
  let enter
  const calls = { get: [], post: [], navigate: [] }
  const searchItems = [item('future-source'), item('search-only')]
  const http = {
    async get(url) {
      calls.get.push(url)
      const path = new URL(url, 'https://test.invalid').pathname
      if (path === '/api/v1/admin/source-providers') return typeof catalog === 'function' ? catalog() : catalog
      if (path === '/api/v1/admin/source-downloads/search') return { results: searchItems, providerErrors: [] }
      if (path === '/api/v1/admin/source-downloads/tasks') return { items: [history], total: 1 }
      if (path === '/api/v1/admin/source-providers/netease/account') return { configured: false, authenticated: false, userId: null, nickname: null, avatarUrl: null, message: null }
      throw new Error(`Unexpected GET ${url}`)
    },
    async post(url, _schema, body) {
      calls.post.push({ url, body })
      if (url.endsWith('/retry')) return history
      if (url.endsWith('/switch-source')) return { autoMatched: true, newProvider: 'another-future-source' }
      if (url.endsWith('/tasks')) return { created: [{ id: 'new-task' }], skippedDuplicates: [] }
      throw new Error(`Unexpected POST ${url}`)
    },
  }
  const service = execute(project, 'services/admin-source-download.ts', {
    './http': { API_PREFIX: '/api/v1', captureSessionRevision: () => 1, downloadBlob() { throw new Error('Unexpected audio request') }, http, request: (method, url) => { assert.equal(method, 'GET'); return http.get(url) } },
  })
  const common = ['loadProviders', 'loadTasks', 'providerOptions', 'providerNotice', 'providersLoading', 'providersError',
    'canSearch', 'canDownload', 'canSelectDownload', 'canRetryTask', 'canSwitchTask', 'results', 'tasks',
    'downloadSelected', 'switchSourceForTask', 'providerLabel', 'resultKey']
  const specific = app
    ? ['doSearch', 'keyword', 'providerFilter', 'selectedKeys', 'selectedCount', 'toggleSelect', 'retryTask', 'goImportReview', 'switchStatusFilter', 'switchTaskSort']
    : ['runSearch', 'searchForm', 'selected', 'onSelectionChange', 'retry', 'taskStatus', 'taskSort', 'taskPage', 'taskPageSize', 'taskKeyword', 'taskTotal']
  const x = execute(project, 'pages/admin/source-download.vue', {
    vue: { ...Vue, onMounted(fn) { enter = fn }, onBeforeUnmount() {}, onUnmounted() {} },
    '@dcloudio/uni-app': { onShow(fn) { enter = fn }, onHide() {}, onUnload() {} },
    'vue-i18n': { useI18n: () => ({ t: (key, values = {}) => Object.entries(values).reduce((text, [name, value]) => text.replace(`{${name}}`, String(value)), app ? labels[key.replace('sourceDownload.', '')] ?? key : key) }) },
    'element-plus': { ElMessage: { success() {}, warning() {}, error() {}, info() {} } },
    '@/services/player': { usePlayer: () => ({ state: Vue.reactive({ isPlaying: false, isLoading: false }), stopPlayback() {}, togglePlayback() {} }) },
    '@/services/session': { isAdmin: Vue.ref(true), sessionGeneration: Vue.ref(1) },
    '@/services/http': { subscribeApiContextChange: () => () => {} },
    '@/services/admin-source-download': service,
    '@/services/errors': { describeError: (error, fallback) => error?.message || fallback },
    '@/utils/format': { formatTime: String, formatDateTime: String },
  }, [...common, ...specific], {
    uni: { showToast() {}, redirectTo() {}, navigateTo: value => calls.navigate.push(value) },
    setInterval: () => 1, clearInterval() {},
  }).subject
  return {
    x, calls, app,
    start() { assert.equal(typeof enter, 'function'); enter() },
    setCatalog(value) { catalog = value },
    search: () => app ? x.doSearch() : x.runSearch(),
    retry: task => app ? x.retryTask(task) : x.retry(task),
    setQuery(value) { if (app) x.keyword.value = value; else x.searchForm.query = value },
    setProvider(value) { if (app) x.providerFilter.value = value; else x.searchForm.provider = value },
    select(items, stale = false) {
      x.results.value = items
      if (app) {
        x.selectedKeys.value = []
        if (stale) x.selectedKeys.value = items.map(x.resultKey)
        else items.forEach(x.toggleSelect)
      } else if (stale) x.selected.value = items
      else x.onSelectionChange(items)
    },
    selectedCount: () => app ? x.selectedCount.value : x.selected.value.length,
  }
}

const searchCalls = h => h.calls.get.filter(url => url.includes('/source-downloads/search?'))
async function assertMutationsBlocked(h, task = history) {
  const posts = h.calls.post.length
  const searches = searchCalls(h).length
  await h.search()
  await h.x.downloadSelected()
  await h.retry(task)
  await h.x.switchSourceForTask(task)
  assert.equal(h.calls.post.length, posts)
  assert.equal(searchCalls(h).length, searches)
}

for (const project of ['ShineMusicWeb', 'ShineMusicApp']) {
  test(`${project}: pending and empty catalogs allow history reads but never search or mutate`, async () => {
    const pending = deferred()
    const h = page(project, () => pending.promise)
    h.start()
    await flush()
    assert.equal(h.x.providersLoading.value, true)
    assert.equal(h.x.tasks.value[0].id, history.id, 'history loads without waiting for the catalog')
    h.setQuery('Song')
    h.select([item('netease')], true)
    await assertMutationsBlocked(h)
    pending.resolve([])
    await flush()
    assert.equal(h.x.providerNotice.value, emptyNotice)
    assert.equal(h.x.providerOptions.value.length, 0)
    assert.equal(h.x.canSearch.value, false)
    assert.equal(h.x.canDownload.value, false)
    assert.equal(h.selectedCount(), 0)
    await assertMutationsBlocked(h)
    assert.ok(h.x.providerLabel('netease'), 'historical labels remain available')
    if (h.app) {
      h.x.switchStatusFilter('failed')
      await flush()
      h.x.switchTaskSort('title:asc')
      await flush()
      h.x.goImportReview()
      assert.equal(h.calls.navigate[0].url, '/pages/admin/import')
    } else {
      h.x.taskStatus.value = 'failed'
      h.x.taskSort.value = 'title:asc'
      h.x.taskKeyword.value = 'archive'
      h.x.taskPage.value = 3
      h.x.taskPageSize.value = 20
      await h.x.loadTasks()
      assert.equal(h.x.taskTotal.value, 1)
    }
    const query = new URL(h.calls.get.at(-1), 'https://test.invalid').searchParams
    assert.equal(query.get('status'), 'failed')
    assert.equal(query.get('sortBy'), 'title')
    assert.equal(query.get('sortDirection'), 'asc')
    assert.equal(query.get('page'), h.app ? '1' : '3')
    if (!h.app) assert.equal(query.get('q'), 'archive')
    assert.equal(h.x.tasks.value[0].id, history.id)
  })

  test(`${project}: catalog failure revokes stale capabilities and recovery uses only the new registry`, async () => {
    const h = page(project, [provider('future-source'), provider('another-future-source')])
    h.start()
    await flush()
    h.select([item('future-source')])
    const current = { ...history, provider: 'future-source' }
    assert.equal(h.x.canRetryTask(current), true)
    assert.equal(h.x.canSwitchTask(current), true)
    const pending = deferred()
    h.setCatalog(() => pending.promise)
    const refresh = h.x.loadProviders()
    assert.equal(h.x.canSearch.value, false)
    assert.equal(h.x.canDownload.value, false)
    await assertMutationsBlocked(h, current)
    pending.reject(new Error('catalog offline'))
    await refresh
    assert.match(h.x.providersError.value, /catalog offline/)
    assert.equal(h.x.providerOptions.value.length, 0)
    assert.equal(h.selectedCount(), 0)
    assert.equal(h.x.tasks.value[0].id, history.id)
    await assertMutationsBlocked(h, current)
    h.setCatalog([provider('replacement-source')])
    await h.x.loadProviders()
    assert.deepEqual(Array.from(h.x.providerOptions.value, option => option.value), ['all', 'replacement-source'])
    assert.equal(h.x.canSearch.value, true)
    assert.equal(h.x.canRetryTask(current), false)
  })

  test(`${project}: new provider IDs work while metadata-only, search-only and removed sources cannot download`, async () => {
    const disabled = { implemented: true, enabled: false, status: 'disabled' }
    const unsupported = { implemented: false, enabled: true, status: 'unsupported' }
    const catalog = [
      provider('metadata-only', { search: disabled, download: disabled }),
      provider('search-only', { download: disabled }),
      provider('future-source'),
      provider('disabled-source', { enabled: false }),
      provider('unimplemented-source', { search: unsupported, download: unsupported }),
    ]
    const h = page(project, catalog)
    h.start()
    await flush()
    assert.deepEqual(Array.from(h.x.providerOptions.value, option => option.value), ['all', 'search-only', 'future-source'])
    h.setQuery('Song')
    h.setProvider('future-source')
    await h.search()
    assert.equal(new URL(searchCalls(h)[0], 'https://test.invalid').searchParams.get('provider'), 'future-source')
    h.select(catalog.map(p => item(p.provider)).concat(item('netease')))
    assert.equal(h.selectedCount(), 1)
    await h.x.downloadSelected()
    assert.equal(h.calls.post.length, 1)
    assert.equal(h.calls.post[0].body.provider, 'future-source')
    const current = { ...history, provider: 'future-source' }
    await h.retry(history)
    await h.x.switchSourceForTask(history)
    assert.equal(h.calls.post.length, 1, 'old source tasks stay read-only even when new sources exist')
    await h.retry(current)
    assert.ok(h.calls.post.at(-1).url.endsWith('/retry'))
    assert.equal(h.x.canSwitchTask(current), false, 'switch requires another searchable download source')
    h.setCatalog([...catalog, provider('another-future-source')])
    await h.x.loadProviders()
    await h.x.switchSourceForTask(current)
    assert.ok(h.calls.post.at(-1).url.endsWith('/switch-source'))
  })

  test(`${project}: a catalog emptied during search refresh prevents the search request`, async () => {
    const h = page(project, [provider('future-source')])
    h.start()
    await flush()
    h.setQuery('Song')
    h.select([item('future-source')])
    h.setCatalog([])
    await h.search()
    assert.equal(searchCalls(h).length, 0)
    assert.equal(h.calls.post.length, 0)
    assert.equal(h.x.providerNotice.value, emptyNotice)
    assert.equal(h.selectedCount(), 0)
  })
}
