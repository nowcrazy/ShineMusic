export const IMPORT_BATCH_MAX_BYTES = 1024 ** 3 - 1024 ** 2

/** Keep one song and its optional sidecar together under the server request limits. */
export function planImportUploadBatches<T extends { name: string; size: number }>(files: readonly T[]): T[][] {
  const groups = new Map<string, { audio?: T; lyrics?: T }>()
  for (const file of files) {
    if (!file.name || !Number.isFinite(file.size) || file.size <= 0) throw new Error('uploadBatchInvalidSize')
    const stem = file.name.replace(/\.[^.]+$/, '').trim().toLowerCase()
    const kind = /\.(lrc|txt)$/i.test(file.name) ? 'lyrics' : 'audio'
    if (file.size > (kind === 'lyrics' ? 512 * 1024 : 250 * 1024 ** 2)) throw new Error('uploadBatchTooLarge')
    const group = groups.get(stem) ?? {}
    if (group[kind]) throw new Error('uploadBatchAmbiguous')
    group[kind] = file
    groups.set(stem, group)
  }
  const batches: T[][] = []
  let batch: T[] = [], bytes = 0, songs = 0
  for (const group of groups.values()) {
    if (!group.audio) throw new Error('uploadBatchUnmatchedLyrics')
    const entries = group.lyrics ? [group.audio, group.lyrics] : [group.audio]
    const size = entries.reduce((sum, file) => sum + file.size, 0)
    if (size > IMPORT_BATCH_MAX_BYTES) throw new Error('uploadBatchTooLarge')
    if (songs === 10 || bytes + size > IMPORT_BATCH_MAX_BYTES) {
      batches.push(batch)
      batch = []; bytes = 0; songs = 0
    }
    batch.push(...entries); bytes += size; songs++
  }
  if (batch.length) batches.push(batch)
  return batches
}
