import { spawn } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync, unlinkSync } from 'node:fs'
import { homedir } from 'node:os'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { setTimeout as delay } from 'node:timers/promises'
import { withServer } from './server.mjs'

const script = fileURLToPath(import.meta.url)
const dir = join(process.env.CODEX_HOME || join(homedir(), '.codex'), 'shinemusic-rotation')
const valid = id => typeof id === 'string' && /^[a-f0-9-]{36}$/i.test(id)

export function count(state, turn) {
  if (state.next || state.last === turn) return state
  return { rounds: (state.rounds || 0) + 1, last: turn }
}

function save(file, state) {
  const tmp = file + '.' + process.pid
  writeFileSync(tmp, JSON.stringify(state), { mode: 0o600 })
  renameSync(tmp, file)
}

export async function fork(call, threadId, lastTurnId) {
  const { thread } = await call('thread/read', { threadId })
  if (thread.parentThreadId || thread.source?.subAgent) return
  // Stop runs before Codex has necessarily persisted turn completion.
  for (let i = 0; i < 30; i++) {
    const { data } = await call('thread/turns/list', { threadId, limit: 5, sortDirection: 'desc', itemsView: 'notLoaded' })
    const turn = data.find(t => t.id === lastTurnId)
    if (turn?.status === 'completed') {
      const result = await call('thread/fork', { threadId, lastTurnId, cwd: thread.cwd, excludeTurns: true })
      return result.thread.id
    }
    if (turn && turn.status !== 'inProgress') return
    await delay(500)
  }
  throw Error('Turn was not persisted in time')
}

async function main() {
  if (process.argv[2] === '--fork') {
    const [, , , threadId, turn] = process.argv
    if (!valid(threadId) || !valid(turn)) return
    const file = join(dir, threadId + '.json')
    const state = JSON.parse(readFileSync(file))
    if (state.next || state.rounds < 80 || state.last !== turn) return
    const lock = file + '.lock'
    try {
      writeFileSync(lock, '', { flag: 'wx' })
    } catch (error) {
      if (error.code === 'EEXIST') return
      throw error
    }
    try {
      await withServer(async call => {
        const next = await fork(call, threadId, turn)
        if (!next) return
        save(file, { ...state, next })
        await call('thread/name/set', { threadId: next, name: 'ShineMusic · 续聊 ' + next.slice(-8) })
      })
    } catch (error) {
      save(file + '.error', { time: Date.now(), message: error.message.slice(0, 150) })
    } finally {
      unlinkSync(lock)
    }
    return
  }

  const event = JSON.parse(readFileSync(0, 'utf8'))
  const threadId = event.thread_id || event.session_id
  const turn = event.turn_id
  if (event.hook_event_name !== 'Stop' || event.agent_id || !valid(threadId) || !valid(turn)) return
  mkdirSync(dir, { recursive: true, mode: 0o700 })
  const file = join(dir, threadId + '.json')
  const previous = existsSync(file) ? JSON.parse(readFileSync(file)) : {}
  const state = count(previous, turn)
  if (state === previous) return
  save(file, state)
  if (state.rounds >= 80) {
    spawn(process.execPath, [script, '--fork', threadId, turn], { detached: true, stdio: 'ignore' }).unref()
  }
}

if (resolve(process.argv[1]) === script) await main()
