/**
 * HTTP 基础设施工厂模块：基于 uni.request 封装，对接后端 /api/v1 REST 契约。
 *
 * 四大机制：
 * 1. baseURL 解析（resolveUrl）：
 *    - H5 开发环境默认使用相对路径，由 Vite devServer 代理转发到后端，天然避免浏览器跨域；
 *    - App 直连内置或用户自定义的服务器，正式包只接受 HTTPS。
 * 2. 鉴权头注入：默认每个请求附带 `Authorization: Bearer <accessToken>`，
 *    匿名接口（首页、目录、能力开关等）在调用时显式传入 withAuth = false；
 * 3. 401 单飞刷新与重试队列：收到 401 时调用 session 模块注册的 refreshHandler；
 *    刷新 Promise 单飞（并发 401 共享一次刷新），成功后原请求带 _retry 标记自动重放一次；
 * 4. ApiError：统一错误对象，携带 HTTP 状态码、后端错误码 code、消息与 traceId；
 *    uni.request 层网络不可达（DNS/断网/超时）时 status 为 0、code 为 'network_error'。
 */
import { t } from '@/locale'
import { clearTokens, getAccessToken, getRefreshToken } from './tokens'
import { clientInfoHeaders } from './client-info'
import { detectPublicIpv4 } from './client-public-ip'
import { detectLocalIpv4 } from './client-local-ip'
import { detectDirectIp } from './client-direct-ip'
import { parseHttpUrl, type HttpUrl } from './http-url'
import { ApiErrorDetailContract, parseApiErrorResponse, parseApiResponse, type ApiContract } from '@/types/api.validation.generated'

/** 后端 API 统一版本前缀，所有业务路径均以此开头，与后端路由 /api/v1 对齐 */
export const API_PREFIX = '/api/v1'
/**
 * 后端基础地址由 vite.config.ts 注入，发布包可用 SM_APP_RELEASE_ORIGIN 指定；
 * 为空串时 H5 走相对路径 + devServer 代理。
 * VITE_API_BASE_URL 仅作为兜底（特殊场景手动覆盖用），日常不要再改它。
 * 实际请求地址取 currentApiBase()：用户在设置页自定义的地址优先于构建期内置值。
 */
export const API_BASE_URL: string =
  typeof __SM_API_BASE__ !== 'undefined' ? __SM_API_BASE__ : (import.meta.env.VITE_API_BASE_URL ?? '')

/** 用户自定义服务器地址的本地存储键（设置页写入；删除该键即恢复内置地址） */
export const SERVER_BASE_STORAGE_KEY = 'sm-server-base'
export const requireHttps = typeof __SM_REQUIRE_HTTPS__ !== 'undefined' && __SM_REQUIRE_HTTPS__

