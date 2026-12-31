import { API_BASE_URL } from '../lib/env'

// Access token in memory; refresh token persisted so a reload keeps you signed in.
// (Storing the refresh token in localStorage is the common SPA trade-off; a backend
// that issues an httpOnly cookie would be stricter.)
let accessToken: string | null = null

const REFRESH_KEY = 'ww.refreshToken'
const ROLE_KEY = 'ww.role'

export function setAccessToken(token: string | null) {
  accessToken = token
}

export function getRole(): string | null {
  return localStorage.getItem(ROLE_KEY)
}

export function setSession(tokens: { accessToken: string; refreshToken: string; role: string }) {
  accessToken = tokens.accessToken
  localStorage.setItem(REFRESH_KEY, tokens.refreshToken)
  localStorage.setItem(ROLE_KEY, tokens.role)
}

export function clearSession() {
  accessToken = null
  localStorage.removeItem(REFRESH_KEY)
  localStorage.removeItem(ROLE_KEY)
}

/** True while a token refresh is in flight — exercised by the concurrency check. */
export function isRefreshing(): boolean {
  return refreshInFlight !== null
}

export function getRefreshToken(): string | null {
  return localStorage.getItem(REFRESH_KEY)
}

export class ApiError extends Error {
  status: number
  /**
   * Machine-readable reason, when the server sends one alongside the message. A status alone cannot
   * say whether retrying could help — two 409s from checkout mean opposite things — and matching on
   * the prose would break the first time someone reworded it.
   */
  code?: string
  constructor(status: number, message: string, code?: string) {
    super(message)
    this.status = status
    this.code = code
  }
}

async function raw(path: string, options: RequestInit): Promise<Response> {
  return fetch(`${API_BASE_URL}${path}`, {
    ...options,
    headers: {
      'Content-Type': 'application/json',
      ...(accessToken ? { Authorization: `Bearer ${accessToken}` } : {}),
      ...(options.headers ?? {}),
    },
  })
}

// Refresh tokens rotate on use, so concurrent refreshes must not be allowed.
// The access token lives in memory only, so after a reload every request in
// flight gets a 401 at once. If each one posted its own refresh, the first
// would succeed and rotate the token while the rest presented an
// already-consumed one, failed, and ran clearSession() — tearing down the
// session the first had just established and signing the user out at random.
//
// Callers therefore share a single in-flight refresh and reuse its outcome.
let refreshInFlight: Promise<boolean> | null = null

function tryRefresh(): Promise<boolean> {
  refreshInFlight ??= oneTabAtATime(runRefresh).finally(() => { refreshInFlight = null })
  return refreshInFlight
}

// The same race exists between tabs, which share the stored token but not the promise above, and
// there the server reads the second use as theft and ends the session everywhere. The browser's own
// lock makes the second tab wait; runRefresh then reads the token the first one stored.
//
// Without the lock (a browser older than 2022, or a page not served over HTTPS) tabs race as before.
function oneTabAtATime(work: () => Promise<boolean>): Promise<boolean> {
  return navigator.locks ? navigator.locks.request('ww.refresh', work) : work()
}

const REFRESH_UNAVAILABLE = 'We could not check your sign-in just now. Please try again in a moment.'

async function runRefresh(): Promise<boolean> {
  const refreshToken = getRefreshToken()
  // Another tab signed out while this one waited for the lock.
  if (!refreshToken) return false
  let res: Response
  try {
    res = await fetch(`${API_BASE_URL}/auth/refresh`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ refreshToken }),
    })
  } catch {
    // fetch rejects only when no answer came back, and its message ("Failed to fetch") tells a
    // shopper nothing. Replaced, not hidden: the caller still fails, and the stored session is left alone.
    throw new ApiError(0, REFRESH_UNAVAILABLE)
  }
  // The visitor can sign out, or in as someone else, while the request is out. The answer then
  // belongs to a session this browser has already left, so it must not touch the stored one.
  const stillCurrent = () => getRefreshToken() === refreshToken
  if (!res.ok) {
    if (!stillCurrent()) return false
    // Only 401 is the server refusing the token. A limit reached or a server in trouble says nothing
    // about it, and signing the visitor out for that would throw away a session that still works.
    if (res.status !== 401) throw new ApiError(res.status, REFRESH_UNAVAILABLE)
    clearSession()
    return false
  }
  const data = await res.json()
  if (!stillCurrent()) {
    void revokeOnServer(data.refreshToken)
    return false
  }
  setSession({ accessToken: data.accessToken, refreshToken: data.refreshToken, role: data.role })
  return true
}

/**
 * Ends the session here at once, and on the server as soon as it can be reached. Clearing only this
 * browser would leave a copied refresh token usable for the rest of its life.
 */
export function signOut() {
  const refreshToken = getRefreshToken()
  clearSession()
  if (refreshToken) void revokeOnServer(refreshToken)
}

async function revokeOnServer(refreshToken: string): Promise<void> {
  try {
    await fetch(`${API_BASE_URL}/auth/logout`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ refreshToken }),
      // Lets the request finish if signing out is the last thing done before closing the tab.
      keepalive: true,
    })
  } catch (err) {
    // fetch rejects when the server cannot be reached. Signing out must not wait for that or fail
    // because of it: this browser has already dropped the token, so there is nothing to undo or
    // retry with, and the server's copy lapses at its normal expiry. Logged for a developer
    // looking at the console; nobody is alerted.
    console.warn('Signed out here, but the server could not be told to end the session.', err)
  }
}

export interface RequestOptions {
  method?: string
  body?: unknown
  auth?: boolean
  /**
   * Extra headers for this one request. Checkout and stock adjustments send an Idempotency-Key, so a
   * retried POST returns the first answer instead of placing a second order or moving stock twice.
   */
  headers?: Record<string, string>
}

export async function api<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const init: RequestInit = {
    method: options.method ?? 'GET',
    body: options.body === undefined ? undefined : JSON.stringify(options.body),
    headers: options.headers,
  }

  let res = await raw(path, init)
  if (res.status === 401 && getRefreshToken()) {
    if (await tryRefresh()) {
      res = await raw(path, init)
    }
  }

  if (!res.ok) {
    let message = `Request failed (${res.status})`
    let code: string | undefined
    try {
      const data = await res.json()
      if (data?.error) message = data.error
      if (data?.code) code = data.code
    } catch {
      // no JSON body
    }
    throw new ApiError(res.status, message, code)
  }

  if (res.status === 204) return undefined as T
  const text = await res.text()
  return (text ? JSON.parse(text) : undefined) as T
}
