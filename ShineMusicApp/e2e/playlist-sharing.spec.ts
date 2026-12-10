import { expect, test, type Page, type Route } from '@playwright/test'

const externalUrl = 'https://music.163.com/playlist?id=123456'
const shareToken = 'share-token-qa'
const track = {
  id: 'track-qa-1', title: '已有歌曲',
  artists: [{ id: 'artist-qa-1', name: '测试歌手' }],
  album: { id: 'album-qa-1', title: '测试专辑' }, genres: [], durationMs: 180_000,
  artworkUrl: null, audio: { container: 'wav', codec: 'pcm_s16le', bitrateKbps: 128 },
}

type Call = { method: string; path: string; url: string; body?: Record<string, unknown>; authorization?: string }
type MockOptions = { matchedCount?: number; expireQueueOnce?: boolean; deletedShare?: boolean; recipient?: boolean }

function previewFor(matchedCount = 1, internal = false) {
  const titles = internal ? ['已有歌曲', '缺失甲', '缺失乙', '待审核曲目', '尚未入库曲目'] : ['已有歌曲', '缺失甲', '缺失乙']
  return {
    platform: internal ? 'shinemusic' : 'netease', name: internal ? '朋友的歌单' : '测试歌单',
    coverUrl: null, total: titles.length, snapshotId: 'preview-snapshot-1',
    tracks: titles.map((title, index) => ({
      title, artists: ['测试歌手'], albumTitle: '测试专辑', durationMs: 180_000,
      matched: index < matchedCount, matchedTrackId: index < matchedCount ? `library-${index}` : null,
    })),
  }
}

function detailFor(preview: ReturnType<typeof previewFor>, id: string, name = preview.name) {
  return {
    id, name, description: null, artworkUrl: null, updatedAt: '2026-12-06T00:00:00Z',
    tracks: preview.tracks.filter(item => item.matched).map((item, index) => ({ ...track, id: `library-${index}`, title: item.title })),
    pendingTracks: preview.tracks.flatMap((item, index) => item.matched ? [] : [{
      id: `pending-${index}`, title: item.title, artists: item.artists, albumTitle: item.albumTitle,
      durationMs: item.durationMs, coverUrl: null, sortOrder: index, status: 'pending',
    }]),
  }
}

function silentWav() {
  const pcmLength = 8_000 * 8 * 2
  const wav = Buffer.alloc(44 + pcmLength)
  wav.write('RIFF', 0); wav.writeUInt32LE(36 + pcmLength, 4); wav.write('WAVE', 8)
  wav.write('fmt ', 12); wav.writeUInt32LE(16, 16); wav.writeUInt16LE(1, 20)
  wav.writeUInt16LE(1, 22); wav.writeUInt32LE(8_000, 24); wav.writeUInt32LE(16_000, 28)
  wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write('data', 36); wav.writeUInt32LE(pcmLength, 40)
  return wav
}

async function json(route: Route, body: unknown, status = 200) {
  const envelope = status >= 400
    ? { data: null, error: { traceId: 'e2e-trace', ...(body as { error: object }).error } }
    : { data: body, error: null }
  await route.fulfill({ status, contentType: 'application/json; charset=utf-8', headers: { 'access-control-allow-origin': '*' }, body: status === 204 ? '' : JSON.stringify(envelope) })
}

