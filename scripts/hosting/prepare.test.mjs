import assert from 'node:assert/strict'
import { test } from 'node:test'
import { mkdtemp, mkdir, readFile, readdir, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { prepareRelease } from './prepare.mjs'

async function fixture(t, development = `{
  // A URL and comment syntax inside strings must remain intact.
  "Url": "https://example.invalid/a//b/*literal*/",
  "Escaped": "a \\\"quote\\\" // text",
  "Storage": {
    "LibraryRoot": "../../existing/library",
    /* multi-line
       comment */ "QuarantineRoot": "../../existing/quarantine",
  },
}`) {
  const root = await mkdtemp(path.join(tmpdir(), 'shinemusic-prepare-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const stateDirectory = path.join(root, '.hosting')
  const api = path.join(root, 'ShineMusicApi', 'ShineMusic.Api')
  const web = path.join(root, 'ShineMusicWeb')
  await Promise.all([
    mkdir(api, { recursive: true }),
    mkdir(path.join(web, 'node_modules', '.bin'), { recursive: true }),
    mkdir(path.join(web, 'dist'), { recursive: true }),
    mkdir(path.join(root, 'config'), { recursive: true }),
    mkdir(path.join(stateDirectory, 'releases', 'old-version'), { recursive: true }),
  ])
  await Promise.all([
    writeFile(path.join(api, 'appsettings.json'), JSON.stringify({ Storage: { LibraryRoot: '../../fallback/library', QuarantineRoot: '../../fallback/quarantine' } })),
    writeFile(path.join(api, 'appsettings.Development.json'), development),
    writeFile(path.join(root, 'config', 'hosts.json'), JSON.stringify({ local: { apiPort: 5180 }, server: { origin: 'http://127.0.0.1:5180', label: 'keep' } })),
    writeFile(path.join(web, 'dist', 'index.html'), 'existing development build'),
    writeFile(path.join(web, 'node_modules', '.bin', 'vue-tsc'), 'fake compiler'),
    writeFile(path.join(web, 'node_modules', '.bin', 'vite'), 'fake bundler'),
    writeFile(path.join(root, 'dotnet'), 'fake dotnet'),
    writeFile(path.join(stateDirectory, 'releases', 'old-version', 'existing.txt'), 'keep old version'),
  ])
  const config = { nodePath: process.execPath, dotnetPath: path.join(root, 'dotnet'), publicOrigin: 'https://fixed.ngrok-free.app' }
  const calls = []
  const runCommand = async (executable, args, options) => {
    calls.push({ executable, args, options })
    if (args.includes('--outDir')) {
      const directory = args[args.indexOf('--outDir') + 1]
      await mkdir(directory, { recursive: true })
      await writeFile(path.join(directory, 'index.html'), '<div id="app"></div>')
    }
    if (args[0] === 'publish') {
      const directory = args[args.indexOf('-o') + 1]
      await mkdir(directory, { recursive: true })
      await writeFile(path.join(directory, 'ShineMusic.Api.dll'), 'compiled snapshot')
    }
  }
  return { root, api, web, stateDirectory, config, calls, runCommand, log: () => {} }
}

test('prepares independent same-origin frontend and exact API project while preserving old builds', async t => {
  const setup = await fixture(t)
  const result = await prepareRelease(setup)
  assert.equal(path.dirname(result.release), path.join(setup.stateDirectory, 'releases'))
  assert.deepEqual(result.storage, {
    libraryRoot: path.resolve(setup.api, '../../existing/library'),
    quarantineRoot: path.resolve(setup.api, '../../existing/quarantine'),
  })
  assert.equal(setup.calls.length, 3)
  assert.deepEqual(setup.calls[0].args, [path.join(setup.web, 'node_modules/.bin/vue-tsc'), '--noEmit'])
  assert.deepEqual(setup.calls[1].args, [
    path.join(setup.web, 'node_modules/.bin/vite'), 'build', '--outDir', path.join(result.release, 'ShineMusicWeb/dist'), '--emptyOutDir',
  ])
  assert.equal(setup.calls[0].options.env.SM_WEB_API_BASE, '')
  assert.equal(setup.calls[1].options.env.SM_WEB_API_BASE, '')
  assert.deepEqual(setup.calls[2].args, [
    'publish', path.join(setup.api, 'ShineMusic.Api.csproj'), '-c', 'Release', '--no-restore', '-o',
    path.join(result.release, 'ShineMusicApi/ShineMusic.Api'),
  ])
  const hosts = JSON.parse(await readFile(path.join(result.release, 'config/hosts.json'), 'utf8'))
  assert.deepEqual(hosts, { local: { apiPort: 5180 }, server: { origin: setup.config.publicOrigin, label: 'keep' } })
  assert.equal(await readFile(path.join(setup.web, 'dist/index.html'), 'utf8'), 'existing development build')
  assert.equal(await readFile(path.join(setup.stateDirectory, 'releases/old-version/existing.txt'), 'utf8'), 'keep old version')
  const originalHosts = JSON.parse(await readFile(path.join(setup.root, 'config/hosts.json'), 'utf8'))
  assert.equal(originalHosts.server.origin, 'http://127.0.0.1:5180')
})

test('resolves absolute storage paths and case-insensitive fallback settings without eval', async t => {
  const setup = await fixture(t, '{ "storage": { "libraryroot": "/custom/existing-library" } }')
  setup.config.publicOrigin = null
  const result = await prepareRelease(setup)
  assert.deepEqual(result.storage, {
    libraryRoot: '/custom/existing-library', quarantineRoot: path.resolve(setup.api, '../../fallback/quarantine'),
  })
  const hosts = JSON.parse(await readFile(path.join(result.release, 'config/hosts.json'), 'utf8'))
  assert.equal(hosts.server.origin, 'http://127.0.0.1:5180')
})

test('stops on build failure and exposes only the step and exit code', async t => {
  const setup = await fixture(t)
  const failure = new Error('secret connection value from arbitrary build error')
  failure.exitCode = 7
  setup.runCommand = async () => { throw failure }
  await assert.rejects(prepareRelease(setup), error => {
    assert.equal(error.message, '准备发布失败（Web 类型检查，退出码 7）')
    assert.equal(error.message.includes('secret'), false)
    return true
  })
  assert.equal(await readFile(path.join(setup.stateDirectory, 'releases/old-version/existing.txt'), 'utf8'), 'keep old version')
})

test('rejects malformed JSONC and invalid public origins before starting build commands', async t => {
  const setup = await fixture(t, '{ /* unterminated secret')
  await assert.rejects(prepareRelease(setup), /读取曲库和站点配置/)
  assert.equal(setup.calls.length, 0)
  await writeFile(path.join(setup.api, 'appsettings.Development.json'), '{}')
  setup.config.publicOrigin = 'https://user:password@example.invalid/path'
  await assert.rejects(prepareRelease(setup), error => !error.message.includes('password') && error.message.includes('读取曲库'))
  assert.equal(setup.calls.length, 0)
  assert.deepEqual(await readdir(path.join(setup.stateDirectory, 'releases')), ['old-version'])
})

test('does not mark a release ready when a build command leaves required outputs missing', async t => {
  const setup = await fixture(t)
  setup.runCommand = async () => {}
  await assert.rejects(prepareRelease(setup), /验证发布产物/)
})
