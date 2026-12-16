import { execFileSync } from 'node:child_process'
import { createInterface } from 'node:readline'
import { selectJobs } from '../ci/plan.mjs'

const tool = {
  name: 'worktree_ci',
  description: 'List ShineMusic CI jobs for staged, unstaged and untracked paths. Does not run tests.',
  annotations: { readOnlyHint: true },
  inputSchema: { type: 'object', properties: {}, additionalProperties: false }
}

function plan() {
  const git = (...args) => execFileSync('git', [...args, '-z'], {
    cwd: new URL('../../', import.meta.url), encoding: 'utf8', timeout: 5000
  }).split('\0').filter(Boolean)
  const paths = [...new Set([
    ...git('diff', '--no-renames', '--name-only', 'HEAD'),
    ...git('diff', '--cached', '--no-renames', '--name-only'),
    ...git('ls-files', '--others', '--exclude-standard')
  ])]
  return { changedPaths: paths.length, jobs: paths.length ? selectJobs('quick', paths) : {} }
}

function handle({ method, params }) {
  switch (method) {
    case 'initialize':
      return { protocolVersion: params.protocolVersion, capabilities: { tools: {} },
        serverInfo: { name: 'shinemusic-ci', version: '1.0.0' } }
    case 'ping': return {}
    case 'tools/list': return { tools: [tool] }
    case 'tools/call':
      if (params.name !== tool.name) throw { code: -32602, message: 'Unknown tool' }
      return { content: [{ type: 'text', text: JSON.stringify(plan()) }] }
    default: throw { code: -32601, message: 'Method not found' }
  }
}

for await (const line of createInterface({ input: process.stdin })) {
  const reply = { jsonrpc: '2.0', id: null }
  try {
    const request = JSON.parse(line)
    if (request.id === undefined) continue
    reply.id = request.id
    reply.result = handle(request)
  } catch (error) {
    reply.error = error.code < 0 ? error : { code: -32603, message: 'Cannot read Git worktree' }
  }
  console.log(JSON.stringify(reply))
}
