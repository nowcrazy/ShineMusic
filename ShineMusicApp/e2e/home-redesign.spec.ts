import { expect, test, type Page, type Route } from '@playwright/test'

const tracks = Array.from({ length: 8 }, (_, index) => ({
  id: `redesign-track-${index}`, title: `曲库歌曲 ${index + 1}`,
  artists: [{ id: `artist-${index}`, name: `艺人 ${index + 1}` }],
  album: { id: `album-${index}`, title: `专辑 ${index + 1}` },
  genres: ['流行'], durationMs: 180_000, artworkUrl: null,
  audio: { container: 'mp3', codec: 'mp3', bitrateKbps: 128 },
}))
const paged = (items: unknown[]) => ({ items, page: 1, pageSize: 20, total: items.length })
type MockOptions = { empty?: boolean; failHomeOnce?: boolean; failArtistsOnce?: boolean; collectionCount?: number }

async function mockHome(page: Page, options: MockOptions = {}) {
  const calls: string[] = []
  let homeFailed = false
  let artistsFailed = false
  const items = options.empty ? [] : tracks
  const json = (route: Route, body: unknown, status = 200) => route.fulfill({
    status, contentType: 'application/json; charset=utf-8', body: JSON.stringify(status >= 400
      ? { data: null, error: { message: 'Temporary failure', traceId: 'e2e-trace', ...(body as { error: object }).error } }
      : { data: body, error: null }),
  })
  await page.route('https://ipv4.icanhazip.com/**', route => route.fulfill({ status: 200, body: '8.8.8.8' }))
  await page.route('**/api/v1/**', async route => {
    const url = new URL(route.request().url())
    const path = url.pathname
    calls.push(path + url.search)
    if (path.endsWith('/system/capabilities')) return json(route, {
      anonymousPlayback: true, userCollections: true, songRequests: true, userUploads: true,
      adminLibraryImport: false, manualReview: true, editorialCollections: true,
      listeningEvents: false, personalizedRecommendations: false, serverTranscoding: true,
      allowedFormats: [], maxUploadSizeBytes: null, minimumPasswordStrength: 2,
    })
    if (path.endsWith('/music/home')) {
      if (options.failHomeOnce && !homeFailed) { homeFailed = true; return json(route, { error: { code: 'temporary_failure' } }, 503) }
      const collections = Array.from({ length: options.collectionCount ?? 0 }, (_, index) => ({
        id: `collection-${index}`, title: `精选歌单 ${index + 1}`, description: '', artworkUrl: null, trackCount: 4,
      }))
      return json(route, { featured: items[0] ?? null, collections, recentlyAdded: paged(items) })
    }
    if (path.endsWith('/genres')) return json(route, paged(options.empty ? [] : ['流行', '电子']))
    if (path.endsWith('/recommendations/daily')) return json(route, { date: '2026-12-06', personalized: false, tracks: items })
    if (path.endsWith('/charts/external')) return json(route, { source: 'netease', items: [] })
    if (path.endsWith('/charts')) return json(route, { items: options.empty ? [] : [{ id: 'weekly-plays', title: '本周播放榜', description: '', source: 'internal', metric: 'listeners', computedAtUtc: '2026-12-06T00:00:00Z', entries: [], tracks: items.slice(0, 3) }] })
    if (path.endsWith('/artists')) {
      if (options.failArtistsOnce && !artistsFailed) { artistsFailed = true; return json(route, { error: { code: 'temporary_failure' } }, 503) }
      return json(route, paged(items.map(item => item.artists[0])))
    }
    if (path.endsWith('/albums')) return json(route, paged(items.map(item => item.album)))
    if (path.endsWith('/tracks')) return json(route, paged(items))
    if (path.endsWith('/auth/login') || path.endsWith('/auth/refresh')) return json(route, { accessToken: 'redesign-token', refreshToken: 'redesign-refresh', tokenType: 'Bearer', expiresIn: 3600 })
    if (path === '/api/v1/me') return json(route, { id: 'redesign-user', displayName: 'Shine 测试', email: 'test@example.test', roles: ['user'] })
    if (path.endsWith('/me/theme')) return json(route, { enabled: false, maskOpacity: 0, accent: null, accent2: null, accent3: null, wallpaperUrl: null })
    if (path.endsWith('/me/feedback')) return json(route, [])
    if (path.endsWith('/me/notifications/unread-count')) return json(route, { count: 0 })
    return json(route, paged([]))
  })
  return calls
}

const panel = (page: Page, name: string) => page.getByTestId(`home-panel-${name}`)

