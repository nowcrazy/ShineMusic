// Run with node scripts/share-web.mjs after starting the local API and building ShineMusicWeb.
import http from 'node:http'
import { randomBytes } from 'node:crypto'
import { spawn } from 'node:child_process'
import { once } from 'node:events'

const origin = 'http://127.0.0.1:5180'
const code = randomBytes(15).toString('base64url')
const ticket = randomBytes(32).toString('hex')
const cookie = '__Host-sm-preview=' + ticket
const form = `<!doctype html><meta charset=utf-8><meta name=viewport content="width=device-width,initial-scale=1">
<title>ShineMusic 临时访问</title><form method=post action="/_preview">
<h2>ShineMusic 临时访问</h2><label>访问码 <input required type=password name=code></label>
<button>继续</button></form>`

const gateway = http.createServer(async (req, res) => {
  res.setHeader('Cache-Control', 'private, no-store')
  res.setHeader('X-Frame-Options', 'DENY')
  const cookies = (req.headers.cookie || '').split(/;\s*/)
  if (!cookies.includes(cookie)) {
    if (req.method === 'POST' && req.url === '/_preview') {
      let body = ''
      try {
        for await (const chunk of req) {
          body += chunk
          if (body.length > 512) return res.writeHead(413).end()
        }
      } catch { return res.destroy() }
      if (new URLSearchParams(body).get('code') === code) {
        return res.writeHead(303, { Location: '/', 'Set-Cookie': cookie + '; Secure; HttpOnly; SameSite=Strict; Path=/' }).end()
      }
    }
    return res.writeHead(403, { 'Content-Type': 'text/html; charset=utf-8' }).end(form)
  }
  if (!/^\/(?!\/)/.test(req.url) || /^\/swagger/i.test(req.url)) return res.writeHead(404).end()
  const headers = { host: '127.0.0.1:5180' }
  for (const key of ['accept','accept-language','authorization','content-type','content-length','range','if-range','if-none-match']) {
    if (req.headers[key]) headers[key] = req.headers[key]
  }
  headers.cookie = cookies.filter(value => !value.startsWith('__Host-sm-preview=')).join('; ')
  const upstream = http.request(origin, { method: req.method, path: req.url, headers }, response => {
    if (response.statusCode >= 500) {
      response.resume()
      return res.writeHead(502).end('Backend error')
    }
    res.writeHead(response.statusCode, { ...response.headers, 'cache-control': 'private, no-store' })
    response.on('error', () => res.destroy()).pipe(res)
  })
  upstream.on('error', () => res.headersSent ? res.destroy() : res.writeHead(502).end())
  res.on('close', () => upstream.destroy())
  req.pipe(upstream)
})

for (const path of ['/health', '/']) {
  const response = await fetch(origin + path, { signal: AbortSignal.timeout(5000) })
  if (!response.ok) throw Error('后台未就绪 ' + path)
  await response.body.cancel()
}
gateway.listen(0, '127.0.0.1')
await once(gateway, 'listening')
const port = gateway.address().port
const check = await fetch('http://127.0.0.1:' + port)
if (check.status !== 403) throw Error('访问验证未生效')
await check.body.cancel()
if (process.argv.includes('--check')) {
  const url = 'http://127.0.0.1:' + port
  for (const value of ['invalid', code]) {
    const response = await fetch(url + '/_preview', {
      method: 'POST', redirect: 'manual', body: new URLSearchParams({ code: value })
    })
    if (response.status !== (value === code ? 303 : 403)) throw Error('访问码检查失败')
    if (value === code && !response.headers.get('set-cookie')?.startsWith(cookie + ';')) throw Error('访问验证失败')
    await response.body?.cancel()
  }
  const page = await fetch(url, { headers: { cookie } })
  if (!page.ok || !(await page.text()).includes('id="app"')) throw Error('后台首页验证失败')
  console.log('访问码、未授权拦截和后台首页转发验证通过。未开启公网。')
  gateway.close()
} else {
  console.log('临时访问码', code, '按 Ctrl+C 停止分享，最多运行两小时。')
  const tunnel = spawn('docker', ['run', '--rm', '--name', 'shinemusic-preview',
    'cloudflare/cloudflared:latest', 'tunnel', '--no-autoupdate', '--url',
    'http://host.docker.internal:' + port], { stdio: 'inherit' })
  function stop() {
    gateway.close()
    gateway.closeAllConnections()
    tunnel.kill('SIGTERM')
  }
  process.once('SIGINT', stop)
  process.once('SIGTERM', stop)
  const timer = setTimeout(stop, 7200000)
  const [status] = await once(tunnel, 'exit')
  clearTimeout(timer)
  gateway.close()
  gateway.closeAllConnections()
  process.exitCode = status ?? 1
}
