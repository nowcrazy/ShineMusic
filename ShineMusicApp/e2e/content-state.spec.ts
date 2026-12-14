import { expect, test, type Page, type Route } from '@playwright/test'

const track = {
  id: 'state-track', title: '真实测试歌曲', artists: [{ id: 'state-artist', name: '测试艺人' }],
  album: { id: 'state-album', title: '测试专辑' }, genres: ['流行'], durationMs: 180_000,
  artworkUrl: null, audio: { container: 'mp3', codec: 'mp3', bitrateKbps: 128 },
}
const paged = (items: unknown[]) => ({ items, page: 1, pageSize: 20, total: items.length })
type ContentPath = 'home' | 'daily' | 'artist' | 'charts'
type Outcome = 'success' | 'empty' | 'abort' | 'unavailable'
type ResponsePlan = (path: ContentPath, call: number) => Outcome | Promise<Outcome>

async function mockContent(page: Page, plan: ResponsePlan) {
  const calls: Record<ContentPath, number> = { home: 0, daily: 0, artist: 0, charts: 0 }
  const json = (route: Route, body: unknown, status = 200) => route.fulfill({
    status, contentType: 'application/json; charset=utf-8',
    body: JSON.stringify(status >= 400
      ? { data: null, error: { code: 'temporary_failure', message: 'Temporary failure', traceId: 'state-test' } }
      : { data: body, error: null }),
  })
  await page.route('https://ipv4.icanhazip.com/**', route => route.fulfill({ status: 200, body: '8.8.8.8' }))
  await page.route('**/api/v1/**', async route => {
    const url = new URL(route.request().url())
    const path = url.pathname
    if (path.endsWith('/system/capabilities')) return json(route, {
      anonymousPlayback: true, userCollections: true, songRequests: true, userUploads: true,
      adminLibraryImport: false, manualReview: true, editorialCollections: true,
      listeningEvents: false, personalizedRecommendations: false, serverTranscoding: true,
      allowedFormats: [], maxUploadSizeBytes: null, minimumPasswordStrength: 2,
    })
    const contentPath: ContentPath | null = path.endsWith('/music/home') ? 'home'
      : path.endsWith('/recommendations/daily') ? 'daily'
        : path.endsWith('/artists') ? 'artist' : path.includes('/charts') ? 'charts' : null
    if (contentPath) {
      const outcome = await plan(contentPath, ++calls[contentPath])
      if (outcome === 'abort') return route.abort('connectionrefused')
      if (outcome === 'unavailable') return json(route, null, 503)
      if (outcome === 'empty') {
        if (contentPath === 'home') return json(route, { featured: null, collections: [], recentlyAdded: paged([]) })
        if (contentPath === 'daily') return json(route, { date: '2026-12-12', personalized: false, tracks: [] })
        if (contentPath === 'artist') return json(route, paged([]))
        if (!path.endsWith('/charts/external')) return json(route, { items: ['weekly-plays', 'favorites', 'new-arrivals'].map(id => ({ id, title: id, description: '', source: 'internal', metric: 'listeners', computedAtUtc: '2026-12-12T00:00:00Z', entries: [], tracks: [] })) })
      }
      if (contentPath === 'home') return json(route, {
        featured: track, collections: [{ id: 'state-collection', title: '真实测试歌单', description: '', artworkUrl: null, trackCount: 1 }],
        recentlyAdded: paged([track]),
      })
      if (contentPath === 'daily') return json(route, { date: '2026-12-11', personalized: false, tracks: [track] })
      if (contentPath === 'artist') return json(route, paged(track.artists))
      const source = url.searchParams.get('source') ?? 'netease'
      return json(route, { source, items: [{
        id: `${source}-state`, source, title: `${source} 测试榜单`, sourceUrl: 'https://example.test/chart',
        updatedAt: '2026-12-11T00:00:00Z', fetchedAt: '2026-12-11T00:00:00Z', stale: false, status: 'ready',
        tracks: [{ rank: 1, sourceTrackId: 'state-external', title: `${source} 测试歌曲`, artists: ['测试艺人'],
          albumTitle: '测试专辑', durationMs: 180_000, artworkUrl: null, sourceUrl: 'https://example.test/song', track }],
      }] })
    }
    if (path.endsWith('/me/notifications/unread-count')) return json(route, { count: 0 })
    return json(route, paged([]))
  })
  return calls
}

const panel = (page: Page, name: string) => page.getByTestId(`home-panel-${name}`)
const openTab = (page: Page, name: string) => page.locator('.tabbar').getByRole('button', { name, exact: true }).click()

