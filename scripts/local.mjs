import { spawnSync } from 'node:child_process'
import { existsSync, realpathSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const apiRoot = resolve(root, 'ShineMusicApi/ShineMusic.Api')
const usage = `用法  node scripts/local.mjs [doctor|api|api-web|worker|archive|jamendo|unm]
  doctor   检查本机 .NET 和媒体工具（默认），不启动服务
  api      单进程开发，含全部后台任务
  api-web  拆分开发，HTTP 和非媒体任务。与 worker 使用相同的 Auth__SigningKey
  worker   拆分开发，媒体任务。请先启动 api-web
  archive / jamendo / unm  分别启动一个独立服务`

function doctor(env, run, output) {
  output.log(`${process.platform}/${process.arch}  Node ${process.version}`)
  const options = { cwd: root, env, encoding: 'utf8', timeout: 10000, windowsHide: true }
  const sdk = run('dotnet', ['--version'], options)
  const runtime = run('dotnet', ['--list-runtimes'], options)
  const version = sdk.status === 0 && sdk.stdout.match(/^(\d+)\.\d+\.\d+/m)
  const hasSdk = version && Number(version[1]) >= 10
  const hasRuntime = runtime.status === 0 && /^Microsoft\.NETCore\.App 10\./m.test(runtime.stdout)
    && /^Microsoft\.AspNetCore\.App 10\./m.test(runtime.stdout)
  output.log(hasSdk ? `.NET SDK ${version[0]} OK` : '需要 .NET 10 或更高版本的 SDK，请检查 dotnet --info')
  output.log(hasRuntime ? '.NET / ASP.NET Core 10 OK' : '缺少 .NET 或 ASP.NET Core 10 运行时，请检查 dotnet --list-runtimes')
  let ok = hasSdk && hasRuntime
  for (const [name, variable] of [
    ['ffmpeg', 'Ffmpeg__ExecutablePath'], ['ffprobe', 'Ffmpeg__ProbeExecutablePath'],
    ['yt-dlp', 'SourceDownload__YtDlp__ExecutablePath']
  ]) {
    const optional = name === 'yt-dlp'
    const configured = env[variable] ?? name
    const file = /[\\/]/.test(configured) ? resolve(apiRoot, configured) : configured
    const args = optional ? ['--ignore-config', '--version'] : ['-version']
    let result = file ? run(file, args, options) : {}
    // Only default command names can fall back to the checkout. Never override an explicit path.
    if (configured === name && ['ENOENT', 'EACCES'].includes(result.error?.code)) {
      const nativeName = process.platform === 'win32' ? `${name}.exe` : name
      const dir = optional ? 'ShineMusicApi/tools' : 'ShineMusicApi/tools/ffmpeg/bin'
      result = run(resolve(root, dir, nativeName), args, options)
    }
    const valid = result.status === 0 && (optional ? /^\d{4}\./.test(result.stdout) : result.stdout.startsWith(`${name} version`))
    output.log(valid ? `${name} OK` : `${name} ${optional ? '可选，歌单解析时需要' : '不可用'}，请检查 PATH 或 ${variable}`)
    if (!valid && !optional) ok = false
  }
  return ok ? 0 : 1
}

export function runLocal(args, { env = process.env, run = spawnSync, output = console } = {}) {
  const [command = 'doctor'] = args
  if (args.length > 1) {
    output.error(usage)
    return 2
  }
  if (command === 'doctor') return doctor(env, run, output)
  if (command === '--help' || command === '-h') {
    output.log(usage)
    return 0
  }

  const options = { cwd: root, env: { ...env }, stdio: 'inherit' }
  let child
  if (['api', 'api-web', 'worker'].includes(command)) {
    const key = env.Auth__SigningKey
    const useProfile = command === 'api' && key === undefined
    if (!useProfile && (!key?.trim() || Buffer.byteLength(key) < 32)) {
      output.error('请配置至少 32 个 UTF-8 字节的 Auth__SigningKey。拆分运行时两个终端应使用相同的值。')
      return 2
    }
    const worker = command === 'worker'
    const project = worker ? 'ShineMusic.Worker' : 'ShineMusic.Api'
    // .NET configuration is case-insensitive. A Windows child can inherit the first spelling only.
    for (const name of Object.keys(options.env)) {
      if (/^(DOTNET_ENVIRONMENT|ASPNETCORE_ENVIRONMENT|WORKER__MODE)$/i.test(name)) delete options.env[name]
    }
    options.env.ASPNETCORE_ENVIRONMENT = options.env.DOTNET_ENVIRONMENT = 'Development'
    options.env.Worker__Mode = command === 'api' ? 'all' : worker ? 'media' : 'web'
    const argv = ['run', '--project', `ShineMusicApi/${project}/${project}.csproj`]
    if (!useProfile) argv.push('--no-launch-profile')
    if (!worker) argv.push('--', '--urls', 'http://127.0.0.1:5180')
    child = run('dotnet', argv, options)
  } else if (command === 'archive' || command === 'jamendo') {
    const project = command === 'archive' ? 'ArchiveLossless' : 'JamendoLossless'
    const port = command === 'archive' ? 5192 : 5193
    child = run('dotnet', ['run', '--project', `services/${command}-lossless/${project}.csproj`,
      '--no-launch-profile', '--', '--urls', `http://127.0.0.1:${port}`], options)
  } else if (command === 'unm') {
    child = run(process.execPath, ['services/unm-playback/server.mjs'], options)
  } else {
    output.error(usage)
    return 2
  }
  if (child.error) output.error(`启动 ${command} 失败，请检查所需程序和 PATH。`)
  return child.status ?? (child.signal === 'SIGINT' ? 130 : 1)
}

const entry = process.argv[1]
if (entry && existsSync(entry) && realpathSync(entry) === fileURLToPath(import.meta.url)) {
  process.exitCode = runLocal(process.argv.slice(2))
}
