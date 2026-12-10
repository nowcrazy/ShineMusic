/** Focused behavior regressions: node --test scripts/test-playlist-share.mjs */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import path from 'node:path'
import { tmpdir } from 'node:os'
import { createRequire } from 'node:module'
import ts from 'typescript'
import { build } from 'vite'
import { apiContracts } from './api-test-contracts.mjs'

const require = createRequire(import.meta.url)
const vue = require('vue')
const read = file => fs.readFileSync(new URL(`../src/${file}`, import.meta.url), 'utf8')
const plain = value => JSON.parse(JSON.stringify(value))
const flush = async () => { for (let i = 0; i < 15; i++) await Promise.resolve(); await vue.nextTick() }
const message = { success() {}, error() {}, warning() {}, info() {} }

function execute(file, dependencies = {}, expose = [], globals = {}) {
  let source = read(file)
  if (file.endsWith('.vue')) source = source.match(/<script setup lang="ts">([\s\S]*?)<\/script>/)[1]
  source = source.replaceAll('import.meta.env', '({})')
  source = source.replaceAll('import.meta.glob', '__importMetaGlob')
  if (expose.length) source += `\nexport const subject = { ${expose.join(', ')} }\n`
  const code = ts.transpileModule(source, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText
  const module = { exports: {} }
  const context = vm.createContext({ console, URL, Error, __importMetaGlob: () => ({}), ...globals })
  vm.runInContext(`(function(require,module,exports){${code}\n})`, context, { filename: file })(name => {
    if (name in dependencies) return dependencies[name]
    if (name === '@/types/api.validation.generated') return apiContracts
    if (name.endsWith('.vue') || name === '@element-plus/icons-vue') return {}
    throw new Error(`Unexpected dependency ${name} in ${file}`)
  }, module, module.exports)
  return module.exports
}

const redirects = execute('services/login-redirect.ts')
test('share login survives refresh with query/hash and never accepts an external/admin destination for ordinary accounts', () => {
  const share = '/share/playlist/token-1?from=friend#tracks'
  assert.equal(redirects.shareLoginRedirect(share), share)
  assert.equal(redirects.authenticatedLoginRedirect(share, false), share)
  assert.equal(redirects.authenticatedLoginRedirect(share, true), share)
  assert.equal(redirects.authenticatedLoginRedirect(undefined, true), '/dashboard')
  for (const value of ['//evil.test', '/\\evil.test', 'https://evil.test', '/login?redirect=/login', '/share/playlist/t/../../dashboard', '/share/playlist/t/extra', '/dashboard', ['/share/playlist/t']]) {
    assert.equal(redirects.shareLoginRedirect(value), null, String(value))
    assert.equal(redirects.authenticatedLoginRedirect(value, false), null, String(value))
  }
})

test('router permits authenticated ordinary share viewing while every admin child inherits the role restriction', async () => {
  const session = { isAdmin: vue.ref(false), isAuthenticated: vue.ref(false), restoreSession: async () => {}, enforceIdleTimeout() {} }
  const router = { beforeEach(fn) { this.guard = fn }, afterEach() {} }
  execute('router/index.ts', {
    'vue-router': { createWebHistory() {}, createRouter(options) { router.routes = options.routes; return router } },
    '@/services/session': session, '@/services/login-redirect': redirects,
  }, [], { document: { title: '' } })
  const share = router.routes.find(item => item.name === 'playlist-share')
  const admin = router.routes.find(item => item.path === '/')
  assert.equal(share.path, '/share/playlist/:token')
  assert.equal(share.children, undefined)
  assert.equal(admin.meta.requiresAdmin, true)
  const route = { name: 'playlist-share', fullPath: '/share/playlist/token-1?from=friend', meta: share.meta }
  assert.deepEqual(plain(await router.guard(route)), { name: 'login', query: { redirect: route.fullPath } })
  session.isAuthenticated.value = true
  assert.equal(await router.guard(route), true)
  for (const child of admin.children) {
    assert.deepEqual(plain(await router.guard({ ...child, meta: { ...admin.meta, ...child.meta } })), { name: 'forbidden' })
  }
  assert.equal(await router.guard({ name: 'login', meta: { public: true }, query: { redirect: route.fullPath } }), route.fullPath)
  session.isAdmin.value = true
  assert.equal(await router.guard({ name: 'login', meta: { public: true }, query: { redirect: route.fullPath } }), route.fullPath)
})

test('login captures the share redirect before the session watcher navigates; regular admin login still rejects ordinary accounts', async () => {
  for (const shareLogin of [true, false]) {
    const route = vue.reactive({ query: shareLogin ? { redirect: '/share/playlist/token-1?from=login' } : {} })
    const navigations = []
    let logouts = 0
    const x = execute('pages/auth/LoginView.vue', {
      vue, 'vue-router': { useRoute: () => route, useRouter: () => ({ replace: async value => navigations.push(value) }) },
      'element-plus': { ElMessage: message }, '@/services/errors': { describeError: error => error.message },
      '@/services/login-redirect': redirects,
      '@/services/session': { isAdmin: vue.ref(false), sessionStatus: vue.ref('anonymous'), restoreSession() {},
        async login() { route.query = {} }, async logout() { logouts++ } },
    }, ['formRef', 'handleSubmit']).subject
    x.formRef.value = { validate: async () => true }
    await x.handleSubmit()
    assert.equal(logouts, shareLogin ? 0 : 1)
    assert.deepEqual(navigations, shareLogin ? ['/share/playlist/token-1?from=login'] : [])
  }
})

test('main session recovery returns ordinary users to the share after refresh without entering admin or looping', async () => {
  const sessionStatus = vue.ref('unavailable')
  const session = { sessionStatus, isAdmin: vue.ref(false), isAuthenticated: vue.computed(() => sessionStatus.value === 'authenticated'),
    startSessionRecovery() {}, expireInactiveSession() {} }
  const share = '/share/playlist/token-1?from=refresh#tracks'
  const navigations = []
  const router = { currentRoute: vue.ref({ name: 'login', fullPath: `/login?redirect=${encodeURIComponent(share)}`, query: { redirect: share }, meta: { public: true } }),
    replace: async value => navigations.push(plain(value)) }
  const app = { use() { return this }, mount() {} }
  const scope = vue.effectScope()
  scope.run(() => execute('main.ts', {
    './platform/install': {}, 'element-plus/dist/index.css': {}, '@/styles/admin.scss': {},
    vue: { ...vue, createApp: () => app }, pinia: { createPinia() {} },
    'element-plus': { default: {}, ElMessage: message }, 'element-plus/es/locale/lang/zh-cn': { default: {} },
    './router': { default: router }, '@/locale': { createAppI18n() {} }, '@/services/session': session,
    '@/services/chunk-load-recovery': { installChunkLoadRecovery(candidate) { assert.equal(candidate, router) } },
    '@/services/login-redirect': redirects,
    '@/services/idle-session': { IDLE_TIMEOUT_MS: 60000, clearActivity() {}, startIdleWatcher() {} },
  }))
  try {
    sessionStatus.value = 'authenticated'
    await flush()
    assert.deepEqual(navigations, [share])
    router.currentRoute.value = { name: 'playlist-share', fullPath: share, query: {}, meta: {} }
    await flush()
    assert.equal(navigations.length, 1)
    router.currentRoute.value = { name: 'dashboard', fullPath: '/dashboard', query: {}, meta: { requiresAdmin: true } }
    await flush()
    assert.deepEqual(navigations.at(-1), { name: 'forbidden' })
  } finally { scope.stop() }
})

const preview = (matches = [true, false, false]) => ({
  platform: 'shinemusic', name: 'Entire playlist', total: matches.length, coverUrl: null, snapshotId: 'snapshot-1',
  tracks: matches.map((matched, index) => ({ title: `Song ${index}`, artists: ['Artist'], albumTitle: '', durationMs: 1000, matched, matchedTrackId: matched ? `track-${index}` : null })),
})
function importPage(parsed = preview()) {
  const calls = { import: [], queue: [], parse: [] }
  const timers = new Map()
  let timer = 0
  const service = {
    PlaylistImportPlatformLabel: {},
    async parsePlaylistImport(url) { calls.parse.push(url); return parsed },
    async importPlaylist(...args) { calls.import.push(plain(args)); return { playlistId: 'my-copy', total: parsed.total, matched: parsed.tracks.filter(item => item.matched).length, pending: parsed.tracks.filter(item => !item.matched).length } },
    async queuePlaylistDownloads(...args) { calls.queue.push(plain(args)); return { total: args[1].length, matched: 0, queued: args[1].length } },
    rematchPlaylist() {},
  }
  const x = execute('pages/admin/playlist-import.vue', {
    vue: { ...vue, onMounted() {}, onUnmounted() {} },
    'vue-router': { useRouter: () => ({ push() {} }) }, 'element-plus': { ElMessage: message },
    '@/services/playlist-import': service,
    '@/services/library': { getPlaylists: async () => ({ items: [] }), getPlaylist: async () => ({ detail: {
      tracks: [{ id: 'published' }], pendingTracks: [
        { id: 'review', title: 'Review', artists: [], status: 'needs_review' },
        { id: 'failed', title: 'Failed', artists: [], status: 'failed' },
      ],
    } }) },
    '@/services/errors': { describeError: error => error.message },
  }, ['form', 'preview', 'previewKeyword', 'previewTracks', 'handleParse', 'handleImport', 'handleQueueDownloads', 'selectTrack', 'selectAllTracks', 'selectedDownloadIndices', 'allTracksSelected', 'partiallySelected', 'queuedResult', 'actionError', 'publishedCount', 'progress'], {
    setInterval(fn) { timers.set(++timer, fn); return timer }, clearInterval(id) { timers.delete(id) },
  }).subject
  return { x, calls, service, timers }
}

test('global select-all/indeterminate/clear-all ignore search and omit matched rows', async () => {
  const { x } = importPage()
  x.form.url = 'https://system.test/share/playlist/token-1'
  await x.handleParse()
  x.previewKeyword.value = 'Song 1'
  assert.equal(x.previewTracks.value.length, 1)
  x.selectAllTracks(true)
  assert.deepEqual(plain(x.selectedDownloadIndices.value), [1, 2])
  assert.equal(x.allTracksSelected.value, true)
  x.selectTrack(1, false)
  assert.equal(x.partiallySelected.value, true)
  x.selectTrack(0, true)
  x.previewKeyword.value = 'no displayed rows'
  assert.deepEqual(plain(x.selectedDownloadIndices.value), [2])
  x.selectAllTracks(false)
  assert.deepEqual(plain(x.selectedDownloadIndices.value), [])
  assert.equal(x.allTracksSelected.value, false)
  assert.equal(x.partiallySelected.value, false)
})

test('only-download sends selected hidden unmatched source indices plus snapshot and never creates a playlist', async () => {
  const { x, calls } = importPage()
  x.form.url = '分享文案 https://external.test/short'
  await x.handleParse()
  await x.handleQueueDownloads()
  assert.equal(calls.queue.length, 0)
  x.selectTrack(2, true)
  x.previewKeyword.value = 'Song 0'
  await x.handleQueueDownloads()
  assert.deepEqual(calls.queue, [[x.form.url || calls.parse[0], [2], 'snapshot-1']])
  assert.equal(calls.import.length, 0)
  assert.equal(x.queuedResult.value.pending, 1)
})

test('create handles the entire parsed playlist with downloadMissing true for all missing, mixed and all matched', async () => {
  for (const matches of [[false, false, false], [true, false, false], [true, true, true]]) {
    const { x, calls, timers } = importPage(preview(matches))
    const url = 'https://system.test/share/playlist/token-1'
    x.form.url = url
    await x.handleParse()
    x.selectTrack(1, true)
    x.previewKeyword.value = 'no displayed rows'
    await x.handleImport()
    assert.deepEqual(calls.import, [[url, 'Entire playlist', true]])
    assert.equal(calls.queue.length, 0)
    assert.equal(x.queuedResult.value.total, 3)
    assert.equal(x.queuedResult.value.pending, matches.filter(item => !item).length)
    assert.equal(x.publishedCount.value, 1)
    assert.equal(x.progress.value.needsReview, 1)
    assert.equal(x.progress.value.failed, 1)
    assert.equal(timers.size, 0, 'review/failed rows must not masquerade as ongoing downloads or playable tracks')
  }
})

test('stale preview rejection retains selection for reparse and displays the backend error', async () => {
  const { x, service } = importPage()
  x.form.url = 'https://system.test/share/playlist/token-1'
  await x.handleParse()
  x.selectTrack(1, true)
  service.queuePlaylistDownloads = async () => { throw new Error('Preview expired; parse again') }
  await x.handleQueueDownloads()
  assert.equal(x.preview.value.snapshotId, 'snapshot-1')
  assert.deepEqual(plain(x.selectedDownloadIndices.value), [1])
  assert.equal(x.actionError.value, 'Preview expired; parse again')
  x.preview.value.snapshotId = null
  await x.handleQueueDownloads()
  assert.match(x.actionError.value, /快照不可用/)
  assert.deepEqual(plain(x.selectedDownloadIndices.value), [1])
})

test('canonical share links use configured system API origin in dev and runtime override when configured', async () => {
  let base = ''
  const calls = []
  const api = execute('services/playlist-share.ts', {
    './http': { API_PREFIX: '/api/v1', currentApiBase: () => base, captureSessionRevision: () => 1, assertSessionRevisionCurrent() {}, http: {
      async post(...args) { calls.push(['POST', ...args]); return { playlistId: 'mine', shareToken: 'token-1', sharePath: '/share/playlist/token-1' } },
      async get(...args) { calls.push(['GET', ...args]); return { id: 'source', tracks: [], pendingTracks: [] } },
    } },
  }, [], {
    __importMetaGlob: () => ({ '../../../config/hosts.json': JSON.stringify({ server: { origin: 'https://canonical.test' } }) }),
    window: { location: { origin: 'http://localhost:5175' } },
  })
  assert.equal(api.playlistShareLink('/share/playlist/token-1'), 'https://canonical.test/share/playlist/token-1')
  base = 'https://override.test/api-base'
  assert.equal(api.playlistShareLink('/share/playlist/token-1'), 'https://override.test/share/playlist/token-1')
  for (const path of ['//evil.test/share/playlist/token-1', '/pages/playlist/detail', '/share/playlist/token-1?other=1']) assert.throws(() => api.playlistShareLink(path))
  await api.createPlaylistShare('mine')
  await api.getPlaylistShare('token-1')
  assert.deepEqual(calls.map(args => args.slice(0, 2)), [['POST', '/api/v1/me/playlists/mine/share'], ['GET', '/api/v1/playlist-shares/token-1']])
  assert.ok(calls.every(args => typeof args[2]?.check === 'function'))
})

test('real Vite builds share links with missing private hosts config and preserves configured origins', async () => {
  const fixture = fs.mkdtempSync(path.join(tmpdir(), 'sm-share-config-'))
  const root = path.join(fixture, 'ShineMusicWeb')
  const entry = path.join(root, 'src/services/playlist-share.ts')
  fs.mkdirSync(path.dirname(entry), { recursive: true })
  fs.writeFileSync(entry, read('services/playlist-share.ts'))
  fs.writeFileSync(path.join(path.dirname(entry), 'http.ts'), `
    export const API_PREFIX = '/api/v1'
    export const currentApiBase = () => globalThis.shareApiBase || ''
    export const captureSessionRevision = () => 1
    export const assertSessionRevisionCurrent = () => {}
    export const http = { post() {}, get() {} }
  `)
  try {
    for (const configuredOrigin of [null, 'https://canonical.test']) {
      if (configuredOrigin) {
        fs.mkdirSync(path.join(fixture, 'config'))
        fs.writeFileSync(path.join(fixture, 'config/hosts.json'), JSON.stringify({ server: { origin: configuredOrigin } }))
      }
      const result = await build({
        root, configFile: false, envFile: false, logLevel: 'silent',
        build: { write: false, minify: false, rollupOptions: { external: ['@/types/api.validation.generated'] }, lib: { entry, formats: ['cjs'], fileName: () => 'share.cjs' } },
      })
      const outputs = Array.isArray(result) ? result.flatMap(item => item.output) : result.output
      const chunk = outputs.find(item => item.type === 'chunk' && item.isEntry)
      assert.ok(chunk, 'Vite emits the share module without requiring a private config file')
      const module = { exports: {} }
      const context = vm.createContext({ module, exports: module.exports, URL, window: { location: { origin: 'https://web.test' } },
        require(name) { assert.equal(name, '@/types/api.validation.generated'); return apiContracts },
      })
      vm.runInContext(chunk.code, context)
      assert.equal(module.exports.playlistShareLink('/share/playlist/token-1'), `${configuredOrigin || 'https://web.test'}/share/playlist/token-1`)
      context.shareApiBase = 'https://override.test/api-base'
      assert.equal(module.exports.playlistShareLink('/share/playlist/token-1'), 'https://override.test/share/playlist/token-1')
    }
  } finally {
    fs.rmSync(fixture, { recursive: true, force: true })
  }
})

test('share detail counts only published tracks as playable, copies the canonical source and handles deletion truthfully', async () => {
  class ApiError extends Error { constructor(status) { super('HTTP failure'); this.status = status } }
  const pending = execute('services/playlist-pending.ts')
  const original = { id: 'source', name: 'Shared playlist', tracks: [{ id: 'published' }], pendingTracks: [
    { id: 'review', title: 'Review', artists: [], sortOrder: 1, status: 'needs_review' },
    { id: 'missing', title: 'Missing', artists: [], sortOrder: 0, status: 'no_source' },
  ] }
  let response = async () => original
  const imports = []
  const route = vue.reactive({ params: { token: 'token-1' }, fullPath: '/share/playlist/token-1' })
  const timers = new Map()
  let timer = 0
  const scope = vue.effectScope()
  let x
  scope.run(() => { x = execute('pages/share/PlaylistShareView.vue', {
    vue: { ...vue, onMounted() {}, onBeforeUnmount() {} },
    'vue-router': { useRoute: () => route, useRouter: () => ({ replace() {} }) },
    'element-plus': { ElMessage: message }, '@/services/http': { ApiError, resolveUrl: value => value },
    '@/services/errors': { describeError: error => error.message },
    '@/services/session': { currentUser: vue.ref({ id: 'receiver' }), isAdmin: vue.ref(false), logout: async () => {} },
    '@/services/playlist-share': { getPlaylistShare: () => response(), playlistShareLink: path => `https://canonical.test${path}` },
    '@/services/playlist-pending': pending,
    '@/services/playlist-import': { async importPlaylist(...args) { imports.push(plain(args)); return { playlistId: 'my-copy', total: 3, matched: 1, pending: 2 } } },
    '@/services/playlist-playback': {}, '@/services/player': { usePlayer: () => ({ state: {}, clearPlayer() {} }) },
    '@/utils/format': { formatTime: String },
  }, ['detail', 'loadShare', 'copyName', 'saveCopy', 'savedCopy', 'loadError', 'pendingRows', 'publishedTracks', 'totalCount'], {
    document: { visibilityState: 'visible' },
    setTimeout(fn) { timers.set(++timer, fn); return timer }, clearTimeout(id) { timers.delete(id) },
  }).subject })
  try {
    await flush()
    assert.equal(x.totalCount.value, 3)
    assert.equal(x.publishedTracks.value.length, 1)
    assert.deepEqual(plain(x.pendingRows.value.map(item => item.meta.label)), ['无音源', '待审核'])
    assert.equal(timers.size, 1, 'review status can still become published and must refresh')
    await x.saveCopy()
    assert.deepEqual(imports, [['https://canonical.test/share/playlist/token-1', 'Shared playlist', true]])
    assert.equal(x.savedCopy.value.playlistId, 'my-copy')
    response = async () => { throw new ApiError(404) }
    await x.loadShare()
    assert.equal(x.detail.value, null)
    assert.equal(x.loadError.value, '歌单不存在或分享已失效')
    assert.equal(x.savedCopy.value.playlistId, 'my-copy', 'deleting the source does not delete the receiver copy')
    assert.equal(timers.size, 0)
  } finally { scope.stop() }
})
