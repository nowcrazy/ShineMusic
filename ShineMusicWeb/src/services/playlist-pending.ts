/** Pending rows never count as published/playable tracks, including downloaded rows awaiting review. */
export interface PendingStatusMeta {
  label: string
  type: 'primary' | 'warning' | 'info' | 'danger' | 'success'
  active: boolean
  hint: string
}

export const PENDING_STATUS_META: Record<string, PendingStatusMeta> = {
  pending: { label: '排队中', type: 'warning', active: true, hint: '等待后台搜索音源' },
  downloading: { label: '下载中', type: 'primary', active: true, hint: '后台正在下载或处理音频' },
  needs_review: { label: '待审核', type: 'info', active: false, hint: '已处理，身份、版本、元数据或发布校验仍需确认，尚不可播放' },
  no_source: { label: '无音源', type: 'danger', active: false, hint: '尚未找到符合要求的音源' },
  failed: { label: '失败', type: 'danger', active: false, hint: '下载、音频校验或导入处理失败' },
  rejected: { label: '已拒绝', type: 'info', active: false, hint: '审核未通过，未发布到曲库' },
  skipped: { label: '未下载', type: 'info', active: false, hint: '尚未加入下载队列，可重新补齐' },
}

export function playlistPendingStatus(status: string): PendingStatusMeta {
  return PENDING_STATUS_META[status] ?? { label: status || '未知', type: 'info', active: false, hint: '曲目尚未入库' }
}
