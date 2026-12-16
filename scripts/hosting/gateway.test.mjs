import test from 'node:test'
import assert from 'node:assert/strict'
import http from 'node:http'
import { once } from 'node:events'
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createGateway } from './gateway.mjs'
import { runtimeEnvironment } from './config.mjs'
import { createSetupServer } from './setup.mjs'

const accessCode = 'long-random-access-code-for-test'
const sessionSecret = 'test-session-secret-that-has-at-least-32-bytes'

async function listen(server, port = 0) {
  server.listen(port, '127.0.0.1')
  await once(server, 'listening')
  return 'http://127.0.0.1:' + server.address().port
}

async function close(server) {
  server.closeAllConnections()
  if (!server.listening) return
  await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()))
}

async function fixture(t, handler, options = {}) {
  const backend = http.createServer(handler)
  const origin = await listen(backend)
  const gateway = createGateway({ origin, accessCode, sessionSecret, ...options })
  const url = await listen(gateway)
  t.after(async () => { await close(gateway); await close(backend) })
  return { backend, gateway, origin, url }
}

async function login(url, fields = {}) {
  const response = await fetch(url + '/_preview', {
    method: 'POST', redirect: 'manual',
    body: new URLSearchParams({ code: accessCode, ...fields }),
  })
  await response.text()
  return { response, cookie: response.headers.get('set-cookie')?.split(';')[0] }
}

test('access verification blocks backend access and does not leak secrets', async t => {
  let calls = 0
  const { url } = await fixture(t, (req, res) => { calls++; res.end('private backend content') })
  for (const path of ['/', '/health', '/_hosting/ready', '/api/v1/users']) {
    const response = await fetch(url + path)
    assert.equal(response.status, 403)
    const body = await response.text()
    assert.match(body, /访问码/)
    assert.ok(!body.includes(accessCode))
    assert.ok(!body.includes(sessionSecret))
    assert.ok(!body.includes('private backend content'))
    assert.equal(response.headers.get('cache-control'), 'private, no-store')
    assert.equal(response.headers.get('referrer-policy'), 'same-origin')
  }
  const failed = await login(url, { code: 'incorrect' })
  assert.equal(failed.response.status, 403)
  assert.equal(failed.cookie, undefined)
  assert.equal(calls, 0)

  const { response, cookie } = await login(url, { returnTo: '/admin/users?sort=name&direction=asc' })
  assert.equal(response.status, 303)
  assert.equal(response.headers.get('location'), '/admin/users?sort=name&direction=asc')
  for (const flag of ['Secure', 'HttpOnly', 'SameSite=Lax', 'Path=/']) assert.ok(response.headers.get('set-cookie').includes(flag))
  const protectedResponse = await fetch(url + '/', { headers: { cookie } })
  assert.equal(await protectedResponse.text(), 'private backend content')
  assert.equal(calls, 1)
})

test('return paths stay within the same site and form fields cannot inject HTML', async t => {
  const { url } = await fixture(t, (req, res) => res.end('ok'))
  for (const returnTo of ['https://evil.invalid', '//evil.invalid', '/\\evil.invalid', '/%2fevil.invalid', '/%5cevil.invalid',
    '/%0d%0aLocation:evil', '/%ZZ', '/safe/..//evil.invalid', '/%2e%2e//evil.invalid', '/safe/../%2fevil.invalid']) {
    const { response } = await login(url, { returnTo })
    assert.equal(response.headers.get('location'), '/', returnTo)
  }
  const response = await fetch(url + '/users?filter=%22%3E%3Cscript%3Ebad%3C/script%3E')
  const body = await response.text()
  assert.ok(!body.includes('<script>'))
  assert.match(response.headers.get('content-security-policy'), /form-action 'self'/)
})

