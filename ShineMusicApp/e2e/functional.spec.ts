import { expect, test, type Page, type Route } from '@playwright/test'

const track = {
  id: 'track-qa-1',
  title: '测试曲目',
  artists: [{ id: 'artist-qa-1', name: '测试歌手' }],
  album: { id: 'album-qa-1', title: '测试专辑' },
  genres: ['华语'],
  durationMs: 180_000,
  artworkUrl: null,
  audio: { container: 'wav', codec: 'pcm_s16le', bitrateKbps: 128 },
}

const qaUser = {
  id: 'user-qa-1',
  email: 'qa@example.test',
  displayName: 'QA 测试用户',
  roles: ['user'],
}

type MockOptions = {
  failFirstTrackList?: boolean
}

type ApiCall = { method: string; path: string; body?: unknown }

function pageResult<T>(items: T[]) {
  return { items, page: 1, pageSize: 100, total: items.length }
}

function silentWav(seconds = 8): Buffer {
  const sampleRate = 8_000
  const pcmLength = sampleRate * seconds * 2
  const wav = Buffer.alloc(44 + pcmLength)
  wav.write('RIFF', 0)
  wav.writeUInt32LE(36 + pcmLength, 4)
  wav.write('WAVE', 8)
  wav.write('fmt ', 12)
  wav.writeUInt32LE(16, 16)
  wav.writeUInt16LE(1, 20) // PCM
  wav.writeUInt16LE(1, 22) // mono
  wav.writeUInt32LE(sampleRate, 24)
  wav.writeUInt32LE(sampleRate * 2, 28)
  wav.writeUInt16LE(2, 32)
  wav.writeUInt16LE(16, 34)
  wav.write('data', 36)
  wav.writeUInt32LE(pcmLength, 40)
  return wav
}

async function fulfillJson(route: Route, body: unknown, status = 200) {
  await route.fulfill({
    status,
    contentType: 'application/json; charset=utf-8',
    body: status === 204 ? '' : JSON.stringify(status >= 400
      ? { data: null, error: { traceId: 'e2e-trace', ...(body as { error: object }).error } }
      : { data: body, error: null }),
  })
}

async function mockApi(page: Page, options: MockOptions = {}) {
  const calls: ApiCall[] = []
  const favorites = new Map<string, typeof track>()
  const playlists: Array<{ id: string; name: string; trackCount: number }> = []
  let failedTrackList = false

  await page.route('https://ipv4.icanhazip.com/**', async (route) => {
    await route.fulfill({ status: 200, contentType: 'text/plain', body: '8.8.8.8' })
  })

  await page.route('**/api/v1/**', async (route) => {
    const request = route.request()
    const url = new URL(request.url())
    const method = request.method()
    const path = url.pathname
    const body = request.postDataJSON?.() ?? undefined
    calls.push({ method, path, body })

    if (method === 'GET' && path.endsWith('/system/capabilities')) {
      return fulfillJson(route, {
        anonymousPlayback: true,
        userCollections: true,
        songRequests: true,
        adminLibraryImport: false,
        manualReview: true,
        editorialCollections: false,
        listeningEvents: false,
        personalizedRecommendations: false,
        serverTranscoding: true,
        userUploads: false,
        allowedFormats: [],
        maxUploadSizeBytes: null,
        minimumPasswordStrength: 2,
      })
    }

    if (method === 'GET' && path.endsWith('/music/home')) {
      return fulfillJson(route, {
        featured: track,
        collections: [],
        recentlyAdded: pageResult([track]),
      })
    }

    if (method === 'GET' && path.endsWith('/recommendations/daily')) {
      return fulfillJson(route, { date: '2026-01-01', personalized: false, tracks: [track] })
    }

    if (method === 'GET' && path.endsWith('/genres')) {
      return fulfillJson(route, pageResult(['华语']))
    }

    if (method === 'GET' && path.endsWith('/tracks')) {
      if (options.failFirstTrackList && !failedTrackList) {
        failedTrackList = true
        return fulfillJson(route, { error: { code: 'temporary_failure', message: 'temporary failure' } }, 503)
      }
      return fulfillJson(route, pageResult([track]))
    }

    if (method === 'GET' && path.endsWith('/stream')) {
      return route.fulfill({ status: 200, contentType: 'audio/wav', body: silentWav() })
    }

    if (method === 'POST' && path.endsWith('/auth/login')) {
      const login = body as { email?: string; password?: string } | undefined
      if (login?.email !== qaUser.email || login.password !== 'qa-password') {
        return fulfillJson(route, { error: { code: 'invalid_credentials', message: 'invalid credentials' } }, 401)
      }
      return fulfillJson(route, {
        accessToken: 'qa-access-token',
        refreshToken: 'qa-refresh-token',
        tokenType: 'Bearer',
        expiresIn: 3600,
      })
    }

    if (method === 'GET' && path.endsWith('/me')) return fulfillJson(route, qaUser)

    if (method === 'POST' && path.endsWith('/auth/refresh')) {
      return fulfillJson(route, {
        accessToken: 'qa-refreshed-access-token',
        refreshToken: 'qa-refreshed-token',
        tokenType: 'Bearer',
        expiresIn: 3600,
      })
    }

    if (method === 'GET' && path.endsWith('/me/favorites')) {
      return fulfillJson(route, pageResult([...favorites.values()]))
    }

    if (method === 'PUT' && /\/me\/favorites\/[^/]+$/.test(path)) {
      favorites.set(track.id, track)
      return route.fulfill({ status: 204 })
    }

    if (method === 'DELETE' && /\/me\/favorites\/[^/]+$/.test(path)) {
      favorites.delete(track.id)
      return route.fulfill({ status: 204 })
    }

    if (method === 'GET' && path.endsWith('/me/playlists')) {
      return fulfillJson(route, pageResult(playlists))
    }

    if (method === 'POST' && path.endsWith('/me/playlists')) {
      const playlist = {
        id: 'playlist-qa-1',
        name: String((body as { name?: unknown } | undefined)?.name ?? ''),
        trackCount: 0,
        updatedAt: '2026-12-06T00:00:00Z',
      }
      playlists.push(playlist)
      return fulfillJson(route, playlist)
    }

    if (method === 'GET' && path.endsWith('/me/feedback')) return fulfillJson(route, [])
    if (method === 'GET' && path.endsWith('/me/theme')) {
      return fulfillJson(route, { enabled: false, maskOpacity: 0, accent: null, accent2: null, accent3: null, wallpaperUrl: null })
    }
    if (method === 'GET' && path.endsWith('/me/notifications/unread-count')) return fulfillJson(route, { count: 0 })
    if (method === 'GET' && /\/tracks\/[^/]+$/.test(path)) return fulfillJson(route, track)
    if (method === 'GET' && path.includes('/lyrics')) return path.endsWith('/default')
      ? fulfillJson(route, { error: { code: 'resource_not_found', message: 'No default lyric' } }, 404)
      : fulfillJson(route, [])

    // Keep unrelated optional page requests deterministic; the tests assert the
    // target user-visible behavior and the focused calls above.
    return fulfillJson(route, pageResult([]))
  })

  return { calls }
}

