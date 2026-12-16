import http from 'node:http'
import https from 'node:https'
import { createHash, createHmac, timingSafeEqual } from 'node:crypto'

const cookieName = '__Host-sm-preview'
const hopHeaders = new Set(['connection', 'keep-alive', 'proxy-authenticate', 'proxy-authorization',
  'proxy-connection', 'te', 'trailer', 'transfer-encoding', 'upgrade'])
const authPath = '/_preview'

function equals(left, right) {
  return timingSafeEqual(createHash('sha256').update(left).digest(), createHash('sha256').update(right).digest())
}

function pathWithinSite(value) {
  if (typeof value !== 'string' || value.length > 8192 || !value.startsWith('/') || value.startsWith('//')
    || /[\\\u0000-\u0020\u007f]/.test(value)) return null
  try {
    const decoded = decodeURIComponent(value)
    if (decoded.startsWith('//') || /[\\\u0000-\u001f\u007f]/.test(decoded)) return null
    const parsed = new URL(value, 'https://gateway.invalid')
    // Dot segments can turn an initially relative path into a network-path reference.
    // Check the normalized pathname too before using it in a Location header.
    if (parsed.origin !== 'https://gateway.invalid' || decodeURIComponent(parsed.pathname).startsWith('//')) return null
    return parsed.pathname + parsed.search + parsed.hash
  } catch {
    return null
  }
}

function originUrl(value, name, httpsOnly = false) {
  const parsed = new URL(value)
  if (!(httpsOnly ? ['https:'] : ['http:', 'https:']).includes(parsed.protocol)
    || parsed.username || parsed.password || parsed.pathname !== '/' || parsed.search || parsed.hash) {
    throw new Error(`${name} must be an HTTP origin${httpsOnly ? ' with HTTPS' : ''}`)
  }
  return parsed
}