test('the session survives a gateway restart and changes when credentials rotate', async t => {
  const { gateway, origin, url } = await fixture(t, (req, res) => res.end('ok'))
  const { cookie } = await login(url)
  await close(gateway)
  const restarted = createGateway({ origin, accessCode, sessionSecret })
  const restartedUrl = await listen(restarted)
  t.after(() => close(restarted))
  const accepted = await fetch(restartedUrl, { headers: { cookie } })
  assert.equal(accepted.status, 200)
  await accepted.text()
  const changed = createGateway({ origin, accessCode, sessionSecret: sessionSecret + '-rotated' })
  const changedUrl = await listen(changed)
  t.after(() => close(changed))
  const rejected = await fetch(changedUrl, { headers: { cookie } })
  assert.equal(rejected.status, 403)
  await rejected.text()
})

test('proxy preserves API and range behavior while stripping forged forwarding and gateway cookies', async t => {
  let received
  const { url, origin } = await fixture(t, (req, res) => {
    received = { headers: req.headers, url: req.url }
    res.writeHead(206, {
      'Content-Range': 'bytes 2-4/8', 'Content-Type': 'audio/mpeg',
      'Accept-Ranges': 'bytes', 'Content-Disposition': 'attachment; filename="clip.mp3"',
      'Content-Length': '3', Connection: 'close, x-backend-hop', 'X-Backend-Hop': 'remove-me',
    })
    res.end('234')
  }, { publicOrigin: 'https://music.example.com' })
  const { cookie } = await login(url)
  const response = await fetch(url + '/api/v1/tracks/1/audio?download=true', {
    headers: {
      cookie: cookie + '; other=preserved', authorization: 'Bearer application-token',
      range: 'bytes=2-4', 'if-range': 'asset-version', 'idempotency-key': 'request-key',
      forwarded: 'for=1.2.3.4', 'x-forwarded-for': '1.2.3.4',
      'x-forwarded-host': 'attacker.invalid', 'x-forwarded-proto': 'http',
      'cf-connecting-ip': '1.2.3.4', 'x-real-ip': '1.2.3.4',
    },
  })
  assert.equal(response.status, 206)
  assert.equal(await response.text(), '234')
  assert.equal(response.headers.get('content-range'), 'bytes 2-4/8')
  assert.match(response.headers.get('content-disposition'), /clip.mp3/)
  assert.equal(response.headers.get('x-backend-hop'), null)
  assert.equal(received.url, '/api/v1/tracks/1/audio?download=true')
  assert.equal(received.headers.host, new URL(origin).host)
  assert.equal(received.headers.cookie, 'other=preserved')
  assert.equal(received.headers.authorization, 'Bearer application-token')
  assert.equal(received.headers['idempotency-key'], 'request-key')
  assert.equal(received.headers.range, 'bytes=2-4')
  assert.equal(received.headers['if-range'], 'asset-version')
  assert.equal(received.headers['x-forwarded-proto'], 'https')
  assert.equal(received.headers['x-forwarded-host'], 'music.example.com')
  for (const header of ['forwarded', 'x-forwarded-for', 'cf-connecting-ip', 'x-real-ip']) assert.equal(received.headers[header], undefined)
})

test('uploads stream before the client has finished sending and connection-nominated headers are removed', async t => {
  let signalFirstChunk
  const firstChunk = new Promise(resolve => { signalFirstChunk = resolve })
  let receivedHeaders
  let total = 0
  const { url } = await fixture(t, (req, res) => {
    receivedHeaders = req.headers
    req.on('data', chunk => { total += chunk.length; signalFirstChunk() })
    req.on('end', () => res.end(String(total)))
  })
  const { cookie } = await login(url)
  const request = http.request(url + '/api/v1/upload', {
    method: 'POST', headers: { cookie, connection: 'close, x-remove-this', 'x-remove-this': 'private-hop-value' },
  })
  request.write(Buffer.alloc(64 * 1024, 1))
  await Promise.race([firstChunk, new Promise((_, reject) => {
    const timer = setTimeout(() => reject(new Error('Upload was buffered')), 1000)
    timer.unref()
  })])
  assert.equal(receivedHeaders['x-remove-this'], undefined)
  const result = once(request, 'response')
  request.end(Buffer.alloc(32 * 1024, 2))
  const [response] = await result
  let body = ''
  for await (const chunk of response) body += chunk
  assert.equal(body, String(96 * 1024))
})

