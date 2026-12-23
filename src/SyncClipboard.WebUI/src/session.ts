import { computed, ref, shallowRef } from 'vue'
import { useRouter } from 'vue-router'
import type { Message } from './preferences'

interface Account {
  userName: string
  passwordChangeRequired: boolean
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
const account = shallowRef<Account | null>(null)
type SessionAction = 'login' | 'logout' | 'saveHistory' | 'changeUserName' | 'changePassword'
const activeAction = ref<SessionAction>()
const busy = computed(() => activeAction.value !== undefined)
const savingHistory = computed(() => activeAction.value === 'saveHistory')
let verifiedLogin: Account | undefined
type LoginNotice = 'changed' | 'renamed' | 'credentialsChanged' | 'expired'
let pendingLoginNotice: LoginNotice | undefined
const notice = ref<Message>()
const checking = ref(false)
const checkError = ref<Message>()
let page = new AbortController()
export const server = location.host
const requestTimeoutMs = 60_000

class RequestTimeout extends Error {}

function requestError(error: unknown) {
  return error instanceof RequestTimeout ? 'timeout' : 'unavailable'
}

// Use the deployment base, never the current (possibly nested) route.
const api = new URL('api/', document.querySelector('base')?.href || location.origin)

async function request(pageSignal: AbortSignal, path: string, method = 'GET', body?: object) {
  const headers = new Headers()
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
    // Keep cancellation active while reading account data and form errors.
    const formError =
      response.status === 400 && response.headers.get('content-type')?.startsWith('application/json')
    const data = (response.ok && method === 'GET') || formError ? await response.json() : undefined
    return { status: response.status, ok: response.ok, data }
  } catch (error) {
    if (controller.signal.aborted && !pageSignal.aborted) throw new RequestTimeout()
    throw error
  } finally {
    clearTimeout(timer)
    pageSignal.removeEventListener('abort', cancel)
  }
}

async function readAccount(signal: AbortSignal): Promise<Account | null> {
  const response = await request(signal, 'account')
  if (response.status === 401) return null
  if (!response.ok) throw new Error('Account unavailable')
  const { data } = response
  if (typeof data?.userName !== 'string' || typeof data.passwordChangeRequired !== 'boolean') {
    throw new Error('Invalid account response')
  }
  return data
}

export function useSession() {
  const router = useRouter()

  function leavePage() {
    page.abort()
    verifiedLogin = undefined
    historyDirty.value = false
    notice.value = undefined
    activeAction.value = undefined
    checking.value = false
  }

  function destination(current: Account) {
    return current.passwordChangeRequired ? 'changePassword' : 'history'
  }

  function enterSettings(current: Account) {
    // Only the immediate destination can use this freshly verified session.
    verifiedLogin = current
    return router.replace({ name: destination(current) })
  }

  async function restore() {
    const verified = verifiedLogin
    leavePage()
    page = new AbortController()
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
    checking.value = true
    try {
      const current = await readAccount(signal)
      if (signal.aborted) return
      const previous = account.value
      account.value = current
      if (!current) {
        if (route.name === 'login') notice.value = loginNotice
        else await endSession(previous ? 'expired' : undefined)
      } else if (
        route.name === 'login' ||
        current.passwordChangeRequired !== (route.name === 'changePassword')
      ) {
        await enterSettings(current)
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
      const current = await readAccount(signal)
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
    return submit('logout', async signal => {
      const response = await request(signal, 'session', 'DELETE')
      if (signal.aborted) return
      if (response.status === 204 || response.status === 401) await endSession()
      else notice.value = 'logoutFailed'
    })
  }

  const historySettings = shallowRef<HistorySettings>()
  const historyError = ref<Message>()
  const saveUnconfirmed = ref(false)

  async function loadHistory() {
    // Keep sign-out available while reading the policy. Leaving the page cancels the read.
    const { signal } = page
    if (signal.aborted) return
    historyError.value = undefined
    try {
      const response = await request(signal, 'account/history-settings')
      if (signal.aborted) return
      if (response.status === 401) await endSession(activeAction.value === 'logout' ? undefined : 'expired')
      else if (response.ok && isHistorySettings(response.data)) historySettings.value = response.data
      else historyError.value = 'historyLoadFailed'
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
        else userNameError.value = response.status === 400 ? 'rejectedUserName' : 'renameFailed'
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
        notice.value = initial
          ? 'invalidCredentials'
          : response.data?.code === 'incorrect_current_password'
            ? 'wrongPassword'
            : 'invalidPassword'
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
    savingHistory,
    notice,
    checking,
    checkError,
    restore,
    leavePage,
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
