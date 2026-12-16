// Apple 芯片上的终端和 HBuilderX 可能分别使用 arm64 与 x64 Node。
// Vite 在读取项目配置前就会加载 Rollup，必须在安装依赖时准备好两种架构。
import { execFileSync } from 'node:child_process'
import fs from 'node:fs'
import { createRequire } from 'node:module'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const modules = path.join(root, 'node_modules')

function installPackages(temp, arch, dependencies) {
  const options = { cwd: temp, stdio: 'pipe', timeout: 30_000 }
  const manifest = path.join(temp, 'package.json')
  if (process.env.npm_config_user_agent?.startsWith('npm/')) {
    // npm 10 仅在处理可选依赖时按 --cpu 选择架构。
    fs.writeFileSync(manifest, JSON.stringify({ private: true, optionalDependencies: dependencies }))
    execFileSync('npm', ['install', `--cpu=${arch}`, '--prefer-offline', '--ignore-scripts',
      '--fetch-retries=0', '--no-package-lock', '--no-audit', '--no-fund'], options)
    return
  }

  // Yarn 1 不会自动向子进程转发命令行指定的缓存目录和离线选项。
  const args = JSON.parse(process.env.npm_config_argv || '{}').original ?? []
  const index = args.findIndex(arg => arg === '--cache-folder' || arg.startsWith('--cache-folder='))
  const cache = index < 0 ? undefined : args[index] === '--cache-folder'
    ? args[index + 1] : args[index].slice('--cache-folder='.length)
  fs.writeFileSync(manifest, JSON.stringify({ private: true, dependencies }))
  fs.copyFileSync(path.join(root, 'yarn.lock'), path.join(temp, 'yarn.lock'))
  execFileSync('yarn', [
    'install', '--frozen-lockfile', '--ignore-scripts', '--ignore-platform', '--non-interactive',
    args.includes('--offline') ? '--offline' : '--prefer-offline',
    ...(cache ? ['--cache-folder', path.resolve(cache)] : []),
  ], options)
}

function prepare() {
  if (process.platform !== 'darwin') return
  if (process.arch !== 'arm64' && !os.cpus()[0]?.model.startsWith('Apple')) return
  const vite = path.join(modules, 'vite/package.json')
  if (!fs.existsSync(vite)) return // 安装时省略了开发依赖

  const fromVite = createRequire(vite)
  const arch = process.arch === 'arm64' ? 'x64' : 'arm64'
  const dependencies = {}
  for (const [tool, name, binary] of [
    ['rollup', `@rollup/rollup-darwin-${arch}`, `rollup.darwin-${arch}.node`],
    ['esbuild', `@esbuild/darwin-${arch}`, 'bin/esbuild'],
  ]) {
    const version = fromVite(`${tool}/package.json`).optionalDependencies?.[name]
    if (!version) continue
    const dir = path.join(modules, name)
    const manifest = path.join(dir, 'package.json')
    if (fs.existsSync(path.join(dir, binary)) && fs.existsSync(manifest)
      && JSON.parse(fs.readFileSync(manifest, 'utf8')).version === version) continue
    dependencies[name] = version
  }
  if (!Object.keys(dependencies).length) return

  // 只在临时项目里允许安装另一架构的包，保留主项目的平台检查和原有依赖。
  const temp = fs.mkdtempSync(path.join(modules, '.hbuilderx-'))
  try {
    installPackages(temp, arch, dependencies)
    for (const name of Object.keys(dependencies)) {
      fs.cpSync(path.join(temp, 'node_modules', name), path.join(modules, name), { recursive: true })
    }
    console.log('HBuilderX 已准备', Object.keys(dependencies).join(', '))
  } catch (error) {
    // 另一架构不可用时仍允许本机 Node 正常开发。
    console.warn(`HBuilderX 未能补齐 ${arch} 编译依赖（${error.code ?? '安装失败'}）。请在 ShineMusicApp 目录重试 yarn install --frozen-lockfile。`)
  } finally {
    fs.rmSync(temp, { recursive: true, force: true })
  }
}

prepare()
