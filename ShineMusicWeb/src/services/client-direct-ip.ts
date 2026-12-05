import {
  cachedPublicIpv4Probe,
  detectPublicIpv4,
  invalidatePublicIpv4,
  type PublicIpv4Probe,
} from './client-public-ip'

/** 当前网络的公网出口快照；沿用现有公网 IPv4 探测，不另行访问业务 API。 */
export type DirectIpProbe = PublicIpv4Probe

export const cachedDirectIpProbe = cachedPublicIpv4Probe
export const invalidateDirectIp = invalidatePublicIpv4

/** 与 public IPv4 检测共享同一个请求、缓存和采样时间。 */
export async function detectDirectIp(): Promise<DirectIpProbe> {
  await detectPublicIpv4()
  return cachedPublicIpv4Probe()
}
