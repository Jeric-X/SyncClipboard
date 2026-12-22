import assert from 'node:assert/strict'
import { after, before, test } from 'node:test'
import { chromium } from 'playwright-core'
import { createServer } from 'vite'

let browser
let server
let origin

before(async () => {
  server = await createServer({ server: { host: '127.0.0.1', port: 0, hmr: false } })
  await server.listen()
  origin = server.resolvedUrls.local[0]
  browser = await chromium.launch({ channel: 'chrome' })
})

after(async () => {
  await browser?.close()
  await server?.close()
})

async function openPage(t, respond) {
  const page = await browser.newPage({ locale: 'en-US' })
  t.after(() => page.close())
  page.setDefaultTimeout(5000)
  await page.route('**/api/**', route => {
    const request = route.request()
    if (request.method() !== 'GET' && request.headers()['x-syncclipboard-request'] !== '1') {
      return route.fulfill({ status: 403 })
    }
    return route.fulfill(respond(request.method(), new URL(request.url()).pathname, request.postDataJSON()))
  })
  return page
}

const signedIn = { json: { userName: 'owner', passwordChangeRequired: false } }
const firstLogin = { json: { userName: 'owner', passwordChangeRequired: true } }
const unauthorized = { status: 401 }
const success = { status: 204 }

async function restoreCachedPage(page) {
  const checked = page.waitForResponse('**/api/account')
  await page.evaluate(() => {
    window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))
  })
  await checked
}

test('Anonymous settings entry, sign-in, reload and sign-out', async t => {
  let active = false
  const page = await openPage(t, (method, path, data) => {
    if (path === '/api/account') return active ? signedIn : unauthorized
    if (path !== '/api/session') return { status: 404 }
    if (method === 'DELETE') {
      active = false
      return success
    }
    active = method === 'POST' && data.userName === 'owner' && data.password === 'correct'
    return active ? success : unauthorized
  })

  await page.goto(origin)
  await page.getByRole('link', { name: 'Settings' }).click()
  const signIn = page.getByRole('button', { name: 'Sign in' })
  await signIn.waitFor()
  assert.equal(await page.getByText(/session has expired/).count(), 0)
  await page.getByLabel('Username').fill('owner')
  const password = page.getByLabel('Password', { exact: true })
  await password.fill('incorrect')
  await signIn.click()
  await page.getByText('Incorrect username or password.').waitFor()
  await password.fill('correct')
  await signIn.click()
  await page.getByRole('heading', { name: 'Account and security' }).waitFor()
  await page.reload()
  await page.getByRole('button', { name: 'Sign out' }).click()
  await signIn.waitFor()
  await page.goBack()
  await page.getByRole('link', { name: 'Settings' }).click()
  await signIn.waitFor()
})

test('First sign-in requires a different password and a new sign-in before settings', async t => {
  let active = false
  let password = 'initial'
  const page = await openPage(t, (method, path, data) => {
    if (path === '/api/session' && method === 'POST') {
      active = data.userName === 'owner' && data.password === password
      return active ? success : unauthorized
    }
    if (!active) return unauthorized
    if (path === '/api/account') return password === 'initial' ? firstLogin : signedIn
    if (path !== '/api/account/password' || method !== 'PUT') return { status: 404 }
    if (data.currentPassword !== password) return { status: 400 }
    password = data.newPassword
    active = false
    return success
  })

  async function signIn(value) {
    await page.getByLabel('Username').fill('owner')
    await page.getByLabel('Password', { exact: true }).fill(value)
    await page.getByRole('button', { name: 'Sign in' }).click()
  }

  await page.goto(origin + 'change-password')
  await signIn('initial')
  await page.getByRole('heading', { name: 'Change your initial password' }).waitFor()
  assert.equal(page.url(), origin + 'change-password')
  await page.getByText(/To access settings/).waitFor()
  await page.getByLabel('Current password', { exact: true }).fill('initial')
  const save = page.getByRole('button', { name: 'Save new password' })
  for (const value of ['initial', 'replacement']) {
    await page.getByLabel('New password', { exact: true }).fill(value)
    await page.getByLabel('Confirm new password', { exact: true }).fill(value)
    await save.click()
    if (value === 'initial') await page.getByText(/Enter a different/).waitFor()
  }
  await page.getByText(/Sign in again with your new password/).waitFor()
  await signIn('replacement')
  const settings = page.getByRole('heading', { name: 'Account and security' })
  await settings.waitFor()
  await page.goto(origin + 'change-password')
  await settings.waitFor()
  assert.equal(page.url(), origin + 'settings/account')
})

test('Pending accounts stay on password change across navigation and can sign out', async t => {
  let session = signedIn
  const page = await openPage(t, (method, path) => {
    if (path === '/api/account') return session
    if (path !== '/api/session' || method !== 'DELETE') return { status: 404 }
    session = unauthorized
    return success
  })

  await page.goto(origin + 'settings')
  const settings = page.getByRole('heading', { name: 'Account and security' })
  await settings.waitFor()
  session = firstLogin
  await restoreCachedPage(page)
  const heading = page.getByRole('heading', { name: 'Change your initial password' })
  await heading.waitFor()
  await page.reload()
  await heading.waitFor()
  for (const path of ['login', 'settings', 'settings/account']) {
    await page.goto(origin + path)
    await heading.waitFor()
    assert.equal(page.url(), origin + 'change-password')
    assert.equal(await settings.count(), 0)
    assert.equal(await page.getByRole('link').count(), 0)
  }
  await page.getByRole('button', { name: 'Sign out' }).click()
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
  assert.equal(page.url(), origin + 'login')
})

