/** Web multipart transport; authentication and retries stay in the HTTP layer. */
import { resolveBrowserFile } from '@/platform/files'
import type { ApiContract } from '@/types/api.validation.generated'
import { assertAuthenticatedRequestAllowed, assertSessionRevisionCurrent, captureSessionRevision,
  fetchWithSession, readJsonResponse, resolveUrl } from './http'

export interface MultipartFile {
  field: string
  source: string | Blob
  filename?: string
}

export async function uploadMultipart<T>(
  path: string,
  valueContract: ApiContract<T>,
  files: MultipartFile[],
  fields: Record<string, string> = {},
  revision = captureSessionRevision(),
  signal?: AbortSignal,
  idempotencyKey?: string,
): Promise<T> {
  assertSessionRevisionCurrent(revision)
  assertAuthenticatedRequestAllowed()
  const url = resolveUrl(path)
  const form = new FormData()
  for (const [name, value] of Object.entries(fields)) form.append(name, value)
  for (const entry of files) {
    const file = await resolveBrowserFile(entry.source, signal)
    assertSessionRevisionCurrent(revision)
    form.append(entry.field, file, entry.filename ?? (file instanceof File ? file.name : 'upload.bin'))
  }
  const headers = idempotencyKey ? { 'Idempotency-Key': idempotencyKey } : undefined
  const response = await fetchWithSession(url, { method: 'POST', body: form, signal, headers }, revision)
  return readJsonResponse(response, valueContract, revision)
}
