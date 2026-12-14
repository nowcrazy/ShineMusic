import { API_PREFIX, request } from './http'
import { contract } from '@/types/api.validation.generated'

export interface SourcePlaybackStatus {
  enabled: boolean
  sources: string[]
  cache: { entries: number; bytes: number; maxBytes: number }
  verification: string
}

const statusContract = contract.object<SourcePlaybackStatus>({
  enabled: { contract: contract.boolean },
  sources: { contract: contract.array(contract.string) },
  cache: { contract: contract.object({
    entries: { contract: contract.number },
    bytes: { contract: contract.number },
    maxBytes: { contract: contract.number },
  }) },
  verification: { contract: contract.string },
})

/** Configuration and cache usage only; does not probe external provider health. */
export function getSourcePlaybackStatus(): Promise<SourcePlaybackStatus> {
  return request('GET', `${API_PREFIX}/admin/source-playback/status`, statusContract)
}

export function clearSourcePlaybackCache(): Promise<SourcePlaybackStatus> {
  return request('DELETE', `${API_PREFIX}/admin/source-playback/cache`, statusContract)
}