async function mockApi(page: Page, options: MockOptions = {}) {
  const calls: Call[] = []
  const pageResult = (items: unknown[]) => ({ items, page: 1, pageSize: 100, total: items.length })
  let parsed = previewFor(options.matchedCount)
  let parsedUrl = ''
  let snapshot = 0
  let expireQueue = options.expireQueueOnce ?? false
  const ownDetail = detailFor(previewFor(), 'owned-playlist')
  const sharedDetail = detailFor(previewFor(1, true), 'original-playlist')
  sharedDetail.pendingTracks.forEach((pending, index) => { pending.status = ['no_source', 'failed', 'needs_review', 'missing'][index] })
  const playlists = new Map([['owned-playlist', ownDetail]])

  await page.route('https://ipv4.icanhazip.com/**', route => route.fulfill({ status: 200, contentType: 'text/plain', body: '8.8.8.8' }))
  await page.route('**/api/v1/**', async route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    const method = request.method()
    const body = request.postData() ? request.postDataJSON() as Record<string, unknown> : undefined
    calls.push({ method, path, url: request.url(), body, authorization: request.headers().authorization })
    if (method === 'OPTIONS') return route.fulfill({ status: 204, headers: {
      'access-control-allow-origin': '*', 'access-control-allow-methods': 'GET,POST,PUT,PATCH,DELETE,OPTIONS',
      'access-control-allow-headers': request.headers()['access-control-request-headers'] ?? '*',
    } })
    if (path.endsWith('/system/capabilities')) return json(route, {
      anonymousPlayback: true, userCollections: true, songRequests: true, adminLibraryImport: false,
      manualReview: true, editorialCollections: false, listeningEvents: false, personalizedRecommendations: false,
      serverTranscoding: true, userUploads: false, allowedFormats: [], maxUploadSizeBytes: null, minimumPasswordStrength: 2,
    })
    if (path.endsWith('/auth/login') || path.endsWith('/auth/refresh')) return json(route, {
      accessToken: 'qa-access-token', refreshToken: 'qa-refresh-token', tokenType: 'Bearer', expiresIn: 3600,
    })
    if (path === '/api/v1/me') return json(route, {
      id: options.recipient ? 'recipient-user' : 'owner-user', email: 'qa@example.test', displayName: '测试用户', roles: ['user'],
    })
    if (path.endsWith('/me/theme')) return json(route, { enabled: false, maskOpacity: 0, accent: null, accent2: null, accent3: null, wallpaperUrl: null })
    if (path.endsWith('/me/feedback')) return json(route, [])
    if (path.endsWith('/me/notifications/unread-count')) return json(route, { count: 0 })
    if (path.endsWith('/music/home')) return json(route, { featured: track, collections: [], recentlyAdded: pageResult([track]) })
    if (path.endsWith('/recommendations/daily')) return json(route, { date: '2026-12-06', personalized: false, tracks: [track] })
    if (path.endsWith('/me/playlist-imports/parse') && method === 'POST') {
      parsedUrl = String(body?.url ?? '')
      parsed = previewFor(options.matchedCount ?? 1, parsedUrl.includes(`/share/playlist/${shareToken}`))
      parsed.snapshotId = `preview-snapshot-${++snapshot}`
      return json(route, parsed)
    }
    if (path.endsWith('/me/playlist-imports/queue') && method === 'POST') {
      if (expireQueue) {
        expireQueue = false
        return json(route, { error: { code: 'validation_error', message: 'url: 预览已过期或发生变化，请重新解析后选择曲目。' } }, 400)
      }
      const indices = body?.selectedIndices as number[] | undefined
      if (body?.url !== parsedUrl || body?.snapshotId !== parsed.snapshotId || !indices?.length || indices.some(index => !parsed.tracks[index] || parsed.tracks[index].matched)) {
        return json(route, { error: { code: 'invalid_selection', message: 'Selection must match the parsed playlist' } }, 400)
      }
      return json(route, { total: indices.length, matched: 0, queued: indices.length })
    }
    if (path.endsWith('/me/playlist-imports/import') && method === 'POST') {
      if (body?.downloadMissing !== true) return json(route, { error: { code: 'missing_download_mode', message: 'Explicit download mode required' } }, 400)
      const original = String(body?.url).includes(`/share/playlist/${shareToken}`) ? previewFor(1, true) : previewFor(options.matchedCount)
      const created = detailFor(original, 'new-playlist', String(body?.name || original.name))
      playlists.set(created.id, created)
      return json(route, { playlistId: created.id, total: original.total, matched: created.tracks.length, pending: created.pendingTracks.length })
    }
    if (path === '/api/v1/me/playlists/owned-playlist/share' && method === 'POST') return json(route, {
      playlistId: ownDetail.id, shareToken, sharePath: `/share/playlist/${shareToken}`,
    })
    if (path.startsWith('/api/v1/playlist-shares/') && method === 'GET') {
      return options.deletedShare ? json(route, { error: { code: 'not_found', message: 'Playlist not found' } }, 404) : json(route, sharedDetail)
    }
    if (path === '/api/v1/me/playlists' && method === 'GET') return json(route, pageResult([...playlists.values()].map(detail => ({ ...detail, trackCount: detail.tracks.length }))))
    if (/\/me\/playlists\/[^/]+$/.test(path) && method === 'GET') {
      const detail = playlists.get(path.split('/').at(-1)!)
      return detail ? json(route, detail) : json(route, { error: { code: 'not_found', message: 'Playlist not found' } }, 404)
    }
    if (path.endsWith('/stream')) return route.fulfill({ status: 200, contentType: 'audio/wav', body: silentWav() })
    if (/\/tracks\/[^/]+$/.test(path)) return json(route, track)
    if (path.includes('/lyrics')) return path.endsWith('/default')
      ? json(route, { error: { code: 'resource_not_found', message: 'No default lyric' } }, 404)
      : json(route, [])
    return json(route, pageResult([]))
  })
  return { calls }
}

