// Run with "node scripts/verify-range.mjs" after installing Web and App dependencies
// and Playwright Chromium. Only a loopback server, synthetic media and fake tickets are used.
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { createRequire } from 'node:module'
import { createInterface } from 'node:readline'
import { setTimeout as delay } from 'node:timers/promises'
import ts from 'typescript'

const { chromium } = createRequire(new URL('../../ShineMusicApp/package.json', import.meta.url))('@playwright/test')
const source = readFileSync(new URL('../src/services/player.ts', import.meta.url), 'utf8')
const js = ts.transpileModule(source, {
  compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
}).outputText

const bytesPerSecond = 48000 * 4
const wav = Buffer.alloc(44 + 96 * bytesPerSecond)
wav.write('RIFF')
wav.writeUInt32LE(wav.length - 8, 4)
wav.write('WAVEfmt ', 8)
wav.writeUInt32LE(16, 16)
wav.writeUInt16LE(1, 20)
wav.writeUInt16LE(2, 22)
wav.writeUInt32LE(48000, 24)
wav.writeUInt32LE(bytesPerSecond, 28)
wav.writeUInt16LE(4, 32)
wav.writeUInt16LE(16, 34)
wav.write('data', 36)
wav.writeUInt32LE(wav.length - 44, 40)
for (let offset = 44; offset < wav.length; offset += 4) {
  const sample = Math.round(900 * Math.sin((offset - 44) * 440 * 2 * Math.PI / bytesPerSecond))
  wav.writeInt16LE(sample, offset)
  wav.writeInt16LE(sample, offset + 2)
}
const chunk = 64 * 1024
const interval = 25

function fixture(mode) {
  let written = 0
  const requests = []
  const server = createServer(async (req, res) => {
    const url = new URL(req.url, 'http://localhost')
    res.setHeader('Cache-Control', 'no-store')
    if (url.pathname === '/') return res.writeHead(200, { 'Content-Type': 'text/html' }).end('<!doctype html><title>Range</title>')
    const match = url.pathname.match(/^\/api\/v1\/tracks\/([12])\/(playback-ticket|stream)$/)
    if (!match) return res.writeHead(404).end()
    const [, id, action] = match
    const ticket = 'test-' + id
    if (action === 'playback-ticket' && req.method === 'POST') {
      return res.writeHead(200, { 'Content-Type': 'application/json' })
        .end(JSON.stringify({ data: { ticket, expiresInSeconds: 300 }, error: null }))
    }
    if (action !== 'stream' || req.method !== 'GET' ||
        (mode === 'range' && url.search !== '?ticket=' + ticket)) return res.writeHead(403).end()
    const range = req.headers.range?.match(/^bytes=(\d+)-(\d*)$/)
    const start = range ? Number(range[1]) : 0
    const end = Math.min(range?.[2] ? Number(range[2]) : wav.length - 1, wav.length - 1)
    if (start > end) return res.writeHead(416, { 'Content-Range': 'bytes */' + wav.length }).end()
    const status = range ? 206 : 200
    requests.push({ id, start, status })
    if (range) res.setHeader('Content-Range', `bytes ${start}-${end}/${wav.length}`)
    res.writeHead(status, { 'Accept-Ranges': 'bytes', 'Content-Length': end - start + 1, 'Content-Type': 'audio/wav' })
    for (let offset = start; offset <= end; offset += chunk) {
      await delay(interval)
      if (res.destroyed) return
      const data = wav.subarray(offset, Math.min(end + 1, offset + chunk))
      written += data.length
      res.write(data)
    }
    res.end()
  })
  return { server, requests, bytes: () => written }
}

// Sum the observed working sets of this Chromium instance only. Shared pages can
// count more than once. Samples exclude the test runner and synthetic server.
async function sampler(browser) {
  const cdp = await browser.newBrowserCDPSession()
  const ps = process.platform === 'win32' && spawn('powershell.exe', [
    '-NoProfile', '-NonInteractive', '-Command',
    'while ($line = [Console]::ReadLine()) { [Console]::WriteLine((Get-Process -Id ([int[]]$line.Split(",")) -ErrorAction SilentlyContinue | Measure-Object WorkingSet64 -Sum).Sum) }',
  ], { windowsHide: true })
  const lines = ps && createInterface({ input: ps.stdout })[Symbol.asyncIterator]()
  const samples = []
  async function sample() {
    const { processInfo } = await cdp.send('SystemInfo.getProcessInfo')
    const ids = processInfo.map(p => p.id).join(',')
    let bytes
    if (ps) {
      ps.stdin.write(ids + '\n')
      bytes = Number((await lines.next()).value)
    } else {
      const rss = execFileSync('ps', ['-o', 'rss=', '-p', ids], { encoding: 'utf8' })
      bytes = rss.trim().split(/\s+/).reduce((sum, kib) => sum + Number(kib) * 1024, 0)
    }
    assert.ok(bytes > 0, 'Could not measure Chromium working set')
    samples.push(bytes)
  }
  let running = true
  const done = (async () => {
    try {
      do {
        await sample()
        await delay(100)
      } while (running)
    } finally {
      if (ps) ps.stdin.end()
    }
  })()
  await Promise.race([done, (async () => { while (!samples.length && running) await delay(20) })()])
  return async () => {
    running = false
    await done
    const mib = bytes => +(bytes / 1024 ** 2).toFixed(1)
    return { initialMiB: mib(samples[0]), peakMiB: mib(Math.max(...samples)), samples: samples.length }
  }
}