async function openHome(page: Page) {
  await page.goto('/')
  await expect(page.getByRole('button', { name: '曲库', exact: true })).toBeVisible()
}

test.describe('App H5 functional smoke', () => {
  test.use({ locale: 'zh-CN' })

  test('anonymous users can browse public tracks and start playback', async ({ page }) => {
    await mockApi(page)
    await openHome(page)

    await page.getByRole('button', { name: '曲库', exact: true }).click()
    const playTrackButton = page.getByRole('button', { name: '播放 测试曲目' })
    await expect(playTrackButton).toBeVisible()
    await playTrackButton.click()

    await expect(page.locator('.now-title')).toHaveText('测试曲目')
    await expect(page.getByRole('button', { name: '暂停' })).toBeVisible()
  })

  test('H5 replay restarts the actual audio and progress while resume keeps its position', async ({ page }) => {
    await mockApi(page)
    await openHome(page)
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    const selectTrack = page.getByRole('button', { name: '播放 测试曲目' })
    // The player creates a detached Audio. Observe it without replacing browser playback or seeking.
    await page.evaluate(() => {
      const play = HTMLMediaElement.prototype.play
      HTMLMediaElement.prototype.play = function () {
        if (this instanceof HTMLAudioElement) Object.assign(window, { qaAudio: this })
        return play.call(this)
      }
    })
    await selectTrack.click()
    const position = () => page.evaluate(async () => {
      const audio = (window as typeof window & { qaAudio: HTMLAudioElement }).qaAudio
      const { state } = (await import('/src/services/player.ts')).usePlayer()
      return { media: audio.currentTime, ui: state.currentTime, paused: audio.paused }
    })
    await expect.poll(async () => (await position()).media).toBeGreaterThan(0)
    for (const paused of [false, true]) {
      await page.evaluate(async () => (await import('/src/services/player.ts')).seek(4))
      await expect.poll(async () => (await position()).media).toBeGreaterThanOrEqual(4)
      if (paused) {
        await page.locator('.now-play').click()
        expect(await position()).toMatchObject({ paused: true })
        await page.locator('.now-play').click()
        expect((await position()).media).toBeGreaterThanOrEqual(4)
        await page.locator('.now-play').click()
      }
      await selectTrack.click()
      await expect.poll(async () => {
        const { media, ui, paused } = await position()
        return !paused && media > 0 && ui > 0 && media < 2 && ui < 2
      }, { timeout: 3000 }).toBe(true)
    }
  })

  test('custom wallpaper remains visible in the full player with readable lyric context', async ({ page }) => {
    await mockApi(page)
    await page.route('**/tracks/track-qa-1/lyrics', route => fulfillJson(route, [{
      id: 'lyric-qa', trackId: track.id, language: 'zh-CN', format: 'lrc', role: 'original',
      isDefault: true, updatedAtUtc: '2026-12-12T00:00:00Z',
      content: Array.from({ length: 12 }, (_, index) => `[00:${String(index * 5).padStart(2, '0')}.00]歌词上下文第 ${index + 1} 行`).join('\n'),
    }]))
    await openHome(page)
    // Apply through the same theme service used by the image picker, without a real account upload.
    await page.evaluate(async () => {
      const theme = await import('/src/services/theme.ts')
      const wallpaper = 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="400" height="800"><rect width="400" height="800" fill="#f4deb1"/><circle cx="100" cy="240" r="160" fill="#477c76"/></svg>')
      theme.applyCustomTheme({ accent: '#f3be68', accent2: '#ee8f70', accent3: '#8fcebb', maskOpacity: 0.45, enabled: true }, wallpaper)
    })
    await page.getByRole('button', { name: '曲库', exact: true }).click()
    await page.getByRole('button', { name: '播放 测试曲目' }).click()
    await page.getByRole('button', { name: '打开播放器' }).click()
    const overlay = page.locator('.player-overlay')
    await expect(overlay).toBeVisible()
    await expect(overlay.locator('.lyric-line')).toHaveCount(12)
    const layout = await overlay.evaluate(element => {
      const lyrics = element.querySelector('.lyric-view')!
      const controls = element.querySelector('.player-controls')!
      const rect = element.getBoundingClientRect()
      const lyricRect = lyrics.getBoundingClientRect()
      const controlRect = controls.getBoundingClientRect()
      return { background: getComputedStyle(element).backgroundImage, inline: element.getAttribute('style'),
        height: rect.height, width: rect.width, lyricHeight: lyricRect.height,
        controlBottom: controlRect.bottom, viewport: innerHeight }
    })
    expect(layout.background).toContain('data:image/svg+xml')
    expect(layout.lyricHeight).toBeGreaterThan(80)
    expect(layout.controlBottom).toBeLessThanOrEqual(layout.viewport + 1)
    await page.screenshot({ path: `../logs/local/ui-completion/player-wallpaper-${test.info().project.name}.png`, fullPage: true })
  })

  test('login validates credentials, restores the session, and enables favorites and playlists', async ({ page }) => {
    const { calls } = await mockApi(page)
    await openHome(page)

    await page.getByRole('button', { name: '我的', exact: true }).click()
    await page.getByRole('button', { name: '登录 / 邀请注册' }).click()
    await expect(page.getByText('登录 Shine Music')).toBeVisible()

    const loginButton = page.getByRole('button', { name: '登录', exact: true })
    await loginButton.click()
    await expect(page.locator('.error-text')).toBeVisible()
    expect(calls.filter((call) => call.method === 'POST' && call.path.endsWith('/auth/login'))).toHaveLength(0)

    const fields = page.locator('.field-input input, input.field-input')
    await fields.nth(0).fill('qa@example.test')
    await fields.nth(1).fill('wrong-password')
    await loginButton.click()
    await expect(page.locator('.error-text')).toBeVisible()

    await fields.nth(1).fill('qa-password')
    await loginButton.click()
    await expect(page.locator('.profile-card .profile-name')).toHaveText('QA 测试用户')

    await page.getByRole('button', { name: '曲库', exact: true }).click()
    await expect(page.getByRole('button', { name: '播放 测试曲目' })).toBeVisible()
    await page.getByRole('button', { name: '全部歌曲', exact: true }).click()
    const favoriteButton = page.locator('.tr-row .tr-like')
    await favoriteButton.click()
    await expect(favoriteButton).toHaveAttribute('aria-pressed', 'true')
    expect(calls.some((call) => call.method === 'PUT' && call.path.endsWith('/me/favorites/track-qa-1'))).toBe(true)

    await page.goto('/')
    await page.getByRole('button', { name: '我的', exact: true }).click()
    await expect(page.locator('.playlist-heading-actions')).toBeVisible()
    await page.locator('.playlist-heading-actions').getByRole('button', { name: '新建歌单' }).click()
    await page.locator('.sheet-input input, input.sheet-input').fill('自动化歌单')
    await page.locator('.sheet-btn.primary').click()
    await expect(page.getByText('自动化歌单')).toBeVisible()
    expect(calls.some((call) => call.method === 'POST' && call.path.endsWith('/me/playlists'))).toBe(true)

    await page.reload()
    await page.getByRole('button', { name: '我的', exact: true }).click()
    await expect(page.locator('.profile-card .profile-name')).toHaveText('QA 测试用户')
  })

  test('public library shows a retry state after a request failure', async ({ page }) => {
    await mockApi(page, { failFirstTrackList: true })
    await openHome(page)

    await page.getByRole('button', { name: '曲库', exact: true }).click()
    await page.getByRole('button', { name: '全部歌曲', exact: true }).click()
    const retry = page.locator('.state-retry').filter({ hasText: '重试' })
    await expect(retry).toBeVisible()
    await retry.click()

    await expect(page.getByRole('button', { name: '播放 测试曲目' })).toBeVisible()
  })
})
