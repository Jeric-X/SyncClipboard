import { computed, ref, shallowRef } from 'vue'
import { useRouter } from 'vue-router'
import type { Message } from './preferences'

function passwordError(code: unknown): Message {
  switch (code) {
    case 'incorrect_current_password':
      return 'wrongPassword'
    case 'empty_password':
      return 'emptyPassword'
    case 'unchanged_password':
      return 'unchangedPassword'
    case 'credentials_too_long':
      return 'credentialsTooLong'
    case 'username_taken':
      return 'userTaken'
    default:
      return 'saveFailed'
  }
}

interface Account {
  sessionMarker: string
  isOwner: boolean
  userName: string
  passwordChangeRequired: boolean
}

// Match UserNameValidator.IsValidNewName without modifying the submitted name.
export function validNewUserName(name: string) {
  return (
    name.length > 0 &&
    name === name.trim() &&
    !/[:\p{Cc}\p{Cf}\p{Default_Ignorable_Code_Point}\u2800]/u.test(name)
  )
}

export interface AdminUser {
  userId: string
  userName: string
  isOwner: boolean
  state: 'enabled' | 'disabled' | 'deleting'
  passwordChangeRequired: boolean
  revision: string
  deletionFailed?: boolean
}

export function isAdminUser(value: unknown): value is AdminUser {
  const user = value as Partial<AdminUser> | null
  return (
    !!user &&
    typeof user.userId === 'string' &&
    typeof user.userName === 'string' &&
    typeof user.isOwner === 'boolean' &&
    (user.state === 'enabled' || user.state === 'disabled' || user.state === 'deleting') &&
    typeof user.passwordChangeRequired === 'boolean' &&
    typeof user.revision === 'string' &&
    (user.deletionFailed === undefined || typeof user.deletionFailed === 'boolean')
  )
}

export async function listUsers(signal: AbortSignal) {
  const { status, ok, data } = await request(signal, 'admin/users')
  const users: AdminUser[] | undefined =
    ok && Array.isArray(data) && data.every(isAdminUser) ? data : undefined
  return { status, ok, data: users }
}

export interface HistorySettings {
  maxSavedHistoryCount: number
  historyRetentionMinutes: number
  protectTaggedRecords: boolean
  protectTitledRecords: boolean
}

function isHistorySettings(value: unknown): value is HistorySettings {
  const isUInt = (n: unknown) => typeof n === 'number' && Number.isInteger(n) && n >= 0 && n <= 0xffffffff
  const settings = value as Partial<HistorySettings> | null
  return (
    !!settings &&
    isUInt(settings.maxSavedHistoryCount) &&
    isUInt(settings.historyRetentionMinutes) &&
    typeof settings.protectTaggedRecords === 'boolean' &&
    typeof settings.protectTitledRecords === 'boolean'
  )
}

const historyDirty = ref(false)
const saveUnconfirmed = ref(false)
const account = shallowRef<Account | null>(null)
type SessionAction =
  | 'login'
  | 'logout'
  | 'saveHistory'
  | 'reloadHistory'
  | 'changeUserName'
  | 'changePassword'
  | 'manageUser'
  | 'storage'
const activeAction = ref<SessionAction>()
const busy = computed(() => activeAction.value !== undefined)
const savingHistory = computed(() => activeAction.value === 'saveHistory')
let verifiedLogin: Account | undefined
type LoginNotice = 'changed' | 'renamed' | 'credentialsChanged' | 'expired'
let pendingLoginNotice: LoginNotice | undefined
const notice = ref<Message>()
const toast = ref<{ message: Message; role: 'alert' | 'status' }>()
const checking = ref(false)
const checkError = ref<Message>()
let page = new AbortController()
export const server = location.host
const requestTimeoutMs = 60_000

function leavePage() {
  page.abort()
  verifiedLogin = undefined
  historyDirty.value = false
  saveUnconfirmed.value = false
  notice.value = undefined
  toast.value = undefined
  activeAction.value = undefined
  checking.value = false
}

function rejectStalePage() {
  leavePage()
  account.value = null
  checkError.value = 'sessionChanged'
}

const sessionHeader = 'X-SyncClipboard-Session'

class RequestTimeout extends Error {}

export function requestError(error: unknown) {
  return error instanceof RequestTimeout ? 'timeout' : 'unavailable'
}

// Use the deployment base, never the current (possibly nested) route.
const api = new URL('api/', document.querySelector('base')?.href || location.origin)

