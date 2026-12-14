// The release address must be an explicit origin. Never derive it from a local
// development port, a legacy address field, or the machine's network settings.
export function releaseOrigin(value) {
  const error = new Error('App release requires an HTTPS origin in SM_APP_RELEASE_ORIGIN or server.origin. For local HTTP use build:app:debug.')
  if (typeof value !== 'string' || !/^https:\/\/[^\s\\/?#@]+\/?$/i.test(value.trim())) throw error
  let url
  try { url = new URL(value.trim()) } catch { throw error }
  const host = url.hostname.toLowerCase().replace(/\.$/, '')
  if (url.port === '0' || host === 'your-node.example.ts.net' || host === 'localhost' || host.endsWith('.localhost') ||
      /^(?:127|0)\./.test(host) || /^\[::1?\]$/.test(host) ||
      /^\[::ffff:(?:7f[\da-f]{2}|[\da-f]{1,2}):/.test(host)) throw error
  return url.origin
}