test.describe('Home redesign', () => {
  test.use({ locale: 'zh-CN' })

  test('library is a finite overview and the complete catalog is requested only on demand', async ({ page }) => {
    const calls = await mockHome(page)
    await page.goto('/')
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    const library = panel(page, '曲库')
    await expect(library.locator('.library-recent .tr-row')).toHaveCount(3)
    expect(calls.filter(path => /^\/api\/v1\/tracks\?/.test(path))).toHaveLength(0)
    await library.getByRole('button', { name: '全部歌曲', exact: true }).click()
    await expect(page).toHaveURL(/pages\/catalog\/tracks/)
    await expect(page.locator('.list-page .tr-row')).toHaveCount(8)
    expect(calls.some(path => path.includes('/tracks?') && path.includes('pageSize=20'))).toBe(true)
    await page.getByRole('button', { name: '按标题', exact: true }).click()
    await expect(page.getByRole('button', { name: '按标题', exact: true })).toHaveAttribute('aria-pressed', 'true')
    expect(calls.some(path => path.includes('sort=title'))).toBe(true)
  })

  test('all featured playlists stays in discovery and exposes the remaining real collections', async ({ page }) => {
    await mockHome(page, { collectionCount: 5 })
    await page.goto('/')
    await page.getByRole('button', { name: '发现', exact: true }).click()
    const recommendation = panel(page, '发现')
    await expect(recommendation.getByText('精选歌单 1', { exact: true })).toBeVisible()
    await expect(recommendation.getByText('精选歌单 5', { exact: true })).toHaveCount(0)
    await recommendation.locator('.section-heading').filter({ hasText: '今天想听' }).getByRole('button', { name: '全部', exact: true }).click()
    await expect(recommendation.getByText('精选歌单 5', { exact: true })).toBeVisible()
    await expect(page.getByRole('button', { name: '发现', exact: true })).toHaveAttribute('aria-current', 'page')
  })

  test('artist directory retries its own failed request and opens a real artist', async ({ page }) => {
    await mockHome(page, { failArtistsOnce: true })
    await page.goto('/')
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    const library = panel(page, '曲库')
    await library.getByRole('button', { name: '艺人', exact: true }).click()
    const directory = library.locator('.catalog-directory')
    await expect(directory.locator('.directory-action')).toContainText('重试')
    await directory.locator('.directory-action').click()
    await expect(directory.locator('.directory-entry')).toHaveCount(8)
    await directory.getByRole('button', { name: '艺人 1', exact: true }).click()
    await expect(page).toHaveURL(/pages\/catalog\/artist\?id=artist-0/)
  })

  test('personal music is reached from My instead of the public catalog', async ({ page }) => {
    await mockHome(page)
    await page.goto('/')
    await page.getByRole('button', { name: '我的', exact: true }).click()
    await panel(page, '我的').getByRole('button', { name: '登录 / 邀请注册', exact: true }).click()
    const fields = page.locator('.field-input input, input.field-input')
    await fields.nth(0).fill('test@example.test')
    await fields.nth(1).fill('test-password')
    await page.getByRole('button', { name: '登录', exact: true }).click()
    await page.getByRole('button', { name: '我的', exact: true }).click()
    const mine = panel(page, '我的')
    await mine.getByRole('button', { name: '我的曲目', exact: true }).click()
    await expect(mine.locator('.personal-library')).toBeVisible()
    await expect(mine.locator('.personal-library')).toContainText('曲库还没有歌曲')
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    await expect(panel(page, '曲库').getByRole('button', { name: '我的曲库', exact: true })).toHaveCount(0)
  })

  test('empty public content displays an empty state without demo songs or infinite loading', async ({ page }) => {
    const calls = await mockHome(page, { empty: true })
    await page.goto('/')
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    const library = panel(page, '曲库')
    await expect(library.locator('.tr-row')).toHaveCount(0)
    await expect(library).toContainText(/还没有|暂无/)
    expect(calls.filter(path => /^\/api\/v1\/tracks\?/.test(path))).toHaveLength(0)
  })

  test('home feed errors can be retried from the library overview', async ({ page }) => {
    await mockHome(page, { failHomeOnce: true })
    await page.goto('/')
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    const recent = panel(page, '曲库').locator('.library-recent')
    await expect(recent.locator('.state-action')).toBeVisible()
    await recent.locator('.state-action').click()
    await expect(recent.locator('.tr-row')).toHaveCount(3)
  })

  test('every main page keeps the avatar and opens the same left drawer', async ({ page }) => {
    await mockHome(page)
    await page.goto('/')
    for (const [label, internal] of [['榜单', '为你'], ['发现', '发现'], ['曲库', '曲库'], ['我的', '我的']]) {
      if (internal !== '为你') await page.getByRole('button', { name: label, exact: true }).click()
      await panel(page, internal).locator('.topbar .avatar').click()
      const drawer = page.locator('.drawer-root')
      await expect(drawer).toHaveAttribute('aria-hidden', 'false')
      await expect(drawer).toHaveClass(/open/)
      const bounds = await drawer.locator('.drawer-panel').boundingBox()
      expect(bounds?.x).toBeLessThanOrEqual(1)
      await drawer.locator('.drawer-close').click()
      await expect(drawer).toHaveAttribute('aria-hidden', 'true')
    }
  })
})

test('English navigation and directory labels do not expose translation keys', async ({ page }) => {
  await page.context().addInitScript(() => localStorage.setItem('shine-music.locale', 'en'))
  await mockHome(page)
  await page.goto('/')
  await page.getByRole('button', { name: 'Library', exact: true }).click()
  await expect(panel(page, '曲库').getByRole('button', { name: 'All songs', exact: true })).toBeVisible()
  await expect(panel(page, '曲库')).not.toContainText('homeDesign.')
})
