import assert from 'node:assert/strict'
import { test } from 'node:test'
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import {
  installService, renderLaunchAgent, servicePaths, serviceStatus,
  startService, stopService, uninstallService,
} from './macos-service.mjs'

const label = 'com.shinemusic.hosting-test'
const renderOptions = {
  label, nodePath: '/usr/local/bin/node', scriptPath: '/Users/test/Music & <Archive>/host.mjs',
  args: ['run', 'quoted "argument"', "other's argument", 'Chinese 音乐 🎵'],
  workingDirectory: '/Users/test/Music & <Archive>', logDirectory: '/Users/test/logs',
}

function simulator() {
  const state = { loaded: false, disabled: false, commands: [] }
  const missing = () => Object.assign(new Error('missing'), { code: 113, stderr: 'Could not find service' })
  const runCommand = async (file, args) => {
    assert.equal(file, '/bin/launchctl')
    state.commands.push(args)
    if (args[0] === 'print') {
      if (!state.loaded) throw missing()
      return { stdout: '\tstate = running\n\tpid = 1423\n\tlast exit code = 0\n' }
    }
    if (args[0] === 'print-disabled') return { stdout: `"${label}" => ${state.disabled}` }
    if (args[0] === 'bootout') {
      if (!state.loaded) throw missing()
      state.loaded = false
    }
    if (args[0] === 'enable') state.disabled = false
    if (args[0] === 'disable') state.disabled = true
    if (args[0] === 'bootstrap') {
      assert.equal(state.disabled, false)
      assert.equal(state.loaded, false)
      state.loaded = true
    }
    return { stdout: '' }
  }
  return { state, runCommand }
}

async function fixture(t) {
  const home = await mkdtemp(path.join(tmpdir(), 'shinemusic-launchd-'))
  t.after(() => rm(home, { recursive: true, force: true }))
  const fake = simulator()
  return { ...fake, options: {
    ...renderOptions, home, logDirectory: path.join(home, 'logs'), uid: 501, runCommand: fake.runCommand,
  } }
}

test('rejects unsafe paths, labels, and invalid XML values before launchd operations', () => {
  for (const bad of ['../outside', '/absolute', 'label\nline', 'a/b']) {
    assert.throws(() => servicePaths(bad, '/Users/test'), /label/)
  }
  assert.throws(() => servicePaths(label, 'relative'), /absolute/)
  assert.throws(() => renderLaunchAgent({ ...renderOptions, scriptPath: 'relative.mjs' }), /absolute/)
  assert.throws(() => renderLaunchAgent({ ...renderOptions, args: ['bad\u0000arg'] }), /XML/)
})

test('macOS parser preserves complex argument values and restart settings', { skip: process.platform !== 'darwin' }, async t => {
  const { options } = await fixture(t)
  const temporaryPlist = path.join(options.home, 'parse.plist')
  await writeFile(temporaryPlist, renderLaunchAgent(renderOptions))
  const { stdout } = await promisify(execFile)('/usr/bin/plutil', ['-convert', 'json', '-o', '-', '--', temporaryPlist])
  const parsed = JSON.parse(stdout)
  assert.deepEqual(parsed.ProgramArguments, [renderOptions.nodePath, renderOptions.scriptPath, ...renderOptions.args])
  assert.equal(parsed.WorkingDirectory, renderOptions.workingDirectory)
  assert.equal(parsed.RunAtLoad, true)
  assert.equal(parsed.KeepAlive, true)
  assert.equal(parsed.Umask, 0o77)
  assert.equal(parsed.ThrottleInterval, 15)
})

