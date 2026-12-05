/** Browser files are resolved locally, without API credentials. */
export const browserFileRegistry = new Map<string, File>()

export async function resolveBrowserFile(source: string | Blob, signal?: AbortSignal): Promise<Blob> {
  signal?.throwIfAborted()
  if (source instanceof Blob) return source
  const registered = browserFileRegistry.get(source)
  if (registered) return registered
  if (source.startsWith('blob:') || source.startsWith('data:')) {
    const response = await fetch(source, { signal })
    if (!response.ok) throw new Error(`无法读取本地文件：${source}`)
    return response.blob()
  }
  throw new Error(`无法读取本地文件：${source}`)
}
