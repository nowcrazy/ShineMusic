import test from 'node:test'
import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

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
  return { root, config, setOrigin, run, directory, env }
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
