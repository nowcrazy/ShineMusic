import { cachedPublicIpv4 } from './client-public-ip'
import { cachedLocalIpv4, cachedLocalIpv4s, cachedLocalIpProbe } from './client-local-ip'
import { cachedDirectIpProbe } from './client-direct-ip'

/** 请求描述只用于日志；平台与入口分开，手机浏览器也属于 Web。 */
export function clientInfoHeaders(): Record<string, string> {
  const headers: Record<string, string> = { 'X-Client-Type': 'web-admin', 'X-Client-Platform': 'web' }
  const ipv4 = cachedPublicIpv4()
  if (ipv4) headers['X-Client-Public-IPv4'] = ipv4
  const localIpv4 = cachedLocalIpv4()
  if (localIpv4) headers['X-Client-Local-IPv4'] = localIpv4
  const localAddresses = cachedLocalIpv4s()
  if (localAddresses.length) headers['X-Client-Local-IPv4s'] = localAddresses.join(',')
  const direct = cachedDirectIpProbe()
  headers['X-Client-Direct-IP-Status'] = direct.status
  if (direct.address) headers['X-Client-Direct-IP'] = direct.address
  if (direct.checkedAt) headers['X-Client-Direct-IP-Checked-At'] = direct.checkedAt
  if (direct.reason) headers['X-Client-Direct-IP-Reason'] = direct.reason
  const local = cachedLocalIpProbe()
  headers['X-Client-Local-IP-Status'] = local.status
  if (local.checkedAt) headers['X-Client-Local-IP-Checked-At'] = local.checkedAt
  if (local.reason) headers['X-Client-Local-IP-Reason'] = local.reason
  if (local.source) headers['X-Client-Local-IP-Source'] = local.source
  return headers
}
