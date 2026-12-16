import test from 'node:test'
import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { backupFiles } from './backup-files.mjs'

function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), 'shinemusic-host-'))
  t.after(() => rmSync(root, { recursive: true, force: true }))
  function directory(name) {
    const path = join(root, name)
    mkdirSync(path, { recursive: true })
    return path
  }
  const cwd = directory('ShineMusicApi/ShineMusic.Api')
  const config = join(directory('config'), 'hosts.json')
  const setOrigin = origin => writeFileSync(config, JSON.stringify({ server: { origin } }))
  setOrigin('https://music.shinemusic-check.net')
  const env = {
    DOTNET_ENVIRONMENT: 'Production', ASPNETCORE_ENVIRONMENT: 'Production',
    Worker__Mode: 'web', Kestrel__Endpoints__Http__Url: 'http://127.0.0.1:5180',
    Database__ConnectionString: 'Host=localhost;Password=test-only',
    Redis__ConnectionString: '127.0.0.1:6379,password=test-only',
    RabbitMQ__Password: 'test-only', Auth__SigningKey: '测'.repeat(10) + '12',
    Storage__LibraryRoot: directory('music'), Storage__QuarantineRoot: directory('music-incoming'),
    SourceDownload__NeteaseEnhanced__CredentialDirectory: directory('accounts'),
    TemporaryPlayback__CacheDirectory: directory('cache'),
    SourceDownload__PlaybackFallback__CacheDirectory: directory('fallback'),
  }
  function run(overrides = {}) {
    const result = spawnSync(process.execPath, [join(import.meta.dirname, 'check-host.mjs')], {
      cwd, env: { ...env, ...overrides }, encoding: 'utf8',
    })
    assert.ifError(result.error)
    assert.equal(result.stdout, '')
    assert.doesNotMatch(result.stderr, /test-only|REPLACE_|shinemusic-host-|测/)
    return result
  }
  function backup(output, overrides = {}) {
    const result = spawnSync(process.execPath,
      [join(import.meta.dirname, 'backup-files.mjs'), output], {
        cwd, env: { ...env, ...overrides }, encoding: 'utf8',
      })
    assert.ifError(result.error)
    return result
  }
  return { root, config, setOrigin, run, directory, env, backup }
}

test('accepts isolated sibling paths and a 32-byte signing key', t => {
  const result = fixture(t).run()
  assert.equal(result.status, 0, result.stderr)
})

test('reports invalid settings without exposing their values', t => {
  const invalid = {
    DOTNET_ENVIRONMENT: 'Development', ASPNETCORE_ENVIRONMENT: '',
    Worker__Mode: 'all', Kestrel__Endpoints__Http__Url: 'http://0.0.0.0:5180',
    Database__ConnectionString: 'Host=localhost;Password=REPLACE_PASSWORD',
    Redis__ConnectionString: 'password=test-only', RabbitMQ__Password: ' ',
    Auth__SigningKey: '测'.repeat(10) + '1',
  }
  const { run } = fixture(t)
  const result = run(invalid)
  assert.equal(result.status, 1)
  for (const key of Object.keys(invalid)) assert.ok(result.stderr.includes(key), key)
  assert.equal(run({ Auth__SigningKey: 'REPLACE_'.repeat(6) }).status, 1)
})

test('rejects missing or malformed hosts and invalid production origins', t => {
  const { config, setOrigin, run } = fixture(t)
  rmSync(config)
  assert.equal(run().status, 1)
  writeFileSync(config, '{')
  assert.equal(run().status, 1)
  for (const origin of ['http://music.shinemusic-check.net', 'https://user:test-only@music.shinemusic-check.net',
    'https://music.shinemusic-check.net/path', 'https://localhost', 'https://your-node.example.ts.net',
    'https://music.example.org', 'https://music.example.invalid', 'https://music.example.test']) {
    setOrigin(origin)
    assert.match(run().stderr, /server\.origin/)
  }
})

test('rejects missing, relative, non-directory and nested paths', t => {
  const { run, config, directory, root } = fixture(t)
  const result = run({
    Storage__QuarantineRoot: directory('music/incoming'),
    SourceDownload__NeteaseEnhanced__CredentialDirectory: config,
    TemporaryPlayback__CacheDirectory: 'relative',
    SourceDownload__PlaybackFallback__CacheDirectory: join(root, 'missing'),
  })
  assert.equal(result.status, 1)
  assert.match(result.stderr, /Storage__LibraryRoot overlaps Storage__QuarantineRoot/)
  assert.match(result.stderr, /CredentialDirectory/)
  assert.match(result.stderr, /TemporaryPlayback__CacheDirectory/)
  assert.match(result.stderr, /PlaybackFallback__CacheDirectory/)
})

