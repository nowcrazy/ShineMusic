/**
 * 用户自定义图片主题服务：对接后端 /api/v1/me/theme 系列端点与远程同步编排。
 *
 * 端点契约：
 * - GET    /me/theme             读取当前用户自定义主题配置（未配置返回全空）
 * - POST   /me/theme/wallpaper   上传/更换壁纸（multipart，字段名 wallpaper，≤8MB，JPEG/PNG/WebP）
 * - GET    /me/theme/wallpaper   读取壁纸二进制（登录态；CSS 背景无法携带请求头，取回后转 objectURL）
 * - PUT    /me/theme             更新主题配置（色板/遮罩/启用开关）
 * - DELETE /me/theme             删除自定义主题（壁纸 + 配置，幂等）
 *
 * 多端同步：后端 enabled 是启用状态的唯一事实源。登录/会话恢复成功后由
 * session 模块调用 syncRemoteTheme()：远端启用 → 拉取配置与壁纸并应用；
 * 远端停用而本地处于 custom → 回退默认预设主题。
 */
import { API_PREFIX, assertApiContextCurrent, captureApiContext, http } from './http'
import { downloadApiFile, uploadApiImage, withApiFetch } from './file-requests'
import { contract } from './api-contracts'
import {
  applyCustomTheme,
  applyTheme,
  currentTheme,
  DEFAULT_THEME,
  MAX_MASK_OPACITY,
  resetCustomTheme,
  type CustomThemeConfig,
} from './theme'

/** 后端下发的自定义主题配置 DTO */
export interface ApiUserTheme {
  accent: string | null
  accent2: string | null
  accent3: string | null
  maskOpacity: number
  enabled: boolean
  wallpaperUrl: string | null
}

const UserThemeContract = contract.object<ApiUserTheme>({
  accent: { contract: contract.nullable(contract.string) },
  accent2: { contract: contract.nullable(contract.string) },
  accent3: { contract: contract.nullable(contract.string) },
  maskOpacity: { contract: contract.number },
  enabled: { contract: contract.boolean },
  wallpaperUrl: { contract: contract.nullable(contract.string) },
})

/** 读取当前用户自定义主题配置 */
export function fetchMyTheme(): Promise<ApiUserTheme> {
  return http.get<ApiUserTheme>(`${API_PREFIX}/me/theme`, UserThemeContract)
}

/**
 * 上传/更换壁纸。
 * @param filePath 本地图片临时路径（uni.chooseImage 返回的 tempFilePaths[0]）
 * @returns 上传成功后的完整主题配置
 *
 * 实现说明：
 * - H5 用原生 fetch + FormData（uni.uploadFile 对 blob: 临时路径的兼容性不稳，
 *   且其 fail 回调拿不到状态码）；由文件请求层统一处理鉴权、刷新与取消。
 * - 非 H5 仍走 uni.uploadFile（原生文件路径可用）。
 */
export function uploadWallpaper(filePath: string): Promise<ApiUserTheme> {
  return uploadApiImage(`${API_PREFIX}/me/theme/wallpaper`, UserThemeContract, filePath, 'wallpaper', 'wallpaper')
}

/** 更新主题配置（色板/遮罩/启用开关；颜色传 null 表示清除该槽位） */
export function updateThemeConfig(config: CustomThemeConfig): Promise<ApiUserTheme> {
  const mask = Math.max(0, Math.min(MAX_MASK_OPACITY, config.maskOpacity))
  return http.put<ApiUserTheme>(`${API_PREFIX}/me/theme`, UserThemeContract, {
    accent: config.accent,
    accent2: config.accent2,
    accent3: config.accent3,
    maskOpacity: mask,
    enabled: config.enabled,
  })
}

/** 删除自定义主题（服务端壁纸 + 配置；本地注入样式与缓存一并清理） */
export async function deleteMyTheme(): Promise<void> {
  await http.delete<void>(`${API_PREFIX}/me/theme`, contract.empty)
  resetCustomTheme()
}

/** 把后端 DTO 转为本地主题配置形态 */
function toConfig(remote: ApiUserTheme): CustomThemeConfig {
  const mask = Number.isFinite(remote.maskOpacity)
    ? Math.max(0, Math.min(MAX_MASK_OPACITY, remote.maskOpacity))
    : 0.45
  return {
    accent: remote.accent ?? null,
    accent2: remote.accent2 ?? null,
    accent3: remote.accent3 ?? null,
    maskOpacity: mask,
    enabled: remote.enabled,
  }
}

/**
 * 以当前登录态请求壁纸二进制并转为 objectURL（仅 H5、仅本次会话有效）。
 * 401 时走单飞刷新后重试一次（与 http 层行为对齐）。
 * 每次调用都会产生新的 objectURL，由调用方负责生命周期（传入 applyCustomTheme 会被接管）。
 * 失败（未登录/无壁纸/网络异常）返回 null，不抛错。
 */
export async function fetchWallpaperObjectUrl(): Promise<string | null> {
  const context = captureApiContext()
  try {
    // #ifdef H5
    if (typeof document === 'undefined') return null
    const blob = await withApiFetch(`${API_PREFIX}/me/theme/wallpaper`, {}, async response => {
      if (!response.ok) return null
      return response.blob()
    }, context)
    assertApiContextCurrent(context)
    return blob ? URL.createObjectURL(blob) : null
    // #endif
    // #ifndef H5
    return await downloadApiFile(`${API_PREFIX}/me/theme/wallpaper`, context)
    // #endif
  } catch {
    return null
  }
}

/**
 * 远程同步自定义主题（登录/会话恢复成功后调用；失败静默，不阻断启动）。
 * - 远端启用：拉取配置与壁纸并应用（账号多端同步的核心路径）；
 * - 远端停用而本地处于 custom：回退默认预设主题；
 * - 远端停用且本地非 custom：无动作（本地预设选择优先）。
 */
export async function syncRemoteTheme(): Promise<void> {
  const context = captureApiContext()
  try {
    const remote = await fetchMyTheme()
    assertApiContextCurrent(context)
    if (remote.enabled) {
      const wallpaperUrl = remote.wallpaperUrl ? await fetchWallpaperObjectUrl() : null
      assertApiContextCurrent(context)
      applyCustomTheme(toConfig(remote), wallpaperUrl)
    } else if (currentTheme.value === 'custom') {
      applyTheme(DEFAULT_THEME)
    }
  } catch {
    // 未登录/网络失败：保持本地状态不变
  }
}
