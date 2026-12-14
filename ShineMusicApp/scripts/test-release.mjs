import assert from 'node:assert/strict'
import { test } from 'node:test'
import { releaseOrigin } from './release-origin.mjs'

test('Release uses a canonical HTTPS origin', () => {
  assert.equal(releaseOrigin(' HTTPS://Music.Example.org:443/ '), 'https://music.example.org')
  assert.equal(releaseOrigin('https://music.example.org:8443'), 'https://music.example.org:8443')
})

test('Invalid release addresses fail without logging their contents', () => {
  for (const address of [
    undefined, '', 'music.example.org', 'http://music.example.org', 'https://your-node.example.ts.net',
    'https://localhost.', 'https://test.localhost', 'https://127.1', 'https://[::1]',
    'https://[::ffff:127.0.0.1]', 'https://0.0.0.0', 'https://music.example.org/path',
    'https://music.example.org?x', 'https://music.example.org#x', 'https://name@music.example.org',
    'https://music.example.org:123456', 'https://music.example.org:0',
  ]) {
    assert.throws(() => releaseOrigin(address), error =>
      /SM_APP_RELEASE_ORIGIN/.test(error.message) && !error.message.includes('music.example.org'))
  }
})
