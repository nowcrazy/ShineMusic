import { expect, test, type Page, type Route } from '@playwright/test'

async function mockDrawerData(page: Page) {
  const paged = { items: [], page: 1, pageSize: 20, total: 0 }
  const json = (route: Route, body: unknown) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ data: body, error: null }) })
  await page.route('https://ipv4.icanhazip.com/**', route => route.fulfill({ status: 200, body: '8.8.8.8' }))
  await page.route('**/api/v1/**', route => {
    const path = new URL(route.request().url()).pathname
    if (route.request().method() === 'OPTIONS') return route.fulfill({ status: 204, headers: {
      'access-control-allow-origin': '*', 'access-control-allow-methods': 'GET,POST,PUT,PATCH,DELETE,OPTIONS',
      'access-control-allow-headers': route.request().headers()['access-control-request-headers'] ?? '*',
    } })
    if (path.endsWith('/system/capabilities')) return json(route, {
      anonymousPlayback: true, userCollections: true, songRequests: true, userUploads: true,
      adminLibraryImport: true, manualReview: true, editorialCollections: true, listeningEvents: false,
      personalizedRecommendations: false, serverTranscoding: true, allowedFormats: [], maxUploadSizeBytes: null, minimumPasswordStrength: 2,
    })
    if (path.endsWith('/auth/login') || path.endsWith('/auth/refresh')) return json(route, {
      accessToken: 'drawer-test-token', refreshToken: 'drawer-refresh-token', tokenType: 'Bearer', expiresIn: 3600,
    })
    if (path === '/api/v1/me') return json(route, { id: 'drawer-admin', displayName: '抽屉测试', email: 'drawer@example.test', roles: ['admin'] })
    if (path.endsWith('/me/theme')) return json(route, { enabled: false, maskOpacity: 0, accent: null, accent2: null, accent3: null, wallpaperUrl: null })
    if (path.endsWith('/me/feedback')) return json(route, [])
    if (path.endsWith('/me/notifications/unread-count')) return json(route, { count: 0 })
    if (path.endsWith('/music/home')) return json(route, { featured: null, collections: [], recentlyAdded: paged })
    if (path.endsWith('/charts/external')) return json(route, { source: 'netease', items: [] })
    if (path.endsWith('/charts')) return json(route, { items: [] })
    if (path.endsWith('/recommendations/daily')) return json(route, { date: '2026-12-06', personalized: false, tracks: [] })
    return json(route, paged)
  })
}

test.describe('Profile drawer survives the four page redesign', () => {
  test.use({ locale: 'zh-CN' })

  test('anonymous listeners can open and close the left drawer from every tab without leaving it', async ({ page }) => {
    await mockDrawerData(page)
    await page.goto('/')
    const drawer = page.locator('.drawer-root')
    for (const [label, internal] of [['榜单', '为你'], ['发现', '发现'], ['曲库', '曲库'], ['我的', '我的']]) {
      await page.locator('.tabbar').getByRole('button', { name: label, exact: true }).click()
      const panel = page.getByTestId(`home-panel-${internal}`)
      await panel.locator('.topbar .avatar').click()
      await expect(drawer).toHaveAttribute('aria-hidden', 'false')
      await expect(drawer).toHaveClass(/open/)
      await expect(page).not.toHaveURL(/pages\/auth\/login/)
      await expect.poll(async () => (await drawer.locator('.drawer-panel').boundingBox())?.x).toBeLessThanOrEqual(1)
      await drawer.locator('.drawer-close').click()
      await expect(drawer).toHaveAttribute('aria-hidden', 'true')
      await expect(panel).toBeVisible()
      await expect(page.locator('.tabbar .active')).toHaveText(label)
    }
  })

  test('original account, settings, language and administrator contents remain available', async ({ page }) => {
    await mockDrawerData(page)
    await page.goto('/#/pages/auth/login')
    const fields = page.locator('.field-input input, input.field-input')
    await fields.nth(0).fill('drawer@example.test')
    await fields.nth(1).fill('drawer-password')
    await page.getByRole('button', { name: '登录', exact: true }).click()
    await page.getByTestId('home-panel-为你').locator('.topbar .avatar').click()
    const drawer = page.locator('.drawer-root')
    await expect(drawer).toHaveAttribute('aria-hidden', 'false')
    await expect(drawer.locator('.drawer-user')).toHaveText('抽屉测试')
    await expect(drawer.locator('.drawer-mail')).toHaveText('drawer@example.test')
    await expect(drawer.locator('.drawer-item-title').filter({ hasText: /^个人资料$/ })).toBeVisible()
    await drawer.getByRole('button', { name: '设置', exact: true }).click()
    await expect(drawer.locator('.theme-icon')).toBeVisible()
    await expect(drawer.locator('.drawer-item-title').filter({ hasText: /^主题外观$/ })).toBeVisible()
    await drawer.locator('.drawer-item:has(.lang-icon)').click()
    await expect(drawer.locator('.lang-chip-label')).toHaveText(['简体中文', 'English', '日本語'])
    await expect(drawer.locator('.request-icon')).toBeVisible()
    const adminToggle = drawer.locator('.drawer-toggle').filter({ hasText: '管理员' })
    await adminToggle.click()
    await expect(drawer.locator('.collection-icon')).toBeVisible()
    await expect(drawer.locator('.import-icon')).toBeVisible()
    await expect(drawer.locator('.invite-icon')).toBeVisible()
    await expect(drawer.locator('.drawer-logout')).toBeVisible()
  })
})
