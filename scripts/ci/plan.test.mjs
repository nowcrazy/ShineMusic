import assert from 'node:assert/strict'
import test from 'node:test'
import { selectJobs } from './plan.mjs'

const selected = (profile, paths) => Object.entries(selectJobs(profile, paths))
  .filter(([, enabled]) => enabled).map(([job]) => job).sort()
const all = ['api', 'app', 'app-e2e', 'compatibility', 'contracts', 'unm', 'web']

test('full and manual preflight cover every functional job', () => {
  for (const mode of ['full', 'preflight']) assert.deepEqual(selected(mode, ['README.md']), all)
})

test('scale runs only the dedicated backend filter', () => {
  assert.deepEqual(selected('scale'), ['api'])
  assert.throws(() => selectJobs('other'))
})

test('unclassified changes and missing or empty comparisons are conservative', () => {
  for (const paths of [null, [], ['.github/workflows/ci.yml'], ['config/hosts.example.json'], ['new/file']])
    assert.deepEqual(selected('quick', paths), all)
})

test('documentation changes keep contract validation', () => {
  assert.deepEqual(selected('quick', ['README.md', 'docs/operations.md']), ['contracts'])
})

test('API and UNM changes run integration checks, shared model changes cover clients', () => {
  assert.deepEqual(selected('quick', ['ShineMusicApi/ShineMusic.Api/Program.cs']), ['api', 'compatibility', 'contracts'])
  assert.deepEqual(selected('quick', ['services/unm-playback/package-lock.json']), ['api', 'contracts', 'unm'])
  assert.deepEqual(selected('quick', ['ShineMusicApi/ShineMusic.Model/Contracts/Test.cs']), all)
  assert.deepEqual(selected('quick', ['ShineMusicApi/tools/ContractGenerator/Program.cs']), all)
})

test('compatibility covers solution, probes and independent services without expanding unrelated checks', () => {
  for (const path of ['ShineMusicApi/ShineMusic.slnx', 'ShineMusicApi/tools/NeteaseProbe/Program.cs', 'ShineMusicApi/tools/PlaybackProbe/Program.cs'])
    assert.deepEqual(selected('quick', [path, 'tools/MetadataProbe/Program.cs']), ['api', 'compatibility', 'contracts'])
  for (const path of ['services/archive-lossless/NuGet.Config', 'services/jamendo-lossless/Program.cs',
    'services/archive-lossless/tests/ArchiveLossless.RegressionTests.csproj',
    'services/jamendo-lossless/tests/JamendoLossless.IntegrityTests.csproj'])
    assert.deepEqual(selected('quick', [path]), all)
  assert.deepEqual(selected('quick', ['tools/MetadataProbe/Program.cs']), ['api', 'contracts'])
})

test('client scripts cross project boundaries and multiple changes combine', () => {
  assert.deepEqual(selected('quick', ['ShineMusicWeb/src/App.vue']), ['app', 'contracts', 'web'])
  assert.deepEqual(selected('quick', ['ShineMusicApp/package.json']), ['app', 'app-e2e', 'contracts', 'web'])
  assert.deepEqual(selected('quick', ['ShineMusicApp/src/main.ts', 'services/unm-playback/server.mjs']), all.filter(job => job !== 'compatibility'))
})
