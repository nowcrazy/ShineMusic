/** Runtime contracts and historical names used by App services. */
import {
  ApiContractError, ApiLyricContract as GeneratedLyricContract,
  ApiSongRequestContract as GeneratedSongRequestContract, contract, type ApiContract,
} from '@/types/api.validation.generated'
import type { ApiLyric, ApiSongRequest, LyricFormat, SongRequestStatus } from '@/types/music'

export * from '@/types/api.validation.generated'
export {
  ApiAuthTokenContract as ApiAuthTokensContract,
  ApiCurrentUserContract as ApiMeContract,
  ApiMusicHomeContract as ApiMusicHomeFeedContract,
  ApiSystemCapabilitiesContract as ApiCapabilitiesContract,
  ApiTrackCommentContract as ApiCommentContract,
  ApiListeningHistoryItemContract as ApiHistoryItemContract,
  ApiUserSummaryContract as ApiUserBriefContract,
  ApiFollowStatusContract as ApiFollowStateContract,
  ApiUploadPrecheckResponseContract as ApiPrecheckResponseContract,
} from '@/types/api.validation.generated'

/** Keep existing mutable-array service signatures while checking every entry. */
export function arrayContract<T>(item: ApiContract<T>): ApiContract<T[]> {
  return { check: contract.array(item).check }
}

export function stringEnumContract<T extends string>(values: readonly T[]): ApiContract<T> {
  return {
    check(value, path = '$') {
      if (typeof value !== 'string' || !values.some(candidate => candidate === value)) {
        throw new ApiContractError(path, 'supported string value')
      }
    },
  }
}

const lyricFields = contract.object<ApiLyric>({
  format: { contract: stringEnumContract<LyricFormat>(['plain', 'lrc']) },
})
export const ApiLyricContract: ApiContract<ApiLyric> = {
  check(value, path) { GeneratedLyricContract.check(value, path); lyricFields.check(value, path) },
}
const songRequestFields = contract.object<ApiSongRequest>({
  status: { contract: stringEnumContract<SongRequestStatus>(['open', 'planned', 'in_progress', 'fulfilled', 'declined', 'withdrawn']) },
})
export const ApiSongRequestContract: ApiContract<ApiSongRequest> = {
  check(value, path) { GeneratedSongRequestContract.check(value, path); songRequestFields.check(value, path) },
}
