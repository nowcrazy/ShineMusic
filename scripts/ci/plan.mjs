// Run from the repository root. Only compare committed revisions (as checked out by Actions).
import { execFileSync } from 'node:child_process'
import { appendFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const functional = { api: true, compatibility: true, contracts: true, app: true, web: true, 'app-e2e': true, unm: true }

export function selectJobs(profile, paths) {
  if (profile === 'scale') return { api: true, compatibility: false, contracts: false, app: false, web: false, 'app-e2e': false, unm: false }
  if (profile === 'full' || profile === 'preflight') return functional
  if (profile !== 'quick') throw new Error('Expected quick, preflight, full or scale')
  if (!paths?.length) return functional

  const jobs = { api: false, compatibility: false, contracts: true, app: false, web: false, 'app-e2e': false, unm: false }
  for (const path of paths) {
    if (path === 'README.md' || path.startsWith('docs/')) continue
    if (path.startsWith('ShineMusicApi/') || path.startsWith('tools/MetadataProbe/')) {
      jobs.api = true
      if (path.startsWith('ShineMusicApi/')) jobs.compatibility = true
      // Both clients consume generated contracts and validation code.
      if (/^ShineMusicApi\/(ShineMusic\.Model|tools\/ContractGenerator)\//.test(path)) return functional
    } else if (path.startsWith('ShineMusicApp/') || path.startsWith('ShineMusicWeb/')) {
      // The two Node suites read each other's upload and source pages.
      jobs.app = jobs.web = true
      if (path.startsWith('ShineMusicApp/')) jobs['app-e2e'] = true
    } else if (path.startsWith('services/unm-playback/')) {
      jobs.api = jobs.unm = true
    } else {
      // Includes changes to CI itself, shared configuration and newly introduced folders.
      return functional
    }
  }
  return jobs
}

function changedPaths(base, head) {
  if (!/^[0-9a-f]{40}$/i.test(base ?? '') || /^0+$/.test(base)) return null
  try {
    // A move between projects must cover both the old and new locations.
    return execFileSync('git', ['diff', '--no-renames', '--name-only', '-z', base, head, '--'],
      { encoding: 'utf8' }).split('\0').filter(Boolean)
  } catch {
    console.error('Base unavailable. Selecting all functional checks.')
    return null
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const profile = process.argv[2] ?? process.env.CI_PROFILE ?? 'quick'
  const base = process.argv[3] ?? process.env.CI_BASE_REF
  const sha = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim()
  const paths = profile === 'quick' ? changedPaths(base, sha) : null
  const jobs = selectJobs(profile, paths)
  console.log(JSON.stringify({ profile, sha, changedPaths: paths?.length ?? null, jobs }, null, 2))
  if (process.env.GITHUB_OUTPUT) {
    appendFileSync(process.env.GITHUB_OUTPUT, `profile=${profile}\nsha=${sha}\njobs=${JSON.stringify(jobs)}\n`)
  }
}