test.describe('Content loading states', () => {
  test.use({ locale: 'zh-CN' })

  test('empty library has one purposeful state per screen and restores content after refresh', async ({ page }) => {
    await mockContent(page, (path, call) => path === 'charts' || call === 1 ? 'empty' : 'success')
    await page.goto('/')
    const charts = panel(page, '为你')
    await charts.locator('.source-tabs').getByRole('button', { name: '站内', exact: true }).click()
    await expect(charts.locator('.empty-music')).toHaveCount(1)
    await expect(charts.locator('.chart-section')).toHaveCount(0)
    await page.screenshot({ path: '../logs/local/mobile-ui/empty-charts.png', fullPage: true })
    await charts.getByRole('button', { name: '逛逛网易云榜单', exact: true }).click()
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
    await openTab(page, '发现')
    const discovery = panel(page, '发现')
    await expect(discovery.locator('.empty-music')).toHaveCount(1)
    await expect(discovery.locator('.content-state')).toHaveCount(0)
    await page.screenshot({ path: '../logs/local/mobile-ui/empty-discover.png', fullPage: true })
    await openTab(page, '曲库')
    const library = panel(page, '曲库')
    await expect(library.locator('.empty-music')).toHaveCount(1)
    await expect(library.locator('.directory-entries').getByRole('button')).toHaveCount(4)
    await page.screenshot({ path: '../logs/local/mobile-ui/empty-library.png', fullPage: true })
    await library.locator('.uni-scroll-view-scrollbar-hidden').evaluate(async element => {
      const touch = (y: number) => new Touch({ identifier: 1, target: element, clientX: 180, clientY: y, pageX: 180, pageY: y })
      element.dispatchEvent(new TouchEvent('touchstart', { bubbles: true, touches: [touch(150)] }))
      for (const y of [170, 240, 330]) {
        element.dispatchEvent(new TouchEvent('touchmove', { bubbles: true, cancelable: true, touches: [touch(y)] }))
        await new Promise(resolve => setTimeout(resolve, 30))
      }
      element.dispatchEvent(new TouchEvent('touchend', { bubbles: true, touches: [], changedTouches: [touch(330)] }))
    })
    await expect(library.locator('.tr-row')).toHaveCount(1)
    await expect(library.locator('.empty-music')).toHaveCount(0)
  })

  test('pull refresh requests charts again, preserves content on failure and recovers', async ({ page }) => {
    const calls = await mockContent(page, (path, call) => path === 'charts' && call === 2 ? 'unavailable' : 'success')
    await page.goto('/')
    const charts = panel(page, '为你')
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
    const pull = async () => {
      await charts.locator('.uni-scroll-view-scrollbar-hidden').evaluate(async element => {
        element.scrollTop = 0
        const touch = (y: number) => new Touch({ identifier: 1, target: element, clientX: 180, clientY: y, pageX: 180, pageY: y })
        element.dispatchEvent(new TouchEvent('touchstart', { bubbles: true, touches: [touch(150)] }))
        for (const y of [170, 220, 290, 370]) {
          element.dispatchEvent(new TouchEvent('touchmove', { bubbles: true, cancelable: true, touches: [touch(y)] }))
          await new Promise(resolve => setTimeout(resolve, 30))
        }
        element.dispatchEvent(new TouchEvent('touchend', { bubbles: true, touches: [], changedTouches: [touch(370)] }))
      })
    }
    await pull()
    await expect.poll(() => calls.charts).toBe(2)
    await expect(charts.getByText('当前显示上次加载的内容', { exact: true })).toBeVisible()
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
    await pull()
    await expect.poll(() => calls.charts).toBe(3)
    await expect(charts.getByText('当前显示上次加载的内容', { exact: true })).toHaveCount(0)
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
  })

  test('discovery combines unavailable modules and retries all of them to recover', async ({ page }) => {
    const calls = await mockContent(page, (_path, call) => call === 1 ? 'abort' : 'success')
    await page.goto('/')
    await openTab(page, '发现')
    const discovery = panel(page, '发现')
    await expect(discovery.getByText('推荐暂时无法加载', { exact: true })).toBeVisible()
    await expect(discovery.locator('.content-state')).toHaveCount(1)
    await expect(discovery.getByRole('button', { name: '重试', exact: true })).toHaveCount(1)
    await expect(discovery.getByText('为你选了几首', { exact: true })).toHaveCount(0)
    await discovery.getByRole('button', { name: '重试', exact: true }).click()
    await expect(discovery.getByText('真实测试歌单', { exact: true })).toBeVisible()
    await expect(discovery.locator('.tr-row')).toHaveCount(1)
    await expect(discovery.getByText('测试艺人', { exact: true }).last()).toBeVisible()
    await expect(discovery.locator('.content-state.error')).toHaveCount(0)
    expect(calls.home).toBe(2)
    expect(calls.daily).toBe(2)
    expect(calls.artist).toBe(2)
  })

  test('retry stays in place and cannot create concurrent duplicate requests', async ({ page }) => {
    let release!: () => void
    const pending = new Promise<void>(resolve => { release = resolve })
    const calls = await mockContent(page, async (path, call) => {
      if (path === 'home' && call === 1) return 'unavailable'
      if (path === 'home' && call === 2) await pending
      return 'success'
    })
    await page.goto('/')
    await openTab(page, '曲库')
    const recent = panel(page, '曲库').locator('.library-recent')
    const retry = recent.getByRole('button', { name: '重试', exact: true })
    await expect(retry).toBeVisible()
    await retry.click()
    try {
      const busy = recent.getByRole('button', { name: '重试中…', exact: true })
      await expect(busy).toBeDisabled()
      await expect(recent.locator('.content-state')).toHaveAttribute('aria-busy', 'true')
      await openTab(page, '发现')
      await openTab(page, '曲库')
      expect(calls.home).toBe(2)
    } finally { release() }
    await expect(recent.locator('.tr-row')).toHaveCount(1)
    await expect(recent.locator('.content-state.error')).toHaveCount(0)
  })

  test('one failed discovery module preserves the successful recommendations', async ({ page }) => {
    await mockContent(page, path => path === 'artist' ? 'unavailable' : 'success')
    await page.goto('/')
    await openTab(page, '发现')
    const discovery = panel(page, '发现')
    await expect(discovery.getByText('艺人推荐暂时无法加载', { exact: true })).toBeVisible()
    await expect(discovery.getByText('真实测试歌单', { exact: true })).toBeVisible()
    await expect(discovery.locator('.tr-row')).toHaveCount(1)
    await expect(discovery.getByText('推荐暂时无法加载', { exact: true })).toHaveCount(0)
    await expect(discovery.locator('.content-state.error')).toHaveCount(1)
  })

  test('library failure keeps the search and catalog navigation available', async ({ page }) => {
    await mockContent(page, () => 'abort')
    await page.goto('/')
    await openTab(page, '曲库')
    const library = panel(page, '曲库')
    await expect(library.getByText('最近加入暂时无法加载', { exact: true })).toBeVisible()
    await expect(library.locator('.search-box')).toBeVisible()
    for (const name of ['全部歌曲', '艺人', '专辑', '风格']) {
      await expect(library.locator('.directory-entries').getByRole('button', { name, exact: true })).toBeVisible()
    }
    await expect(library.locator('.tr-row')).toHaveCount(0)
  })

  test('failed chart refresh preserves only that source cache and can recover', async ({ page }) => {
    const calls = await mockContent(page, (path, call) => path === 'charts' && call === 3 ? 'unavailable' : 'success')
    await page.goto('/')
    const charts = panel(page, '为你')
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
    await charts.locator('.source-tabs').getByRole('button', { name: 'QQ 音乐', exact: true }).click()
    await expect(charts.locator('.chart-title')).toHaveText('qq 测试榜单')
    await charts.locator('.source-tabs').getByRole('button', { name: '网易云音乐', exact: true }).click()
    await expect(charts.getByText('当前显示上次加载的内容', { exact: true })).toBeVisible()
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
    await expect(charts.locator('.preview-row')).toHaveCount(1)
    await expect(charts.getByText('qq 测试榜单', { exact: true })).toHaveCount(0)
    await charts.getByRole('button', { name: '重试', exact: true }).click()
    await expect(charts.getByText('当前显示上次加载的内容', { exact: true })).toHaveCount(0)
    await expect(charts.locator('.chart-title')).toHaveText('netease 测试榜单')
    expect(calls.charts).toBe(4)
  })

  test('service errors leave the guest identity and local settings accessible', async ({ page }) => {
    await mockContent(page, () => 'abort')
    await page.goto('/')
    await openTab(page, '我的')
    const mine = panel(page, '我的')
    await expect(mine.getByText('尚未登录', { exact: true })).toBeVisible()
    await expect(mine.getByRole('button', { name: '登录 / 邀请注册', exact: true })).toBeVisible()
    await expect(mine.locator('.content-state.error')).toHaveCount(0)
    await mine.locator('.topbar .avatar').click()
    const drawer = page.locator('.drawer-root')
    await expect(drawer.locator('.drawer-user')).toHaveText('访客')
    await drawer.getByRole('button', { name: '设置', exact: true }).click()
    await expect(drawer.locator('.theme-icon')).toBeVisible()
    await expect(drawer.locator('.lang-icon')).toBeVisible()
  })
})
