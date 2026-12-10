/** Load the real generated validators in focused Node harnesses without a bundler. */
import fs from 'node:fs'
import vm from 'node:vm'
import ts from 'typescript'

const code = ts.transpileModule(fs.readFileSync(new URL('../src/types/api.validation.generated.ts', import.meta.url), 'utf8'), {
  compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
}).outputText
const module = { exports: {} }
vm.runInNewContext(`(function(module,exports){${code}\n})`, { Error, console })(module, module.exports)
export const apiContracts = module.exports
export const okContract = apiContracts.contract.object({ ok: { contract: apiContracts.contract.boolean } })
export const idContract = apiContracts.contract.object({ id: { contract: apiContracts.contract.string } })
export const successEnvelope = data => ({ data, error: null })
export const errorEnvelope = (code = 'internal_error', message = 'Request failed', traceId = 'trace-test') => ({
  data: null, error: { code, message, traceId },
})
export const wireBody = (body, status = 200) => status >= 200 && status < 300
  ? successEnvelope(body)
  : { data: null, error: { code: 'internal_error', message: 'Request failed', traceId: 'trace-test', ...body?.error } }
export const authTokens = (accessToken, refreshToken) => ({ accessToken, refreshToken, tokenType: 'Bearer', expiresIn: 3600 })
