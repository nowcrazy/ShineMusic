import { expect, test, type Page, type Route } from '@playwright/test'

const track = {
  id: '00000000-0000-0000-0000-000000000002', title: '已收录的第二名',
  artists: [{ id: 'chart-artist', name: '榜单艺人' }],
  album: { id: 'chart-album', title: '榜单专辑' }, genres: ['流行'], durationMs: 180_000,
  artworkUrl: null, audio: { container: 'mp3', codec: 'mp3', bitrateKbps: 128 },
}
const paged = (items: unknown[]) => ({ items, page: 1, pageSize: 20, total: items.length })
function externalChart(source: string, overrides: Record<string, unknown> = {}) {
  return {
    id: `${source}-hot`, source, title: source === 'netease' ? '网易云热歌榜' : 'QQ音乐热歌榜',
    sourceUrl: 'https://example.test/chart', updatedAt: '2026-12-06T08:00:00Z',
    fetchedAt: '2026-12-06T08:10:00Z', stale: false, status: 'ready',
    tracks: [
      { rank: 1, sourceTrackId: 'external-only', title: '尚未收录的第一名', artists: ['外部艺人'], albumTitle: '外部专辑', durationMs: 180_000, artworkUrl: null, sourceUrl: 'https://example.test/song/1', track: null },
      { rank: 2, sourceTrackId: 'external-matched', title: track.title, artists: ['榜单艺人'], albumTitle: '榜单专辑', durationMs: 180_000, artworkUrl: null, sourceUrl: 'https://example.test/song/2', track },
    ],
    ...overrides,
  }
}
type MockOptions = { external?: (source: string, call: number) => Promise<ReturnType<typeof externalChart>> }
async function mockCharts(page: Page, options: MockOptions = {}) {
  const calls: Record<string, number> = {}
  const json = (route: Route, body: unknown) => route.fulfill({ status: 200, contentType: 'application/json; charset=utf-8', body: JSON.stringify({ data: body, error: null }) })
  await page.route('https://ipv4.icanhazip.com/**', route => route.fulfill({ status: 200, body: '8.8.8.8' }))
  await page.route('**/api/v1/**', async route => {
    const url = new URL(route.request().url())
    const path = url.pathname
    if (route.request().method() === 'OPTIONS') return route.fulfill({ status: 204 })
    if (path.endsWith('/system/capabilities')) return json(route, {
      anonymousPlayback: true, userCollections: true, songRequests: true, userUploads: false,
      adminLibraryImport: false, manualReview: true, editorialCollections: true, listeningEvents: false,
      personalizedRecommendations: false, serverTranscoding: true, allowedFormats: [], maxUploadSizeBytes: null, minimumPasswordStrength: 2,
    })
    if (path.endsWith('/charts/external')) {
      const source = url.searchParams.get('source') ?? 'netease'
      const call = calls[source] = (calls[source] ?? 0) + 1
      return json(route, { source, items: [options.external ? await options.external(source, call) : externalChart(source)] })
    }
    if (path.endsWith('/charts')) return json(route, { items: [
      { id: 'weekly-plays', title: '七日热听榜', description: '', source: 'internal', metric: 'listeners', computedAtUtc: '2026-12-06T08:00:00Z', periodStartUtc: '2026-11-29T08:00:00Z', entries: [{ rank: 1, trackId: track.id, listenerCount: 7, playCount: 24, favoriteCount: null }], tracks: [track] },
      { id: 'favorites', title: '收藏榜', description: '', source: 'internal', metric: 'favorites', computedAtUtc: '2026-12-06T08:00:00Z', entries: [{ rank: 1, trackId: track.id, listenerCount: null, playCount: null, favoriteCount: 3 }], tracks: [track] },
      { id: 'new-arrivals', title: '新上架', description: '', source: 'internal', metric: 'publishedAt', computedAtUtc: '2026-12-06T08:00:00Z', entries: [], tracks: [track] },
      { id: 'all-time-plays', title: '累计热听榜', description: '', source: 'internal', metric: 'listeners', computedAtUtc: '2026-12-06T08:00:00Z', entries: [], tracks: [] },
    ] })
    if (path.endsWith('/music/home')) return json(route, { featured: null, collections: [], recentlyAdded: paged([]) })
    if (path.endsWith('/recommendations/daily')) return json(route, { date: '2026-12-06', personalized: false, tracks: [] })
    if (path.endsWith('/me/notifications/unread-count')) return json(route, { count: 0 })
    if (path.endsWith('/me/feedback')) return json(route, [])
    return json(route, paged([]))
  })
  return calls
}

