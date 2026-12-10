import type { ApiLibraryWorkflowPage, ApiLibraryWorkflowReview, ApiLibraryWorkflowSettings } from '@/types/api.generated'
import { API_PREFIX, downloadBlob, http } from './http'
import { ApiLibraryWorkflowPageContract, ApiLibraryWorkflowReviewContract, ApiLibraryWorkflowSettingsContract } from '@/types/api.validation.generated'

function pageQuery(status: string | undefined, page: number, pageSize: number) {
  const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (status) params.set('status', status)
  return params.toString()
}

export function getAdminLibraryCandidates(status = 'pending', page = 1, pageSize = 20) {
  return http.get<ApiLibraryWorkflowPage<ApiLibraryWorkflowReview>>(
    `${API_PREFIX}/admin/library-candidates?${pageQuery(status, page, pageSize)}`,
    ApiLibraryWorkflowPageContract(ApiLibraryWorkflowReviewContract),
  )
}

export function getAdminLibraryCandidateSettings() {
  return http.get<ApiLibraryWorkflowSettings>(`${API_PREFIX}/admin/library-candidates/settings`, ApiLibraryWorkflowSettingsContract)
}

export function getAdminLibraryCandidate(id: string) {
  return http.get<ApiLibraryWorkflowReview>(`${API_PREFIX}/admin/library-candidates/${encodeURIComponent(id)}`, ApiLibraryWorkflowReviewContract)
}

export async function resolveAdminLibraryCandidate(id: string, decision: 'approve' | 'separate' | 'reject', reason?: string): Promise<void> {
  await http.post(`${API_PREFIX}/admin/library-candidates/${encodeURIComponent(id)}/resolve`, ApiLibraryWorkflowReviewContract, { decision, reason })
}

/** <audio> cannot set Authorization, so fetch and return an object URL instead of putting a token in the URL. */
export async function fetchAdminLibraryCandidateAudio(id: string): Promise<Blob> {
  return downloadBlob(`${API_PREFIX}/admin/library-candidates/${encodeURIComponent(id)}/stream?format=aac`)
}
