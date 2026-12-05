/** 管理员查看和维护用户个人歌单；普通用户仍通过 /me/playlists 访问自己的歌单。 */
import type {
  ApiAdminPlaylistDetail,
  ApiAdminPlaylistSummary,
  ApiPageResult,
  ApiUpdateAdminPlaylist,
} from '@/types/music'
import { API_PREFIX, http } from './http'

export interface AdminPlaylistQuery {
  q?: string
  userId?: string
  page?: number
  pageSize?: number
}

export function getAdminPlaylists(query: AdminPlaylistQuery = {}): Promise<ApiPageResult<ApiAdminPlaylistSummary>> {
  const params = new URLSearchParams()
  if (query.q?.trim()) params.set('q', query.q.trim())
  if (query.userId) params.set('userId', query.userId)
  params.set('page', String(query.page ?? 1))
  params.set('pageSize', String(query.pageSize ?? 100))
  return http.get(`${API_PREFIX}/admin/playlists?${params.toString()}`)
}

export function getAdminPlaylist(playlistId: string): Promise<ApiAdminPlaylistDetail> {
  return http.get(`${API_PREFIX}/admin/playlists/${encodeURIComponent(playlistId)}`)
}

export function updateAdminPlaylist(playlistId: string, input: ApiUpdateAdminPlaylist): Promise<void> {
  return http.patch(`${API_PREFIX}/admin/playlists/${encodeURIComponent(playlistId)}`, input)
}

export function deleteAdminPlaylist(playlistId: string): Promise<void> {
  return http.delete(`${API_PREFIX}/admin/playlists/${encodeURIComponent(playlistId)}`)
}

export function removeAdminPlaylistTrack(playlistId: string, trackId: string): Promise<void> {
  return http.delete(`${API_PREFIX}/admin/playlists/${encodeURIComponent(playlistId)}/tracks/${encodeURIComponent(trackId)}`)
}

export function removeAdminPlaylistPendingTrack(playlistId: string, pendingId: string): Promise<void> {
  return http.delete(`${API_PREFIX}/admin/playlists/${encodeURIComponent(playlistId)}/pending/${encodeURIComponent(pendingId)}`)
}
