import { spawn, execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { openSync, closeSync } from 'node:fs'
import { readFile, mkdir, unlink, rename, stat } from 'node:fs/promises'
import path from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { readConfig, runtimeEnvironment, infrastructureEnvironment, writePrivate } from './config.mjs'
import { createGateway } from './gateway.mjs'
import { createSetupServer } from './setup.mjs'

const execute = promisify(execFile)
const containerName = 'shinemusic-public'
const containerLabel = 'com.shinemusic.hosting=fixed-web'
const defaultImage = 'ngrok/ngrok@sha256:12a5c331cf3698cafcabe7ea799ddf12b03bbaca167799f69f4c3ad5d3b600d3'

async function isReady(url, html = false) {
  try {
    const response = await fetch(url, { signal: AbortSignal.timeout(3000) })
    if (!response.ok) { await response.body?.cancel(); return false }
    if (html) return (await response.text()).includes('id="app"')
    await response.body?.cancel()
    return true
  } catch { return false }
}

function alive(child) { return child && child.exitCode === null && child.signalCode === null }

async function terminate(child) {
  if (!alive(child)) return
  child.kill('SIGTERM')
  for (let attempt = 0; attempt < 30 && alive(child); attempt++) await delay(300)
  if (alive(child)) child.kill('SIGKILL')
}

async function launch(file, args, cwd, env, logFile) {
  try {
    if ((await stat(logFile)).size > 10 * 1024 * 1024) await rename(logFile, logFile + '.previous')
  } catch (error) { if (error.code !== 'ENOENT') throw error }
  const fd = openSync(logFile, 'a', 0o600)
  const child = spawn(file, args, { cwd, env, stdio: ['ignore', fd, fd] })
  child.on('error', () => {})
  closeSync(fd)
  await new Promise((resolve, reject) => { child.once('spawn', resolve); child.once('error', reject) })
  return child
}

async function cleanContainer(dockerPath, signal) {
  try {
    const result = await execute(dockerPath, ['inspect', '--format', '{{index .Config.Labels "com.shinemusic.hosting"}}', containerName], { timeout: 5000, signal })
    if (result.stdout.trim() !== 'fixed-web') throw Error('同名容器不属于本服务')
    await execute(dockerPath, ['rm', '-f', containerName], { timeout: 5000, signal })
  } catch (error) {
    if (error.message === '同名容器不属于本服务') throw error
    if (!/No such (object|container)/i.test(error.stderr ?? '')) throw error
  }
}

export async function runSupervisor({ root, stateDirectory }) {
  await mkdir(path.join(stateDirectory, 'logs'), { recursive: true, mode: 0o700 })
  const lockPath = path.join(stateDirectory, 'supervisor.lock')
  try {
    const previous = Number(await readFile(lockPath, 'utf8'))
    try { process.kill(previous, 0); throw Error('托管服务已经运行') } catch (error) { if (error.code !== 'ESRCH') throw error }
    await unlink(lockPath)
  } catch (error) { if (error.code !== 'ENOENT') throw error }
  const lock = await import('node:fs/promises').then(fs => fs.open(lockPath, 'wx', 0o600))
  await lock.writeFile(String(process.pid))
  await lock.close()
  const controller = new AbortController()
  const stop = () => controller.abort()
  process.once('SIGINT', stop)
  process.once('SIGTERM', stop)
  let api, tunnel, caffeinate, gateway, setupServer, openedDockerAt = 0, dependenciesStarted = false
  let previousState = '', apiSignature = '', dockerPath
  let gatewaySignature = '', lastApiStart = 0, failedChecks = 0, lastTunnelStart = 0
  const report = async status => {
    const message = JSON.stringify(status)
    if (message !== previousState) { console.log(new Date().toISOString(), status.message); previousState = message }
    await writePrivate(path.join(stateDirectory, 'status.json'), JSON.stringify({ ...status, pid: process.pid, checkedAt: new Date().toISOString() }, null, 2))
  }
  try {
    const initialConfig = await readConfig(stateDirectory)
    setupServer = createSetupServer({ stateDirectory, nonce: initialConfig.setupNonce })
    await new Promise((resolve, reject) => { setupServer.once('error', reject); setupServer.listen(initialConfig.setupPort, '127.0.0.1', resolve) })
    while (!controller.signal.aborted) {
      try {
        const config = await readConfig(stateDirectory)
        dockerPath = config.dockerPath
        if (!config.release) throw Error('请先执行 prepare 构建服务快照')
        if (config.keepAwake && !alive(caffeinate)) {
          caffeinate = spawn('/usr/bin/caffeinate', ['-s', '-w', String(process.pid)], { stdio: 'ignore' })
          caffeinate.on('error', () => {})
        } else if (!config.keepAwake && alive(caffeinate)) await terminate(caffeinate)
        try { await execute(dockerPath, ['info', '--format', '{{.ServerVersion}}'], { timeout: 10000, signal: controller.signal }) } catch {
          if (controller.signal.aborted) break
          dependenciesStarted = false
          if (Date.now() - openedDockerAt > 120000) {
            openedDockerAt = Date.now()
            await execute('/usr/bin/open', ['-g', '-a', 'Docker'], { timeout: 15000, signal: controller.signal })
          }
          await report({ apiReady: false, tunnelConfigured: Boolean(config.publicOrigin), message: '等待 Docker Desktop 启动' })
          await delay(5000, undefined, { signal: controller.signal })
          continue
        }
        if (!dependenciesStarted) {
          await execute(dockerPath, ['compose', 'up', '-d', '--no-build', '--pull', 'never', 'postgres', 'redis', 'rabbitmq', 'netease-enhanced'], { cwd: root, timeout: 45000, signal: controller.signal })
          dependenciesStarted = true
        }
        const env = runtimeEnvironment(config, root, infrastructureEnvironment(await readFile(path.join(root, '.env'), 'utf8')))
        const signature = JSON.stringify([config.release, config.publicOrigin, env])
        if (alive(api) && apiSignature !== signature) { await terminate(api); lastApiStart = 0 }
        if (!alive(api) && Date.now() - lastApiStart > 15000) {
          lastApiStart = Date.now()
          api = await launch(config.dotnetPath, [path.join(config.release, 'ShineMusicApi/ShineMusic.Api/ShineMusic.Api.dll')],
            path.join(config.release, 'ShineMusicApi/ShineMusic.Api'), env, path.join(stateDirectory, 'logs/api.log'))
          apiSignature = signature
          failedChecks = 0
        }
        const currentGateway = JSON.stringify([config.apiPort, config.gatewayPort, config.publicOrigin, config.accessCode, config.sessionSecret])
        if (gateway && currentGateway !== gatewaySignature) {
          await new Promise(resolve => { gateway.close(resolve); gateway.closeAllConnections() })
          gateway = null
          await terminate(tunnel)
        }
        if (!gateway) {
          gateway = createGateway({ origin: `http://127.0.0.1:${config.apiPort}`, accessCode: config.accessCode, sessionSecret: config.sessionSecret, publicOrigin: config.publicOrigin || undefined })
          await new Promise((resolve, reject) => { gateway.once('error', reject); gateway.listen(config.gatewayPort, '127.0.0.1', resolve) })
          gatewaySignature = currentGateway
        }
        const apiReady = alive(api) && await isReady(`http://127.0.0.1:${config.apiPort}/health`) && await isReady(`http://127.0.0.1:${config.apiPort}/`, true)
        if (apiReady) failedChecks = 0
        else if (alive(api) && ++failedChecks >= 12) { await terminate(api); failedChecks = 0 }
        if (apiReady && config.publicOrigin && !alive(tunnel) && Date.now() - lastTunnelStart > 30000) {
          lastTunnelStart = Date.now()
          await cleanContainer(dockerPath, controller.signal)
          tunnel = await launch(dockerPath, ['run', '--rm', '--name', containerName, '--label', containerLabel,
            '--user', `${process.getuid()}:${process.getgid()}`, '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges:true',
            '--mount', `type=bind,source=${path.join(stateDirectory, 'ngrok.yml')},target=/etc/ngrok.yml,readonly`,
            config.tunnelImage || defaultImage, 'http', `http://host.docker.internal:${config.gatewayPort}`, '--url', config.publicOrigin,
            '--config', '/etc/ngrok.yml', '--inspect=false', '--log', 'stdout', '--log-format', 'json', '--log-level', 'warn'],
          root, process.env, path.join(stateDirectory, 'logs/tunnel.log'))
        }
        const status = { apiReady, tunnelConfigured: Boolean(config.publicOrigin), tunnelRunning: alive(tunnel), publicOrigin: config.publicOrigin,
          message: !apiReady ? '等待后台完成启动，失败时自动重试' : config.publicOrigin ? '后台已就绪，固定网址连接进程已启动，公网状态需另行验证' : '后台已就绪，等待配置免费账号的固定域名和连接令牌' }
        await report(status)
      } catch (error) {
        if (controller.signal.aborted) break
        // Never print child-process errors, which can include .env-derived connection strings.
        await report({ apiReady: false, message: '托管依赖暂不可用，将自动重试。详情见私有日志目录。' })
      }
      await delay(5000, undefined, { signal: controller.signal }).catch(() => {})
    }
  } finally {
    process.removeListener('SIGINT', stop)
    process.removeListener('SIGTERM', stop)
    if (gateway) { gateway.close(); gateway.closeAllConnections() }
    if (setupServer) { setupServer.close(); setupServer.closeAllConnections() }
    // Complete within launchd's 20 second exit window, even when Docker is unresponsive.
    await Promise.allSettled([
      dockerPath ? cleanContainer(dockerPath) : undefined,
      terminate(api), terminate(tunnel), terminate(caffeinate),
    ])
    await unlink(lockPath).catch(() => {})
    await writePrivate(path.join(stateDirectory, 'status.json'), JSON.stringify({ apiReady: false, message: '托管服务已停止', checkedAt: new Date().toISOString() }))
  }
}
