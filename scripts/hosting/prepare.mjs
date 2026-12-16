import { spawn } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { access, mkdir, readFile, stat, writeFile } from 'node:fs/promises'
import path from 'node:path'

// JSONC comments are removed only outside strings. Never execute configuration text.
function parseJsonc(contents) {
  const source = contents.replace(/^\uFEFF/, '')
  let clean = ''
  let quoted = false
  let escaped = false
  for (let index = 0; index < source.length; index++) {
    const character = source[index]
    if (quoted) {
      clean += character
      if (escaped) escaped = false
      else if (character === '\\') escaped = true
      else if (character === '"') quoted = false
      continue
    }
    if (character === '"') {
      quoted = true
      clean += character
    } else if (character === '/' && source[index + 1] === '/') {
      clean += '  '
      index += 2
      while (index < source.length && !/[\r\n]/.test(source[index])) {
        clean += ' '
        index++
      }
      if (index < source.length) clean += source[index]
    } else if (character === '/' && source[index + 1] === '*') {
      clean += '  '
      index += 2
      while (index < source.length && !(source[index] === '*' && source[index + 1] === '/')) {
        clean += /[\r\n]/.test(source[index]) ? source[index] : ' '
        index++
      }
      if (index >= source.length) throw new SyntaxError('Unterminated JSONC comment')
      clean += '  '
      index++
    } else {
      clean += character
    }
  }
  // ASP.NET configuration also accepts trailing commas. Remove those outside strings.
  let json = ''
  quoted = false
  escaped = false
  for (let index = 0; index < clean.length; index++) {
    const character = clean[index]
    if (quoted) {
      json += character
      if (escaped) escaped = false
      else if (character === '\\') escaped = true
      else if (character === '"') quoted = false
    } else if (character === '"') {
      quoted = true
      json += character
    } else if (character !== ',' || !/^\s*[}\]]/.test(clean.slice(index + 1))) {
      json += character
    }
  }
  return JSON.parse(json)
}

const setting = (object, key) => Object.entries(object ?? {}).find(([name]) => name.toLowerCase() === key.toLowerCase())?.[1]

async function storagePaths(apiDirectory) {
  const defaults = parseJsonc(await readFile(path.join(apiDirectory, 'appsettings.json'), 'utf8'))
  let development = {}
  try {
    development = parseJsonc(await readFile(path.join(apiDirectory, 'appsettings.Development.json'), 'utf8'))
  } catch (error) {
    if (error.code !== 'ENOENT') throw error
  }
  const baseStorage = setting(defaults, 'Storage')
  const devStorage = setting(development, 'Storage')
  const resolve = key => {
    const value = setting(devStorage, key) ?? setting(baseStorage, key)
    if (typeof value !== 'string' || !value.trim() || /[\u0000-\u001F]/.test(value)) throw new Error('Invalid storage configuration')
    return path.resolve(apiDirectory, value)
  }
  return { libraryRoot: resolve('LibraryRoot'), quarantineRoot: resolve('QuarantineRoot') }
}

function runProcess(executable, args, options) {
  return new Promise((resolve, reject) => {
    const child = spawn(executable, args, { ...options, stdio: 'inherit', shell: false })
    child.once('error', () => reject(Object.assign(new Error('Build process could not start'), { exitCode: 'start' })))
    child.once('close', (code, signal) => {
      if (code === 0) resolve()
      else reject(Object.assign(new Error('Build process failed'), { exitCode: code ?? signal ?? 'unknown' }))
    })
  })
}

/** Build a separate immutable release. The caller activates it only after this returns. */
export async function prepareRelease({ root, stateDirectory, config, runCommand = runProcess, log = console.log }) {
  let step = '检查构建配置'
  try {
    for (const value of [root, stateDirectory, config?.nodePath, config?.dotnetPath]) {
      if (typeof value !== 'string' || !path.isAbsolute(value) || /[\u0000-\u001F]/.test(value)) throw new Error('Invalid build path')
    }
    const apiSource = path.join(root, 'ShineMusicApi', 'ShineMusic.Api')
    const webSource = path.join(root, 'ShineMusicWeb')
    const vueTsc = path.join(webSource, 'node_modules', '.bin', 'vue-tsc')
    const vite = path.join(webSource, 'node_modules', '.bin', 'vite')
    for (const executable of [config.nodePath, config.dotnetPath, vueTsc, vite]) await access(executable)

    step = '读取曲库和站点配置'
    const storage = await storagePaths(apiSource)
    const hosts = parseJsonc(await readFile(path.join(root, 'config', 'hosts.json'), 'utf8'))
    if (config.publicOrigin) {
      const origin = new URL(config.publicOrigin)
      if (origin.protocol !== 'https:' || origin.username || origin.password || origin.pathname !== '/' || origin.search || origin.hash) {
        throw new Error('Invalid public origin')
      }
      hosts.server = { ...hosts.server, origin: origin.origin }
    }

    const releases = path.join(stateDirectory, 'releases')
    const release = path.join(releases, `${new Date().toISOString().replace(/[:.]/g, '-')}-${randomBytes(3).toString('hex')}`)
    const apiOutput = path.join(release, 'ShineMusicApi', 'ShineMusic.Api')
    const webOutput = path.join(release, 'ShineMusicWeb', 'dist')
    step = '创建发布目录'
    await mkdir(releases, { recursive: true, mode: 0o700 })
    await mkdir(release, { mode: 0o700 })
    await mkdir(path.join(release, 'config'), { recursive: true, mode: 0o700 })
    await writeFile(path.join(release, 'config', 'hosts.json'), JSON.stringify(hosts, null, 2) + '\n', { mode: 0o600 })

    step = 'Web 类型检查'
    log(`[ShineMusic] ${step}`)
    await runCommand(config.nodePath, [vueTsc, '--noEmit'], { cwd: webSource, env: { ...process.env, SM_WEB_API_BASE: '' } })
    step = 'Web 生产构建'
    log(`[ShineMusic] ${step}`)
    await runCommand(config.nodePath, [vite, 'build', '--outDir', webOutput, '--emptyOutDir'], {
      cwd: webSource, env: { ...process.env, SM_WEB_API_BASE: '' },
    })
    step = 'API Release 发布'
    log(`[ShineMusic] ${step}`)
    await runCommand(config.dotnetPath, [
      'publish', path.join(apiSource, 'ShineMusic.Api.csproj'), '-c', 'Release', '--no-restore', '-o', apiOutput,
    ], { cwd: root, env: { ...process.env } })

    step = '验证发布产物'
    for (const file of [path.join(webOutput, 'index.html'), path.join(apiOutput, 'ShineMusic.Api.dll')]) {
      const info = await stat(file)
      if (!info.isFile() || info.size === 0) throw new Error('Missing build output')
    }
    log('[ShineMusic] 独立发布版本准备完成')
    return { release, storage }
  } catch (error) {
    // Avoid including configuration contents, environment, or raw subprocess errors.
    const reportedExit = error?.exitCode ?? error?.code
    const exit = Number.isInteger(reportedExit) || (typeof reportedExit === 'string' && /^[A-Z0-9_-]{1,20}$/i.test(reportedExit))
      ? reportedExit : '无'
    throw new Error(`准备发布失败（${step}，退出码 ${exit}）`)
  }
}
