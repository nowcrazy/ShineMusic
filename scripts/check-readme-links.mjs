// Check local README file links without requiring a Markdown package or network access.
import { execFileSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import { join, posix } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const lines = readFileSync(join(root, 'README.md'), 'utf8').split(/\r?\n/)

// Local edits may reference new, unstaged files. Git's list excludes ignored files
// and supplies canonical spelling even on a case-insensitive Windows checkout.
const files = execFileSync('git', ['ls-files', '-z', '--cached', '--others', '--exclude-standard'], {
  cwd: root, encoding: 'utf8', maxBuffer: 16 * 1024 * 1024,
}).split('\0').filter(Boolean)
const paths = new Set(['.'])
for (const file of files) {
  if (!existsSync(join(root, file))) continue // deleted but still in the index
  for (let path = file; !paths.has(path); path = posix.dirname(path)) paths.add(path)
}

function check(target, lineNumber) {
  if (/^(?:https?:|mailto:|tel:|\/\/|#)/i.test(target)) return
  const raw = target.split(/[?#]/, 1)[0]
  if (!raw) return
  let path
  try {
    path = posix.normalize(decodeURIComponent(raw).replaceAll('\\', '/')).replace(/\/$/, '')
  } catch {
    console.error(`README.md:${lineNumber} malformed URL encoding in ${target}`)
    process.exitCode = 1
    return
  }
  if (!paths.has(path)) {
    console.error(`README.md:${lineNumber} missing, ignored or incorrectly cased path in ${target}`)
    process.exitCode = 1
  }
}

let fence
for (const [index, original] of lines.entries()) {
  if (fence) {
    if (fence.test(original)) fence = undefined
    continue
  }
  const marker = original.match(/^ {0,3}(`{3,}|~{3,})/)?.[1]
  if (marker) {
    fence = new RegExp(`^ {0,3}${marker[0]}{${marker.length},}\\s*$`)
    continue
  }
  const line = original.replace(/(`+).*?\1/g, '')
  // Inline links/images, reference definitions and quoted HTML links/images.
  for (const match of line.matchAll(/(?:\]\(\s*|^ {0,3}\[[^\]]+\]:\s*)(?:<([^>]+)>|((?:[^\s()]|\([^()]*\))+))/g)) {
    check(match[1] ?? match[2], index + 1)
  }
  for (const match of line.matchAll(/<(?:a|img)\b[^>]*?\s(?:href|src)\s*=\s*(["'])(.*?)\1/gi)) {
    check(match[2], index + 1)
  }
}
if (!process.exitCode) console.log('README local file links passed.')
