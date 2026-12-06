/** App's JavaScript service runtime does not always provide the browser URL API. */
export interface HttpUrl {
  protocol: string
  origin: string
  pathname: string
  search: string
  hash: string
  username: string
  password: string
  href: string
}

/** Some App runtimes expose a URL stub without the browser constructor/properties. */
function hasNativeHttpUrl(): boolean {
  if (typeof URL !== 'function') return false
  try {
    const absolute = new URL('https://url-capability.invalid:443/root/?a=1#fragment')
    const relative = new URL('../child', 'https://url-capability.invalid/root/')
    return absolute.protocol === 'https:' && absolute.origin === 'https://url-capability.invalid' &&
      absolute.pathname === '/root/' && absolute.search === '?a=1' && absolute.hash === '#fragment' &&
      absolute.username === '' && absolute.password === '' &&
      relative.origin === absolute.origin && relative.pathname === '/child' &&
      relative.href === 'https://url-capability.invalid/child'
  } catch {
    return false
  }
}

const nativeHttpUrlAvailable = hasNativeHttpUrl()

/** Parse only HTTP URLs. The native fallback deliberately rejects ambiguous hosts. */
export function parseHttpUrl(input: string, base?: string): HttpUrl {
  if (nativeHttpUrlAvailable) return base === undefined ? new URL(input) : new URL(input, base)
  if (/[\\\s\u0000-\u001f\u007f]/.test(input)) throw new Error('Invalid HTTP URL')
  let absolute = input
  if (!/^https?:\/\//i.test(absolute)) {
    if (!base || /^[a-z][a-z\d+.-]*:/i.test(absolute)) throw new Error('Invalid HTTP URL')
    const parent = parseHttpUrl(base)
    if (absolute.startsWith('//')) absolute = `${parent.protocol}${absolute}`
    else if (absolute.startsWith('/')) absolute = `${parent.origin}${absolute}`
    else if (absolute.startsWith('#')) absolute = `${parent.origin}${parent.pathname}${parent.search}${absolute}`
    else if (absolute.startsWith('?')) absolute = `${parent.origin}${parent.pathname}${absolute}`
    else absolute = `${parent.origin}${parent.pathname.slice(0, parent.pathname.lastIndexOf('/') + 1)}${absolute}`
  }
  const match = /^(https?):\/\/([^/?#]+)([^?#]*)(\?[^#]*)?(#.*)?$/i.exec(absolute)
  if (!match) throw new Error('Invalid HTTP URL')
  const protocol = `${match[1].toLowerCase()}:`
  // No credentials, escaped hosts, non-ASCII hostnames, or browser-specific numeric hosts.
  const authority = /^(\[[a-f\d:.]+\]|[a-z\d.-]+)(?::(\d+))?$/i.exec(match[2])
  if (!authority) throw new Error('Invalid HTTP authority')
  let host = authority[1].toLowerCase()
  if (host.startsWith('[')) {
    if (!host.includes(':')) throw new Error('Invalid IPv6 host')
  } else {
    if (host.endsWith('.')) host = host.slice(0, -1)
    if (!host || host.split('.').some(label => !label || label.startsWith('-') || label.endsWith('-'))) throw new Error('Invalid host')
    if (/^[\d.]+$/.test(host)) {
      const octets = host.split('.')
      if (octets.length !== 4 || octets.some(part => !/^(0|[1-9]\d{0,2})$/.test(part) || Number(part) > 255)) throw new Error('Invalid IPv4 host')
    } else {
      const labels = host.split('.')
      if (/^(?:0x[\da-f]+|\d+)$/i.test(labels[labels.length - 1])) throw new Error('Ambiguous numeric host')
    }
  }
  const portNumber = authority[2] === undefined ? undefined : Number(authority[2])
  if (portNumber !== undefined && (!Number.isInteger(portNumber) || portNumber > 65535)) throw new Error('Invalid port')
  const port = portNumber === undefined || (protocol === 'http:' && portNumber === 80) || (protocol === 'https:' && portNumber === 443) ? '' : `:${portNumber}`
  const origin = `${protocol}//${host}${port}`
  const parts: string[] = []
  const rawPath = match[3] || '/'
  for (const part of rawPath.split('/').slice(1)) {
    const dot = part.replace(/%2e/ig, '.')
    if (dot === '..') parts.pop()
    else if (dot !== '.') parts.push(part)
  }
  let pathname = `/${parts.join('/')}`
  if (/(?:\/|\/(?:\.|%2e){1,2})$/i.test(rawPath) && !pathname.endsWith('/')) pathname += '/'
  const search = match[4] || ''
  const hash = match[5] || ''
  return { protocol, origin, pathname, search, hash, username: '', password: '', href: `${origin}${pathname}${search}${hash}` }
}
