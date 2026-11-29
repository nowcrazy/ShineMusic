interface ClientDescription {
  clientPlatform?: string | null
  clientType?: string | null
  deviceInfo?: string | null
}

/** 仅为没有新字段的历史记录使用已保存的入口/设备信息作兼容展示。 */
export function clientPlatformLabel(client: ClientDescription, system = false): string {
  if (system) return '系统'
  const platform = client.clientPlatform?.toLowerCase()
  if (platform) return ({ web: 'Web', android: 'Android', ios: 'iOS', unknown: '未知' } as Record<string, string>)[platform] ?? '未知'
  if (client.clientType === 'web-admin' || client.clientType === 'web-app') return 'Web'
  if (client.clientType === 'app') {
    if (/\bandroid\b/i.test(client.deviceInfo ?? '')) return 'Android'
    if (/\b(?:ios|ipados|iphone|ipad)\b/i.test(client.deviceInfo ?? '')) return 'iOS'
  }
  return '未知'
}
