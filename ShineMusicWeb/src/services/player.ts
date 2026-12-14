/** Web 后台单例播放器。会话只用于换取短时曲目票据，浏览器直接按需加载音频。 */
import { reactive, readonly } from 'vue'
import type { Track } from '@/types/music'
import { assertSessionRevisionCurrent, captureSessionRevision, fetchWithSession, readJsonResponse } from './http'
import { contract } from '@/types/api.validation.generated'

export type PlayMode = 'order' | 'shuffle' | 'one'
const state = reactive({
  currentTrack: null as Track | null,
  queue: [] as Track[],
  queueIndex: -1,
  currentTime: 0,
  duration: 0,
  isPlaying: false,
  isLoading: false,
  audioError: false,
  errorMessage: '',
  playMode: 'order' as PlayMode,
})
const playbackTicketContract = contract.object<{ ticket: string; expiresInSeconds: number }>({
  ticket: { contract: contract.string },
  expiresInSeconds: { contract: contract.number },
})
let audio: HTMLAudioElement | null = null
let controller: AbortController | null = null
let generation = 0
let wantsPlayback = false
let playAttempt = 0
let renewAt = 0
let compatible = false
let awaitingMetadata = false

function releaseMedia() {
  controller?.abort()
  awaitingMetadata = false
  ++playAttempt
  controller = null
  if (audio) {
    // Detach callbacks before releasing the old element: queued events cannot update a new track.
    audio.onplaying = audio.onpause = audio.onwaiting = audio.onended = null
    audio.ontimeupdate = audio.onloadedmetadata = audio.onerror = null
    audio.pause()
    audio.removeAttribute('src')
    audio.load()
    audio = null
  }
}
function fail(error: unknown) {
  wantsPlayback = false
  state.isPlaying = false
  state.isLoading = false
  state.audioError = true
  state.errorMessage = error instanceof Error ? error.message : '音频播放失败，请重试'
}
async function startAudio(element: HTMLAudioElement, attempt: number) {
  const playback = ++playAttempt
  state.isLoading = true
  try {
    await element.play()
    if (attempt !== generation || element !== audio || playback !== playAttempt) return
    if (!wantsPlayback) { element.pause(); return }
    state.isPlaying = true
    state.isLoading = false
  } catch (error) {
    if (attempt !== generation || element !== audio || playback !== playAttempt || !wantsPlayback) return
    // A media failure also rejects play(). Only one of these events may switch the source.
    if (element.error || (error as Error)?.name === 'NotSupportedError') recoverMedia(element.error?.code ?? 4)
    else fail(error)
  }
}
function recoverMedia(code?: number) {
  const track = state.currentTrack
  if (track && wantsPlayback) {
    if (Date.now() >= renewAt) return void loadTrack(track, compatible)
    if (!compatible && (code === 3 || code === 4)) return void loadTrack(track, true)
  }
  fail(new Error('音频无法解码或播放，请重试'))
}
async function loadTrack(track: Track, useAac = false, autoplay = true) {
  const attempt = ++generation
  const revision = captureSessionRevision()
  releaseMedia()
  awaitingMetadata = true
  const request = new AbortController()
  controller = request
  state.audioError = false
  state.errorMessage = ''
  state.isLoading = true
  state.isPlaying = false
  wantsPlayback = autoplay
  compatible = useAac
  try {
    const streamUrl = new URL(track.audioUrl, window.location.origin)
    streamUrl.search = ''
    streamUrl.hash = ''
    if (streamUrl.pathname !== `/api/v1/tracks/${encodeURIComponent(track.id)}/stream`)
      throw new Error('音频播放地址无效')
    const ticketUrl = new URL('playback-ticket', streamUrl)
    const ticketResponse = await fetchWithSession(ticketUrl.toString(), {
      method: 'POST', signal: request.signal, redirect: 'error',
    }, revision)
    const ticket = await readJsonResponse(ticketResponse, playbackTicketContract, revision)
    assertSessionRevisionCurrent(revision)
    if (attempt !== generation) return
    if (!ticket.ticket.trim() || ticket.expiresInSeconds <= 0) throw new Error('播放授权已过期，请重试')
    renewAt = Date.now() + ticket.expiresInSeconds * 1000
    controller = null
    const element = new Audio()
    audio = element
    const current = () => attempt === generation && audio === element
    element.preload = 'auto'
    element.crossOrigin = 'anonymous'
    element.onloadedmetadata = () => {
      if (!current()) return
      if (Number.isFinite(element.duration) && element.duration > 0) state.duration = element.duration
      // The user may have moved the slider while the ticket or metadata was loading.
      if (awaitingMetadata && state.currentTime > 0) {
        if (state.duration > 0) state.currentTime = Math.min(state.currentTime, Math.max(0, state.duration - 0.1))
        element.currentTime = state.currentTime
      }
      awaitingMetadata = false
    }
    element.ontimeupdate = () => { if (current() && !awaitingMetadata) state.currentTime = element.currentTime || 0 }
    element.onplaying = () => {
      if (!current()) return
      if (!wantsPlayback) { element.pause(); return }
      state.isPlaying = true
      state.isLoading = false
    }
    element.onpause = () => {
      if (!current() || !element.paused || element.error) return
      wantsPlayback = false
      ++playAttempt
      state.isPlaying = false
      state.isLoading = false
    }
    element.onwaiting = () => { if (current() && wantsPlayback) state.isLoading = true }
    element.onerror = () => { if (current()) recoverMedia(element.error?.code) }
    element.onended = () => { if (current()) handleEnded() }
    if (useAac) streamUrl.searchParams.set('format', 'aac')
    streamUrl.searchParams.set('ticket', ticket.ticket)
    element.src = streamUrl.toString()
    if (wantsPlayback) await startAudio(element, attempt)
    else state.isLoading = false
  } catch (error) {
    if (attempt === generation) {
      releaseMedia()
      fail(error)
    }
  }
}

