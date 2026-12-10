/** Run generated response validators against valid and malformed wire data. */
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import vm from 'node:vm'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import test from 'node:test'

const root = fileURLToPath(new URL('../', import.meta.url))
const frontendRoots = ['ShineMusicApp', 'ShineMusicWeb']
let ts
for (const candidate of [process.cwd(), ...frontendRoots.map(name => path.join(root, name))]) {
  try { ts = createRequire(path.join(candidate, 'package.json'))('typescript'); break } catch {}
}
if (!ts) throw new Error('Install App or Web locked dependencies before running response contract tests.')

function load(frontend) {
  const source = fs.readFileSync(path.join(root, frontend, 'src/types/api.validation.generated.ts'), 'utf8')
  const { outputText } = ts.transpileModule(source, {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  })
  const module = { exports: {} }
  vm.runInNewContext(`(function(exports,module){${outputText}\n})`, { console })(module.exports, module)
  return module.exports
}

const user = () => ({ id: 'user-1', email: 'user@example.test', displayName: 'Listener', roles: ['user'] })
const success = data => ({ data, error: null })

for (const frontend of frontendRoots) {
  const api = load(frontend)
  const { contract, parseApiResponse, parseApiErrorResponse, ApiContractError, ApiCurrentUserContract, ApiPageResultContract, ApiErrorDetailContract } = api
  const rejects = (value, schema, expectedPath) => assert.throws(
    () => parseApiResponse(success(value), schema),
    error => error instanceof ApiContractError && error.path === expectedPath,
  )

  test(`${frontend}: validates required fields, nullable fields and compatible additions`, () => {
    const value = { ...user(), avatarUrl: null, futureField: { enabled: true } }
    assert.equal(parseApiResponse(success(value), ApiCurrentUserContract), value)
    assert.equal(parseApiResponse(success(user()), ApiCurrentUserContract).displayName, 'Listener')
    const missing = user()
    delete missing.email
    rejects(missing, ApiCurrentUserContract, '$.data.email')
    rejects({ ...user(), avatarUrl: 12 }, ApiCurrentUserContract, '$.data.avatarUrl')
    rejects({ ...user(), displayName: null }, ApiCurrentUserContract, '$.data.displayName')
    rejects({ ...user(), roles: ['user', 7] }, ApiCurrentUserContract, '$.data.roles[1]')
    rejects([], ApiCurrentUserContract, '$.data')
  })

  test(`${frontend}: validates nested paginated arrays instead of trusting HTTP 200`, () => {
    const page = { items: [user()], page: 1, pageSize: 20, total: 1 }
    const schema = ApiPageResultContract(ApiCurrentUserContract)
    assert.equal(parseApiResponse(success(page), schema), page)
    rejects({ ...page, total: '1' }, schema, '$.data.total')
    rejects({ ...page, pageSize: Infinity }, schema, '$.data.pageSize')
    rejects({ ...page, items: [{ ...user(), roles: null }] }, schema, '$.data.items[0].roles')
    rejects({ ...page, items: {} }, schema, '$.data.items')
    assert.equal(parseApiResponse(success([user()]), contract.array(ApiCurrentUserContract)).length, 1)
  })

  test(`${frontend}: enforces both envelope fields and success/error exclusivity`, () => {
    for (const malformed of [user(), { data: user() }, { error: null }, { data: user(), error: {} }, null, []]) {
      assert.throws(() => parseApiResponse(malformed, ApiCurrentUserContract), ApiContractError)
    }
    const inherited = Object.create({ data: user(), error: null })
    assert.throws(() => parseApiResponse(inherited, ApiCurrentUserContract), ApiContractError)
    const detail = { code: 'validation_error', message: 'Invalid field.', traceId: 'trace-1' }
    assert.equal(parseApiErrorResponse({ data: null, error: detail }, ApiErrorDetailContract), detail)
    for (const malformed of [
      { error: detail }, { data: user(), error: detail }, { data: null, error: null },
      { data: null, error: { ...detail, code: 400 } },
      { data: null, error: { code: detail.code, message: detail.message } },
    ]) assert.throws(() => parseApiErrorResponse(malformed, ApiErrorDetailContract), ApiContractError)
  })

  test(`${frontend}: validates explicit dictionaries and empty-body contracts`, () => {
    const metadata = contract.record(contract.nullable(contract.array(contract.number)))
    assert.equal(parseApiResponse(success({ levels: [1, 2], absent: null }), metadata).levels[1], 2)
    rejects({ levels: [1, '2'] }, metadata, '$.data.levels[1]')
    assert.doesNotThrow(() => contract.empty.check(undefined))
    rejects(null, contract.empty, '$.data')
    assert.throws(() => contract.empty.check({}), ApiContractError)
  })
}

test('App and Web use the identical generated runtime contract', () => {
  assert.equal(
    fs.readFileSync(path.join(root, 'ShineMusicApp/src/types/api.validation.generated.ts'), 'utf8'),
    fs.readFileSync(path.join(root, 'ShineMusicWeb/src/types/api.validation.generated.ts'), 'utf8'),
  )
})
