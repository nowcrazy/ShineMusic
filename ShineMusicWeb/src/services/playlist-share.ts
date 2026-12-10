import type { ApiPlaylistDetail } from '@/types/music'
import type { ApiPlaylistShare } from '@/types/api.generated'
import { API_PREFIX, assertSessionRevisionCurrent, captureSessionRevision, currentApiBase, http } from './http'
import { ApiPlaylistDetailContract, ApiPlaylistShareContract } from '@/types/api.validation.generated'

export type PlaylistShareResult = ApiPlaylistShare

interface HostsConfig {
  server?: { origin?: string; apiOrigin?: string; appApiOrigin?: string; webOrigin?: string }
}

// Private local configuration is optional in a clean checkout such as CI.
const hostsFiles = import.meta.glob<string>('../../../config/hosts.json', { query: '?raw', import: 'default', eager: true })
const hostsText = Object.values(hostsFiles)[0] ?? '{}'

/** Dev requests use the Web proxy; links must still identify the configured API instance. */
export function playlistShareLink(sharePath: string): string {
  if (!/^\/share\/playlist\/[A-Za-z0-9_-]+$/.test(sharePath)) throw new Error('歌单分享路径无效')
  const server = (JSON.parse(hostsText) as HostsConfig).server ?? {}
  const configuredOrigin = server.origin || server.apiOrigin || server.appApiOrigin || server.webOrigin
  const base = currentApiBase() || import.meta.env.VITE_API_BASE_URL || configuredOrigin || window.location.origin
  const url = new URL(base, window.location.origin)
  if (!/^https?:$/.test(url.protocol) || url.username || url.password) throw new Error('系统分享地址配置无效')
  return new URL(sharePath, url.origin).href
}

/** Owner-only on the server; callers offer this only for the current user's own playlists. */
export async function createPlaylistShare(playlistId: string): Promise<PlaylistShareResult> {
  return http.post<PlaylistShareResult>(`${API_PREFIX}/me/playlists/${encodeURIComponent(playlistId)}/share`, ApiPlaylistShareContract)
}

/** Uses the existing authenticated PlaylistDetailDto, including published tracks and pending rows. */
export async function getPlaylistShare(token: string): Promise<ApiPlaylistDetail> {
  const revision = captureSessionRevision()
  const detail = await http.get<ApiPlaylistDetail>(`${API_PREFIX}/playlist-shares/${encodeURIComponent(token)}`, ApiPlaylistDetailContract)
  assertSessionRevisionCurrent(revision)
  return detail
}
