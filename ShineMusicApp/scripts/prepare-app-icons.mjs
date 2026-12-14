// HBuilderX 读取 unpackage 目录下的原生打包图标。仅补齐 manifest 使用的文件。
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const manifest = JSON.parse(fs.readFileSync(path.join(root, 'src/manifest.json'), 'utf8'))
const pngHeader = Buffer.from('89504e470d0a1a0a0000000d49484452', 'hex')

function iconPaths(value) {
  return typeof value === 'string' ? [value] : Object.values(value).flatMap(iconPaths)
}

const icons = new Set(iconPaths(manifest['app-plus'].distribute.icons))
if (!icons.size) throw new Error('manifest.json 未配置原生打包图标')

// 写入前检查所有资源和本机已有文件，避免冲突时只准备好一部分图标。
const missing = new Map()
for (const icon of icons) {
  const match = /^unpackage\/res\/icons\/(\d+)x\1\.png$/.exec(icon)
  if (!match) throw new Error('不支持的打包图标路径 ' + icon)
  const size = Number(match[1])
  const source = path.join(root, 'resources/icons', path.basename(icon))
  const bytes = fs.readFileSync(source)
  if (bytes.length < 33 || !bytes.subarray(0, 16).equals(pngHeader)
    || bytes.readUInt32BE(16) !== size || bytes.readUInt32BE(20) !== size) {
    throw new Error('打包图标的 PNG 文件头或尺寸与文件名不符 ' + source)
  }
  const target = path.join(root, icon)
  if (!fs.existsSync(target)) {
    missing.set(target, bytes)
  } else if (!fs.readFileSync(target).equals(bytes)) {
    throw new Error(icon + ' 与 resources/icons 中的原图不同，已保留本机文件。请先备份并移走冲突文件再重试。')
  }
}

fs.mkdirSync(path.join(root, 'unpackage/res/icons'), { recursive: true })
for (const [target, bytes] of missing) fs.writeFileSync(target, bytes, { flag: 'wx' })
console.log('原生打包图标共 %d 张，补齐 %d 张。', icons.size, missing.size)