test('backend errors are masked, application 401 is preserved, and the gateway recovers', async t => {
  let status = 500
  const { url } = await fixture(t, (req, res) => res.writeHead(status).end(status === 500 ? 'sensitive exception details' : 'authentication required'))
  const { cookie } = await login(url)
  const failed = await fetch(url, { headers: { cookie } })
  assert.equal(failed.status, 502)
  assert.ok(!(await failed.text()).includes('sensitive exception'))
  status = 401
  const unauthorized = await fetch(url, { headers: { cookie } })
  assert.equal(unauthorized.status, 401)
  assert.equal(await unauthorized.text(), 'authentication required')
  status = 200
  const recovered = await fetch(url, { headers: { cookie } })
  assert.equal(recovered.status, 200)
  await recovered.text()
})

test('timeouts return a generic error and later requests can succeed', async t => {
  let hang = true
  const { url } = await fixture(t, (req, res) => { if (!hang) res.end('recovered') }, { upstreamTimeoutMs: 30 })
  const { cookie } = await login(url)
  const timedOut = await fetch(url, { headers: { cookie } })
  assert.equal(timedOut.status, 502)
  await timedOut.text()
  hang = false
  const recovered = await fetch(url, { headers: { cookie } })
  assert.equal(await recovered.text(), 'recovered')
})

test('Swagger remains private after verification and local redirects stay on the public site', async t => {
  let backendCalls = 0
  let backendOrigin
  const result = await fixture(t, (req, res) => {
    backendCalls++
    res.writeHead(302, { Location: backendOrigin + '/login?return=admin' }).end()
  })
  backendOrigin = result.origin
  const { cookie } = await login(result.url)
  for (const path of ['/swagger', '/swagger/v1/swagger.json', '/%73wagger/index.html']) {
    const response = await fetch(result.url + path, { headers: { cookie } })
    assert.equal(response.status, 404)
    await response.text()
  }
  assert.equal(backendCalls, 0)
  const redirected = await fetch(result.url, { headers: { cookie }, redirect: 'manual' })
  assert.equal(redirected.headers.get('location'), '/login?return=admin')
  await redirected.text()
})

test('cross-site access-code submissions are refused for a configured public origin', async t => {
  const { url } = await fixture(t, (req, res) => res.end('ok'), { publicOrigin: 'https://music.example.com' })
  for (const origin of ['https://evil.invalid', 'null']) {
    const response = await fetch(url + '/_preview', {
      method: 'POST', headers: { origin },
      body: new URLSearchParams({ code: accessCode }),
    })
    assert.equal(response.status, 403)
    assert.equal(response.headers.get('set-cookie'), null)
    await response.text()
  }
})

test('runtime overrides preserve Production and loopback settings using .NET case-insensitive keys', () => {
  const config = { apiPort: 5181, dotnetPath: '/usr/local/share/dotnet/dotnet', signingKey: sessionSecret,
    storage: { libraryRoot: '/private/library', quarantineRoot: '/private/quarantine' } }
  for (const environment of [
    { worker__mode: 'web' }, { aspnetcore_environment: 'Development' }, { dotnet_environment: 'Development' },
    { Kestrel__Endpoints__Http__URL: 'http://0.0.0.0:5181' },
    { Kestrel__Endpoints__Public__Url: 'http://0.0.0.0:5184' },
  ]) {
    assert.throws(() => runtimeEnvironment({ ...config, environment }, '/private/project', {}, { HOME: '/private/home' }), /Production 回环/)
  }
  const env = runtimeEnvironment({ ...config, environment: {
    worker__mode: 'all', Kestrel__Endpoints__Http__URL: 'http://127.0.0.1:5181', Logging__LogLevel__Default: 'Warning',
  } }, '/private/project', {}, { HOME: '/private/home' })
  assert.equal(env.Worker__Mode, 'all')
  assert.equal(env.Kestrel__Endpoints__Http__Url, 'http://127.0.0.1:5181')
  assert.equal(env.worker__mode, undefined)
  assert.equal(env.Kestrel__Endpoints__Http__URL, undefined)
  assert.equal(env.Logging__LogLevel__Default, 'Warning')
})

