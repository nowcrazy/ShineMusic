import type { ApiLyric } from '@/types/music'

export interface LyricLine {
  /** Playback position in seconds, including the LRC offset. */
  time: number
  text: string
  translatedText?: string
  /** Effective position of the translation actually matched, in seconds. */
  translationTime?: number
}

export interface BilingualLyricPair {
  original: ApiLyric
  translation: ApiLyric
}

/** Trust explicit language tags; infer only unlabelled lyrics from their sung text. */
export function isChineseLyric(lyric: Pick<ApiLyric, 'language' | 'content' | 'format'>): boolean {
  const language = lyric.language?.trim().toLowerCase().replace(/_/g, '-') ?? ''
  if (/^(?:zh|zho|chi|cmn|yue|wuu|hak|nan|gan|hsn|cdo|cjy|cpx|czh|czo|mnp)(?:-|$)/.test(language)
    || ['中文', '汉语', '漢語', '普通话', '普通話', '粤语', '粵語', '国语', '國語'].includes(language)) return true
  if (language && !/^(?:und|unknown)(?:-|$)/.test(language)) return false
  const text = lyric.format === 'lrc' ? parseLrc(lyric.content).map((line) => line.text).join('\n') : lyric.content
  // Japanese and Korean can contain many Han characters; do not infer Chinese for them.
  if (/[\p{Script=Hiragana}\p{Script=Katakana}\p{Script=Hangul}]/u.test(text)) return false
  const han = text.match(/\p{Script=Han}/gu)?.length ?? 0
  const letters = text.match(/\p{L}/gu)?.length ?? 0
  return han > 0 && han * 2 > letters
}

function isLinkedTranslation(original: ApiLyric, translation: ApiLyric): boolean {
  return !!original.id && !!original.trackId
    && original.role !== 'translation' && translation.role === 'translation'
    && translation.translationOfLyricId?.toLowerCase() === original.id.toLowerCase()
    && translation.trackId.toLowerCase() === original.trackId.toLowerCase()
}

/** Offer explicit non-Chinese originals with Chinese translations; Chinese songs stay monolingual. */
export function getBilingualLyricPairs(lyrics: readonly ApiLyric[]): BilingualLyricPair[] {
  const originals = lyrics.filter((lyric) => lyric.role !== 'translation' && lyric.content.trim() && !isChineseLyric(lyric))
  const pairs: BilingualLyricPair[] = []
  for (const translation of lyrics) {
    if (translation.role !== 'translation' || !translation.content.trim() || !isChineseLyric(translation)) continue
    const original = originals.find((candidate) => isLinkedTranslation(candidate, translation))
    if (original) pairs.push({ original, translation })
  }
  return pairs.sort((left, right) =>
    Number(right.original.isDefault) - Number(left.original.isDefault),
  )
}

/** Parse standard LRC; metadata and malformed timestamps are ignored. */
export function parseLrc(content: string): LyricLine[] {
  const lines: LyricLine[] = []
  let offset = 0
  const source = content.replace(/^\uFEFF/, '').split(/\r\n?|\n/)
  // A file-wide offset applies even when the tag follows the lyrics; last valid tag wins.
  for (const row of source) {
    const match = /^\s*\[offset:([+-]?\d+)\]\s*$/i.exec(row)
    if (match && Number.isFinite(Number(match[1]))) offset = Number(match[1]) / 1000
  }
  for (const row of source) {
    const times: number[] = []
    let rest = row.trimStart()
    while (true) {
      const match = /^\[(\d+):(\d{2})(?:\.(\d{1,3}))?\]/.exec(rest)
      if (!match) break
      const seconds = Number(match[2])
      const time = Number(match[1]) * 60 + seconds + Number(`0.${match[3] ?? '0'}`)
      if (seconds < 60 && Number.isFinite(time)) times.push(time)
      rest = rest.slice(match[0].length)
    }
    // Do not display broken timestamp prefixes as lyric text.
    if (/^\[\d[^\]]*\]/.test(rest)) continue
    for (const time of times) lines.push({ time: Math.max(0, time + offset), text: rest })
  }
  return lines.sort((a, b) => a.time - b.time)
}

/** One highlight target per effective millisecond, preserving all original text. */
function groupLrcLines(content: string): LyricLine[] {
  const grouped = new Map<number, LyricLine>()
  for (const line of parseLrc(content)) {
    const timestamp = Math.round(line.time * 1_000)
    const previous = grouped.get(timestamp)
    if (previous) previous.text += `\n${line.text}`
    else grouped.set(timestamp, { ...line })
  }
  return [...grouped.values()]
}

/** Attach a linked translation without changing the original lyric's playback timeline. */
export function buildBilingualLyricLines(original: ApiLyric | null, translation: ApiLyric | null): LyricLine[] {
  if (!original || original.format !== 'lrc') return []
  const lines = groupLrcLines(original.content)
  if (!translation || translation.format !== 'lrc' || !isLinkedTranslation(original, translation)) return lines
  const translated = groupLrcLines(translation.content).filter((line) => line.text.trim())
  const originalTimes = lines.map((line) => Math.round(line.time * 1_000))
  const translatedTimes = translated.map((line) => Math.round(line.time * 1_000))
  const used = new Set<number>()
  for (let index = 0; index < lines.length; index++) {
    const timestamp = originalTimes[index]!
    const exact = translatedTimes.findIndex((time, candidate) => time === timestamp && !used.has(candidate))
    let match = exact
    if (match < 0) {
      const nearby = translatedTimes.flatMap((time, candidate) =>
        !used.has(candidate) && Math.abs(time - timestamp) <= 30 ? [candidate] : [],
      )
      if (nearby.length !== 1) continue
      const candidate = nearby[0]!
      // A rounded timestamp near multiple originals must not be assigned by array order.
      if (originalTimes.filter((time) => Math.abs(time - translatedTimes[candidate]!) <= 30).length !== 1) continue
      match = candidate
    }
    lines[index]!.translatedText = translated[match]!.text
    lines[index]!.translationTime = translated[match]!.time
    used.add(match)
  }
  return lines
}

/** Last row at or before the supplied time; -1 before the first row or for invalid time. */
export function findActiveLyricIndex(lines: readonly LyricLine[], time: number): number {
  if (!Number.isFinite(time)) return -1
  let low = 0
  let high = lines.length
  while (low < high) {
    const middle = low + Math.floor((high - low) / 2)
    if (lines[middle]!.time <= time) low = middle + 1
    else high = middle
  }
  return low - 1
}