function escapeHtml(value) {
  return value.replace(/[&<>"']/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[char])
}

function page(returnTo, wrongCode = false) {
  return `<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>ShineMusic 访问验证</title><style>body{font:16px system-ui;margin:12vh auto;padding:24px;max-width:360px;color:#18232f;background:#f5f7fa}form{background:white;padding:28px;border-radius:16px}h1{font-size:24px}label,input,button{display:block;box-sizing:border-box;width:100%}input,button{font:inherit;padding:12px;margin-top:10px;border:1px solid #c7d0dc;border-radius:8px}button{background:#1c664c;color:white;cursor:pointer}p{line-height:1.6;color:#536273}.error{color:#a32323}</style>
<form method="post" action="${authPath}"><h1>ShineMusic</h1><p>输入访问码后继续。</p>${wrongCode ? '<p class="error" role="alert">访问码无效，请重试。</p>' : ''}
<input type="hidden" name="returnTo" value="${escapeHtml(returnTo)}"><label>访问码<input required type="password" name="code" autocomplete="current-password" maxlength="256"></label><button type="submit">继续</button></form></html>`
}

function strippedHeaders(headers) {
  const omitted = new Set(hopHeaders)
  for (const token of (headers.connection || '').split(',')) omitted.add(token.trim().toLowerCase())
  return Object.fromEntries(Object.entries(headers).filter(([name]) => !omitted.has(name)))
}

/** Creates an unbound gateway. The caller must listen on a loopback address. */
export function createGateway({ origin, accessCode, sessionSecret, publicOrigin, upstreamTimeoutMs = 120_000 }) {
  const target = originUrl(origin, 'origin')
  const publicUrl = publicOrigin ? originUrl(publicOrigin, 'publicOrigin', true) : null
  if (typeof accessCode !== 'string' || accessCode.length < 12 || accessCode.length > 256) {
    throw new Error('accessCode must contain between 12 and 256 characters')
  }
  if (typeof sessionSecret !== 'string' || Buffer.byteLength(sessionSecret) < 32) {
    throw new Error('sessionSecret must contain at least 32 bytes')
  }
  if (!Number.isFinite(upstreamTimeoutMs) || upstreamTimeoutMs <= 0) throw new Error('Invalid upstreamTimeoutMs')
  const ticket = createHmac('sha256', sessionSecret).update('shinemusic-gateway-session-v1\0' + accessCode).digest('base64url')
  const transport = target.protocol === 'https:' ? https : http
  let attemptWindow = 0
  let attempts = 0

  const server = http.createServer(async (req, res) => {
    res.setHeader('Cache-Control', 'private, no-store')
    res.setHeader('X-Frame-Options', 'DENY')
    res.setHeader('X-Content-Type-Options', 'nosniff')
    res.setHeader('Referrer-Policy', 'same-origin')
    const safePath = pathWithinSite(req.url)
    if (!safePath) return res.writeHead(400).end('Invalid request')
    const url = new URL(safePath, 'https://gateway.invalid')
    const cookies = (req.headers.cookie || '').split(/;\s*/)
    const suppliedCookie = cookies.find(cookie => cookie.startsWith(cookieName + '='))?.slice(cookieName.length + 1) || ''
    const authorized = equals(suppliedCookie, ticket)

    if (url.pathname === authPath && req.method === 'POST') {
      // A configured fixed origin also protects against cross-site form submission.
      if (publicUrl && req.headers.origin && req.headers.origin !== publicUrl.origin) {
        req.resume()
        return res.writeHead(403).end('Invalid request')
      }
      const now = Date.now()
      if (now - attemptWindow >= 60_000) {
        attemptWindow = now
        attempts = 0
      }
      if (++attempts > 30) {
        req.resume()
        return res.writeHead(429, { 'Retry-After': '60' }).end('Please try again shortly')
      }
      if (!(req.headers['content-type'] || '').toLowerCase().startsWith('application/x-www-form-urlencoded')) {
        req.resume()
        return res.writeHead(415).end('Unsupported form')
      }
      let body = ''
      try {
        let size = 0
        for await (const chunk of req) {
          size += chunk.length
          if (size > 2048) {
            req.resume()
            return res.writeHead(413).end('Form too large')
          }
          body += chunk.toString('utf8')
        }
      } catch {
        return res.destroy()
      }
      const fields = new URLSearchParams(body)
      const returnTo = pathWithinSite(fields.get('returnTo')) || '/'
      if (equals(fields.get('code') || '', accessCode)) {
        return res.writeHead(303, {
          Location: returnTo,
          'Set-Cookie': `${cookieName}=${ticket}; Secure; HttpOnly; SameSite=Lax; Path=/; Max-Age=2592000`,
        }).end()
      }
      res.setHeader('Content-Security-Policy', "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'")
      return res.writeHead(403, { 'Content-Type': 'text/html; charset=utf-8' }).end(page(returnTo, true))
    }
    if (!authorized) {
      req.resume()
      res.setHeader('Content-Security-Policy', "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'")
      return res.writeHead(403, { 'Content-Type': 'text/html; charset=utf-8' }).end(page(safePath))
    }
    const decodedPath = decodeURIComponent(url.pathname).toLowerCase()
    if (/^\/+swagger(?:\/|$)/.test(decodedPath)) {
      req.resume()
      return res.writeHead(404).end()
    }
    if (url.pathname === '/_hosting/ready') {
      req.resume()
      return res.writeHead(200, { 'Content-Type': 'application/json' }).end('{"gateway":"ready"}')
    }
    const headers = strippedHeaders(req.headers)
    for (const name of Object.keys(headers)) {
      if (name === 'host' || name === 'forwarded' || /^(?:x-forwarded-|cf-|x-real-ip$)/.test(name)) delete headers[name]
    }
    headers.host = target.host
    const remainingCookies = cookies.filter(cookie => cookie && !cookie.startsWith(cookieName + '='))
    if (remainingCookies.length) headers.cookie = remainingCookies.join('; ')
    else delete headers.cookie
    if (publicUrl) {
      headers['x-forwarded-proto'] = 'https'
      headers['x-forwarded-host'] = publicUrl.host
    }
    const upstream = transport.request(target, {
      method: req.method, path: url.pathname + url.search, headers,
    }, response => {
      if (response.statusCode >= 500) {
        response.resume()
        return res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' }).end('后台暂时不可用，请稍后重试。')
      }
      const responseHeaders = strippedHeaders(response.headers)
      responseHeaders['cache-control'] = 'private, no-store'
      if (responseHeaders.location) {
        try {
          const destination = new URL(responseHeaders.location, target)
          if (destination.origin === target.origin) responseHeaders.location = destination.pathname + destination.search + destination.hash
        } catch { delete responseHeaders.location }
      }
      if (responseHeaders['set-cookie']) {
        responseHeaders['set-cookie'] = responseHeaders['set-cookie'].filter(cookie => !cookie.startsWith(cookieName + '='))
      }
      res.writeHead(response.statusCode, responseHeaders)
      response.on('error', () => res.destroy()).pipe(res)
    })
    upstream.setTimeout(upstreamTimeoutMs, () => upstream.destroy(new Error('Upstream timeout')))
    upstream.on('error', () => {
      if (res.destroyed) return
      if (res.headersSent) res.destroy()
      else res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' }).end('后台暂时不可用，请稍后重试。')
    })
    req.on('aborted', () => upstream.destroy())
    req.on('error', () => upstream.destroy())
    res.on('close', () => upstream.destroy())
    req.pipe(upstream)
  })
  server.headersTimeout = 15_000
  server.requestTimeout = 30 * 60_000
  server.keepAliveTimeout = 5_000
  server.maxHeadersCount = 100
  server.on('connect', (req, socket) => socket.end('HTTP/1.1 405 Method Not Allowed\r\nConnection: close\r\n\r\n'))
  server.on('upgrade', (req, socket) => socket.end('HTTP/1.1 426 Upgrade Required\r\nConnection: close\r\n\r\n'))
  return server
}