test('installs, stops across logins, resumes, updates, and uninstalls while retaining logs', async t => {
  const { options, state } = await fixture(t)
  const paths = await installService(options)
  assert.equal(state.loaded, true)
  assert.equal((await stat(paths.plistPath)).mode & 0o777, 0o600)
  assert.equal((await readFile(paths.plistPath, 'utf8')).includes('Managed by ShineMusic'), true)
  let status = await serviceStatus(options)
  assert.deepEqual([status.installed, status.loaded, status.enabled, status.pid, status.lastExitCode], [true, true, true, 1423, 0])
  const bootstrap = state.commands.find(args => args[0] === 'bootstrap')
  assert.deepEqual(bootstrap, ['bootstrap', 'gui/501', paths.plistPath])
  await stopService(options)
  await stopService(options)
  status = await serviceStatus(options)
  assert.deepEqual([status.installed, status.loaded, status.enabled], [true, false, false])
  await startService(options)
  await startService(options)
  assert.equal(state.loaded, true)
  await installService({ ...options, args: ['run', '--new-version'] })
  assert.match(await readFile(paths.plistPath, 'utf8'), /--new-version/)
  const retainedLog = path.join(paths.logDirectory, 'evidence.log')
  await writeFile(retainedLog, 'retained')
  await uninstallService(options)
  await uninstallService(options)
  await assert.rejects(stat(paths.plistPath), { code: 'ENOENT' })
  assert.equal(await readFile(retainedLog, 'utf8'), 'retained')
  assert.deepEqual([state.loaded, state.disabled], [false, true])
})

test('refuses unmanaged on-disk or loaded service collisions without stopping them', async t => {
  const { options, state } = await fixture(t)
  state.loaded = true
  await assert.rejects(installService(options), /without a managed/)
  assert.equal(state.commands.some(args => args[0] === 'bootout'), false)
  const { plistPath } = servicePaths(label, options.home)
  await mkdir(path.dirname(plistPath), { recursive: true })
  await writeFile(plistPath, '<plist>manually configured</plist>')
  await assert.rejects(installService(options), /unmanaged/)
  await assert.rejects(uninstallService(options), /unmanaged/)
  assert.equal(await readFile(plistPath, 'utf8'), '<plist>manually configured</plist>')
  assert.equal(state.commands.some(args => args[0] === 'bootout'), false)
})

test('reports permission errors instead of confusing them with an unloaded service', async t => {
  const { options } = await fixture(t)
  const denied = Object.assign(new Error('permission denied'), { code: 1, stderr: 'Operation not permitted' })
  await assert.rejects(serviceStatus({ ...options, runCommand: async () => { throw denied } }), error => error === denied)
})

test('recognizes boolean and macOS 15 word forms in print-disabled output', async t => {
  const { options, runCommand } = await fixture(t)
  for (const [value, enabled] of [['true', false], ['disabled', false], ['false', true], ['enabled', true]]) {
    const status = await serviceStatus({
      ...options,
      runCommand: async (file, args) => args[0] === 'print-disabled'
        ? { stdout: `disabled services = {\n\t"${label}.other" => disabled\n\t"${label}" => ${value}\n}\n` }
        : runCommand(file, args),
    })
    assert.equal(status.enabled, enabled, `print-disabled state ${value}`)
  }
})

test('waits for asynchronous bootout before restarting or replacing an installed service', async t => {
  const { options, state, runCommand } = await fixture(t)
  await installService(options)
  let unloading = false
  let checksDuringUnload = 0
  const asynchronousOptions = {
    ...options,
    runCommand: async (file, args, executionOptions) => {
      if (args[0] === 'bootout' && state.loaded) {
        state.commands.push(args)
        unloading = true
        setTimeout(() => { state.loaded = false; unloading = false }, 30)
        return { stdout: '' }
      }
      if (args[0] === 'print' && unloading) checksDuringUnload++
      if (args[0] === 'bootstrap') assert.equal(unloading, false, 'replacement must wait for unload')
      return runCommand(file, args, executionOptions)
    },
  }
  await stopService(asynchronousOptions)
  assert.equal(state.loaded, false)
  await startService(asynchronousOptions)
  assert.equal(state.loaded, true)
  await installService({ ...asynchronousOptions, args: ['run', '--updated'] })
  assert.equal(state.loaded, true)
  assert.ok(checksDuringUnload >= 2, 'stop and install both verify asynchronous unloading')
})

test('reports a bounded stop timeout without starting a replacement service', async t => {
  const { options, state, runCommand } = await fixture(t)
  await installService(options)
  state.commands.length = 0
  const stuckOptions = {
    ...options, stopTimeoutMs: 25,
    runCommand: async (file, args, executionOptions) => {
      if (args[0] === 'bootout') { state.commands.push(args); return { stdout: '' } }
      return runCommand(file, args, executionOptions)
    },
  }
  await assert.rejects(stopService(stuckOptions), /等待托管登录服务卸载超时/)
  assert.equal(state.loaded, true)
  assert.equal(state.disabled, true)
  assert.equal(state.commands.some(args => args[0] === 'bootstrap'), false)
})
