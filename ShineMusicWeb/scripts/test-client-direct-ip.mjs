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
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 },
  }).outputText
  vm.runInContext(`(function(require,module,exports){${code}\n})`, context)(require, module, module.exports)
  return module.exports
}

test('direct-IP detection reuses the shared public IPv4 result and cache', async () => {
  const probe = { address: '117.185.162.50', status: 'success', checkedAt: '2026-12-05T16:00:00.000Z', reason: null }
  let detections = 0
  let invalidations = 0
  const shared = {
    cachedPublicIpv4Probe: () => ({ ...probe }),
    async detectPublicIpv4() { detections++; return probe.address },
    invalidatePublicIpv4() { invalidations++ },
  }
  const api = load(shared)

  assert.deepEqual(await api.detectDirectIp(), probe)
  assert.deepEqual(api.cachedDirectIpProbe(), probe)
  assert.equal(detections, 1)
  assert.equal(api.invalidateDirectIp, shared.invalidatePublicIpv4)
  api.invalidateDirectIp()
  assert.equal(invalidations, 1)
})

test('failure snapshots are reused without inventing an address or starting another probe', async () => {
  const probe = { ...emptyProbe(), status: 'timeout', checkedAt: '2026-12-05T16:00:01.000Z', reason: 'timeout' }
  let detections = 0
  const api = load({
    cachedPublicIpv4Probe: () => ({ ...probe }),
    async detectPublicIpv4() { detections++; return null },
    invalidatePublicIpv4() {},
  })

  assert.deepEqual(await api.detectDirectIp(), probe)
  assert.equal(api.cachedDirectIpProbe().address, null)
  assert.equal(api.cachedDirectIpProbe().reason, 'timeout')
  assert.equal(detections, 1)
})