export function playTrack(track: Track, queue?: readonly Track[]) {
  const nextQueue = queue?.length ? [...queue] : [...state.queue]
  let index = nextQueue.findIndex(item => item.id === track.id)
  if (index < 0) { nextQueue.push(track); index = nextQueue.length - 1 }
  state.queue = nextQueue
  state.queueIndex = index
  state.currentTrack = track
  state.currentTime = 0
  state.duration = track.duration || 0
  void loadTrack(track)
}
export function playQueue(tracks: readonly Track[], startIndex = 0) {
  if (tracks[startIndex]) playTrack(tracks[startIndex], tracks)
}
/** 追加时保留当前音频与播放进度，按曲目 ID 跳过已有项。 */
export function enqueueTracks(tracks: readonly Track[]): number {
  const ids = new Set(state.queue.map(track => track.id))
  const additions = tracks.filter(track => {
    if (ids.has(track.id)) return false
    ids.add(track.id)
    return true
  })
  if (!additions.length) return 0
  state.queue = [...state.queue, ...additions]
  if (!state.currentTrack) playFromQueue(0)
  return additions.length
}
export function togglePlayback() {
  const track = state.currentTrack
  if (!track) return
  if (wantsPlayback && (state.isPlaying || state.isLoading)) {
    wantsPlayback = false
    audio?.pause()
    state.isPlaying = false
    ++playAttempt
    state.isLoading = false
    return
  }
  wantsPlayback = true
  const replay = state.duration > 0 && state.currentTime >= state.duration - 0.1
  if (replay) state.currentTime = 0
  if (!audio || state.audioError || Date.now() >= renewAt) {
    void loadTrack(track, compatible)
  } else {
    if (replay && !awaitingMetadata) audio.currentTime = 0
    void startAudio(audio, generation)
  }
}
function randomOtherIndex() {
  const length = state.queue.length
  return length > 1 ? (state.queueIndex + 1 + Math.floor(Math.random() * (length - 1))) % length : 0
}
function handleEnded() {
  state.isPlaying = false
  state.isLoading = false
  wantsPlayback = false
  if (state.playMode === 'one') {
    state.currentTime = 0
    if (state.currentTrack && Date.now() >= renewAt) void loadTrack(state.currentTrack, compatible)
    else if (audio) { audio.currentTime = 0; wantsPlayback = true; void startAudio(audio, generation) }
  } else if (state.playMode === 'shuffle' && state.queue.length > 1) {
    playFromQueue(randomOtherIndex())
  } else if (state.queueIndex < state.queue.length - 1) {
    playFromQueue(state.queueIndex + 1)
  }
}
export function playFromQueue(index: number) {
  const track = state.queue[index]
  if (track) playTrack(track, state.queue)
}
export function nextTrack() {
  if (state.queue.length) playFromQueue(state.playMode === 'shuffle' ? randomOtherIndex() : (state.queueIndex + 1) % state.queue.length)
}
export function previousTrack() {
  if (state.queue.length) playFromQueue((state.queueIndex - 1 + state.queue.length) % state.queue.length)
}
export function cyclePlayMode() {
  const modes: PlayMode[] = ['order', 'shuffle', 'one']
  setPlayMode(modes[(modes.indexOf(state.playMode) + 1) % modes.length])
}
export function setPlayMode(mode: PlayMode): void {
  state.playMode = mode
}
export function seek(seconds: number) {
  if (!state.currentTrack || !Number.isFinite(seconds) || state.duration <= 0) return
  const value = Math.max(0, Math.min(seconds, state.duration))
  if (awaitingMetadata) {
    state.currentTime = value
    return
  }
  if (!audio) return
  if (Date.now() >= renewAt) {
    state.currentTime = value
    void loadTrack(state.currentTrack, compatible, wantsPlayback)
    return
  }
  try { audio.currentTime = value; state.currentTime = value } catch { /* 元数据未就绪时保持当前进度。 */ }
}
export function stopPlayback() {
  wantsPlayback = false
  audio?.pause()
  if (audio) { try { audio.currentTime = 0 } catch { /* ignore */ } }
  // Invalidate pending loads as well as stopping an already playing element.
  ++generation
  releaseMedia()
  state.currentTime = 0
  state.isPlaying = false
  state.isLoading = false
}
/** 会话变化或关闭播放栏时清理全部资源；不持久化其他账号的播放现场。 */
export function clearPlayer() {
  stopPlayback()
  state.currentTrack = null
  state.queue = []
  state.queueIndex = -1
  state.duration = 0
  state.audioError = false
  state.errorMessage = ''
  state.playMode = 'order'
}
export function removeFromQueue(trackId: string) {
  if (state.currentTrack?.id === trackId) {
    stopPlayback()
    state.currentTrack = null
    state.duration = 0
    state.audioError = false
    state.errorMessage = ''
  }
  state.queue = state.queue.filter(track => track.id !== trackId)
  state.queueIndex = state.currentTrack ? state.queue.findIndex(track => track.id === state.currentTrack?.id) : -1
}
export function usePlayer() {
  return { state: readonly(state), playTrack, playQueue, togglePlayback, nextTrack, previousTrack,
    playFromQueue, enqueueTracks, cyclePlayMode, setPlayMode, seek, stopPlayback, clearPlayer, removeFromQueue }
}
