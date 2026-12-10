/** Execute the generated runtime validators in Node harnesses without replacing their checks. */
import fs from 'node:fs'
import vm from 'node:vm'
import ts from 'typescript'

const filename = new URL('../src/types/api.validation.generated.ts', import.meta.url)
const source = fs.readFileSync(filename, 'utf8')
const { outputText } = ts.transpileModule(source, {
  fileName: filename.pathname,
  compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
})
const module = { exports: {} }
vm.runInNewContext(`(function(module,exports){${outputText}\n})`, {}, { filename: filename.pathname })(module, module.exports)
export const apiContracts = module.exports
export const successEnvelope = data => ({ data, error: null })
export const errorEnvelope = (code, message = code, traceId = 'test-trace') => ({ data: null, error: { code, message, traceId } })
