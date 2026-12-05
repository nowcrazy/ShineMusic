/** Presentation labels and tones for song-request pages. */
import { t } from '@/locale'
import type { SongRequestStatus } from '@/types/music'

/** 时间线事件类型的本地化标签 */
export const SONG_REQUEST_EVENT_LABEL: Record<string, string> = {
  submitted: t('requests.eventSubmitted'),
  planned: t('requests.eventPlanned'),
  in_progress: t('requests.eventStarted'),
  fulfilled: t('requests.eventFulfilled'),
  declined: t('requests.eventDeclined'),
  withdrawn: t('requests.eventWithdrawn'),
  reopened: t('requests.eventReopened'),
}

/**
 * 点歌请求状态的本地化标签与样式色调映射，供 UI 展示使用。
 */
export const SONG_REQUEST_STATUS: Record<SongRequestStatus, { label: string; tone: string }> = {
  open: { label: t('requests.statusLabelOpen'), tone: 'open' },
  planned: { label: t('requests.statusLabelPlanned'), tone: 'planned' },
  in_progress: { label: t('requests.statusLabelInProgress'), tone: 'progress' },
  fulfilled: { label: t('requests.statusLabelFulfilled'), tone: 'fulfilled' },
  declined: { label: t('requests.statusLabelDeclined'), tone: 'declined' },
  withdrawn: { label: t('requests.statusLabelWithdrawn'), tone: 'withdrawn' },
}
