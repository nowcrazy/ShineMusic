import { randomBytes } from 'node:crypto'
import { mkdir, readFile, rename, writeFile, chmod } from 'node:fs/promises'
import path from 'node:path'

export function normalizeOrigin(value) {
  const input = String(value ?? '').trim()
  const url = new URL(input.includes('://') ? input : `https://${input}`)
  if (url.protocol !== 'https:' || url.username || url.password || url.port || url.pathname !== '/' || url.search || url.hash
    || !/^[a-z0-9-]+\.(?:ngrok-free\.app|ngrok-free\.dev|ngrok\.app)$/i.test(url.hostname)) {
    throw Error('请填写 ngrok 账号分配的完整 HTTPS 域名')
  }
  return url.origin
}

export async function writePrivate(file, value) {
  await mkdir(path.dirname(file), { recursive: true, mode: 0o700 })
  const temporary = `${file}.${randomBytes(8).toString('hex')}.tmp`
  await writeFile(temporary, value, { mode: 0o600, flag: 'wx' })
  await rename(temporary, file)
  await chmod(file, 0o600)
}

export async function readConfig(stateDirectory) {
  return JSON.parse(await readFile(path.join(stateDirectory, 'config.json'), 'utf8'))
}

export async function initializeConfig(stateDirectory, paths) {
  try { return await readConfig(stateDirectory) } catch (error) { if (error.code !== 'ENOENT') throw error }
  const config = {
    version: 1, ...paths, apiPort: 5181, gatewayPort: 5182, setupPort: 5183, keepAwake: true,
    setupNonce: randomBytes(24).toString('base64url'),
    publicOrigin: null, accessCode: randomBytes(18).toString('base64url'),
    sessionSecret: randomBytes(48).toString('base64url'), signingKey: randomBytes(48).toString('base64url'),
    release: null,
  }
  await writePrivate(path.join(stateDirectory, 'config.json'), JSON.stringify(config, null, 2) + '\n')
  return config
}

export function infrastructureEnvironment(contents) {
  const values = {}
  for (const line of contents.split(/\r?\n/)) {
    const match = line.match(/^\s*(POSTGRES_PASSWORD|REDIS_PASSWORD|RABBITMQ_DEFAULT_PASS)\s*=(.*)$/)
    if (match) values[match[1]] = match[2].trim()
  }
  for (const name of ['POSTGRES_PASSWORD', 'REDIS_PASSWORD', 'RABBITMQ_DEFAULT_PASS']) {
    if (!values[name]) throw Error(`根 .env 缺少 ${name}`)
  }
  if (values.REDIS_PASSWORD.includes(',')) throw Error('根 .env 的 REDIS_PASSWORD 不能包含逗号')
  const quoted = value => `"${value.replaceAll('"', '""')}"`
  return {
    Database__ConnectionString: `Host=127.0.0.1;Port=5432;Database=shinemusic;Username=shinemusic;Password=${quoted(values.POSTGRES_PASSWORD)}`,
    Redis__ConnectionString: `127.0.0.1:6379,password=${values.REDIS_PASSWORD}`,
    RabbitMQ__HostName: '127.0.0.1', RabbitMQ__Password: values.RABBITMQ_DEFAULT_PASS,
  }
}

export function runtimeEnvironment(config, root, infrastructure, inherited = process.env) {
  if (!config.storage?.libraryRoot || !config.storage?.quarantineRoot) throw Error('缺少原曲库路径，请先执行 prepare')
  // Hosting uses a persistent signing key and explicit Production settings.
  const env = { PATH: '/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin', HOME: inherited.HOME,
    DOTNET_ROOT: path.dirname(config.dotnetPath), DOTNET_ENVIRONMENT: 'Production', ASPNETCORE_ENVIRONMENT: 'Production',
    ...infrastructure,
    Kestrel__Endpoints__Http__Url: `http://127.0.0.1:${config.apiPort}`,
    Auth__SigningKey: config.signingKey, Worker__Mode: 'all',
    Storage__LibraryRoot: config.storage.libraryRoot,
    Storage__QuarantineRoot: config.storage.quarantineRoot,
    SourceDownload__NeteaseEnhanced__CredentialDirectory: path.join(root, 'ShineMusicApi/ShineMusic.Api/data/netease-enhanced'),
    SourceDownload__PlaybackFallback__CacheDirectory: path.join(root, 'ShineMusicApi/ShineMusic.Api/data/source-playback'),
    TemporaryPlayback__CacheDirectory: path.join(root, 'ShineMusicApi/ShineMusic.Api/data/temporary-playback'),
  }
  // Optional machine-specific overrides stay in the ignored private config.
  const protectedSettings = new Map(['Worker__Mode', 'ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT',
    'Kestrel__Endpoints__Http__Url'].map(key => [key.toUpperCase(), { key, value: env[key] }]))
  for (const [key, value] of Object.entries(config.environment ?? {})) {
    if (typeof value !== 'string' || !/^[A-Za-z][A-Za-z0-9_]*$/.test(key)) throw Error('无效的运行环境配置')
    // .NET treats configuration keys as case-insensitive, even on macOS. A differently
    // cased override or an additional endpoint must not bypass the loopback boundary.
    const normalizedKey = key.toUpperCase()
    const protectedSetting = protectedSettings.get(normalizedKey)
    if ((protectedSetting && value !== protectedSetting.value)
        || (normalizedKey.startsWith('KESTREL__ENDPOINTS__') && !protectedSetting)) {
      throw Error('托管服务须以单进程 Production 回环模式运行')
    }
    env[protectedSetting?.key ?? key] = value
  }
  if (env.Worker__Mode !== 'all' || env.ASPNETCORE_ENVIRONMENT !== 'Production' || env.DOTNET_ENVIRONMENT !== 'Production'
      || env.Kestrel__Endpoints__Http__Url !== `http://127.0.0.1:${config.apiPort}`) throw Error('托管服务须以单进程 Production 回环模式运行')
  return env
}

export async function configureTunnel(stateDirectory, originValue, token) {
  const origin = normalizeOrigin(originValue)
  if (typeof token !== 'string' || token.length < 12 || token.length > 2048 || /[\s\x00-\x1f]/.test(token)) throw Error('连接令牌格式无效')
  const config = await readConfig(stateDirectory)
  // JSON is valid YAML. Keep the credential out of process arguments and docker inspect env.
  await writePrivate(path.join(stateDirectory, 'ngrok.yml'), JSON.stringify({ version: '3', agent: { authtoken: token, web_addr: false } }, null, 2) + '\n')
  config.publicOrigin = origin
  if (config.release) {
    const hosts = path.join(config.release, 'config/hosts.json')
    const values = JSON.parse(await readFile(hosts, 'utf8'))
    values.server.origin = origin
    await writePrivate(hosts, JSON.stringify(values, null, 2) + '\n')
  }
  await writePrivate(path.join(stateDirectory, 'config.json'), JSON.stringify(config, null, 2) + '\n')
  return origin
}