test('detects a second name for the same directory', t => {
  const { run, root, env } = fixture(t)
  const alias = join(root, 'alias')
  symlinkSync(env.Storage__LibraryRoot, alias, 'junction')
  assert.equal(run({ TemporaryPlayback__CacheDirectory: alias }).status, 1)
})

test('backs up and restores configured external roots, including a root alias', t => {
  const { directory, env, root, run, backup } = fixture(t)
  const library = directory('external disk/music with spaces')
  const alias = join(root, 'library-alias')
  symlinkSync(library, alias, 'junction')
  const overrides = { Storage__LibraryRoot: alias }
  assert.equal(run(overrides).status, 0)
  const sources = {
    library: library,
    quarantine: env.Storage__QuarantineRoot,
    netease: env.SourceDownload__NeteaseEnhanced__CredentialDirectory,
  }
  for (const [name, source] of Object.entries(sources)) {
    mkdirSync(join(source, 'nested'))
    writeFileSync(join(source, 'nested', 'marker.bin'), Buffer.from(`test-only-${name}-\u0000\u00ff`))
  }
  const linkedFiles = directory('other disk/linked album')
  writeFileSync(join(linkedFiles, 'linked-track.flac'), 'test-only-linked-audio')
  symlinkSync(linkedFiles, join(library, 'linked album'), 'junction')
  // Rebuildable caches must not be included in a persistent-data backup.
  writeFileSync(join(env.TemporaryPlayback__CacheDirectory, 'cache-only'), 'test-only-cache')
  const output = directory('backup output')
  const result = backup(output, overrides)
  assert.equal(result.status, 0, result.stderr)
  rmSync(linkedFiles, { recursive: true, force: true })
  assert.deepEqual(readdirSync(output).sort(), ['library.tar', 'netease.tar', 'quarantine.tar', 'roots.json'])
  const manifest = JSON.parse(readFileSync(join(output, 'roots.json'), 'utf8'))
  assert.deepEqual(manifest.roots.map(item => item.archive).sort(),
    ['library.tar', 'netease.tar', 'quarantine.tar'])
  for (const [name, source] of Object.entries(sources)) {
    const restored = directory(`restore/${name}`)
    const extract = spawnSync('tar', ['-xf', join(output, `${name}.tar`), '-C', restored], { encoding: 'utf8' })
    assert.ifError(extract.error)
    assert.equal(extract.status, 0, extract.stderr)
    assert.deepEqual(readFileSync(join(restored, 'nested', 'marker.bin')),
      readFileSync(join(source, 'nested', 'marker.bin')))
    if (name === 'library') assert.equal(readFileSync(join(restored, 'linked album', 'linked-track.flac'), 'utf8'),
      'test-only-linked-audio')
  }
})

test('rejects an output inside a runtime root and missing sources before writing archives', t => {
  const { directory, env, root, backup } = fixture(t)
  const nested = directory('music/backup')
  assert.equal(backup(nested).status, 1)
  assert.deepEqual(readdirSync(nested), [])
  const output = directory('backup output')
  const result = backup(output, { Storage__QuarantineRoot: join(root, 'missing') })
  assert.equal(result.status, 1)
  assert.match(result.stderr, /Storage__QuarantineRoot/)
  assert.deepEqual(readdirSync(output), [])
  assert.doesNotMatch(result.stderr, /test-only|shinemusic-host-|\u6d4b/)
})

test('does not overwrite an existing backup archive', t => {
  const { directory, backup } = fixture(t)
  const output = directory('backup output')
  const existing = join(output, 'library.tar')
  writeFileSync(existing, 'previous-backup')
  const result = backup(output)
  assert.equal(result.status, 1)
  assert.equal(readFileSync(existing, 'utf8'), 'previous-backup')
  assert.deepEqual(readdirSync(output), ['library.tar'])
})

test('does not publish a manifest or partial archives when tar fails', t => {
  const { directory, env } = fixture(t)
  const output = directory('backup output')
  let calls = 0
  assert.throws(() => backupFiles(env, output, () => {
    calls++
    return { status: calls === 2 ? 1 : 0 }
  }), /Could not archive Storage__QuarantineRoot/)
  assert.equal(calls, 2)
  assert.deepEqual(readdirSync(output), [])
})

test('rejects directory link cycles and links reaching the backup output', t => {
  const { directory, env, backup } = fixture(t)
  const output = directory('backup output')
  const link = join(env.Storage__LibraryRoot, 'linked-directory')
  symlinkSync(env.Storage__LibraryRoot, link, 'junction')
  const cycle = backup(output)
  assert.equal(cycle.status, 1)
  assert.match(cycle.stderr, /Directory link cycle in Storage__LibraryRoot/)
  rmSync(link)
  symlinkSync(output, link, 'junction')
  const intoBackup = backup(output)
  assert.equal(intoBackup.status, 1)
  assert.match(intoBackup.stderr, /Backup output must be outside all linked persistent directories/)
  assert.deepEqual(readdirSync(output), [])
})
