/**
 * 个人资料服务：昵称修改、头像上传/删除、密码修改。
 *
 * 对齐后端 /api/v1/me 下的端点：
 * - PATCH  /me          修改展示昵称
 * - POST   /me/avatar   上传/更换头像（multipart，字段名 avatar，≤2MB，JPEG/PNG/WebP）
 * - GET    /me/avatar   读取当前用户头像（鉴权）
 * - DELETE /me/avatar   删除头像
 * - POST   /me/password 修改登录密码（旧密码 + 新密码）
 *
 * 头像走 uni.uploadFile（multipart/form-data）；其余为 JSON 请求经 http 层。
 * 上传成功直接用返回的头像 URL 更新会话；图片由 services/avatar 带鉴权下载，
 * 资料页、抽屉和首页同步更新（不能直接给 image 使用受保护的 /me/avatar URL）。
 */
import { API_PREFIX, http } from './http'
import { uploadApiImage } from './file-requests'
import type { ApiMe } from '@/types/music'
import { ApiMeContract, contract } from './api-contracts'

const AvatarUploadContract = contract.object<{ avatarUrl: string }>({
  avatarUrl: { contract: contract.string },
})

/** 修改展示昵称（1-100 字符）。返回更新后的用户资料。 */
export function updateDisplayName(displayName: string): Promise<ApiMe> {
  return http.patch<ApiMe>(`${API_PREFIX}/me`, ApiMeContract, { displayName })
}

/**
 * 上传/更换头像。
 * @param filePath 本地图片路径（建议先经 utils/image-compress 压缩到 512px）
 * @returns 上传成功响应 { avatarUrl }（带版本参数）
 *
 * 认证、401 刷新和会话切换保护统一交由文件请求层处理。
 */
export function uploadAvatar(filePath: string): Promise<{ avatarUrl: string }> {
  return uploadApiImage(`${API_PREFIX}/me/avatar`, AvatarUploadContract, filePath, 'avatar', 'avatar.jpg')
}

/** 删除当前头像（幂等：无头像也返回成功）。 */
export function deleteAvatar(): Promise<void> {
  return http.delete<void>(`${API_PREFIX}/me/avatar`, contract.empty)
}

/**
 * 修改登录密码（需提供当前密码；新密码强度由服务端 Identity 策略校验）。
 * 成功后当前会话保持有效，无需重新登录。
 */
export function changePassword(currentPassword: string, newPassword: string): Promise<void> {
  return http.post<void>(`${API_PREFIX}/me/password`, contract.empty, { currentPassword, newPassword })
}
