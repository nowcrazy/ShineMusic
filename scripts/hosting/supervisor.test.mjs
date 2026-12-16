import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { test } from 'node:test'

for (const blockedCommand of ['info', 'compose']) {
  test(`stops during a blocked Docker ${blockedCommand} command and clears its lock`, async t => {
    const directory = await mkdtemp(path.join(tmpdir(), 'shinemusic-supervisor-'))
    const marker = path.join(directory, 'docker-started')
    const fakeDocker = path.join(directory, 'docker.mjs')
    const runner = path.join(directory, 'run.mjs')
    let child
    t.after(async () => {
      if (child && child.exitCode === null && child.signalCode === null) child.kill('SIGKILL')
      try { process.kill(Number(await readFile(marker, 'utf8')), 'SIGKILL') } catch {}
      await rm(directory, { recursive: true, force: true })
    })
    await writeFile(fakeDocker, `#!${process.execPath}
import { writeFile } from 'node:fs/promises'
const command = process.argv[2]
if (command === ${JSON.stringify(blockedCommand)}) {
  await writeFile(${JSON.stringify(marker)}, String(process.pid))
  setInterval(() => {}, 1000)
} else if (command === 'inspect') {
  console.error('No such container')
  process.exitCode = 1
} else console.log('ready')
`, { mode: 0o700 })
    await writeFile(path.join(directory, 'config.json'), JSON.stringify({
      setupNonce: 'test-nonce-with-at-least-24-characters', setupPort: 0,
      keepAwake: false, dockerPath: fakeDocker, release: path.join(directory, 'release'),
    }))
    await writeFile(runner, `import { runSupervisor } from ${JSON.stringify(new URL('./supervisor.mjs', import.meta.url).href)}
await runSupervisor({ root: ${JSON.stringify(directory)}, stateDirectory: ${JSON.stringify(directory)} })
`)
    child = spawn(process.execPath, [runner], { stdio: ['ignore', 'pipe', 'pipe'] })
    let output = ''
    child.stdout.on('data', chunk => { output += chunk })
    child.stderr.on('data', chunk => { output += chunk })
    const exited = once(child, 'exit')
    for (let attempt = 0; ; attempt++) {
      try { await stat(marker); break } catch (error) {
        if (error.code !== 'ENOENT') throw error
        assert.ok(attempt < 250 && child.exitCode === null, `Docker test command did not start: ${output}`)
        await delay(20)
      }
    }
    child.kill('SIGTERM')
    const result = await Promise.race([exited, delay(3000).then(() => null)])
    assert.deepEqual(result, [0, null], `Supervisor did not stop promptly: ${output}`)
    await assert.rejects(stat(path.join(directory, 'supervisor.lock')), { code: 'ENOENT' })
    assert.equal(JSON.parse(await readFile(path.join(directory, 'status.json'), 'utf8')).message, '托管服务已停止')
    const dockerPid = Number(await readFile(marker, 'utf8'))
    assert.throws(() => process.kill(dockerPid, 0), { code: 'ESRCH' })
  })
}
