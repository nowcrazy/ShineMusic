import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { readFile, realpath } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import path from 'node:path'
import { initializeConfig, readConfig, writePrivate } from './hosting/config.mjs'
import { prepareRelease } from './hosting/prepare.mjs'
import { installService, startService, stopService, serviceStatus, uninstallService } from './hosting/macos-service.mjs'
import { runSupervisor } from './hosting/supervisor.mjs'

const root = fileURLToPath(new URL('../', import.meta.url))
const stateDirectory = path.join(root, '.hosting')
const label = 'com.shinemusic.web-hosting'
const execute = promisify(execFile)
const help = `ShineMusic Mac 长期后台访问
运行 node scripts/host-web.mjs <命令>

prepare     构建独立的 Production 发布快照，保留原曲库路径
install     安装并启动用户登录项，接电时阻止空闲睡眠
start       恢复已安装服务
stop        停止服务并禁用登录自动启动
restart     重载服务
status      查看本机服务和固定网址配置状态（默认）
access      显示仅本机可用的配置页面和后台访问码
verify      验证本机后台、保护代理，以及已配置的公网入口
uninstall   删除本服务登录项，保留数据库、曲库和私有配置

固定网址需要 ngrok 免费账号。在 access 显示的本机页面填写域名和令牌。
免费计划每月有 1 GB 出站流量和 20,000 次 HTTP 请求，额度用尽会暂停访问。
用户登录后服务自动启动，关机、注销、合盖和断网期间网站可能中断。`

async function executable(name) {
  const { stdout } = await execute('/usr/bin/which', [name])
  return realpath(stdout.trim())
}

async function verify(config) {
  for (const uri of ['/health', '/']) {
    const response = await fetch(`http://127.0.0.1:${config.apiPort}${uri}`, { signal: AbortSignal.timeout(5000) })
    if (!response.ok) throw Error('后台尚未就绪')
    if (uri === '/') {
      if (!(await response.text()).includes('id="app"')) throw Error('后台首页内容不正确')
    } else await response.body?.cancel()
  }
  const gateway = `http://127.0.0.1:${config.gatewayPort}`
  const denied = await fetch(gateway, { signal: AbortSignal.timeout(5000) })
  if (denied.status !== 403) throw Error('访问保护未生效')
  await denied.body?.cancel()
  console.log('本机后台首页、健康检查和未授权拦截已通过')
  if (!config.publicOrigin) { console.log('尚未配置固定域名，公网访问未启用'); return }
  const response = await fetch(config.publicOrigin, {
    headers: { 'ngrok-skip-browser-warning': 'true' }, signal: AbortSignal.timeout(15000),
  })
  if (response.status !== 403 || !(await response.text()).includes('ShineMusic')) throw Error('公网入口尚未通过验证，请查看 ngrok 额度和私有隧道日志')
  console.log('公网 HTTPS 入口和访问码页面验证通过')
}

export async function main(args) {
  const [command = 'status'] = args
  if (args.length > 1) throw Error('命令参数过多，使用 --help 查看用法')
  if (['help', '--help', '-h'].includes(command)) { console.log(help); return }
  if (!['prepare','install','start','stop','restart','status','access','verify','uninstall','run'].includes(command)) throw Error('未知命令，使用 --help 查看用法')
  if (process.platform !== 'darwin') throw Error('此托管入口仅支持 macOS')
  if (command === 'prepare') {
    const config = await initializeConfig(stateDirectory, { nodePath: process.execPath, dockerPath: await executable('docker'), dotnetPath: await executable('dotnet') })
    const prepared = await prepareRelease({ root, stateDirectory, config })
    config.release = prepared.release
    config.storage = prepared.storage
    await writePrivate(path.join(stateDirectory, 'config.json'), JSON.stringify(config, null, 2) + '\n')
    console.log('发布快照已准备，运行 install 可启用登录托管')
    return
  }
  if (command === 'run') return runSupervisor({ root, stateDirectory })
  if (command === 'status') {
    console.log(await serviceStatus({ label }))
    try { console.log(JSON.parse(await readFile(path.join(stateDirectory, 'status.json'), 'utf8'))) } catch (error) { if (error.code !== 'ENOENT') throw error }
    return
  }
  if (command === 'uninstall') { await uninstallService({ label }); console.log('登录项已卸载，数据和配置已保留'); return }
  const config = await readConfig(stateDirectory)
  if (command === 'install') {
    if (!config.release) throw Error('请先执行 prepare')
    const result = await installService({ label, nodePath: config.nodePath, scriptPath: fileURLToPath(import.meta.url), args: ['run'], workingDirectory: root })
    console.log('登录托管已启用，日志目录', result.logDirectory)
  } else if (command === 'start') { await startService({ label }); console.log('托管服务已启动') }
  else if (command === 'stop') { await stopService({ label }); console.log('托管服务已停止，登录自动启动已禁用') }
  else if (command === 'restart') { await stopService({ label }); await startService({ label }); console.log('托管服务已重载') }
  else if (command === 'access') {
    console.log(`仅本机配置页面 http://127.0.0.1:${config.setupPort}/setup/${config.setupNonce}`)
    console.log('后台访问码', config.accessCode)
    if (config.publicOrigin) console.log('固定公网入口', config.publicOrigin)
  } else if (command === 'verify') await verify(config)
}

if (process.argv[1] && await realpath(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).catch(error => { console.error(error.message); process.exitCode = 1 })
}