async function run(mode) {
  const { server, requests, bytes } = fixture(mode)
  const browser = await chromium.launch({
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
    args: ['--autoplay-policy=no-user-gesture-required'],
  })
  let stop
  try {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
    const page = await browser.newPage()
    const partial = []
    page.on('response', response => {
      if (response.status() === 206) partial.push(response.headers()['content-range'])
    })
    await page.goto('http://127.0.0.1:' + server.address().port)
    let atPlaying
    await page.exposeFunction('recordPlaying', () => { atPlaying ??= bytes() })
    await page.evaluate(code => {
      const NativeAudio = window.Audio
      window.Audio = function () {
        const audio = window.media = new NativeAudio()
        audio.addEventListener('playing', () => {
          window.firstMs ??= performance.now() - window.started
          void window.recordPlaying()
        }, { once: true })
        return audio
      }
      const deps = {
        vue: { reactive: value => value, readonly: value => value },
        '@/types/api.validation.generated': { contract: { object: () => ({}) } },
        './http': {
          captureSessionRevision: () => 1,
          assertSessionRevisionCurrent: () => {},
          fetchWithSession: (url, options) => fetch(url, options),
          readJsonResponse: async response => (await response.json()).data,
        },
      }
      const module = { exports: {} }
      new Function('require', 'module', 'exports', code)(name => deps[name], module, module.exports)
      window.player = module.exports.usePlayer()
      window.tracks = ['1', '2'].map(id => ({ id, duration: 96, audioUrl: '/api/v1/tracks/' + id + '/stream' }))
    }, js)
    stop = await sampler(browser)
    await page.evaluate(async mode => {
      window.started = performance.now()
      if (mode === 'blob') {
        const response = await fetch(tracks[0].audioUrl)
        const blob = await response.blob()
        const audio = new Audio()
        audio.src = URL.createObjectURL(blob)
        await audio.play()
      } else {
        player.playQueue(tracks)
      }
    }, mode)
    await page.waitForFunction(() => window.firstMs || player.state.audioError)
    const { ms, error } = await page.evaluate(() => ({ ms: window.firstMs, error: player.state.errorMessage }))
    assert.ok(ms > 0, error || 'No playing event')
    await delay(1000)
    const memory = await stop()
    stop = null
    console.log(JSON.stringify({ mode, chromium: browser.version(), firstPlayingMs: Math.round(ms), bytesAtPlaying: atPlaying, ...memory }))
    if (mode === 'blob') return assert.equal(atPlaying, wav.length)
    assert.ok(atPlaying > 0 && atPlaying < wav.length, 'Expected playback before full download')
    assert.ok(partial.some(value => value?.startsWith('bytes 0-')))
    await page.evaluate(() => player.togglePlayback())
    await page.waitForFunction(() => media.paused && !player.state.isPlaying)
    const count = requests.length
    await page.evaluate(() => { player.seek(80); player.togglePlayback() })
    await page.waitForFunction(() => media.currentTime > 80.1 && !media.paused && player.state.isPlaying)
    const seek = requests.slice(count).find(r => r.id === '1' && r.status === 206 && r.start > wav.length / 2)
    assert.ok(seek && partial.some(value => value?.startsWith('bytes ' + seek.start + '-')), 'Missing 206 after seek')
    await page.evaluate(() => { window.old = media; player.nextTrack() })
    await page.waitForFunction(() => old !== media && old.paused && media.currentTime > 0 && player.state.isPlaying)
    assert.ok(requests.some(r => r.id === '2' && r.status === 206))
    await page.evaluate(() => player.clearPlayer())
    assert.ok(await page.evaluate(() => media.paused && !media.hasAttribute('src') && !player.state.currentTrack))
    console.log(JSON.stringify({ passed: ['pause', 'seek', 'resume', 'next', 'clear'], contentRanges: partial }))
  } finally {
    if (stop) await stop()
    await browser.close()
    server.closeAllConnections()
    server.close()
  }
}

console.log(JSON.stringify({ wavBytes: wav.length, bytesPerChunk: chunk, intervalMs: interval, sampleUntil: 'playing + 1s' }))
await run('blob')
if (!process.argv.includes('--baseline-only')) await run('range')
