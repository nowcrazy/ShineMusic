import { cachedPublicIpv4 } from './client-public-ip'
import { cachedLocalIpv4 } from './client-local-ip'

/** 请求描述只用于日志；平台与入口分开，手机浏览器也属于 Web。 */
export function clientInfoHeaders(): Record<string, string> {
  const headers: Record<string, string> = { 'X-Client-Type': 'web-admin', 'X-Client-Platform': 'web' }
  const ipv4 = cachedPublicIpv4()
  if (ipv4) headers['X-Client-Public-IPv4'] = ipv4
  const localIpv4 = cachedLocalIpv4()
  if (localIpv4) headers['X-Client-Local-IPv4'] = localIpv4
  return headers
}