/** 正式版手输域名默认 HTTPS，升级前保存的无协议地址不能自动迁移到新来源。 */
function normalizeServerBase(raw: string, fromStorage = false): string {
  const trimmed = raw.trim()
  if (!trimmed) return ''
  if (requireHttps && fromStorage && !/^https:\/\//i.test(trimmed)) return ''
  const candidate = /^https?:\/\//i.test(trimmed) ? trimmed : `${requireHttps ? 'https' : 'http'}://${trimmed}`
  let parsed: HttpUrl
  try {
    parsed = parseHttpUrl(candidate)
  } catch {
    throw new Error(t('services.invalidServerAddress'))
  }
  if ((requireHttps ? parsed.protocol !== 'https:' : !['http:', 'https:'].includes(parsed.protocol)) ||
      parsed.username || parsed.password ||
      (parsed.pathname !== '/' && parsed.pathname !== '') || parsed.search || parsed.hash) {
    throw new Error(t('services.serverOriginOnly'))
  }
  return parsed.origin
}

/** 运行时覆盖地址：设置页保存后立即生效，无需重启 App */
let overrideBase = ''
try {
  const saved = uni.getStorageSync(SERVER_BASE_STORAGE_KEY)
  if (typeof saved === 'string' && saved.trim()) overrideBase = normalizeServerBase(saved, true)
} catch {
  // 本地存储不可用时静默降级，走构建期内置地址
}

/** 当前生效的服务器地址：用户自定义 > 构建期内置 */
export function currentApiBase(): string {
  return overrideBase || API_BASE_URL.replace(/\/+$/, '')
}

export function currentApiOrigin(): string {
  return contextOrigin(currentApiBase())
}

/** 读取用户自定义地址（设置页回显用），未自定义时为空串 */
export function getApiBaseOverride(): string {
  return overrideBase
}

export interface ApiRequestContext {
  readonly revision: number
  readonly base: string
  readonly origin: string
  readonly userId: string | null
  readonly scope: string
}

export interface ApiContextChange {
  readonly reason: 'origin' | 'user' | 'session'
  readonly previous: ApiRequestContext
  readonly current: ApiRequestContext
}

let apiRevision = 0
let apiUserId: string | null = null
const contextListeners = new Set<(change: ApiContextChange) => void>()
const activeRequests = new Map<number, { revision: number; cancel: () => void }>()
let requestId = 0

function contextOrigin(base: string): string {
  if (!base) {
    // H5 relative requests are same-origin and use the proxy; browser origin is their trust boundary.
    try { return typeof location !== 'undefined' ? location.origin : '(relative)' } catch { return '(relative)' }
  }
  try { return parseHttpUrl(base).origin } catch { return base.replace(/\/+$/, '') }
}

function makeApiContext(): ApiRequestContext {
  const base = currentApiBase()
  const origin = contextOrigin(base)
  return Object.freeze({
    revision: apiRevision,
    base,
    origin,
    userId: apiUserId,
    scope: `${origin}|${apiUserId ?? 'anonymous'}`,
  })
}

/** Capture the server/user boundary before starting any asynchronous work. */
export function captureApiContext(): ApiRequestContext {
  return makeApiContext()
}

export function isApiContextCurrent(context: ApiRequestContext): boolean {
  return context.revision === apiRevision
}

export class ApiContextChangedError extends Error {
  readonly code = 'api_context_changed'
  constructor() {
    super(t('services.apiContextChanged'))
    this.name = 'ApiContextChangedError'
  }
}

export function assertApiContextCurrent(context: ApiRequestContext): void {
  if (!isApiContextCurrent(context)) throw new ApiContextChangedError()
}

/** Reject an absolute URL outside the server captured for this operation. */
export function assertApiRequestOrigin(context: ApiRequestContext, url: string): void {
  const target = parseHttpUrl(url, context.base || (typeof location !== 'undefined' ? location.origin : undefined))
  if (target.origin !== context.origin) {
    throw new ApiError(0, 'untrusted_origin', t('services.untrustedOrigin'))
  }
  assertApiContextCurrent(context)
  assertSessionAvailable()
}

/** Abort work that belongs to an older server/account before listeners can start new requests. */
export function trackApiRequest(context: ApiRequestContext, cancel: () => void): () => void {
  assertApiContextCurrent(context)
  const id = ++requestId
  activeRequests.set(id, { revision: context.revision, cancel })
  return () => activeRequests.delete(id)
}

export function subscribeApiContextChange(listener: (change: ApiContextChange) => void): () => void {
  contextListeners.add(listener)
  return () => contextListeners.delete(listener)
}

function changeApiContext(reason: ApiContextChange['reason'], update: () => void, clearCredentials = false) {
  const previous = makeApiContext()
  update()
  apiRevision += 1
  if (clearCredentials) clearTokens()
  const current = makeApiContext()
  for (const [id, request] of activeRequests) {
    if (request.revision === previous.revision) {
      activeRequests.delete(id)
      try { request.cancel() } catch { /* cancellation must not block isolation */ }
    }
  }
  const change = Object.freeze({ reason, previous, current })
  for (const listener of [...contextListeners]) {
    try { listener(change) } catch (error) { console.error('API context reset failed', error) }
  }
}

/** Associate subsequent user API work and persisted state with the authenticated server user. */
export function setApiUserId(userId: string | null): void {
  const normalized = userId?.trim() || null
  if (normalized === apiUserId) return
  changeApiContext('user', () => { apiUserId = normalized })
}

/** Every authentication boundary invalidates pending work, including while still anonymous. */
export function invalidateApiSession(): void {
  changeApiContext('session', () => { apiUserId = null })
}

/**
 * 保存用户自定义服务器地址（设置页调用）：立即生效并持久化到本地存储。
 * @param url 形如 http://域名或IP:端口；传空串清除自定义、恢复内置地址
 */
export function setApiBaseOverride(url: string) {
  const nextBase = normalizeServerBase(url)
  if (nextBase === overrideBase) return
  const previousOrigin = currentApiOrigin()
  const nextOrigin = contextOrigin(nextBase || API_BASE_URL.replace(/\/+$/, ''))
  if (nextOrigin !== previousOrigin) {
    changeApiContext('origin', () => { overrideBase = nextBase; apiUserId = null }, true)
  } else {
    overrideBase = nextBase
  }
  try {
    if (overrideBase) uni.setStorageSync(SERVER_BASE_STORAGE_KEY, overrideBase)
    else uni.removeStorageSync(SERVER_BASE_STORAGE_KEY)
  } catch {
    // 持久化失败不阻断：本次会话内已生效
  }
}
/** 单次请求超时（毫秒）：避免弱网/后端无响应时请求长时间挂起 */
const REQUEST_TIMEOUT_MS = 15000

/**
 * 统一 API 错误类型。
 * 业务代码可据此区分网络错误（status === 0）、HTTP 错误（4xx/5xx），
 * 并可用 traceId 向后端日志定位单次请求。
 */
export class ApiError extends Error {
  constructor(
    /** HTTP 状态码；0 表示请求未到达后端（网络层失败） */
    public readonly status: number,
    /** 机器可读错误码：优先取后端 error.code，缺省为 internal_error / network_error */
    public readonly code: string,
    message: string,
    /** 后端链路追踪 ID，便于排查；网络错误时不存在 */
    public readonly traceId?: string,
  ) {
    super(message)
    this.name = 'ApiError'
  }
}

/** Invalid wire data never reaches callers or appears in user-facing errors. */
export function invalidApiResponse(status: number): ApiError {
  return new ApiError(status, 'invalid_response', t('services.invalidResponse'))
}

export function apiErrorFromResponse(status: number, raw: unknown): ApiError {
  try {
    const detail = parseApiErrorResponse(raw, ApiErrorDetailContract)
    return new ApiError(status, detail.code, detail.message, detail.traceId)
  } catch {
    return invalidApiResponse(status)
  }
}

/** A 204 has no envelope; its caller must explicitly expect an empty response. */
export function decodeApiResponse<T>(status: number, raw: unknown, schema: ApiContract<T>): T {
  if (status < 200 || status >= 300) throw apiErrorFromResponse(status, raw)
  try {
    if (status === 204) {
      if (raw !== undefined && raw !== null && raw !== '') throw invalidApiResponse(status)
      schema.check(undefined)
      return undefined as T
    }
    return parseApiResponse(raw, schema)
  } catch {
    throw invalidApiResponse(status)
  }
}

type HttpMethod = 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'

interface RequestOptions {
  // 匿名接口可不附带凭证；默认附带
  withAuth?: boolean
  // 内部：401 后是否允许刷新重试
  _retry?: boolean
  // 覆盖默认超时（毫秒）；外部平台解析等慢接口使用
  timeoutMs?: number
}

/**
 * 把后端相对路径解析为可请求的完整 URL。
 * - 已是 http(s) 绝对地址的原样返回（封面等可能由后端给出绝对地址）；
 * - 有生效地址（用户自定义或构建期内置）时拼接为绝对地址（自动去掉末尾斜杠避免双斜杠）；
 * - 未配置时 H5 直接返回相对路径走 Vite 代理；非 H5 环境无法解析，告警后仍返回相对路径。
 * @param path 后端返回的相对路径或任意 http(s) URL
 * @returns 解析后的请求地址
 */
export function resolveUrl(path: string): string {
  if (/^https?:\/\//i.test(path)) return path
  const base = currentApiBase()
  if (base) return `${base.replace(/\/$/, '')}${path}`
  // #ifdef H5
  return path
  // #endif
  // #ifndef H5
  console.warn('未配置 VITE_API_BASE_URL，非 H5 环境无法访问相对接口路径')
  return path
  // #endif
}


/**
 * 执行单次 uni.request（Promise 化），负责内容类型与鉴权头注入。
 * @param method HTTP 方法
 * @param url 已解析的完整地址
 * @param data 请求体（GET 不发送 body）
 * @param withAuth 是否注入 Authorization 头
 * @returns resolve 为 { status, data }（HTTP 错误状态也在此返回，由上层统一抛错）；
 *          reject 仅发生在 uni.request 网络层失败，包装为 ApiError(0, 'network_error')
 */
function sendRequest(method: HttpMethod, url: string, data: unknown, withAuth: boolean, context: ApiRequestContext, timeoutMs?: number) {
  return new Promise<{ status: number; data: unknown }>((resolve, reject) => {
    let settled = false
    let unregister: () => void = () => {}
    const finish = <T>(handler: (value: T) => void, value: T) => {
      if (settled) return
      settled = true
      unregister()
      if (!isApiContextCurrent(context)) {
        reject(new ApiContextChangedError())
        return
      }
      handler(value)
    }
    const header: Record<string, string> = clientInfoHeaders()
    if (data !== undefined && method !== 'GET') header['Content-Type'] = 'application/json'
    let target: HttpUrl
    try {
      target = parseHttpUrl(url, context.base || (typeof location !== 'undefined' ? location.origin : undefined))
    } catch {
      reject(new ApiError(0, 'invalid_url', t('services.invalidRequestUrl')))
      return
    }
    if (target.origin !== context.origin) {
      reject(new ApiError(0, 'untrusted_origin', t('services.untrustedOrigin')))
      return
    }
    const token = getAccessToken()
    if (withAuth && token) header.Authorization = `Bearer ${token}`
    let task: ReturnType<typeof uni.request> | undefined
    try {
      assertApiContextCurrent(context)
      task = uni.request({
      url: target.href,
      method: method as any,
      data: data as AnyObject | undefined,
      header,
      timeout: timeoutMs ?? REQUEST_TIMEOUT_MS,
      success: ({ statusCode, data: body }) => finish(resolve, { status: statusCode, data: body }),
      fail: (error) => finish(reject, new ApiError(0, 'network_error', error.errMsg || t('services.networkError'))),
    })
      unregister = trackApiRequest(context, () => {
        task?.abort?.()
        finish(reject, new ApiContextChangedError())
      })
      if (settled) unregister()
    } catch (error) {
      reject(error)
    }
  })
}

// 由 session 模块注册：401 时用 refresh token 换新 access token。
let refreshHandler: (() => Promise<boolean>) | null = null
let authRequestGuard: (() => boolean) | null = null
let authenticationFailureHandler: (() => void) | null = null
let authenticationUnavailableHandler: (() => void) | null = null

export function setAuthenticationFailureHandler(handler: () => void): void {
  authenticationFailureHandler = handler
}

export function setAuthenticationUnavailableHandler(handler: () => void): void {
  authenticationUnavailableHandler = handler
}

export function setAuthRequestGuard(guard: () => boolean): void {
  authRequestGuard = guard
}

function assertSessionAvailable(): void {
  if (authRequestGuard && !authRequestGuard()) {
    throw new ApiError(0, 'session_unavailable', t('services.sessionUnavailable'))
  }
}
/**
 * 注册令牌刷新处理器（由 session 模块在初始化时调用）。
 * 处理器需返回布尔结果：true 表示刷新成功（可重试原请求），false 表示刷新失败（应放弃）。
 * @param handler 刷新回调，内部负责单飞去重与令牌落盘
 */
export function setRefreshHandler(handler: () => Promise<boolean>) {
  refreshHandler = handler
}

/**
 * 主动触发一次令牌刷新（单飞去重由 session 端的 handler 保证）。
 * 供绕过 uni.request 的请求路径（如文件上传、blob 拉取）在收到 401 时复用刷新机制。
 * @returns 是否刷新成功（未注册处理器或无 refresh token 时为 false）
 */
export async function refreshAccessToken(): Promise<boolean> {
  if (!refreshHandler || !getRefreshToken()) {
    if (getAccessToken()) authenticationFailureHandler?.()
    return false
  }
  return refreshHandler()
}

/**
 * 核心请求函数：发送 HTTP 请求并处理 401 自动刷新重试与错误归一化。
 *
 * 处理流程：
 * 1. 发送请求；
 * 2. 若响应为 401、此前未重试过、请求带鉴权、本地存在 refresh token 且已注册刷新器，
 *    则调用刷新器；刷新成功后以 _retry: true 递归重放同一请求（只重试一次）；
 * 3. 非 2xx 响应校验统一错误外壳并抛出 ApiError；
 * 4. 成功响应解包并以调用方显式提供的契约校验，204 只允许空响应契约。
 * @param method HTTP 方法
 * @param path 以 /api/v1 开头的接口路径（或经 resolveUrl 兼容的地址）
 * @param data 请求体数据，GET/DELETE 不传
 * @param options.withAuth 是否附带鉴权头（默认 true）；options._retry 为内部重试标记
 * @returns 响应体（类型由调用方按后端 DTO 指定）
 * @throws {ApiError} 非 2xx 响应或网络失败时抛出
 */
export async function request<T>(
  method: HttpMethod,
  path: string,
  schema: ApiContract<T>,
  data?: unknown,
  options: RequestOptions = {},
): Promise<T> {
  const context = captureApiContext()
  const { withAuth = true, _retry = false, timeoutMs } = options
  // /me is the authentication probe used to recover an unavailable session.
  if (withAuth && path !== `${API_PREFIX}/me`) assertSessionAvailable()
  let response: { status: number; data: unknown }
  try {
    if (method !== 'GET') {
      // 探测可能跨过登出/切服；恢复后重新检查原有请求边界，避免旧写操作发送。
      const targetUrl = resolveUrl(path)
      let target: HttpUrl
      try {
        target = parseHttpUrl(targetUrl, context.base || (typeof location !== 'undefined' ? location.origin : undefined))
      } catch {
        throw new ApiError(0, 'invalid_url', t('services.invalidRequestUrl'))
      }
      if (target.origin !== context.origin) throw new ApiError(0, 'untrusted_origin', t('services.untrustedOrigin'))
      await Promise.all([detectPublicIpv4(), detectLocalIpv4(), detectDirectIp()])
      assertApiContextCurrent(context)
      if (withAuth && path !== `${API_PREFIX}/me`) assertSessionAvailable()
    }
    response = await sendRequest(method, resolveUrl(path), data, withAuth, context, timeoutMs)
  } catch (error) {
    if (withAuth && isApiContextCurrent(context) && error instanceof ApiError && error.code === 'network_error') {
      authenticationUnavailableHandler?.()
    }
    throw error
  }
  const { status, data: body } = response
  assertApiContextCurrent(context)
  const failure = status < 200 || status >= 300 ? apiErrorFromResponse(status, body) : null
  if (failure?.code === 'invalid_response') throw failure

  if (status === 401 && !_retry && withAuth && getRefreshToken() && refreshHandler) {
    const refreshed = await refreshHandler()
    assertApiContextCurrent(context)
    if (refreshed) {
      return request<T>(method, path, schema, data, { withAuth, _retry: true, timeoutMs })
    }
  }

  if (failure) {
    if (status === 401 && withAuth) authenticationFailureHandler?.()
    if (status >= 500 && withAuth) authenticationUnavailableHandler?.()
    throw failure
  }

  return decodeApiResponse(status, body, schema)
}

/**
 * HTTP 动词快捷方法集合。
 * - 每次调用必须提供响应契约；get/delete 在契约后传 withAuth。
 * - post/put/patch 在契约后传请求体与 withAuth。
 * 路径均为以 /api/v1 开头的后端相对路径。
 */
export const http = {
  get: <T>(path: string, schema: ApiContract<T>, withAuth = true, timeoutMs?: number) =>
    request<T>('GET', path, schema, undefined, { withAuth, timeoutMs }),
  post: <T>(path: string, schema: ApiContract<T>, body?: unknown, withAuth = true) =>
    request<T>('POST', path, schema, body ?? {}, { withAuth }),
  put: <T>(path: string, schema: ApiContract<T>, body?: unknown, withAuth = true) =>
    request<T>('PUT', path, schema, body ?? {}, { withAuth }),
  patch: <T>(path: string, schema: ApiContract<T>, body?: unknown, withAuth = true) =>
    request<T>('PATCH', path, schema, body ?? {}, { withAuth }),
  delete: <T>(path: string, schema: ApiContract<T>, withAuth = true) => request<T>('DELETE', path, schema, undefined, { withAuth }),
}