export async function request(
  pageSignal: AbortSignal,
  path: string,
  method = 'GET',
  body?: object,
  revision?: string,
) {
  const headers = new Headers()
  if (account.value) headers.set(sessionHeader, account.value.sessionMarker)
  if (revision !== undefined) headers.set('If-Match', `"${revision}"`)
  if (method !== 'GET') headers.set('X-SyncClipboard-Request', '1')
  if (body) headers.set('Content-Type', 'application/json')

  const controller = new AbortController()
  const cancel = () => controller.abort()
  if (pageSignal.aborted) cancel()
  else pageSignal.addEventListener('abort', cancel)
  const timer = setTimeout(cancel, requestTimeoutMs)
  try {
    const response = await fetch(new URL(path, api), {
      method,
      headers,
      body: JSON.stringify(body),
      mode: 'same-origin',
      redirect: 'error',
      cache: 'no-store',
      signal: controller.signal,
    })
    // Keep cancellation active while reading responses, including one-time credentials.
    const json = response.headers.get('content-type')?.startsWith('application/json')
    const readJson =
      [400, 409].includes(response.status) || (method === 'POST' && [200, 201].includes(response.status))
    const data = (response.ok && method === 'GET') || (readJson && json) ? await response.json() : undefined
    if (!pageSignal.aborted && response.status === 409 && data?.code === 'session_changed') {
      rejectStalePage()
    }
    return { status: response.status, ok: response.ok, data, marker: response.headers.get(sessionHeader) }
  } catch (error) {
    if (controller.signal.aborted && !pageSignal.aborted) throw new RequestTimeout()
    throw error
  } finally {
    clearTimeout(timer)
    pageSignal.removeEventListener('abort', cancel)
  }
}

async function readAccount(
  signal: AbortSignal,
  expected = account.value?.sessionMarker,
): Promise<Account | null> {
  const response = await request(signal, 'account')
  if (response.status === 401) return null
  if (!response.ok) throw new Error('Account unavailable')
  const { data, marker } = response
  if (!marker || typeof data?.userName !== 'string' || typeof data.passwordChangeRequired !== 'boolean') {
    throw new Error('Invalid account response')
  }
  if (!signal.aborted && expected && marker !== expected) {
    rejectStalePage()
    return null
  }
  return { ...data, sessionMarker: marker }
}

