/** 歌单解析、整单创建并下载及独立下载队列；外部和系统分享链接均由服务端识别。 */
import type {
  ApiPlaylistDownloadQueue,
  ApiPlaylistImportParseResponse,
  ApiPlaylistImportResponse,
  ApiPlaylistRematch,
} from '@/types/api.generated'
import { request } from './http'
import { ApiPlaylistDownloadQueueContract, ApiPlaylistImportParseResponseContract, ApiPlaylistImportResponseContract, ApiPlaylistRematchContract } from './api-contracts'

export type { ApiPlaylistImportPreviewTrack } from '@/types/api.generated'
export type ApiPlaylistImportParse = ApiPlaylistImportParseResponse
export type ApiPlaylistImportResult = ApiPlaylistImportResponse

/** 解析歌单预览，包含仅下载所需的 snapshotId。 */
export async function parsePlaylistImport(url: string): Promise<ApiPlaylistImportParse> {
  return request<ApiPlaylistImportParse>('POST', '/api/v1/me/playlist-imports/parse', ApiPlaylistImportParseResponseContract, { url }, { timeoutMs: 60000 })
}

/** 创建完整歌单；只补齐缺失歌曲，已匹配歌曲直接关联。 */
export async function importPlaylist(url: string, name?: string, downloadMissing = true): Promise<ApiPlaylistImportResult> {
  return request<ApiPlaylistImportResult>('POST', '/api/v1/me/playlist-imports/import', ApiPlaylistImportResponseContract, { url, name, downloadMissing }, { timeoutMs: 180000 })
}

/** 仅将预览中明确选中的缺失歌曲排队，不创建歌单。 */
export async function queuePlaylistDownloads(url: string, selectedIndices: number[], snapshotId?: string | null) {
  return request<ApiPlaylistDownloadQueue>('POST', '/api/v1/me/playlist-imports/queue', ApiPlaylistDownloadQueueContract, {
    url, selectedIndices, snapshotId,
  }, { timeoutMs: 120000 })
}

/** 重新匹配并补齐自己歌单的未完成条目。 */
export async function rematchPlaylist(playlistId: string) {
  return request<ApiPlaylistRematch>('POST', `/api/v1/me/playlist-imports/playlists/${encodeURIComponent(playlistId)}/rematch`, ApiPlaylistRematchContract, undefined, { timeoutMs: 120000 })
}