test('local setup requires its nonce, loopback host, and same-origin submission before privately saving a tunnel', async t => {
  const stateDirectory = await mkdtemp(path.join(tmpdir(), 'shinemusic-setup-'))
  const release = path.join(stateDirectory, 'release')
  await mkdir(path.join(release, 'config'), { recursive: true })
  await writeFile(path.join(release, 'config/hosts.json'), JSON.stringify({ server: { origin: 'http://127.0.0.1:5181', label: 'preserved' } }))
  await writeFile(path.join(stateDirectory, 'config.json'), JSON.stringify({ release, publicOrigin: null, accessCode, sessionSecret }))
  const nonce = 'synthetic-setup-nonce-at-least-24-characters'
  const server = createSetupServer({ stateDirectory, nonce })
  const origin = await listen(server)
  const url = origin + '/setup/' + nonce
  t.after(async () => { await close(server); await rm(stateDirectory, { recursive: true, force: true }) })
  const forgedHostStatus = await new Promise((resolve, reject) => {
    http.get(url, { headers: { Host: 'attacker.invalid' } }, response => {
      response.resume()
      response.on('end', () => resolve(response.statusCode))
    }).on('error', reject)
  })
  assert.equal(forgedHostStatus, 403)
  for (const [target, options, expected] of [
    [origin + '/setup/wrong-nonce', {}, 404],
    [url, { headers: { origin: 'https://attacker.invalid' } }, 403],
    [url, { method: 'POST', headers: { origin: 'null' }, body: new URLSearchParams({ domain: 'fixed.ngrok-free.app', token: 'synthetic-token-for-test' }) }, 403],
    [url, { method: 'POST', body: new URLSearchParams({ domain: 'fixed.ngrok-free.app', token: 'synthetic-token-for-test' }) }, 403],
  ]) {
    const response = await fetch(target, options)
    assert.equal(response.status, expected)
    assert.ok(!(await response.text()).includes(accessCode))
  }
  const response = await fetch(url, {
    method: 'POST', headers: { origin },
    body: new URLSearchParams({ domain: 'fixed.ngrok-free.app', token: 'synthetic-token-for-test' }),
  })
  assert.equal(response.status, 200)
  assert.equal(response.headers.get('referrer-policy'), 'same-origin')
  const page = await response.text()
  assert.match(page, /配置已保存/)
  assert.ok(!page.includes('synthetic-token-for-test'))
  const saved = JSON.parse(await readFile(path.join(stateDirectory, 'config.json'), 'utf8'))
  assert.equal(saved.publicOrigin, 'https://fixed.ngrok-free.app')
  assert.equal(saved.release, release)
  const hosts = JSON.parse(await readFile(path.join(release, 'config/hosts.json'), 'utf8'))
  assert.equal(hosts.server.origin, saved.publicOrigin)
  assert.equal(hosts.server.label, 'preserved')
  for (const file of ['config.json', 'ngrok.yml']) assert.equal((await stat(path.join(stateDirectory, file))).mode & 0o777, 0o600)
  const tunnel = JSON.parse(await readFile(path.join(stateDirectory, 'ngrok.yml'), 'utf8'))
  assert.equal(tunnel.agent.authtoken, 'synthetic-token-for-test')
})
