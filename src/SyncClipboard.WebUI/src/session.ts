import { ref, shallowRef } from 'vue'
import { useRouter } from 'vue-router'
import type { Message } from './preferences'

interface Account {
  userName: string
  passwordChangeRequired: boolean
}

const account = shallowRef<Account | null>(null)
const busy = ref(false)
let pendingLogin = false
type LoginNotice = 'changed' | 'renamed' | 'expired' | 'cookies'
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
    notice.value = undefined
    busy.value = false
    checking.value = false
  }

  async function restore() {
    leavePage()
    page = new AbortController()
    const { signal } = page
    const route = router.currentRoute.value
    const afterLogin = pendingLogin
    const loginNotice = pendingLoginNotice
    pendingLogin = false
    pendingLoginNotice = undefined
    if (!route.matched.length || route.meta.public) return
    checking.value = true
    checkError.value = undefined
    try {
      const current = await readAccount(signal)
      if (signal.aborted) return
      const previous = account.value
      account.value = current
      if (!current) {
        if (route.name === 'login') notice.value = loginNotice
        else await endSession(afterLogin ? 'cookies' : previous ? 'expired' : undefined)
      } else if (current.passwordChangeRequired) {
        if (route.name !== 'changePassword') await router.replace('/change-password')
      } else if (route.name === 'login' || route.name === 'changePassword') {
        await router.replace('/settings')
      }
    } catch (error) {
      if (!signal.aborted) checkError.value = requestError(error)
    } finally {
      if (!signal.aborted) checking.value = false
    }
  }

  async function submit(action: (signal: AbortSignal) => Promise<void>, errorNotice = notice) {
    const { signal } = page
    if (busy.value || signal.aborted) return
    busy.value = true
    errorNotice.value = undefined
    try {
      await action(signal)
    } catch (error) {
      if (!signal.aborted) errorNotice.value = requestError(error)
    } finally {
      if (!signal.aborted) busy.value = false
    }
  }

  function login(userName: string, password: string) {
    return submit(async signal => {
      const response = await request(signal, 'session', 'POST', { userName, password })
      if (signal.aborted) return
      if (response.status !== 204) {
        notice.value = response.status === 401 ? 'invalidLogin' : 'unavailable'
        return
      }
      // The settings route verifies that the browser accepted the session cookie.
      pendingLogin = true
      await router.replace('/settings')
    })
  }

  async function endSession(message?: LoginNotice) {
    account.value = null
    pendingLoginNotice = message
    await router.replace('/login')
  }

  function logout() {
    return submit(async signal => {
      const response = await request(signal, 'session', 'DELETE')
      if (signal.aborted) return
      if (response.status === 204 || response.status === 401) await endSession()
      else notice.value = 'logoutFailed'
    })
  }

  const userNameError = ref<Message>()

  function changeUserName(userName: string) {
    return submit(async signal => {
      const response = await request(signal, 'account/username', 'PUT', { userName })
      if (signal.aborted) return
      if (response.status === 204) await endSession('renamed')
      else if (response.status === 401) await endSession('expired')
      else userNameError.value = response.status === 400 ? 'rejectedUserName' : 'renameFailed'
    }, userNameError)
  }

  function changePassword(currentPassword: string, newPassword: string) {
    return submit(async signal => {
      const response = await request(signal, 'account/password', 'PUT', { currentPassword, newPassword })
      if (signal.aborted) return
      if (response.status === 204) {
        await endSession('changed')
      } else if (response.status === 401) {
        await endSession('expired')
      } else if (response.status === 400) {
        notice.value =
          response.data?.code === 'incorrect_current_password' ? 'wrongPassword' : 'invalidPassword'
      } else {
        notice.value = 'saveFailed'
      }
    })
  }

  return {
    account,
    busy,
    notice,
    checking,
    checkError,
    restore,
    leavePage,
    login,
    logout,
    changePassword,
    changeUserName,
    userNameError,
  }
}
