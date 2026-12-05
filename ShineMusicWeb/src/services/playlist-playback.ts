import type { ApiTrack } from '@/types/music'
import { mapTrack } from './catalog'
import { playQueue, setPlayMode, togglePlayback, usePlayer } from './player'

function hasPlaylistQueue(tracks: readonly ApiTrack[]): boolean {
  const { state } = usePlayer()
  return state.queue.length === tracks.length
    && state.queue.every((item, position) => item.id === tracks[position]?.id)
}

export function isPlaylistTrackPlaying(track: ApiTrack, tracks: readonly ApiTrack[]): boolean {
  const { state } = usePlayer()
  return state.currentTrack?.id === track.id && hasPlaylistQueue(tracks)
    && (state.isPlaying || state.isLoading)
}

/** 显式选择歌单的顺序/随机播放，避免沿用上一次的单曲循环。 */
export function playPlaylist(tracks: readonly ApiTrack[], mode: 'order' | 'shuffle' = 'order'): void {
  if (!tracks.length) return
  setPlayMode(mode)
  const startIndex = mode === 'shuffle' ? Math.floor(Math.random() * tracks.length) : 0
  playQueue(tracks.map(mapTrack), startIndex)
}

/** 单曲操作也携带完整歌单，确保下一首继续在当前歌单中播放。 */
export function playPlaylistTrack(track: ApiTrack, tracks: readonly ApiTrack[]): void {
  const index = tracks.findIndex(item => item.id === track.id)
  if (index < 0) return
  const { state } = usePlayer()
  if (state.currentTrack?.id === track.id && hasPlaylistQueue(tracks)) togglePlayback()
  else playQueue(tracks.map(mapTrack), index)
}
