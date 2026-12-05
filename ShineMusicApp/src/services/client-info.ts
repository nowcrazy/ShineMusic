import { cachedPublicIpv4 } from './client-public-ip'
import { cachedLocalIpv4, cachedLocalIpv4s, cachedLocalIpProbe } from './client-local-ip'
import { cachedDirectIpProbe } from './client-direct-ip'

interface SystemDescription {
  brand?: string
  model?: string
  osName?: string
  osVersion?: string
  platform?: string
  system?: string
  appVersion?: string
}

/** 原生 HTTP 头必须是可打印 ASCII，不能因中文型号或控制字符导致请求失败。 */
function headerValue(value: unknown): string {
  return typeof value === 'string' ? value.replace(/[^\x20-\x7e]/g, ' ').replace(/\s+/g, ' ').trim() : ''
}

/** 自动描述当前客户端；不采集永久设备标识，不把手机浏览器当原生 App。 */
export function clientInfoHeaders(): Record<string, string> {
  const ipv4 = cachedPublicIpv4()
  const publicIpHeader: Record<string, string> = ipv4 ? { 'X-Client-Public-IPv4': ipv4 } : {}
  const localIpv4 = cachedLocalIpv4()
  if (localIpv4) publicIpHeader['X-Client-Local-IPv4'] = localIpv4
  const localAddresses = cachedLocalIpv4s()
  if (localAddresses.length) publicIpHeader['X-Client-Local-IPv4s'] = localAddresses.join(',')
  const direct = cachedDirectIpProbe()
  publicIpHeader['X-Client-Direct-IP-Status'] = direct.status
  if (direct.address) publicIpHeader['X-Client-Direct-IP'] = direct.address
  if (direct.checkedAt) publicIpHeader['X-Client-Direct-IP-Checked-At'] = direct.checkedAt
  if (direct.reason) publicIpHeader['X-Client-Direct-IP-Reason'] = direct.reason
  const local = cachedLocalIpProbe()
  publicIpHeader['X-Client-Local-IP-Status'] = local.status
  if (local.checkedAt) publicIpHeader['X-Client-Local-IP-Checked-At'] = local.checkedAt
  if (local.reason) publicIpHeader['X-Client-Local-IP-Reason'] = local.reason
  if (local.source) publicIpHeader['X-Client-Local-IP-Source'] = local.source
  // #ifdef H5
  return { 'X-Client-Type': 'web-app', 'X-Client-Platform': 'web', ...publicIpHeader }
  // #endif
  // #ifndef H5
  const headers: Record<string, string> = { 'X-Client-Type': 'app', 'X-Client-Platform': 'unknown', ...publicIpHeader }
  try {
    const info = uni.getSystemInfoSync() as SystemDescription
    const platform = [info.osName, info.platform, info.system].filter(Boolean).join(' ')
    if (/\bandroid\b/i.test(platform)) headers['X-Client-Platform'] = 'android'
    else if (/\b(?:ios|ipados|iphone|ipad)\b/i.test(platform)) headers['X-Client-Platform'] = 'ios'
    const device = [info.brand, info.model].map(headerValue).filter(Boolean).join(' ')
    const os = headerValue(info.system) || [info.osName || info.platform, info.osVersion].map(headerValue).filter(Boolean).join(' ')
    const description = [device, os].filter(Boolean).join(' - ').slice(0, 250)
    if (description) headers['X-Device-Info'] = description
    const version = headerValue(info.appVersion).slice(0, 40)
    if (version) headers['X-App-Version'] = version
  } catch {
    // 缺少系统 API 时保留 App / unknown，不阻断登录、上传或下载。
  }
  return headers
  // #endif
}
