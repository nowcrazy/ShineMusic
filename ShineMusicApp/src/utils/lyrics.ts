import type { ApiLyric } from '@/types/music'

/** One playback time may contain several original lines, but has one highlight target. */
export interface LyricLine {
  time: number
  text: string
  translatedText?: string
}

/** Select translations only through their explicit link; language alone is not a pairing. */
export function selectPlaybackLyrics(lyrics: readonly ApiLyric[]): {
  original: ApiLyric | null
  translation: ApiLyric | null
} {
  const originals = lyrics.filter((lyric) => lyric.role !== 'translation')
  const original = originals.find((lyric) => lyric.isDefault) ?? originals[0] ?? null
  if (!original) return { original: null, translation: null }
  const translation = lyrics.find((lyric) =>
    lyric.role === 'translation'
    && /^zh(?:-|$)/i.test(lyric.language ?? '')
    && lyric.translationOfLyricId?.toLowerCase() === original.id.toLowerCase(),
  ) ?? null
  return { original, translation }
}

/** Parse LRC at millisecond precision, apply offset, and group repeated timestamps. */
export function parseLyricLines(content: string, format: string): LyricLine[] {
  const rawLines = content.replace(/\r\n?/g, '\n').split('\n')
  if (format !== 'lrc') {
    return rawLines.map((text) => ({ time: -1, text: text.trim() })).filter((line) => line.text)
  }
  let offsetMs = 0
  for (const line of rawLines) {
    const offset = line.match(/^\s*\[offset:([+-]?\d+)\]\s*$/i)
    if (offset && Number.isFinite(Number(offset[1]))) offsetMs = Number(offset[1])
  }
  const timed = new Map<number, string[]>()
  const untimed: LyricLine[] = []
  for (const line of rawLines) {
    const prefix = line.match(/^\s*((?:\[\d+:[0-5]\d(?:[.:]\d{1,3})?\]\s*)+)/)
    if (!prefix) {
      const text = line.trim()
      // Metadata and malformed timestamp tags must never appear as sung words.
      if (text && !/^(?:\s*\[[a-zA-Z#][^\]]*\])+\s*$/.test(text) && !/^\s*\[[+\-\d]/.test(text)) {
        untimed.push({ time: -1, text })
      }
      continue
    }
    const text = line.slice(prefix[0].length).trim()
    for (const stamp of prefix[1].matchAll(/\[(\d+):([0-5]\d)(?:[.:](\d{1,3}))?\]/g)) {
      const timeMs = Number(stamp[1]) * 60_000 + Number(stamp[2]) * 1_000
        + Number((stamp[3] ?? '').padEnd(3, '0')) + offsetMs
      if (!Number.isFinite(timeMs)) continue
      const normalizedTime = Math.max(0, timeMs)
      const texts = timed.get(normalizedTime) ?? []
      if (text && !texts.includes(text)) texts.push(text)
      timed.set(normalizedTime, texts)
    }
  }
  return [
    ...untimed,
    ...[...timed].sort(([left], [right]) => left - right)
      .map(([timeMs, texts]) => ({ time: timeMs / 1_000, text: texts.join('\n') })),
  ]
}

/** Pair synchronized lines conservatively; pure text is displayed separately by the UI. */
export function buildBilingualLyricLines(original: ApiLyric | null, translation: ApiLyric | null): LyricLine[] {
  if (!original) return []
  const lines = parseLyricLines(original.content, original.format)
  if (!translation || original.format !== 'lrc' || translation.format !== 'lrc') return lines
  const translated = parseLyricLines(translation.content, translation.format).filter((line) => line.time >= 0)
  const timed = lines.filter((line) => line.time >= 0)
  const used = new Set<LyricLine>()
  for (const line of timed) {
    const exact = translated.find((candidate) => !used.has(candidate) && Math.abs(candidate.time - line.time) < 0.000_1)
    const nearby = translated.filter((candidate) => !used.has(candidate) && Math.abs(candidate.time - line.time) <= 0.03)
    const candidate = exact ?? (nearby.length === 1 ? nearby[0] : undefined)
    if (!candidate || !candidate.text) continue
    // A rounded timestamp close to two originals is ambiguous; exact matches remain safe.
    if (!exact && timed.filter((other) => Math.abs(other.time - candidate.time) <= 0.03).length !== 1) continue
    line.translatedText = candidate.text
    used.add(candidate)
  }
  return lines
}
