/** Historical service names and the closed values used by Web view models. */
import type { ApiLyric, ApiSongRequest } from './music'
import {
  ApiLyricContract as GeneratedLyricContract,
  ApiSongRequestContract as GeneratedSongRequestContract,
  type ApiContract,
} from './api.validation.generated'


export const ApiLyricContract: ApiContract<ApiLyric> = {
  check(value, path = '$') {
    GeneratedLyricContract.check(value, path)
    if (!['plain', 'lrc'].includes((value as ApiLyric).format)) throw new Error('Invalid lyric format')
  },
}

export const ApiSongRequestContract: ApiContract<ApiSongRequest> = {
  check(value, path = '$') {
    GeneratedSongRequestContract.check(value, path)
    if (!['open', 'planned', 'in_progress', 'fulfilled', 'declined', 'withdrawn'].includes((value as ApiSongRequest).status)) {
      throw new Error('Invalid song request status')
    }
  },
}
