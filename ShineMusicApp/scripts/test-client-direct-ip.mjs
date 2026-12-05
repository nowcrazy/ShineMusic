/** Verify the direct-IP adapter reuses the shared public IPv4 probe and cache. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import test from 'node:test'
import ts from 'typescript'

const source = fs.readFileSync(new URL('../src/services/client-direct-ip.ts', import.meta.url), 'utf8')
const emptyProbe = () => ({ address: null, status: 'not_detected', checkedAt: null, reason: null })

function load(sharedPublicIpv4) {
  const context = vm.createContext({})
  const module = { exports: {} }
  const require = name => {
    assert.equal(name, './client-public-ip')
    return sharedPublicIpv4
  }
  const code = ts.transpileModule(source, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText
  vm.runInContext(`(function(require,module,exports){${code}\n})`, context)(require, module, module.exports)
  return module.exports
}

test('direct-IP detection shares the public IPv4 sample and invalidation', async () => {
  const probe = { address: '117.185.162.50', status: 'success', checkedAt: new Date(1000).toISOString(), reason: null }
  let detections = 0
  let invalidations = 0
  const api = load({
    cachedPublicIpv4Probe: () => ({ ...probe }),
    async detectPublicIpv4() { detections++; return probe.address },
    invalidatePublicIpv4() { invalidations++ },
  })

  assert.deepEqual(await api.detectDirectIp(), probe)
  assert.deepEqual(api.cachedDirectIpProbe(), probe)
  assert.equal(detections, 1)
  api.invalidateDirectIp()
  assert.equal(invalidations, 1)
})

test('failed public IPv4 snapshots are forwarded without fabricating an address', async () => {
  const probe = { ...emptyProbe(), status: 'failed', checkedAt: new Date(2000).toISOString(), reason: 'network_error' }
  let detections = 0
  const api = load({
    cachedPublicIpv4Probe: () => ({ ...probe }),
    async detectPublicIpv4() { detections++; return null },
    invalidatePublicIpv4() {},
  })

  assert.deepEqual(await api.detectDirectIp(), probe)
  assert.equal(api.cachedDirectIpProbe().address, null)
  assert.equal(api.cachedDirectIpProbe().reason, 'network_error')
  assert.equal(detections, 1)
})
