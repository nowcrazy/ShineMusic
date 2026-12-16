import { accessSync, constants, realpathSync, statSync } from 'node:fs'
import { isAbsolute, relative, sep } from 'node:path'

export const persistentDirectories = [
  { key: 'Storage__LibraryRoot', archive: 'library.tar' },
  { key: 'Storage__QuarantineRoot', archive: 'quarantine.tar' },
  { key: 'SourceDownload__NeteaseEnhanced__CredentialDirectory', archive: 'netease.tar' },
]

export const runtimeDirectoryKeys = [
  ...persistentDirectories.map(item => item.key),
  'TemporaryPlayback__CacheDirectory', 'SourceDownload__PlaybackFallback__CacheDirectory',
]

// Compare canonical paths so aliases and nested cache directories are detected.
export function containsPath(parent, child) {
  const path = relative(parent, child)
  return !isAbsolute(path) && path !== '..' && !path.startsWith('..' + sep)
}

export function runtimePaths(env, keys = runtimeDirectoryKeys, access = constants.R_OK | constants.W_OK | constants.X_OK) {
  const errors = []
  const roots = new Map()
  for (const key of keys) {
    const path = env[key]
    try {
      if (!path?.trim() || /REPLACE_/i.test(path) || !isAbsolute(path) || !statSync(path).isDirectory()) {
        errors.push(key)
        continue
      }
      accessSync(path, access)
      const root = realpathSync.native(path)
      for (const [name, other] of roots) {
        if (containsPath(root, other) || containsPath(other, root)) errors.push(`${name} overlaps ${key}`)
      }
      roots.set(key, root)
    } catch {
      errors.push(key)
    }
  }
  return { roots, errors }
}
