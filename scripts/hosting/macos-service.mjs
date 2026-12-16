import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { mkdir, readFile, rename, unlink, writeFile } from 'node:fs/promises'
import { homedir } from 'node:os'
import path from 'node:path'
import { randomBytes } from 'node:crypto'
import { setTimeout as delay } from 'node:timers/promises'

const execute = promisify(execFile)
const managedMarker = '<!-- Managed by ShineMusic hosting. -->'

function validateLabel(label) {
  if (typeof label !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._-]{1,159}$/.test(label)) {
    throw new TypeError('Invalid launchd service label')
  }
  return label
}

function xml(value) {
  if (typeof value !== 'string' || /[\u0000-\u0008\u000B\u000C\u000E-\u001F\uD800-\uDFFF]/u.test(value)) {
    throw new TypeError('LaunchAgent values must be valid XML strings')
  }
  return value.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;').replaceAll("'", '&apos;')
}

function absolute(value, name) {
  if (typeof value !== 'string' || !path.isAbsolute(value) || /[\u0000-\u001F]/u.test(value)) {
    throw new TypeError(`${name} must be an absolute path without control characters`)
  }
  return value
}

export function servicePaths(label, home = homedir()) {
  validateLabel(label)
  absolute(home, 'home')
  const logDirectory = path.join(home, 'Library', 'Logs', 'ShineMusic', label)
  return {
    plistPath: path.join(home, 'Library', 'LaunchAgents', `${label}.plist`),
    logDirectory,
    stdoutPath: path.join(logDirectory, 'stdout.log'),
    stderrPath: path.join(logDirectory, 'stderr.log'),
  }
}

export function renderLaunchAgent({ label, nodePath, scriptPath, args = [], workingDirectory, logDirectory }) {
  validateLabel(label)
  for (const [name, value] of Object.entries({ nodePath, scriptPath, workingDirectory, logDirectory })) {
    absolute(value, name)
  }
  if (!Array.isArray(args)) throw new TypeError('args must be an array of strings')
  const argumentsXml = [nodePath, scriptPath, ...args].map(value => `      <string>${xml(value)}</string>`).join('\n')
  return `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
${managedMarker}
<plist version="1.0">
  <dict>
    <key>Label</key><string>${xml(label)}</string>
    <key>ProgramArguments</key>
    <array>
${argumentsXml}
    </array>
    <key>WorkingDirectory</key><string>${xml(workingDirectory)}</string>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><true/>
    <key>ThrottleInterval</key><integer>15</integer>
    <key>ExitTimeOut</key><integer>20</integer>
    <key>ProcessType</key><string>Background</string>
    <key>Umask</key><integer>63</integer>
    <key>StandardOutPath</key><string>${xml(path.join(logDirectory, 'stdout.log'))}</string>
    <key>StandardErrorPath</key><string>${xml(path.join(logDirectory, 'stderr.log'))}</string>
    <key>EnvironmentVariables</key>
    <dict>
      <key>PATH</key><string>/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin</string>
    </dict>
  </dict>
</plist>
`
}

function context(options) {
  if (process.platform !== 'darwin' && !options.runCommand) throw new Error('LaunchAgents require macOS')
  const label = validateLabel(options.label)
  const uid = options.uid ?? process.getuid?.()
  if (!Number.isSafeInteger(uid) || uid < 0) throw new TypeError('Invalid macOS user ID')
  const stopTimeoutMs = options.stopTimeoutMs ?? 25000
  if (!Number.isSafeInteger(stopTimeoutMs) || stopTimeoutMs <= 0) throw new TypeError('Invalid service stop timeout')
  return {
    ...servicePaths(label, options.home),
    domain: `gui/${uid}`,
    target: `gui/${uid}/${label}`,
    run: options.runCommand ?? execute,
    stopTimeoutMs,
  }
}

function absent(error) {
  return error?.code === 113 || /Could not find service|No such process/i.test(error?.stderr ?? '')
}

async function readManaged(plistPath, required = true) {
  try {
    const content = await readFile(plistPath, 'utf8')
    if (!content.includes(managedMarker)) throw new Error('Refusing to modify an unmanaged LaunchAgent')
    return content
  } catch (error) {
    if (!required && error.code === 'ENOENT') return null
    throw error
  }
}

