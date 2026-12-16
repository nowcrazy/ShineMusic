// Run with the same EnvironmentFile as the stopped API and worker hosts.
import { spawnSync } from 'node:child_process'
import {
  closeSync, constants, linkSync, mkdtempSync, openSync, readdirSync, realpathSync,
  rmSync, statSync, unlinkSync, writeFileSync,
} from 'node:fs'
import { isAbsolute, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { containsPath, persistentDirectories, runtimePaths } from './runtime-paths.mjs'

function checkLinkedDirectories(source, destination, key) {
  const active = new Set()
  const checked = new Set()
  function visit(directory) {
    if (active.has(directory)) throw new Error(`Directory link cycle in ${key}`)
    if (containsPath(directory, destination)) throw new Error('Backup output must be outside all linked persistent directories')
    if (checked.has(directory)) return
    active.add(directory)
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
      const path = join(directory, entry.name)
      if (entry.isSymbolicLink()) {
        const target = realpathSync.native(path)
        if (statSync(target).isDirectory()) visit(target)
      } else if (entry.isDirectory()) {
        visit(path)
      }
    }
    active.delete(directory)
    checked.add(directory)
  }
  try {
    visit(source)
  } catch (error) {
    if (/^Directory link cycle|^Backup output/.test(error.message)) throw error
    throw new Error(`Could not read linked directories in ${key}`)
  }
}

export function backupFiles(env, output, runTar = spawnSync) {
  const { roots, errors } = runtimePaths(env, persistentDirectories.map(item => item.key), constants.R_OK | constants.X_OK)
  if (errors.length) throw new Error(`Check these settings: ${errors.join(', ')}`)
  let destination
  try {
    if (!output || !isAbsolute(output) || !statSync(output).isDirectory()) throw new Error()
    destination = realpathSync.native(output)
  } catch {
    throw new Error('Backup output must be an existing absolute directory')
  }
  for (const root of roots.values()) {
    if (containsPath(root, destination)) throw new Error('Backup output must be outside all persistent directories')
  }
  for (const [key, source] of roots) checkLinkedDirectories(source, destination, key)

  const staged = mkdtempSync(join(destination, '.files-'))
  const published = []
  try {
    const manifest = { version: 1, roots: [] }
    for (const { key, archive } of persistentDirectories) {
      const source = roots.get(key)
      const descriptor = openSync(join(staged, archive), 'wx', 0o600)
      let result
      try {
        // Follow links inside a persistent root as well: a restored backup must
        // contain their bytes instead of links back to the old host's disks.
        // The directory scan above rejects cycles and links into the output.
        result = runTar('tar', ['-chf', '-', '-C', source, '.'], {
          stdio: ['ignore', descriptor, 'pipe'], encoding: 'utf8', windowsHide: true,
        })
      } finally {
        closeSync(descriptor)
      }
      // tar reports changed/unreadable files as failure; do not publish a partial backup.
      if (result.error || result.status !== 0) throw new Error(`Could not archive ${key}; check tar and source access`)
      manifest.roots.push({ key, source, archive })
    }
    writeFileSync(join(staged, 'roots.json'), JSON.stringify(manifest, null, 2) + '\n', { flag: 'wx', mode: 0o600 })
    // Staging is on the same filesystem. Exclusive hard links publish without
    // overwriting an older backup, even if another process creates a destination.
    for (const file of [...persistentDirectories.map(item => item.archive), 'roots.json']) {
      const target = join(destination, file)
      try {
        linkSync(join(staged, file), target)
      } catch {
        throw new Error('Could not publish backup files; use a writable directory without existing backup files')
      }
      published.push(target)
    }
  } catch (error) {
    for (const file of published) unlinkSync(file)
    throw error
  } finally {
    rmSync(staged, { recursive: true, force: true })
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    if (process.argv.length !== 3) throw new Error('Usage: node deploy/backup-files.mjs /absolute/backup-directory')
    backupFiles(process.env, process.argv[2])
  } catch (error) {
    console.error(`ShineMusic file backup failed. ${error.message}`)
    process.exitCode = 1
  }
}