export function useSession() {
  const router = useRouter()

  function destination(current: Account) {
    return current.passwordChangeRequired ? 'changePassword' : 'history'
  }

  function enterSettings(current: Account) {
    // Only the immediate destination can use this freshly verified session.
    verifiedLogin = current
    return router.replace({ name: destination(current) })
  }

  async function checkVisibleSession() {
    const { signal } = page
    if (
      document.hidden ||
      signal.aborted ||
      !account.value ||
      busy.value ||
      checking.value ||
      checkError.value
    )
      return
    try {
      const current = await readAccount(signal)
      if (!signal.aborted && !current) await endSession('expired')
    } catch {
      // A transient network failure needn't discard a draft. Its next request still checks the marker.
    }
  }

  function restore(): Promise<void> {
    return restorePage()
  }

  async function restorePage(logoutError?: Message) {
    const verified = verifiedLogin
    // A failed sign-out already has a fresh signal. Keep an unsaved history form
    // mounted until we know whether the same account is still signed in.
    const keepDraft = !!logoutError && historyDirty.value
    if (!logoutError) {
      leavePage()
      page = new AbortController()
    }
    const { signal } = page
    const route = router.currentRoute.value
    const loginNotice = pendingLoginNotice
    pendingLoginNotice = undefined
    if (!route.matched.length || route.meta.public) return
    checkError.value = undefined
    if (verified && route.name === destination(verified)) {
      account.value = verified
      return
    }
    checking.value = !keepDraft
    try {
      const current = await readAccount(signal)
      if (signal.aborted) return
      const previous = account.value
      if (
        keepDraft &&
        current &&
        (current.userName !== previous?.userName || current.passwordChangeRequired)
      ) {
        return restore()
      }
      account.value = current
      if (!current) {
        if (route.name !== 'login') await endSession(previous && !logoutError ? 'expired' : undefined)
        else if (loginNotice && loginNotice !== 'expired')
          toast.value = { message: loginNotice, role: 'status' }
        else notice.value = loginNotice
      } else if (
        route.name === 'login' ||
        (route.meta.owner && current.isOwner !== true) ||
        current.passwordChangeRequired !== (route.name === 'changePassword')
      ) {
        await enterSettings(current)
      } else if (logoutError) {
        toast.value = { message: logoutError, role: 'alert' }
      }
    } catch (error) {
      if (!signal.aborted) checkError.value = requestError(error)
    } finally {
      if (!signal.aborted) checking.value = false
    }
  }

  async function submit(
    kind: SessionAction,
    action: (signal: AbortSignal) => Promise<void>,
    errorNotice = notice,
  ) {
    const { signal } = page
    if (busy.value || signal.aborted) return
    if (kind === 'login' || kind === 'logout') toast.value = undefined
    activeAction.value = kind
    errorNotice.value = undefined
    try {
      await action(signal)
    } catch (error) {
      if (!signal.aborted) errorNotice.value = requestError(error)
    } finally {
      if (!signal.aborted) activeAction.value = undefined
    }
  }

  function login(userName: string, password: string) {
    return submit('login', async signal => {
      const response = await request(signal, 'session', 'POST', { userName, password })
      if (signal.aborted) return
      if (response.status !== 204) {
        if (response.status === 429) notice.value = 'tooManyAttempts'
        else notice.value = response.status === 401 ? 'invalidLogin' : 'unavailable'
        return
      }
      const current = await readAccount(signal, response.marker ?? undefined)
      if (signal.aborted) return
      if (current) await enterSettings(current)
      else notice.value = 'cookies'
    })
  }

  async function endSession(message?: LoginNotice) {
    account.value = null
    pendingLoginNotice = message
    await router.replace('/login')
  }

  function logout() {
    if (!account.value || activeAction.value === 'logout' || page.signal.aborted) return
    // Sign-out supersedes all page requests, including writes whose responses may be lost.
    if (savingHistory.value) saveUnconfirmed.value = true
    page.abort()
    activeAction.value = undefined
    page = new AbortController()
    return submit('logout', async signal => {
      let failure: Message = 'logoutFailed'
      try {
        const response = await request(signal, 'session', 'DELETE')
        if (signal.aborted) return
        if (response.status === 204 || response.status === 401) return endSession()
      } catch (error) {
        if (signal.aborted) return
        failure = requestError(error)
      }
      // A missing response can also mean the server has already signed us out.
      await restorePage(failure)
    })
  }

  const historySettings = shallowRef<HistorySettings>()
  const historyError = ref<Message>()

  async function loadHistory() {
    // Keep sign-out available while reading the policy. Leaving the page cancels the read.
    const { signal } = page
    if (signal.aborted) return
    historyError.value = undefined
    try {
      const response = await request(signal, 'account/history-settings')
      if (signal.aborted) return
      if (response.status === 401) await endSession('expired')
      else if (response.ok && isHistorySettings(response.data)) {
        historySettings.value = response.data
        saveUnconfirmed.value = false
      } else historyError.value = 'historyLoadFailed'
    } catch (error) {
      if (!signal.aborted) historyError.value = requestError(error)
    }
  }

  function saveHistory(settings: HistorySettings) {
    return submit(
      'saveHistory',
      async signal => {
        const response = await request(signal, 'account/history-settings', 'PUT', settings).catch(error => {
          // The server may have committed the write before we lost its response.
          if (!signal.aborted) saveUnconfirmed.value = true
          throw error
        })
        if (signal.aborted) return
        if (response.status === 204) {
          saveUnconfirmed.value = false
          historySettings.value = settings
        } else if (response.status === 401) {
          await endSession('expired')
        } else {
          if (response.status >= 500) saveUnconfirmed.value = true
          historyError.value = response.status === 400 ? 'historyRejected' : 'historySaveFailed'
        }
      },
      historyError,
    )
  }

  const userNameError = ref<Message>()

  function changeUserName(userName: string) {
    return submit(
      'changeUserName',
      async signal => {
        const response = await request(signal, 'account/username', 'PUT', { userName })
        if (signal.aborted) return
        if (response.status === 204) await endSession('renamed')
        else if (response.status === 401) await endSession('expired')
        else if (response.status === 400)
          userNameError.value = response.data?.code === 'username_taken' ? 'userTaken' : 'rejectedUserName'
        else userNameError.value = 'renameFailed'
      },
      userNameError,
    )
  }

  function changePassword(
    change: { userName: string; newPassword: string } | { currentPassword: string; newPassword: string },
  ) {
    return submit('changePassword', async signal => {
      const initial = 'userName' in change
      const path = initial ? 'account/initial-credentials' : 'account/password'
      const response = await request(signal, path, 'PUT', change)
      if (signal.aborted) return
      if (response.status === 204) {
        await endSession(initial ? 'credentialsChanged' : 'changed')
      } else if (response.status === 401) {
        await endSession('expired')
      } else if (response.status === 400) {
        notice.value = passwordError(response.data?.code)
      } else if (response.status === 429) {
        notice.value = 'tooManyAttempts'
      } else {
        notice.value = 'saveFailed'
      }
    })
  }

  return {
    account,
    busy,
    activeAction,
    savingHistory,
    notice,
    toast,
    checking,
    checkError,
    restore,
    checkVisibleSession,
    leavePage,
    pageSignal: () => page.signal,
    endSession,
    submit,
    login,
    logout,
    historyDirty,
    historySettings,
    historyError,
    saveUnconfirmed,
    loadHistory,
    saveHistory,
    changePassword,
    changeUserName,
    userNameError,
  }
}