async function signIn(page: Page) {
  await page.goto('/#/pages/auth/login')
  const fields = page.locator('.field-input input, input.field-input')
  await fields.nth(0).fill('qa@example.test')
  await fields.nth(1).fill('qa-password')
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.getByRole('button', { name: '曲库', exact: true })).toBeVisible()
}

async function parse(page: Page, url = externalUrl) {
  await page.goto('/#/pages/playlist/import')
  await page.locator('.url-input input, input.url-input').fill(url)
  await expect(page.getByRole('button', { name: '解析', exact: true })).toBeEnabled()
  await page.getByRole('button', { name: '解析', exact: true }).click()
  await expect(page.locator('.summary-name')).toBeVisible()
}

function postCalls(calls: Call[], suffix: string) {
  return calls.filter(call => call.method === 'POST' && call.path.endsWith(suffix))
}

test.describe('App playlist import and sharing', () => {
  test.use({ locale: 'zh-CN' })

  test('all, none and mixed selection include hidden missing tracks and exclude matched rows', async ({ page }) => {
    await mockApi(page)
    await signIn(page)
    await parse(page)
    const all = page.getByRole('checkbox', { name: '全选待下载歌曲', exact: true })
    const first = page.getByRole('checkbox', { name: '选择下载 缺失甲', exact: true })
    const second = page.getByRole('checkbox', { name: '选择下载 缺失乙', exact: true })
    await expect(page.getByRole('checkbox', { name: '选择下载 已有歌曲', exact: true })).toBeDisabled()
    await expect(all).toHaveAttribute('aria-checked', 'true')
    await all.click()
    await expect(all).toHaveAttribute('aria-checked', 'false')
    await expect(page.getByRole('button', { name: '仅下载', exact: true })).toBeDisabled()
    await first.click()
    await expect(all).toHaveAttribute('aria-checked', 'mixed')
    await page.locator('.search-input input, input.search-input').fill('缺失乙')
    await expect(page.locator('.track-row')).toHaveCount(1)
    await expect(page.locator('.selected-count')).toHaveText('已选 1 首待下载')
    await all.click()
    await expect(page.locator('.selected-count')).toHaveText('已选 2 首待下载')
    await expect(second).toHaveAttribute('aria-checked', 'true')
    await all.click()
    await expect(page.locator('.selected-count')).toHaveText('已选 0 首待下载')
    await page.locator('.search-input input, input.search-input').fill('')
    await expect(first).toHaveAttribute('aria-checked', 'false')
    await expect(second).toHaveAttribute('aria-checked', 'false')
    await second.click()
    await expect(first).toHaveAttribute('aria-checked', 'false')
    await expect(all).toHaveAttribute('aria-checked', 'mixed')
  })

  test('creation includes the entire parsed playlist despite partial selection, search and an edited URL', async ({ page }) => {
    const { calls } = await mockApi(page)
    await signIn(page)
    const shareText = `分享歌单：测试歌单 ${externalUrl}，来听听吧`
    await parse(page, shareText)
    await page.getByRole('checkbox', { name: '全选待下载歌曲', exact: true }).click()
    await page.getByRole('checkbox', { name: '选择下载 缺失乙', exact: true }).click()
    await page.locator('.search-input input, input.search-input').fill('缺失乙')
    await page.locator('.url-input input, input.url-input').fill('https://music.163.com/playlist?id=unparsed')
    await page.getByRole('button', { name: '创建歌单并下载', exact: true }).click()
    await expect(page.locator('.detail-title')).toHaveText('测试歌单')
    expect(postCalls(calls, '/playlist-imports/import').map(call => call.body)).toEqual([{ url: shareText, name: '测试歌单', downloadMissing: true }])
    expect(postCalls(calls, '/playlist-imports/queue')).toHaveLength(0)
    await expect(page.locator('.tr-row')).toHaveCount(1)
    await expect(page.locator('.pending-row')).toHaveCount(2)
    await expect(page.locator('.playable-count')).toHaveText('可播放 1 首')
  })

  for (const matchedCount of [0, 3]) {
    test(`creation handles ${matchedCount === 0 ? 'an entirely missing' : 'an entirely matched'} playlist with no selection`, async ({ page }) => {
      const { calls } = await mockApi(page, { matchedCount })
      await signIn(page)
      await parse(page)
      const all = page.getByRole('checkbox', { name: '全选待下载歌曲', exact: true })
      if (matchedCount === 0) await all.click()
      else await expect(all).toBeDisabled()
      await expect(page.getByRole('button', { name: '仅下载', exact: true })).toBeDisabled()
      await page.locator('.search-input input, input.search-input').fill('没有匹配的搜索')
      await expect(page.locator('.track-row')).toHaveCount(0)
      await page.getByRole('button', { name: '创建歌单并下载', exact: true }).click()
      await expect(page.locator('.detail-title')).toHaveText('测试歌单')
      await expect(page.locator('.tr-row')).toHaveCount(matchedCount)
      await expect(page.locator('.pending-row')).toHaveCount(3 - matchedCount)
      await expect(page.locator('.playable-count')).toHaveText(`可播放 ${matchedCount} 首`)
      expect(postCalls(calls, '/playlist-imports/import')[0]?.body?.downloadMissing).toBe(true)
      expect(postCalls(calls, '/playlist-imports/queue')).toHaveLength(0)
    })
  }

  test('download only enqueues selected missing indices from the parsed snapshot and never creates a playlist', async ({ page }) => {
    const { calls } = await mockApi(page)
    await signIn(page)
    await parse(page)
    await page.getByRole('checkbox', { name: '全选待下载歌曲', exact: true }).click()
    await page.getByRole('checkbox', { name: '选择下载 缺失乙', exact: true }).click()
    await page.locator('.search-input input, input.search-input').fill('已有歌曲')
    await page.locator('.url-input input, input.url-input').fill('https://music.163.com/playlist?id=unparsed')
    await page.getByRole('button', { name: '仅下载', exact: true }).click()
    await expect(page.locator('.queue-message')).toContainText('已加入下载队列 1 首')
    await expect(page.locator('.queue-message')).toContainText('未创建歌单')
    expect(postCalls(calls, '/playlist-imports/queue').map(call => call.body)).toEqual([{ url: externalUrl, selectedIndices: [2], snapshotId: 'preview-snapshot-1' }])
    expect(postCalls(calls, '/playlist-imports/import')).toHaveLength(0)
    expect(postCalls(calls, '/me/playlists')).toHaveLength(0)
    await expect(page).toHaveURL(/pages\/playlist\/import/)
    await expect(page.getByRole('button', { name: '仅下载', exact: true })).toBeDisabled()
  })

  test('an expired snapshot requires a new parse before selected downloads can be submitted again', async ({ page }) => {
    const { calls } = await mockApi(page, { expireQueueOnce: true })
    await signIn(page)
    await parse(page)
    await page.getByRole('button', { name: '仅下载', exact: true }).click()
    await expect(page.locator('.queue-message')).toContainText('请重新解析')
    await expect(page.getByRole('button', { name: '仅下载', exact: true })).toBeDisabled()
    await page.getByRole('button', { name: '解析', exact: true }).click()
    await expect(page.getByRole('button', { name: '仅下载', exact: true })).toBeEnabled()
    await page.getByRole('button', { name: '仅下载', exact: true }).click()
    await expect(page.locator('.queue-message')).toContainText('已加入下载队列 2 首')
    expect(postCalls(calls, '/playlist-imports/queue')[1]?.body?.snapshotId).toBe('preview-snapshot-2')
    expect(postCalls(calls, '/playlist-imports/import')).toHaveLength(0)
  })

  test('an owner generates and copies the canonical server share link', async ({ page, context }) => {
    await context.grantPermissions(['clipboard-read', 'clipboard-write'])
    const { calls } = await mockApi(page)
    await signIn(page)
    await page.goto('/#/pages/playlist/detail?id=owned-playlist')
    await page.getByRole('button', { name: '分享', exact: true }).click()
    await expect(page.getByText('分享链接已复制', { exact: true })).toBeVisible()
    const shareCall = postCalls(calls, '/owned-playlist/share')[0]!
    expect(shareCall.authorization).toBe('Bearer qa-access-token')
    const expectedUrl = `${new URL(shareCall.url).origin}/share/playlist/${shareToken}`
    await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(expectedUrl)
  })

  test('internal links parse through the server and open a playable read-only original that can be saved as a copy', async ({ page }) => {
    const { calls } = await mockApi(page, { recipient: true })
    await signIn(page)
    const serverOrigin = new URL(calls.find(call => call.path === '/api/v1/me')!.url).origin
    const internalUrl = `${serverOrigin}/share/playlist/${shareToken}`
    const shareText = `朋友分享了歌单：${internalUrl}`
    await parse(page, shareText)
    expect(postCalls(calls, '/playlist-imports/parse').at(-1)?.body).toEqual({ url: shareText })
    await expect(page.locator('.summary-name')).toHaveText('朋友的歌单')
    await page.getByRole('button', { name: '查看原歌单并播放', exact: true }).click()
    await expect(page.locator('.detail-title')).toHaveText('朋友的歌单')
    await expect(page.locator('.shared-notice')).toContainText('原歌单只读')
    await expect(page.locator('.playable-count')).toHaveText('可播放 1 首')
    await expect(page.locator('.pending-row')).toHaveCount(4)
    for (const status of ['暂无音源', '获取失败', '待审核', '尚未入库']) {
      await expect(page.locator('.pending-summary')).toContainText(`${status} 1 首`)
    }
    await expect(page.locator('.management-bar')).toHaveCount(0)
    await expect(page.locator('.share-button')).toHaveCount(0)
    await expect(page.getByRole('button', { name: '添加歌曲', exact: true })).toHaveCount(0)
    await page.getByRole('button', { name: '播放 已有歌曲', exact: true }).click()
    await expect(page.locator('.now-title')).toHaveText('已有歌曲')
    await page.getByRole('button', { name: '保存为我的歌单并下载', exact: true }).click()
    await expect(page).toHaveURL(/pages\/playlist\/detail\?id=new-playlist/)
    await expect(page.locator('.management-bar')).toBeVisible()
    await expect(page.locator('.shared-notice:visible')).toHaveCount(0)
    expect(postCalls(calls, '/playlist-imports/import').map(call => call.body)).toEqual([{ url: internalUrl, name: '朋友的歌单', downloadMissing: true }])
    expect(calls.some(call => /\/me\/playlists\/original-playlist/.test(call.path))).toBe(false)
    expect(calls.some(call => ['PATCH', 'DELETE', 'PUT'].includes(call.method))).toBe(false)
  })

  test('a removed shared playlist shows the unavailable state without play or original management actions', async ({ page }) => {
    await mockApi(page, { deletedShare: true, recipient: true })
    await signIn(page)
    await page.goto(`/#/pages/playlist/detail?shareToken=${shareToken}`)
    await expect(page.getByText(/歌单不存在/)).toBeVisible()
    await expect(page.locator('.save-copy')).toHaveCount(0)
    await expect(page.locator('.management-bar')).toHaveCount(0)
    await expect(page.locator('.tr-row')).toHaveCount(0)
  })
})