test('Restoring a cached login form clears the previous sign-in error', async t => {
  const page = await openPage(t, () => unauthorized)
  await page.goto(origin + 'login')
  await page.getByLabel('Username').fill('owner')
  await page.getByLabel('Password', { exact: true }).fill('incorrect')
  const signIn = page.getByRole('button', { name: 'Sign in' })
  await signIn.click()
  const error = page.getByText('Incorrect username or password.')
  await error.waitFor()
  await restoreCachedPage(page)
  await signIn.waitFor()
  assert.equal(await error.count(), 0)
})

test('Session timeout allows retry without AbortSignal.any', { timeout: 15000 }, async t => {
  const page = await openPage(t, () => unauthorized)
  await page.addInitScript(() => {
    delete AbortSignal.any
    delete AbortSignal.timeout
  })
  await page.clock.install()
  const pending = Promise.withResolvers()
  await page.route('**/api/account', route => pending.resolve(route), { times: 1 })
  await page.goto(origin + 'login')
  const account = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === account.request())
  await page.clock.fastForward(55_000)
  await page.getByText(/Checking your session/).waitFor()
  await page.clock.fastForward(5_000)
  await page.getByText('Request timed out. Please try again.').waitFor()
  await account.fulfill(signedIn)
  await cancelled
  await page.getByRole('button', { name: 'Retry' }).click()
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
})

test('Leaving sign-in cancels login and stays on the home page', { timeout: 15000 }, async t => {
  const page = await openPage(t, () => unauthorized)
  await page.goto(origin + 'login')
  await page.getByLabel('Username').fill('owner')
  await page.getByLabel('Password', { exact: true }).fill('correct')
  const pending = Promise.withResolvers()
  await page.route('**/api/session', route => pending.resolve(route), { times: 1 })
  await page.getByRole('button', { name: 'Sign in' }).click()
  const login = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === login.request())
  await page.getByRole('link', { name: 'SyncClipboard' }).click()
  await login.fulfill(success)
  await cancelled
  assert.equal(page.url(), origin)
  await page.getByRole('link', { name: 'Settings' }).click()
  const signIn = page.getByRole('button', { name: 'Sign in' })
  await signIn.waitFor()
  assert(await signIn.isEnabled())
  assert.equal(await page.getByRole('status').count(), 0)
})

test('Restoring a cached page replaces the old session check', { timeout: 15000 }, async t => {
  const page = await openPage(t, () => signedIn)
  const pending = Promise.withResolvers()
  await page.route('**/api/account', route => pending.resolve(route), { times: 1 })
  await page.goto(origin + 'settings/account')
  const account = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === account.request())
  await page.evaluate(() => {
    window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))
  })
  await account.fulfill(unauthorized)
  await cancelled
  await page.getByRole('heading', { name: 'Account and security' }).waitFor()
  assert.equal(page.url(), origin + 'settings/account')
})

test('A wrong password and a failed save allow retry, a successful change requires sign-in', async t => {
  let active = true
  let failSave = true
  const page = await openPage(t, (method, path, data) => {
    if (path === '/api/account') return active ? signedIn : unauthorized
    if (method !== 'PUT' || path !== '/api/account/password') return { status: 404 }
    if (data.currentPassword !== 'old') return { status: 400, json: { code: 'incorrect_current_password' } }
    if (data.newPassword !== 'new') return { status: 400 }
    if (failSave) return { status: 500 }
    active = false
    return success
  })

  await page.goto(origin + 'settings/account')
  const current = page.getByLabel('Current password', { exact: true })
  await current.fill('wrong')
  await page.getByLabel('New password', { exact: true }).fill('new')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new')
  const save = page.getByRole('button', { name: 'Save new password' })
  await save.click()
  await page.getByText('Incorrect current password.').waitFor()
  await current.fill('old')
  await page.getByLabel('New password', { exact: true }).fill('rejected')
  await page.getByLabel('Confirm new password', { exact: true }).fill('rejected')
  await save.click()
  await page.getByText(/The server rejected the new password/).waitFor()
  await page.getByLabel('New password', { exact: true }).fill('new')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new')
  await save.click()
  await page.getByText(/Could not save/).waitFor()
  failSave = false
  await save.click()
  await page.getByText(/Password changed/).waitFor()
  assert.equal(await page.getByLabel('Password', { exact: true }).inputValue(), '')
  await restoreCachedPage(page)
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
  assert.equal(await page.getByText(/Password changed/).count(), 0)
})

test(
  'Leaving during the post-change session check restores a fresh sign-in form',
  { timeout: 15000 },
  async t => {
    let active = true
    const page = await openPage(t, method => {
      if (method === 'PUT') {
        active = false
        return success
      }
      return active ? signedIn : unauthorized
    })
    await page.goto(origin + 'settings/account')
    await page.getByLabel('Current password', { exact: true }).fill('old')
    await page.getByLabel('New password', { exact: true }).fill('new')
    await page.getByLabel('Confirm new password', { exact: true }).fill('new')
    const pending = Promise.withResolvers()
    await page.route('**/api/account', route => pending.resolve(route), { times: 1 })
    await page.getByRole('button', { name: 'Save new password' }).click()
    const account = await pending.promise
    await restoreCachedPage(page)
    await account.fulfill(unauthorized)
    await page.getByRole('button', { name: 'Sign in' }).waitFor()
    assert.equal(await page.getByText(/Password changed/).count(), 0)
  },
)

test('A revoked session during a password change returns to sign-in', async t => {
  let active = true
  const page = await openPage(t, () => (active ? signedIn : unauthorized))
  await page.goto(origin + 'settings')
  await page.getByLabel('Current password', { exact: true }).fill('old')
  await page.getByLabel('New password', { exact: true }).fill('new')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new')
  active = false
  await page.getByRole('button', { name: 'Save new password' }).click()
  await page.getByText(/session has expired/).waitFor()
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
})
