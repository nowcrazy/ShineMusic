import test from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { count, fork } from './rotate.mjs'

test('each turn counted once and successor starts independently', () => {
  let state = {}
  for (let i = 1; i <= 80; i++) {
    state = count(state, String(i))
    assert.equal(count(state, String(i)).rounds, i)
  }
  assert.equal(count({ ...state, next: 'child' }, '81').rounds, 80)
  assert.equal(count({}, '81').rounds, 1)
})

test('fork through the completed turn, never a different concurrent thread', async () => {
  const next = await fork(async (method, params) => {
    assert.equal(params.threadId, 'source')
    if (method === 'thread/read') return { thread: {} }
    if (method === 'thread/turns/list') return { data: [{ id: '80', status: 'completed' }] }
    assert.equal(method, 'thread/fork')
    assert.equal(params.lastTurnId, '80')
    return { thread: { id: 'child' } }
  }, 'source', '80')
  assert.equal(next, 'child')
})

test('ignore subagent threads', async () => {
  assert.equal(await fork(async () => ({ thread: { parentThreadId: 'parent' } }), 'agent', '80'), undefined)
})

test('CI tool returns a plan without raw paths', () => {
  const input = JSON.stringify({ id: 1, method: 'tools/call', params: { name: 'worktree_ci' } }) + '\n'
  const reply = JSON.parse(execFileSync(process.execPath, ['scripts/codex/ci-mcp.mjs'], { input }))
  assert.deepEqual(Object.keys(JSON.parse(reply.result.content[0].text)), ['changedPaths', 'jobs'])
})
