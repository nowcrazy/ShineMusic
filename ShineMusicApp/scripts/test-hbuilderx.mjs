import assert from 'node:assert/strict'
import { accessSync, constants } from 'node:fs'
import { createRequire } from 'node:module'
import { cpus } from 'node:os'
import { test } from 'node:test'

const fromVite = createRequire(createRequire(import.meta.url).resolve('vite/package.json'))

test('Vite can transform TypeScript with esbuild and parse the result with Rollup', () => {
  const { code } = fromVite('esbuild').transformSync('export const n: number = 1', { loader: 'ts' })
  const ast = fromVite('rollup/parseAst').parseAst(code)
  assert.equal(ast.body[0].type, 'ExportNamedDeclaration')
})

if (process.platform === 'darwin' && (process.arch === 'arm64' || cpus()[0]?.model.startsWith('Apple'))) {
  for (const arch of ['arm64', 'x64']) {
    test(`Vite has matching macOS ${arch} binaries for the terminal and HBuilderX`, () => {
      for (const [tool, name, binary, mode] of [
        ['rollup', `@rollup/rollup-darwin-${arch}`, `rollup.darwin-${arch}.node`, constants.R_OK],
        ['esbuild', `@esbuild/darwin-${arch}`, 'bin/esbuild', constants.X_OK],
      ]) {
        const fromTool = createRequire(fromVite.resolve(`${tool}/package.json`))
        const expected = fromVite(`${tool}/package.json`).optionalDependencies[name]
        assert.equal(fromTool(`${name}/package.json`).version, expected, name)
        accessSync(fromTool.resolve(`${name}/${binary}`), mode)
      }
    })
  }
}
