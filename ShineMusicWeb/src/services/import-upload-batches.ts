export interface ImportUploadFile { name: string; size: number }
export interface ImportUploadLimits { maxFilesPerBatch: number; maxFileSizeBytes: number; maxBatchSizeBytes: number }
export const defaultImportUploadLimits: ImportUploadLimits = {
  maxFilesPerBatch: 10, maxFileSizeBytes: 250 * 1024 * 1024, maxBatchSizeBytes: 1024 * 1024 * 1024,
}

const isLyrics = (file: ImportUploadFile) => /\.(lrc|txt)$/i.test(file.name)

/** randomUUID is unavailable on HTTP LAN deployments. Keep the same UUIDv4 format there. */
export function newImportUploadKey(): string {
  if (crypto.randomUUID) return crypto.randomUUID()
  const bytes = crypto.getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  return Array.from(bytes, (byte, i) =>
    ([4, 6, 8, 10].includes(i) ? '-' : '') + byte.toString(16).padStart(2, '0')).join('')
}
const stem = (file: ImportUploadFile) => file.name.replace(/^.*[\\/]/, '').replace(/\.[^.]*$/, '').trim().toLowerCase()

/** Validate the complete selection before splitting, so splitting cannot hide ambiguous pairs. */
export function planImportUploadBatches<T extends ImportUploadFile>(files: T[], limits = defaultImportUploadLimits): T[][] {
  const groups = new Map<string, T[]>()
  for (const file of files) {
    const key = stem(file)
    groups.set(key, [...(groups.get(key) ?? []), file])
  }
  const pairs: T[][] = []
  for (const group of groups.values()) {
    const audio = group.filter(file => !isLyrics(file))
    const lyrics = group.filter(isLyrics)
    if (audio.length > 1 || lyrics.length > 1)
      throw new Error(`“${group[0].name}”存在重复歌曲或歌词，请每首只保留一个音频和一份歌词后上传。`)
    if (audio.length === 0)
      throw new Error(`歌词“${lyrics[0].name}”缺少同名音频，请一起选择后上传。`)
    if (audio[0].size > limits.maxFileSizeBytes)
      throw new Error(`“${audio[0].name}”超过单首 ${Math.floor(limits.maxFileSizeBytes / 1024 / 1024)} MiB 限制。`)
    if (!Number.isFinite(audio[0].size) || audio[0].size <= 0) throw new Error(`“${audio[0].name}”为空或大小无效。`)
    if (lyrics.some(file => !Number.isFinite(file.size) || file.size <= 0 || file.size > 512 * 1024))
      throw new Error(`“${lyrics[0].name}”必须为非空且不超过 512 KiB 的歌词。`)
    pairs.push(group)
  }
  if (pairs.length === 0) throw new Error('请选择至少一个音频文件')
  const batches: T[][] = []
  let batch: T[] = [], count = 0, bytes = 0
  // Reserve room for multipart boundaries, filenames and optional form fields.
  const maxBytes = limits.maxBatchSizeBytes - 1024 * 1024
  for (const pair of pairs) {
    const pairBytes = pair.reduce((total, file) => total + file.size, 0)
    if (pairBytes > maxBytes) throw new Error(`“${pair[0].name}”及歌词超过单批大小限制。`)
    if (count && (count >= limits.maxFilesPerBatch || bytes + pairBytes > maxBytes)) {
      batches.push(batch)
      batch = []; count = 0; bytes = 0
    }
    batch.push(...pair); count++; bytes += pairBytes
  }
  if (batch.length) batches.push(batch)
  return batches
}

/** Stop at the first failed batch and retain exactly the unconfirmed selection for retry. */
export async function sendImportUploadBatches<T extends ImportUploadFile, R>(
  batches: T[][], send: (files: T[], index: number) => Promise<R>, progress?: (completed: number, total: number) => void,
): Promise<{ completed: R[]; remaining: T[]; error?: unknown }> {
  const completed: R[] = []
  for (let index = 0; index < batches.length; index++) {
    progress?.(index, batches.length)
    try { completed.push(await send(batches[index], index)) }
    catch (error) { return { completed, remaining: batches.slice(index).flat(), error } }
  }
  progress?.(batches.length, batches.length)
  return { completed, remaining: [] }
}
