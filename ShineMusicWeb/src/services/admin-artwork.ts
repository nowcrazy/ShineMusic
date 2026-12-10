/**
 * 管理端封面图上传服务：把本地图片上传到后端并登记一条 Artwork 记录。
 *
 * 对齐后端 /api/v1/admin/artwork（POST，multipart/form-data，仅管理员）：
 * - 请求字段名固定为 "file"；
 * - 成功响应 { id, artworkUrl }，id 用于后续 PATCH 曲目/专辑/歌单的 artworkId。
 */
import { API_PREFIX } from './http'
import { uploadMultipart } from './files'
import { ApiArtworkUploadResultContract } from '@/types/api.validation.generated'

/** 上传封面后的返回：新封面 Id 与其读取地址（相对路径，显示时需经 resolveUrl 解析）。 */
export interface UploadArtworkResult {
  id: string // 新生成的 Artwork 记录 Id
  artworkUrl: string // 封面读取地址（/api/v1/artwork/{id}）
}

/**
 * 上传封面图片（浏览器已选文件路径、File 或 Blob）。
 * @param filePath 浏览器已选图片路径或 File/Blob
 * @returns 新封面的 Id 与读取地址
 * @throws 任何非 2xx 或网络失败时抛出带可读消息的 Error
 */
export function uploadArtwork(filePath: string | Blob): Promise<UploadArtworkResult> {
  return uploadMultipart(`${API_PREFIX}/admin/artwork`, ApiArtworkUploadResultContract, [{ field: 'file', source: filePath }])
}
