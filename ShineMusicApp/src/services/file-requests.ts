/** App-owned file transport. Business modules supply endpoints, fields and validation. */
import { t } from '@/locale'
import { clientInfoHeaders } from './client-info'
import { getAccessToken } from './tokens'
import {
  ApiContextChangedError, ApiError, assertApiContextCurrent, assertApiRequestOrigin,
  captureApiContext, isApiContextCurrent, refreshAccessToken, resolveUrl, trackApiRequest,
  type ApiRequestContext,
} from './http'

function authHeaders(context: ApiRequestContext, target: string): Record<string, string> {
  assertApiRequestOrigin(context, target)
  const token = getAccessToken()
  return { ...clientInfoHeaders(), ...(token ? { Authorization: `Bearer ${token}` } : {}) }
}

/** Keep the original context through refresh and consumption of the response body. */
export async function withApiFetch<T>(
  path: string,
  options: RequestInit & { timeoutMs?: number; retry?: boolean },
  consume: (response: Response) => Promise<T>,
  context = captureApiContext(),
): Promise<T> {
  const target = resolveUrl(path)
  assertApiRequestOrigin(context, target)
  const { timeoutMs = 120000, retry = true, signal, ...init } = options
  const controller = new AbortController()
  const abort = () => controller.abort()
  signal?.addEventListener('abort', abort, { once: true })
  if (signal?.aborted) abort()
  const unregister = trackApiRequest(context, abort)
  const timeout = setTimeout(abort, timeoutMs)
  const send = () => {
    controller.signal.throwIfAborted()
    const headers = new Headers(init.headers)
    for (const [name, value] of Object.entries(authHeaders(context, target))) headers.set(name, value)
    return fetch(target, { ...init, headers, signal: controller.signal })
  }
  try {
    let response = await send()
    assertApiContextCurrent(context)
    if (response.status === 401 && retry && await refreshAccessToken()) {
      assertApiContextCurrent(context)
      response = await send()
      assertApiContextCurrent(context)
    }
    controller.signal.throwIfAborted()
    const result = await consume(response)
    assertApiContextCurrent(context)
    return result
  } catch (error) {
    assertApiContextCurrent(context)
    throw error
  } finally {
    clearTimeout(timeout)
    signal?.removeEventListener('abort', abort)
    unregister()
  }
}

interface UploadOptions {
  name: string
  filePath?: string | Blob
  files?: Array<{ name: string; uri: string }>
  formData?: Record<string, string>
  timeoutMs?: number
  retry?: boolean
  networkMessage?: string
  timeoutMessage?: string
  parseMessage?: string
}

function uploadBody<T>(status: number, raw: unknown, parseMessage?: string): T {
  let body: any
  try { body = typeof raw === 'string' ? JSON.parse(raw) : raw } catch {
    if (status >= 200 && status < 300) throw new Error(parseMessage || t('services.uploadResponseParseFailed'))
  }
  if (status < 200 || status >= 300) {
    const detail = body?.error
    throw new ApiError(status, detail?.code || (status === 413 ? 'upload_too_large' : 'internal_error'),
      detail?.message || t('services.uploadFailedWithStatus', { status }), detail?.traceId)
  }
  return body as T
}

/** Promise/abort bridge shared by uni upload and download. Late files are discarded. */
function fileTask<T>(
  context: ApiRequestContext,
  start: (resolve: (result: T) => void, reject: (error: unknown) => void) => { abort(): void },
  discard?: (result: T) => void,
): Promise<T> {
  return new Promise((resolve, reject) => {
    let settled = false
    let task: { abort(): void } | undefined
    let unregister: () => void = () => {}
    const finish = (result?: T, error?: unknown) => {
      if (settled) { if (result !== undefined) discard?.(result); return }
      settled = true
      unregister()
      if (!isApiContextCurrent(context)) {
        if (result !== undefined) discard?.(result)
        reject(new ApiContextChangedError())
      } else if (error !== undefined) reject(error)
      else resolve(result as T)
    }
    try {
      assertApiContextCurrent(context)
      task = start(result => finish(result), error => finish(undefined, error))
      unregister = trackApiRequest(context, () => {
        finish(undefined, new ApiContextChangedError())
        try { task?.abort() } catch { /* cancellation must still settle the promise */ }
      })
      if (settled) unregister()
    } catch (error) {
      finish(undefined, error)
    }
  })
}

