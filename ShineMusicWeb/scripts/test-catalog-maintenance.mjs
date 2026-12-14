import assert from 'node:assert/strict'
import fs from 'node:fs'
import test from 'node:test'
import vm from 'node:vm'
import ts from 'typescript'
import { fileURLToPath } from 'node:url'

function loadCatalogService(relativePath, app) {
  const filename = fileURLToPath(new URL(relativePath, import.meta.url))
  const source = fs.readFileSync(filename, 'utf8')
  const code = ts.transpileModule(source, {
    fileName: filename,
    compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS },
  }).outputText
  const calls = []
  const resultContract = { name: 'catalog-metadata-result' }
  const contract = {
    object: fields => ({ fields }),
    array: item => ({ item }),
    nullable: item => ({ nullable: item }),
    empty: {},
  }
  const dependencies = app
    ? {
        './http': { API_PREFIX: '/api/v1', http: { post: async (path, schema, body) => { calls.push({ method: 'POST', path, body }); return { items: [] } } } },
        './api-contracts': { contract, arrayContract: item => ({ item }), ApiLyricContract: {} },
        '@/types/api.contracts': { ApiLyricContract: {} },
        '@/types/api.validation.generated': { ApiCatalogMetadataResultContract: resultContract },
      }
    : {
        './http': { API_PREFIX: '/api/v1', http: { post: async (path, schema, body) => { calls.push({ method: 'POST', path, body }); return { items: [] } } } },
        '@/types/api.validation.generated': {
          ApiPageResultContract: () => ({}), ApiTrackContract: {}, ApiTrackDeleteResultContract: {}, ApiCatalogMetadataResultContract: resultContract, contract,
        },
        '@/types/api.contracts': { ApiLyricContract: {} },
      }
  const module = { exports: {} }
  vm.runInNewContext(code, {
    module,
    exports: module.exports,
    require: name => {
      assert.ok(dependencies[name], `Unexpected import ${name}`)
      return dependencies[name]
    },
  }, { filename })
  return { service: module.exports, calls, resultContract }
}

for (const app of [false, true]) {
  test(`${app ? 'App' : 'Web'} catalog maintenance requests preserve preview versions and explicit scope`, async () => {
    const { service, calls, resultContract } = loadCatalogService(
      app ? '../../ShineMusicApp/src/services/admin-catalog.ts' : '../src/services/admin-catalog.ts', app,
    )
    await service.previewCatalogMetadata({ trackIds: ['track-a'] })
    await service.applyCatalogMetadata({ items: [{ trackId: 'track-a', version: 'preview-v1', repairStatus: false }] })
    await service.rollbackCatalogMetadata({ operationIds: ['operation-a'] })

    assert.deepEqual(calls.map(call => [call.method, call.path, JSON.parse(JSON.stringify(call.body))]), [
      ['POST', '/api/v1/admin/tracks/backfill-metadata/preview', { trackIds: ['track-a'] }],
      ['POST', '/api/v1/admin/tracks/backfill-metadata/apply', { items: [{ trackId: 'track-a', version: 'preview-v1', repairStatus: false }] }],
      ['POST', '/api/v1/admin/tracks/backfill-metadata/rollback', { operationIds: ['operation-a'] }],
    ])
    assert.equal(calls.length, 3)
    assert.ok(calls.every(call => call.path.startsWith('/api/v1/admin/tracks/backfill-metadata/')))
    assert.equal(resultContract.name, 'catalog-metadata-result')
  })
}
