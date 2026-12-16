import { spawn } from 'node:child_process'
import { createInterface } from 'node:readline'

// Sequential requests over the local Codex app-server stdio transport.
export async function withServer(run) {
  const child = spawn(process.env.CODEX_CLI_PATH || 'codex', ['app-server'], {
    stdio: ['pipe', 'pipe', 'ignore'], timeout: 60000
  })
  const lines = createInterface({ input: child.stdout })[Symbol.asyncIterator]()
  let id = 0
  function send(request) {
    child.stdin.write(JSON.stringify(request) + '\n')
  }
  async function call(method, params) {
    send({ method, params, id: ++id })
    while (true) {
      const line = await lines.next()
      if (line.done) throw Error('Codex app-server disconnected')
      const message = JSON.parse(line.value)
      if (message.id !== id || message.method) continue
      if (message.error) throw Error(method + ' failed: ' + message.error.code)
      return message.result
    }
  }
  try {
    await call('initialize', { clientInfo: { name: 'shinemusic', version: '1' },
      capabilities: { experimentalApi: true } })
    send({ method: 'initialized' })
    return await run(call)
  } finally {
    child.stdin.end()
    child.kill()
  }
}
