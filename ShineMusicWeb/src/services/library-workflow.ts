import type { ApiLibraryWorkflowPage, ApiLibraryWorkflowReview, ApiLibraryWorkflowSettings } from '@/types/api.generated'
import { API_PREFIX, downloadBlob, http } from './http'

function pageQuery(status: string | undefined, page: number, pageSize: number) {
  const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (status) params.set('status', status)
  return params.toString()
}

export function getAdminLibraryCandidates(status = 'pending', page = 1, pageSize = 20) {
  return http.get<ApiLibraryWorkflowPage<ApiLibraryWorkflowReview>>(
    `${API_PREFIX}/admin/library-candidates?${pageQuery(status, page, pageSize)}`,
  )
}

export function getAdminLibraryCandidateSettings() {
  return http.get<ApiLibraryWorkflowSettings>(`${API_PREFIX}/admin/library-candidates/settings`)
}

export function getAdminLibraryCandidate(id: string) {
  return http.get<ApiLibraryWorkflowReview>(`${API_PREFIX}/admin/library-candidates/${encodeURIComponent(id)}`)
}

export function resolveAdminLibraryCandidate(id: string, decision: 'approve' | 'separate' | 'reject', reason?: string) {
  return http.post<void>(`${API_PREFIX}/admin/library-candidates/${encodeURIComponent(id)}/resolve`, { decision, reason })
}

/** <audio> cannot set Authorization, so fetch and return an object URL instead of putting a token in the URL. */
export async function fetchAdminLibraryCandidateAudio(id: string): Promise<Blob> {
  return downloadBlob(`${API_PREFIX}/admin/library-candidates/${encodeURIComponent(id)}/stream?format=aac`)
}
