/** 将采集事实显示为状态；空历史记录不推断为失败或浏览器限制。 */
const statusLabels: Record<string, string> = {
  success: '已获取', not_detected: '未检测', not_configured: '未配置',
  unsupported: '当前平台不支持', unavailable: '未取得地址', timeout: '检测超时', failed: '检测失败',
}
const reasonLabels: Record<string, string> = {
  api_unavailable: '采集接口不可用', no_candidate: '未提供可用内网地址',
  address_not_exposed: '浏览器未公开地址', timeout: '请求超时',
  probe_error: '采集异常', network_error: '网络请求失败', http_error: '检测服务响应异常',
  invalid_response: '检测服务返回无效结果', invalid_configuration: '检测地址配置无效',
  network_changed: '检测期间网络变化', invalid_token: '探测凭据无效或已过期',
  invalid_address: '地址格式无效', invalid_status: '采集状态无效',
}
export function probeStatusLabel(status?: string | null, value?: string | null): string {
  if (!status) return value ? '已记录（旧版）' : '历史未记录'
  return statusLabels[status] ?? '未知状态'
}
export function probeReasonLabel(reason?: string | null): string {
  return reason ? reasonLabels[reason] ?? '采集未完成' : ''
}
export function localIpSourceLabel(source?: string | null): string {
  return ({ webrtc: '浏览器', android_interface: 'Android 网卡', client_reported: '客户端上报' } as Record<string, string>)[source ?? ''] ?? ''
}

/** 优先显示多地址记录；旧数据仅展示当时保存的单地址，不推断网卡类型。 */
export function localIpAddresses(row: { localIpv4s?: string[] | null; localIpv4?: string | null }): string[] {
  const values = row.localIpv4s?.length ? row.localIpv4s : row.localIpv4 ? [row.localIpv4] : []
  return [...new Set(values)]
}