/** Same-origin multipart upload; native paths and multi-file payloads stay with uni. */
export async function uploadApiFile<T>(path: string, options: UploadOptions, context = captureApiContext()): Promise<T> {
  const target = resolveUrl(path)
  // #ifdef H5
  if (options.files?.length) {
    assertApiRequestOrigin(context, target)
    const controller = new AbortController()
    const unregister = trackApiRequest(context, () => controller.abort())
    const timeout = setTimeout(() => controller.abort(), options.timeoutMs ?? 120000)
    try {
      const form = new FormData()
      for (const [name, value] of Object.entries(options.formData ?? {})) form.append(name, value)
      for (const file of options.files) {
        const source = await fetch(file.uri, { signal: controller.signal })
        const blob = await source.blob()
        assertApiContextCurrent(context)
        form.append(options.name, blob, file.name)
      }
      return await withApiFetch(path, {
        method: 'POST', body: form, signal: controller.signal,
        timeoutMs: options.timeoutMs, retry: options.retry,
      }, async response => uploadBody<T>(response.status, await response.text(), options.parseMessage), context)
    } catch (error) {
      assertApiContextCurrent(context)
      throw error
    } finally {
      clearTimeout(timeout)
      unregister()
    }
  }
  // #endif
  const send = () => {
    const header = authHeaders(context, target)
    return fileTask<UniApp.UploadFileSuccessCallbackResult>(context, (resolve, reject) => uni.uploadFile({
      url: target, name: options.name, filePath: options.filePath as string,
      files: options.files, formData: options.formData, header, timeout: options.timeoutMs ?? 120000,
      success: resolve,
      fail: error => reject(new ApiError(0, 'network_error',
        options.timeoutMessage && /timeout|timed out/i.test(error.errMsg || '') ? options.timeoutMessage :
          error.errMsg || options.networkMessage || t('services.networkError'))),
    }))
  }
  let response = await send()
  assertApiContextCurrent(context)
  if (response.statusCode === 401 && options.retry !== false && await refreshAccessToken()) {
    assertApiContextCurrent(context)
    response = await send()
    assertApiContextCurrent(context)
  }
  assertApiContextCurrent(context)
  return uploadBody<T>(response.statusCode, response.data, options.parseMessage)
}

/** Browser multipart transport also used for mixed audio/lyrics import batches. */
export function uploadApiForm<T>(path: string, form: FormData, context = captureApiContext()): Promise<T> {
  return withApiFetch(path, { method: 'POST', body: form }, async response =>
    uploadBody<T>(response.status, await response.text()), context)
}

/** Images use browser Blob loading on H5 and native file paths on App. */
export async function uploadApiImage<T>(path: string, filePath: string, name: string, filename: string): Promise<T> {
  const context = captureApiContext()
  // #ifdef H5
  const controller = new AbortController()
  const unregister = trackApiRequest(context, () => controller.abort())
  const timeout = setTimeout(() => controller.abort(), 120000)
  try {
    const source = await fetch(filePath, { signal: controller.signal })
    const blob = await source.blob()
    assertApiContextCurrent(context)
    const form = new FormData()
    form.append(name, blob, filename)
    return await uploadApiForm<T>(path, form, context)
  } catch (error) {
    assertApiContextCurrent(context)
    throw error
  } finally {
    clearTimeout(timeout)
    unregister()
  }
  // #endif
  // #ifndef H5
  return uploadApiFile<T>(path, { filePath, name }, context)
  // #endif
}

function discardDownload(result: UniApp.DownloadSuccessData): void {
  if (!result.tempFilePath) return
  // #ifdef APP-PLUS
  try { plus.io.resolveLocalFileSystemURL(result.tempFilePath, entry => entry.remove(() => {}, () => {}), () => {}) } catch { /* best effort */ }
  // #endif
}

/** Private native resources return a temporary path owned by the successful caller. */
export async function downloadApiFile(path: string, context = captureApiContext()): Promise<string> {
  const target = resolveUrl(path)
  const send = () => {
    const header = authHeaders(context, target)
    return fileTask<UniApp.DownloadSuccessData>(context, (resolve, reject) => uni.downloadFile({
      url: target, header, timeout: 120000, success: resolve, fail: reject,
    }), discardDownload)
  }
  let result = await send()
  try {
    assertApiContextCurrent(context)
    if (result.statusCode === 401) {
      discardDownload(result)
      result = { ...result, tempFilePath: '' }
      if (await refreshAccessToken()) {
        assertApiContextCurrent(context)
        result = await send()
      }
    }
    assertApiContextCurrent(context)
    if (result.statusCode !== 200 || !result.tempFilePath) {
      throw new ApiError(result.statusCode, 'download_failed', t('services.requestFailed', { status: result.statusCode }))
    }
    return result.tempFilePath
  } catch (error) {
    discardDownload(result)
    assertApiContextCurrent(context)
    throw error
  }
}
