import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { mkdtempSync, rmSync, symlinkSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { tmpdir } from 'node:os'
import { fileURLToPath } from 'node:url'
import test from 'node:test'
import { runLocal } from './local.mjs'

const cli = fileURLToPath(new URL('./local.mjs', import.meta.url))

// Run outside the checkout with no SDK on PATH. Even a valid command with extra arguments must stop at parsing.
test('help and invalid input never require dotnet or start a service', () => {
  for (const [args, code] of [[['--help'], 0], [['ap1'], 2], [['api', '--create-admin'], 2], [['doctor', 'api'], 2], [['constructor'], 2]]) {
    const result = spawnSync(process.execPath, [cli, ...args], { cwd: tmpdir(), encoding: 'utf8', env: { PATH: '' } })
    assert.equal(result.status, code, result.stderr)
    assert.match(code ? result.stderr : result.stdout, /node scripts\/local\.mjs/)
  }
})

function invoke(args, env, execute) {
  const calls = []
  const messages = []
  const collect = message => messages.push(message)
  const code = runLocal(args, {
    env, output: { log: collect, error: collect },
    run(file, argv, options) {
      calls.push({ file, argv, ...options })
      return execute(file, argv)
    }
  })
  return { calls, code, text: messages.join('\n') }
}

const versions = {
  '--version': '10.0.100',
  '--list-runtimes': 'Microsoft.NETCore.App 10.0.16 [lib]\nMicrosoft.AspNetCore.App 10.0.16 [lib]'
}

test('default is a read-only version check, with optional yt-dlp and no service launch', () => {
  const result = invoke([], {}, (file, argv) => {
    if (file === 'dotnet') return { status: 0, stdout: versions[argv[0]] }
    if (file === 'ffmpeg' || file === 'ffprobe') return { status: 0, stdout: `${file} version 7.0` }
    return { status: 1, stderr: 'do not echo child output' }
  })
  assert.equal(result.code, 0, result.text)
  assert.ok(result.calls.every(({ argv, timeout }) => timeout > 0 && ['--version', '--list-runtimes', '-version'].includes(argv.at(-1))))
  assert.match(result.text, /ffprobe/)
  assert.match(result.text, /yt-dlp/)
  assert.doesNotMatch(result.text, /do not echo/)
})

test('doctor rejects a missing web runtime and an invalid explicit tool without falling back', () => {
  const env = { Ffmpeg__ProbeExecutablePath: 'missing tools/ffprobe' }
  const result = invoke(['doctor'], env, (file, argv) => {
    if (file === 'dotnet') return { status: 0, stdout: argv[0] === '--version' ? '10.0.100' : 'Microsoft.NETCore.App 10.0.16 [lib]' }
    if (file === 'ffmpeg') return { status: 0, stdout: 'ffmpeg version 7.0' }
    return { status: null, error: { code: 'ENOENT' } }
  })
  assert.equal(result.code, 1)
  assert.match(result.text, /缺少.*ASP\.NET Core/)
  assert.match(result.text, /Ffmpeg__ProbeExecutablePath/)
  const probes = result.calls.filter(call => call.file.includes('ffprobe'))
  assert.equal(probes.length, 1)
  assert.equal(probes[0].file, fileURLToPath(new URL('../ShineMusicApi/ShineMusic.Api/missing tools/ffprobe', import.meta.url)))
})

test('split startup requires an explicit shared signing key before launching either host', () => {
  for (const command of ['api-web', 'worker']) {
    for (const key of [undefined, 'x'.repeat(31), ' '.repeat(32)]) {
      const result = invoke([command], { Auth__SigningKey: key }, assert.fail)
      assert.equal(result.code, 2)
      assert.match(result.text, /32.*Auth__SigningKey/)
      assert.doesNotMatch(result.text, /x{31}/)
    }
  }
})

test('api-web and worker run from the checkout in Development and share the supplied key', () => {
  const env = { Auth__SigningKey: '测试'.repeat(6), Worker__Mode: 'all', DOTNET_ENVIRONMENT: 'Production' }
  for (const command of ['api-web', 'worker']) {
    const { calls, code, text } = invoke([command], env, () => ({ status: 17 }))
    assert.equal(code, 17)
    assert.equal(calls.length, 1)
    const child = calls[0]
    assert.equal(child.file, 'dotnet')
    assert.equal(child.cwd, fileURLToPath(new URL('../', import.meta.url)))
    assert.equal(child.env.DOTNET_ENVIRONMENT, 'Development')
    assert.equal(child.env.ASPNETCORE_ENVIRONMENT, 'Development')
    assert.equal(child.env.Auth__SigningKey, env.Auth__SigningKey)
    assert.ok(child.argv.includes('--no-launch-profile'))
    assert.ok(![text, ...child.argv].join(' ').includes(env.Auth__SigningKey))
    if (command === 'api-web') {
      assert.ok(child.argv.includes('ShineMusicApi/ShineMusic.Api/ShineMusic.Api.csproj'))
      assert.ok(child.argv.includes('http://127.0.0.1:5180'))
      assert.equal(child.env.Worker__Mode, 'web')
    } else {
      assert.ok(child.argv.includes('ShineMusicApi/ShineMusic.Worker/ShineMusic.Worker.csproj'))
      assert.equal(child.env.Worker__Mode, 'media')
    }
  }
  assert.equal(env.Worker__Mode, 'all')
  assert.equal(env.DOTNET_ENVIRONMENT, 'Production')
})

test('api runs all workers on loopback and uses the launch profile only when no key is supplied', () => {
  for (const key of [undefined, 'y'.repeat(32)]) {
    const result = invoke(['api'], { Worker__Mode: 'web', Auth__SigningKey: key }, () => ({ status: 0 }))
    assert.equal(result.code, 0)
    assert.equal(result.calls.length, 1)
    const [child] = result.calls
    assert.equal(child.file, 'dotnet')
    assert.equal(child.env.Worker__Mode, 'all')
    assert.ok(child.argv.includes('ShineMusicApi/ShineMusic.Api/ShineMusic.Api.csproj'))
    assert.ok(child.argv.includes('http://127.0.0.1:5180'))
    assert.equal(child.argv.includes('--no-launch-profile'), Boolean(key))
  }
})

test('standalone commands each select a single service, without a shell or implicit install', () => {
  for (const [command, entry] of [
    ['archive', 'services/archive-lossless/ArchiveLossless.csproj'],
    ['jamendo', 'services/jamendo-lossless/JamendoLossless.csproj'],
    ['unm', 'services/unm-playback/server.mjs']
  ]) {
    const { calls, code } = invoke([command], {}, () => ({ status: 7 }))
    assert.equal(code, 7)
    assert.equal(calls.length, 1)
    assert.equal(calls[0].file, command === 'unm' ? process.execPath : 'dotnet')
    assert.ok(calls[0].argv.includes(entry))
    assert.ok(!calls[0].shell)
  }
})

test('startup errors and interrupted commands cannot be reported as success', () => {
  const failed = invoke(['api'], {}, () => ({ status: null, error: new Error('private') }))
  assert.equal(failed.code, 1)
  assert.match(failed.text, /PATH/)
  assert.doesNotMatch(failed.text, /private/)
  assert.equal(invoke(['api'], {}, () => ({ status: null, signal: 'SIGINT' })).code, 130)
})

test('calling the CLI through a linked directory still runs the selected command', t => {
  const dir = mkdtempSync(join(tmpdir(), 'shine local '))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const link = join(dir, 'scripts')
  symlinkSync(dirname(cli), link, 'junction')
  const result = spawnSync(process.execPath, [join(link, 'local.mjs'), '--help'], { encoding: 'utf8' })
  assert.equal(result.status, 0, result.stderr)
  assert.match(result.stdout, /node scripts\/local\.mjs/)
})

test('case variants cannot override the web-only group in the child process', () => {
  const env = { WORKER__MODE: 'all', dotnet_environment: 'Production', Auth__SigningKey: 'x'.repeat(32) }
  const { calls, code } = invoke(['api-web'], env, () => ({ status: 0 }))
  assert.equal(code, 0)
  const child = calls[0].env
  assert.equal(child.WORKER__MODE, undefined)
  assert.equal(child.Worker__Mode, 'web')
  assert.equal(child.dotnet_environment, undefined)
  assert.equal(child.DOTNET_ENVIRONMENT, 'Development')
})

test('a non-executable PATH entry allows a native repository tool as fallback', () => {
  const result = invoke(['doctor'], {}, (file, argv) => {
    if (file === 'dotnet') return { status: 0, stdout: versions[argv[0]] }
    if (file === 'ffmpeg') return { status: null, error: { code: 'EACCES' } }
    if (file === 'ffprobe') return { status: 0, stdout: 'ffprobe version 7' }
    if (file === 'yt-dlp') return { status: 1 }
    const nativeName = process.platform === 'win32' ? 'ffmpeg.exe' : 'ffmpeg'
    assert.equal(file, fileURLToPath(new URL(`../ShineMusicApi/tools/ffmpeg/bin/${nativeName}`, import.meta.url)))
    return { status: 0, stdout: 'ffmpeg version 7' }
  })
  assert.equal(result.code, 0, result.text)
})