test.describe('Charts', () => {
  test.use({ locale: 'zh-CN' })

  test('the first tab is Charts and starts with the NetEase source', async ({ page }) => {
    const calls = await mockCharts(page)
    await page.goto('/')
    await expect(page.locator('.tabbar .active')).toHaveText('榜单')
    await expect(page.locator('.source-tabs').getByRole('button', { name: '网易云音乐', exact: true })).toHaveAttribute('aria-pressed', 'true')
    await expect(page.locator('.chart-title')).toHaveText('网易云热歌榜')
    await expect(page.locator('.chart-meta')).toContainText('2 首 · 本站可播放 1 首')
    await expect(page.locator('.preview-row .uncollected')).toHaveText('未收录')
    expect(calls.netease).toBe(1)
    expect(calls.qq).toBeUndefined()
  })

  test('a late response from the previous source cannot replace the selected chart', async ({ page }) => {
    let releaseNetEase!: () => void
    const netEaseGate = new Promise<void>(resolve => { releaseNetEase = resolve })
    let netEaseStarted!: () => void
    const started = new Promise<void>(resolve => { netEaseStarted = resolve })
    await mockCharts(page, { external: async source => {
      if (source === 'netease') { netEaseStarted(); await netEaseGate }
      return externalChart(source)
    } })
    await page.goto('/')
    await started
    await page.locator('.source-tabs').getByRole('button', { name: 'QQ 音乐', exact: true }).click()
    await expect(page.locator('.chart-title')).toHaveText('QQ音乐热歌榜')
    const oldResponse = page.waitForResponse(response => response.url().includes('/charts/external?source=netease'))
    releaseNetEase()
    await (await oldResponse).finished()
    await page.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())))
    await expect(page.locator('.chart-title')).toHaveText('QQ音乐热歌榜')
    await expect(page.locator('.source-tabs').getByRole('button', { name: 'QQ 音乐', exact: true })).toHaveAttribute('aria-pressed', 'true')
  })

  test('external details keep the original rank when only playable songs are shown', async ({ page }) => {
    await mockCharts(page)
    await page.goto('/#/pages/charts/detail?id=netease-hot&source=netease')
    await expect(page.locator('.uncollected-row')).toContainText('尚未收录的第一名')
    await expect(page.locator('.uncollected-row .entry-rank')).toHaveText('01')
    await expect(page.locator('.tr-row .tr-index')).toHaveText('02')
    await expect(page.getByRole('button', { name: '播放已收录', exact: true })).toBeEnabled()
    await page.getByRole('button', { name: '仅可播放', exact: true }).click()
    await expect(page.locator('.uncollected-row')).toHaveCount(0)
    await expect(page.locator('.tr-row')).toHaveCount(1)
    await expect(page.locator('.tr-row .tr-index')).toHaveText('02')
    await page.getByRole('button', { name: '完整榜单', exact: true }).click()
    await expect(page.locator('.uncollected-row')).toHaveCount(1)
  })

  test('unavailable charts can retry and recover without fabricated songs', async ({ page }) => {
    await mockCharts(page, { external: async (source, call) => externalChart(source, call === 1 ? { status: 'unavailable', tracks: [], updatedAt: null, fetchedAt: null } : {}) })
    await page.goto('/')
    await expect(page.locator('.chart-meta')).toContainText('暂时无法获取这个榜单')
    await expect(page.locator('.preview-row')).toHaveCount(0)
    await page.getByRole('button', { name: '重新获取', exact: true }).click()
    await expect(page.locator('.preview-row')).toHaveCount(2)
    await expect(page.locator('.chart-meta')).toContainText('本站可播放 1 首')
  })

  test('stale snapshots keep their songs and disclose the failed sync in both views', async ({ page }) => {
    await mockCharts(page, { external: async source => externalChart(source, { stale: true }) })
    await page.goto('/')
    await expect(page.locator('.sync-notice')).toContainText('正在展示上次获取的榜单')
    await expect(page.locator('.preview-row')).toHaveCount(2)
    await page.getByRole('button', { name: '查看完整榜单', exact: true }).click()
    await expect(page).toHaveURL(/source=netease/)
    await expect(page.locator('.chart-page .sync-notice')).toContainText('正在展示上次获取的榜单')
    await expect(page.locator('.uncollected-row')).toHaveCount(1)
    await expect(page.locator('.tr-row')).toHaveCount(1)
  })

  test('site charts show their listener and favorite counts and distinguish new arrivals', async ({ page }) => {
    await mockCharts(page)
    await page.goto('/')
    await page.locator('.source-tabs').getByRole('button', { name: '站内', exact: true }).click()
    const weekly = page.locator('.chart-section').filter({ has: page.locator('.chart-title', { hasText: '七日热听' }) })
    await expect(weekly.locator('.metric')).toHaveText('7 位听众')
    const favorites = page.locator('.chart-section').filter({ has: page.locator('.chart-title', { hasText: '大家收藏' }) })
    await expect(favorites.locator('.metric')).toHaveText('3 人收藏')
    const arrivals = page.locator('.chart-section').filter({ has: page.locator('.chart-title', { hasText: '新上架' }) })
    await expect(arrivals.locator('.chart-rule')).toContainText('本站公开上架时间')
    await expect(page.getByText('累计热听', { exact: true })).toHaveCount(0)
    await page.getByRole('button', { name: '更多站内榜单', exact: true }).click()
    await expect(page.getByText('累计热听', { exact: true })).toBeVisible()
    await arrivals.getByRole('button', { name: '新上架', exact: true }).click()
    await expect(page).toHaveURL(/id=new-arrivals/)
    await expect(page.locator('.chart-page .title')).toHaveText('新上架')
    await expect(page.locator('.chart-page .description')).toContainText('本站公开上架时间')
  })
})

