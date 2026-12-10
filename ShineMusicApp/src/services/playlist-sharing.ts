import { t } from '@/locale'
import type { ApiPlaylistShare } from '@/types/api.generated'
import type { ApiPlaylistDetail } from '@/types/music'
import { mapTrack } from './catalog'
import { assertApiContextCurrent, captureApiContext, currentApiBase, currentApiOrigin, http } from './http'
import { ApiPlaylistDetailContract, ApiPlaylistShareContract } from './api-contracts'

/** HTTP 分享落点属于当前服务端实例，始终使用 Web 的 /share/playlist 路径。 */
export function playlistShareUrl(sharePath: string): string {
  if (!/^\/share\/playlist\/[A-Za-z0-9_-]+$/.test(sharePath)) throw new Error(t('playlistShare.shareFailed'))
  const link = new URL(sharePath, currentApiBase() || currentApiOrigin())
  if (link.protocol !== 'http:' && link.protocol !== 'https:') throw new Error(t('playlistShare.shareFailed'))
  return link.href
}

/** 只有已登录的歌单所有者可生成分享；此端点与共享只读读取分离。 */
export async function createPlaylistShare(playlistId: string) {
  const context = captureApiContext()
  const result = await http.post<ApiPlaylistShare>(
    `/api/v1/me/playlists/${encodeURIComponent(playlistId)}/share`,
    ApiPlaylistShareContract,
  )
  assertApiContextCurrent(context)
  return { ...result, url: playlistShareUrl(result.sharePath) }
}

/** 使用现有会话恢复与请求守卫，读取原歌单的最新可播放曲目和待补齐状态。 */
export async function getPlaylistShare(token: string) {
  const detail = await http.get<ApiPlaylistDetail>(`/api/v1/playlist-shares/${encodeURIComponent(token)}`, ApiPlaylistDetailContract)
  return { detail, tracks: detail.tracks.map(mapTrack) }
}
