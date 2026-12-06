/** Keep login redirects inside this Web application and away from the login page itself. */
export function safeLoginRedirect(value: unknown): string | null {
  if (typeof value !== 'string' || !value.startsWith('/') || value.startsWith('//')
    || /[\\\u0000-\u0020]/.test(value)) return null
  try {
    const url = new URL(value, 'https://redirect.invalid')
    if (url.origin !== 'https://redirect.invalid' || /^\/login\/?$/i.test(url.pathname)) return null
    return `${url.pathname}${url.search}${url.hash}`
  } catch {
    return null
  }
}

/** Ordinary accounts may sign in here only to return to a playlist share. */
export function shareLoginRedirect(value: unknown): string | null {
  const redirect = safeLoginRedirect(value)
  return redirect && /^\/share\/playlist\/[A-Za-z0-9_-]+\/?(?:[?#]|$)/.test(redirect) ? redirect : null
}

/** Shared by the route guard and session recovery so their destinations cannot compete. */
export function authenticatedLoginRedirect(value: unknown, admin: boolean): string | null {
  return admin ? safeLoginRedirect(value) ?? '/dashboard' : shareLoginRedirect(value)
}
