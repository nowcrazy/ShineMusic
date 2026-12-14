// Run as the service user from the API working directory, before either host starts.
import { accessSync, constants, readFileSync, realpathSync, statSync } from 'node:fs'
import { isAbsolute, relative, sep } from 'node:path'

const env = process.env
const errors = []
const configured = value => Boolean(value?.trim()) && !/REPLACE_/i.test(value)

function check(key, valid) {
  if (!valid) errors.push(key)
}

for (const key of ['DOTNET_ENVIRONMENT', 'ASPNETCORE_ENVIRONMENT']) {
  check(key, env[key] === 'Production')
}
check('Worker__Mode', env.Worker__Mode === 'web')
check('Kestrel__Endpoints__Http__Url', env.Kestrel__Endpoints__Http__Url === 'http://127.0.0.1:5180')
check('Database__ConnectionString', configured(env.Database__ConnectionString)
  && /(?:^|;)\s*Host\s*=\s*[^;\s]/i.test(env.Database__ConnectionString))
check('Redis__ConnectionString', configured(env.Redis__ConnectionString)
  && env.Redis__ConnectionString.split(',').some(part => /^[^\s=,]+$/.test(part.trim())))
check('RabbitMQ__Password', configured(env.RabbitMQ__Password))
check('Auth__SigningKey', configured(env.Auth__SigningKey) && Buffer.byteLength(env.Auth__SigningKey) >= 32)

function validOrigin() {
  try {
    const json = readFileSync('../../config/hosts.json', 'utf8').replace(/^\uFEFF/, '')
    const origin = JSON.parse(json)?.server?.origin
    if (typeof origin !== 'string' || !configured(origin) || !/^https:\/\/[^/?#@\\\s]+\/?$/i.test(origin)) return false
    const host = new URL(origin).hostname.replace(/\.$/, '')
    const reserved = host === 'your-node.example.ts.net' || host === 'example.com'
      || host === 'example.net' || host === 'example.org'
      || ['.invalid', '.test', '.example', '.example.com', '.example.net', '.example.org']
        .some(suffix => host.endsWith(suffix))
    return !reserved && !['localhost', '0.0.0.0', '[::]', '[::1]'].includes(host)
      && !host.startsWith('127.') && !host.endsWith('.localhost')
  } catch {
    return false
  }
}
check('config/hosts.json server.origin', validOrigin())

// Compare canonical paths so aliases and nested cache directories are detected.
function contains(parent, child) {
  const path = relative(parent, child)
  return !isAbsolute(path) && path !== '..' && !path.startsWith('..' + sep)
}

const roots = new Map()
for (const key of [
  'Storage__LibraryRoot', 'Storage__QuarantineRoot',
  'SourceDownload__NeteaseEnhanced__CredentialDirectory',
  'TemporaryPlayback__CacheDirectory', 'SourceDownload__PlaybackFallback__CacheDirectory',
]) {
  const path = env[key]
  try {
    if (!configured(path) || !isAbsolute(path) || !statSync(path).isDirectory()) {
      errors.push(key)
      continue
    }
    accessSync(path, constants.R_OK | constants.W_OK | constants.X_OK)
    const root = realpathSync.native(path)
    for (const [name, other] of roots) {
      if (contains(root, other) || contains(other, root)) errors.push(`${name} overlaps ${key}`)
    }
    roots.set(key, root)
  } catch {
    errors.push(key)
  }
}

if (errors.length) {
  console.error('ShineMusic host check failed. Check these settings:', errors.join(', '))
  process.exitCode = 1
}