async function bootout(ctx) {
  const deadline = Date.now() + ctx.stopTimeoutMs
  try {
    await ctx.run('/bin/launchctl', ['bootout', ctx.target], { timeout: ctx.stopTimeoutMs })
  } catch (error) {
    if (absent(error)) return
    throw error
  }
  // launchctl may acknowledge bootout before the old service has disappeared.
  // Do not let a following start mistake that exiting service for a running one.
  while (Date.now() < deadline) {
    try {
      await ctx.run('/bin/launchctl', ['print', ctx.target], { timeout: Math.max(1, Math.min(1000, deadline - Date.now())) })
    } catch (error) {
      if (absent(error)) return
      throw error
    }
    await delay(Math.min(100, Math.max(0, deadline - Date.now())))
  }
  throw new Error('等待托管登录服务卸载超时；请检查 launchctl 状态后重试，未启动替代服务')
}

// Installation only happens when explicitly called by the hosting CLI.
export async function installService(options) {
  const ctx = context(options)
  const logDirectory = options.logDirectory ?? ctx.logDirectory
  const content = renderLaunchAgent({ ...options, logDirectory })
  const previous = await readManaged(ctx.plistPath, false)
  if (!previous) {
    try {
      await ctx.run('/bin/launchctl', ['print', ctx.target])
      throw new Error('Refusing to replace a loaded service without a managed LaunchAgent')
    } catch (error) {
      if (!absent(error)) throw error
    }
  }
  await mkdir(path.dirname(ctx.plistPath), { recursive: true, mode: 0o700 })
  await mkdir(logDirectory, { recursive: true, mode: 0o700 })
  const temporaryPath = `${ctx.plistPath}.${randomBytes(6).toString('hex')}.tmp`
  try {
    await writeFile(temporaryPath, content, { mode: 0o600, flag: 'wx' })
    await rename(temporaryPath, ctx.plistPath)
  } finally {
    await unlink(temporaryPath).catch(error => { if (error.code !== 'ENOENT') throw error })
  }
  await bootout(ctx)
  await ctx.run('/bin/launchctl', ['enable', ctx.target])
  await ctx.run('/bin/launchctl', ['bootstrap', ctx.domain, ctx.plistPath])
  return {
    plistPath: ctx.plistPath, logDirectory,
    stdoutPath: path.join(logDirectory, 'stdout.log'), stderrPath: path.join(logDirectory, 'stderr.log'),
  }
}

// Stopping persists across logins until startService is called again.
export async function stopService(options) {
  const ctx = context(options)
  await readManaged(ctx.plistPath)
  await ctx.run('/bin/launchctl', ['disable', ctx.target])
  await bootout(ctx)
}

export async function startService(options) {
  const ctx = context(options)
  await readManaged(ctx.plistPath)
  await ctx.run('/bin/launchctl', ['enable', ctx.target])
  try {
    await ctx.run('/bin/launchctl', ['print', ctx.target])
    return
  } catch (error) {
    if (!absent(error)) throw error
  }
  await ctx.run('/bin/launchctl', ['bootstrap', ctx.domain, ctx.plistPath])
}

export async function serviceStatus(options) {
  const ctx = context(options)
  const installed = Boolean(await readManaged(ctx.plistPath, false))
  let output = ''
  let loaded = false
  try {
    output = (await ctx.run('/bin/launchctl', ['print', ctx.target])).stdout ?? ''
    loaded = true
  } catch (error) {
    if (!absent(error)) throw error
  }
  const disabled = (await ctx.run('/bin/launchctl', ['print-disabled', ctx.domain])).stdout ?? ''
  const escapedLabel = options.label.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  return {
    installed,
    loaded,
    enabled: !new RegExp(`"${escapedLabel}"\\s*=>\\s*(?:true|disabled)\\b`).test(disabled),
    pid: Number(output.match(/^\s*pid = (\d+)\s*$/m)?.[1]) || null,
    state: output.match(/^\s*state = (.+)$/m)?.[1]?.trim() ?? null,
    lastExitCode: output.match(/^\s*last exit code = (-?\d+)\s*$/m)
      ? Number(output.match(/^\s*last exit code = (-?\d+)\s*$/m)[1]) : null,
    plistPath: ctx.plistPath,
    logDirectory: options.logDirectory ?? ctx.logDirectory,
  }
}

export async function uninstallService(options) {
  const ctx = context(options)
  if (!await readManaged(ctx.plistPath, false)) return
  await stopService(options)
  await unlink(ctx.plistPath)
  // Logs and application data are retained for diagnosis and future reinstalls.
}
