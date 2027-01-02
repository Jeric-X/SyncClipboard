import assert from 'node:assert/strict'
import { test } from 'node:test'
import {
  openPage,
  origin,
  restoreCachedPage,
  routeOnce,
  signedIn,
  success,
  unauthorized,
} from '../browser.mjs'

const firstLogin = { json: { userName: 'owner', passwordChangeRequired: true } }
const historySettings = {
  json: {
    maxSavedHistoryCount: 1000,
    historyRetentionMinutes: 0,
    protectTaggedRecords: true,
    protectTitledRecords: true,
  },
}

const rateLimited = { status: 429, headers: { 'Retry-After': '60' } }

async function checkRateLimit(page, method, endpoint, submit) {
  const url = page.url()
  await routeOnce(page, method, endpoint, route => route.fulfill(rateLimited))
  await submit.click()
  const notice = page.getByText('Too many attempts. Please try again later.', { exact: true })
  await notice.waitFor()
  await page.clock.fastForward(61_000)
  assert.equal(page.url(), url)
  assert(await notice.isVisible())
  assert(await submit.isEnabled())
}

test('Anonymous settings entry, sign-in, reload and sign-out', async t => {
  let active = false
  const page = await openPage(t, (method, path, data) => {
    if (path === '/api/history/settings') return historySettings
    if (path !== '/api/session') return { status: 404 }
    if (method === 'GET') return active ? signedIn : unauthorized
    if (method === 'DELETE') {
      active = false
      return success
    }
    active = method === 'POST' && data.userName === 'owner' && data.password === 'correct'
    return active ? success : unauthorized
  })

  await page.clock.install()
  await page.goto(origin)
  const signIn = page.getByRole('button', { name: 'Sign in' })
  await signIn.waitFor()
  assert.equal(await page.getByText(/session has expired/).count(), 0)
  await page.getByLabel('Username').fill('owner')
  const password = page.getByLabel('Password', { exact: true })
  await password.fill('incorrect')
  await signIn.click()
  await page.getByText('Incorrect username or password.').waitFor()
  await password.fill('correct')
  await checkRateLimit(page, 'POST', '**/api/session', signIn)
  await signIn.click()
  await page.getByRole('heading', { name: 'History' }).waitFor()
  await page.reload()
  await page.getByRole('button', { name: 'Sign out' }).click()
  await signIn.waitFor()
  await page.goto(origin)
  await signIn.waitFor()
  assert.equal(page.url(), origin + 'login')
})

test('Sign-in verifies the session before leaving the login form', { timeout: 15000 }, async t => {
  const page = await openPage(t, (method, path) => {
    if (path === '/api/session' && method === 'POST') return success
    if (path === '/api/history/settings') return historySettings
    return unauthorized
  })
  await page.goto(origin + 'login')
  await page.getByLabel('Username').fill('owner')
  await page.getByLabel('Password', { exact: true }).fill('correct')
  const signIn = page.getByRole('button', { name: 'Sign in' })
  await signIn.click()
  await page.getByText(/Allow cookies/).waitFor()
  assert.equal(page.url(), origin + 'login')

  const pending = Promise.withResolvers()
  await routeOnce(page, 'GET', '**/api/session', route => pending.resolve(route))
  await signIn.click()
  const account = await pending.promise
  assert.equal(page.url(), origin + 'login')
  assert(await page.getByRole('button', { name: 'Signing in…' }).isDisabled())
  await account.fulfill(signedIn)
  await page.getByLabel('Record limit').waitFor()
  assert.equal(page.url(), origin + 'settings/history')
})

test('First sign-in replaces both credentials without resending the initial password', async t => {
  let active = false
  let changed = false
  const writes = []
  const page = await openPage(t, (method, path, data) => {
    if (path === '/api/session' && method === 'POST') {
      active = changed
        ? data.userName === 'updated' && data.password === 'replacement'
        : data.userName === 'owner' && data.password === 'initial'
      return active ? success : unauthorized
    }
    if (!active) return unauthorized
    if (path === '/api/history/settings') return historySettings
    if (method === 'GET' && path === '/api/session')
      return changed ? { json: { userName: 'updated', passwordChangeRequired: false } } : firstLogin
    if (path !== '/api/credentials/initial' || method !== 'PUT') return { status: 404 }
    writes.push(data)
    if (data.newPassword === 'initial') return { status: 400, json: { code: 'unchanged_password' } }
    changed = true
    active = false
    return success
  })

  async function signIn(name, value) {
    await page.getByLabel('Username', { exact: true }).fill(name)
    await page.getByLabel('Password', { exact: true }).fill(value)
    await page.getByRole('button', { name: 'Sign in' }).click()
  }

  await page.clock.install()
  await page.goto(origin)
  await signIn('owner', 'initial')
  await page.getByRole('heading', { name: 'Set up your account' }).waitFor()
  assert.equal(page.url(), origin + 'change-password')
  assert.equal(await page.getByLabel('Current password', { exact: true }).count(), 0)
  const name = page.getByLabel('Username', { exact: true })
  const save = page.getByRole('button', { name: 'Save username and password' })
  assert.equal(await name.inputValue(), 'owner')
  await page.getByLabel('New password', { exact: true }).fill('initial')
  await page.getByLabel('Confirm new password', { exact: true }).fill('initial')
  await save.click()
  await page.getByText(/must be different from the current password/).waitFor()
  await name.fill('updated')
  await page.getByLabel('New password', { exact: true }).fill('replacement')
  await page.getByLabel('Confirm new password', { exact: true }).fill('replacement')
  await checkRateLimit(page, 'PUT', '**/api/credentials/initial', save)
  await save.click()
  await page.getByText(/Account updated/).waitFor()
  assert.deepEqual(writes, [
    { userName: 'owner', newPassword: 'initial' },
    { userName: 'updated', newPassword: 'replacement' },
  ])
  await signIn('updated', 'replacement')
  const settings = page.getByRole('heading', { name: 'History' })
  await settings.waitFor()
  await page.goto(origin + 'change-password')
  await settings.waitFor()
  assert.equal(page.url(), origin + 'settings/history')
})

test('Pending accounts stay on password change across navigation and can sign out', async t => {
  let session = signedIn
  const page = await openPage(t, (method, path) => {
    if (path === '/api/history/settings') return historySettings
    if (method === 'GET' && path === '/api/session') return session
    if (path !== '/api/session' || method !== 'DELETE') return { status: 404 }
    session = unauthorized
    return success
  })

  await page.goto(origin + 'settings')
  const settings = page.getByRole('heading', { name: 'History' })
  await settings.waitFor()
  session = firstLogin
  await restoreCachedPage(page)
  const heading = page.getByRole('heading', { name: 'Set up your account' })
  await heading.waitFor()
  await page.reload()
  await heading.waitFor()
  for (const path of ['', 'login', 'settings', 'settings/account', 'settings/history', 'settings/about']) {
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
  await routeOnce(page, 'GET', '**/api/session', route => pending.resolve(route))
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

test(
  'Anonymous home navigation cancels a pending login and returns to sign-in',
  { timeout: 15000 },
  async t => {
    const page = await openPage(t, () => unauthorized)
    await page.goto(origin + 'login')
    await page.getByLabel('Username').fill('owner')
    await page.getByLabel('Password', { exact: true }).fill('correct')
    const pending = Promise.withResolvers()
    await routeOnce(page, 'POST', '**/api/session', route => pending.resolve(route))
    await page.getByRole('button', { name: 'Sign in' }).click()
    const login = await pending.promise
    const cancelled = page.waitForEvent('requestfailed', request => request === login.request())
    await page.getByRole('link', { name: 'SyncClipboard' }).click()
    await login.fulfill(success)
    await cancelled
    await page.waitForURL(origin + 'login')
    const signIn = page.getByRole('button', { name: 'Sign in' })
    await signIn.waitFor()
    assert(await signIn.isEnabled())
    assert.equal(await page.getByRole('status').count(), 0)
    assert.equal(await page.getByRole('alert').count(), 0)
  },
)

test('A late 429 from a previous login cannot update the new form', async t => {
  const page = await openPage(t, () => unauthorized)
  await page.goto(origin + 'login')
  await page.evaluate(() => {
    const fetch = window.fetch
    window.fetch = (url, options) => {
      if (options.method !== 'POST') return fetch(url, options)
      return new Promise(resolve => {
        window.finishLogin = () => resolve(new Response(null, { status: 429 }))
      })
    }
  })
  await page.getByLabel('Username').fill('owner')
  await page.getByLabel('Password', { exact: true }).fill('correct')
  await page.getByRole('button', { name: 'Sign in' }).click()
  await page.getByRole('button', { name: 'Signing in…' }).waitFor()
  await page.getByRole('link', { name: 'SyncClipboard' }).click()
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
  await page.evaluate(() => window.finishLogin())
  assert.equal(await page.getByRole('alert').count(), 0)
})

test('Restoring a cached page replaces the old session check', { timeout: 15000 }, async t => {
  const page = await openPage(t, () => signedIn)
  const pending = Promise.withResolvers()
  await routeOnce(page, 'GET', '**/api/session', route => pending.resolve(route))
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
    if (method === 'GET' && path === '/api/session') return active ? signedIn : unauthorized
    if (method !== 'PUT' || path !== '/api/credentials/password') return { status: 404 }
    if (data.currentPassword !== 'old') return { status: 400, json: { code: 'incorrect_current_password' } }
    if (data.newPassword !== 'new') return { status: 400, json: { code: 'credentials_too_long' } }
    if (failSave) return { status: 500 }
    active = false
    return success
  })

  await page.clock.install()
  await page.goto(origin + 'settings/account')
  const current = page.getByLabel('Current password', { exact: true })
  await current.fill('wrong')
  await page.getByLabel('New password', { exact: true }).fill('new')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new')
  const save = page.getByRole('button', { name: 'Save new password' })
  await save.click()
  await page.getByText('Incorrect current password.').waitFor()
  await current.fill('old')
  const replacement = page.getByLabel('New password', { exact: true })
  const confirmation = page.getByLabel('Confirm new password', { exact: true })
  for (const value of ['', '   ', 'old']) {
    await replacement.fill(value)
    await confirmation.fill(value)
    await save.click()
    await page
      .getByRole('alert')
      .filter({ hasText: value === 'old' ? /must be different/ : /Enter a new password/ })
      .waitFor()
  }
  await replacement.fill('rejected')
  await page.getByLabel('Confirm new password', { exact: true }).fill('rejected')
  await save.click()
  await page.getByText(/username and password are too long together/).waitFor()
  await page.getByLabel('New password', { exact: true }).fill('new')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new')
  await save.click()
  await page.getByText(/Could not save/).waitFor()
  failSave = false
  await checkRateLimit(page, 'PUT', '**/api/credentials/password', save)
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
    await routeOnce(page, 'GET', '**/api/session', route => pending.resolve(route))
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
  await page.goto(origin + 'settings/account')
  await page.getByLabel('Current password', { exact: true }).fill('old')
  await page.getByLabel('New password', { exact: true }).fill('new')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new')
  active = false
  await page.getByRole('button', { name: 'Save new password' }).click()
  await page.getByText(/session has expired/).waitFor()
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
})

test('An existing long username can be shortened to 64 code points without changing the password', async t => {
  const name = '中'.repeat(63) + '😀'
  const original = name + '字'
  let userName = original
  let active = true
  const writes = []
  const page = await openPage(t, (method, path, data) => {
    if (path === '/api/history/settings') return historySettings
    if (method === 'GET' && path === '/api/session')
      return active ? { json: { userName, passwordChangeRequired: false } } : unauthorized
    if (method === 'PUT' && path === '/api/credentials/username') {
      writes.push(data)
      userName = data.userName
      active = false
      return success
    }
    if (method === 'POST' && path === '/api/session') {
      active = data.userName === userName && data.password === 'original'
      return active ? success : unauthorized
    }
    return { status: 404 }
  })

  await page.goto(origin + 'settings/account')
  await page.getByText(original, { exact: true }).first().waitFor()
  await page.getByLabel('Current password', { exact: true }).fill('unsaved')
  const edit = page.getByRole('button', { name: 'Edit username' })
  await edit.click()
  const input = page.getByLabel('New username', { exact: true })
  const save = page.getByRole('button', { name: 'Save username' })
  assert.equal(await input.inputValue(), original)
  await page.getByText('65 / 64').waitFor()
  await page.getByText(/at most 64 Unicode code points/).waitFor()
  assert(await save.isDisabled())
  await input.fill('temporary')
  await page.getByRole('button', { name: 'Cancel' }).click()
  assert.equal(await page.getByLabel('Current password', { exact: true }).inputValue(), 'unsaved')
  await edit.click()
  assert.equal(await input.inputValue(), original)
  await input.fill(name + '😀')
  assert(await save.isDisabled())
  await input.fill(name)
  await page.getByText('64 / 64').waitFor()
  await save.click()
  await page.getByText(/Username changed.*original password.*sync clients/).waitFor()
  assert.deepEqual(writes, [{ userName: name }])
  await page.getByLabel('Username').fill(name)
  await page.getByLabel('Password', { exact: true }).fill('original')
  await page.getByRole('button', { name: 'Sign in' }).click()
  await page.getByRole('link', { name: 'Account and security' }).click()
  await edit.waitFor()
  await page.getByText(name, { exact: true }).first().waitFor()
})

test('Invalid usernames stay local and failed saves can be retried in the dialog', async t => {
  const writes = []
  const page = await openPage(t, (method, path, data) => {
    if (method === 'GET' && path === '/api/session') return writes.length < 3 ? signedIn : unauthorized
    if (method !== 'PUT' || path !== '/api/credentials/username') return { status: 404 }
    writes.push(data.userName)
    return { status: [400, 500, 204][writes.length - 1] }
  })
  await page.goto(origin + 'settings/account')
  await page.getByRole('button', { name: 'Edit username' }).click()
  const dialog = page.getByRole('dialog')
  const input = dialog.getByLabel('New username')
  const save = dialog.getByRole('button', { name: 'Save username' })
  await save.click()
  await dialog.getByText(/different username/).waitFor()
  for (const invalid of ['', '  ', 'bad:name', 'bad\u007fname']) {
    await input.fill(invalid)
    await save.click()
    await dialog.getByText(/non-blank username/).waitFor()
  }
  assert.deepEqual(writes, [])
  await input.fill('rejected')
  await save.click()
  await dialog.getByText(/server rejected/).waitFor()
  assert.equal(await input.inputValue(), 'rejected')
  await input.fill('replacement')
  await save.click()
  await dialog.getByText(/Could not save/).waitFor()
  assert.equal(await input.inputValue(), 'replacement')
  await save.click()
  await page.getByText(/Username changed/).waitFor()
  assert.deepEqual(writes, ['rejected', 'replacement', 'replacement'])
})

test(
  'Restoring a cached page cancels a pending rename and reloads the account',
  { timeout: 15000 },
  async t => {
    let account = signedIn
    const page = await openPage(t, () => account)
    const pending = Promise.withResolvers()
    await page.route('**/api/credentials/username', route => pending.resolve(route), { times: 1 })
    await page.goto(origin + 'settings/account')
    await page.getByRole('button', { name: 'Edit username' }).click()
    await page.getByLabel('New username').fill('pending')
    await page.getByRole('button', { name: 'Save username' }).click()
    const rename = await pending.promise
    const cancelled = page.waitForEvent('requestfailed', request => request === rename.request())
    account = { json: { userName: 'latest', passwordChangeRequired: false } }
    await restoreCachedPage(page)
    await rename.fulfill(success)
    await cancelled
    await page.getByText('latest', { exact: true }).first().waitFor()
    assert.equal(await page.getByRole('dialog').count(), 0)
    assert.equal(page.url(), origin + 'settings/account')
  },
)

test('Signed-in home and the brand link open history settings', async t => {
  const page = await openPage(t, (method, path) =>
    method === 'GET' && path === '/api/session' ? signedIn : historySettings,
  )
  await page.goto(origin)
  const history = page.getByRole('heading', { name: 'History' })
  await history.waitFor()
  assert.equal(page.url(), origin + 'settings/history')
  await page.getByRole('link', { name: 'Account and security' }).click()
  await page.getByLabel('Current password', { exact: true }).waitFor()
  await page.getByRole('link', { name: 'SyncClipboard' }).click()
  await history.waitFor()
  assert.equal(page.url(), origin + 'settings/history')
})

test('About keeps the settings navigation and preferences during session checks', async t => {
  const page = await openPage(t, (method, path) =>
    method === 'GET' && path === '/api/session' ? signedIn : historySettings,
  )
  await page.setViewportSize({ width: 360, height: 740 })
  await page.goto(origin)
  const navigation = await page.getByRole('button', { name: 'Menu' }).elementHandle()
  const owner = await page.getByText('owner', { exact: true }).elementHandle()
  const appearance = page.getByRole('combobox', { name: 'Appearance, System' })
  await appearance.click()
  await page.getByRole('option', { name: 'Dark' }).click()
  const signOut = await page.getByRole('button', { name: 'Sign out' }).elementHandle()
  const pending = Promise.withResolvers()
  await routeOnce(page, 'GET', '**/api/session', route => pending.resolve(route))
  await navigation.click()
  const panel = page.getByRole('dialog', { name: 'Menu' })
  await panel.waitFor()
  assert.notEqual(await panel.evaluate(el => getComputedStyle(el).backgroundColor), 'rgba(0, 0, 0, 0)')
  await page.keyboard.press('Escape')
  await panel.waitFor({ state: 'hidden' })
  await navigation.click()
  await page.getByRole('link', { name: 'About' }).click()
  const check = await pending.promise
  assert(await navigation.isVisible())
  assert(await owner.isVisible())
  assert(await signOut.isVisible())
  await check.fulfill(signedIn)
  await page.getByRole('heading', { name: 'About' }).waitFor()
  assert.equal(page.url(), origin + 'settings/about')
  assert.equal(
    await page.getByRole('link', { name: 'Documentation' }).getAttribute('href'),
    'https://syncclipboard.top/en/',
  )
  await page.getByRole('combobox', { name: 'Language, System' }).click()
  await page.getByRole('option', { name: '简体中文' }).click()
  await page.getByRole('heading', { name: '关于' }).waitFor()
  assert.equal(
    await page.getByRole('link', { name: '使用文档' }).getAttribute('href'),
    'https://syncclipboard.top/',
  )
  await page.getByRole('button', { name: '菜单' }).click()
  await page.getByRole('link', { name: '账号与安全' }).click()
  await page.getByRole('heading', { name: '账号与安全' }).waitFor()
  assert(await navigation.isVisible())
  assert(await owner.isVisible())
  assert(await signOut.isVisible())
  await page.getByRole('combobox', { name: '外观，深色' }).waitFor()
})

test('Custom appearance and language menus', async t => {
  const page = await openPage(t, (method, path) =>
    method === 'GET' && path === '/api/session' ? signedIn : historySettings,
  )
  await page.goto(origin)
  const picker = name => page.getByRole('combobox', { name, exact: true })
  await picker('Appearance, System').click()
  const menu = page.getByRole('listbox')
  await menu.waitFor()
  assert.notEqual(await menu.evaluate(el => getComputedStyle(el).backgroundColor), 'rgba(0, 0, 0, 0)')
  await page.getByRole('option', { name: 'Dark' }).click()
  await picker('Appearance, Dark').waitFor()
  await picker('Language, System').click()
  await page.getByRole('option', { name: '简体中文' }).click()
  await page.reload()
  await page.getByRole('heading', { name: '历史记录' }).waitFor()
  assert.equal(await page.locator('html').getAttribute('data-theme'), 'dark')
  await picker('语言，简体中文').waitFor()
  await picker('外观，深色').press('Enter')
  await page.getByRole('option', { name: '深色' }).waitFor()
  await page.keyboard.press('Escape')
  assert.equal(await page.getByRole('listbox').count(), 0)
})

test('Tab visits credential inputs, submit and password controls without trapping focus', async t => {
  let account = unauthorized
  const page = await openPage(t, () => account)
  const cases = [
    [unauthorized, 'login', ['Username', 'Password'], 'Sign in'],
    [
      firstLogin,
      'change-password',
      ['Username', 'New password', 'Confirm new password'],
      'Save username and password',
    ],
    [
      signedIn,
      'settings/account',
      ['Current password', 'New password', 'Confirm new password'],
      'Save new password',
    ],
  ]

  for (const [session, path, labels, submit] of cases) {
    account = session
    await page.goto(origin + path)
    const fields = labels.map(label => page.getByLabel(label, { exact: true }))
    const toggleLabels = labels.filter(label => label !== 'Username')
    const toggles = toggleLabels.map(label =>
      page.getByRole('button', { name: 'Show ' + label, exact: true }),
    )
    const controls = [...fields, page.getByRole('button', { name: submit, exact: true }), ...toggles]
    await fields[0].focus()
    for (const next of controls.slice(1)) {
      await page.keyboard.press('Tab')
      assert(await next.evaluate(el => el === document.activeElement), String(next))
    }
    for (const previous of controls.slice(0, -1).reverse()) {
      await page.keyboard.press('Shift+Tab')
      assert(await previous.evaluate(el => el === document.activeElement), String(previous))
    }
    await page.keyboard.press('Shift+Tab')
    assert.equal(await page.locator('form :focus').count(), 0)
    await toggles.at(-1).focus()
    await page.keyboard.press('Tab')
    assert.equal(await page.locator('form :focus').count(), 0)
    for (const label of toggleLabels) {
      const field = page.getByLabel(label, { exact: true })
      await page.getByRole('button', { name: 'Show ' + label, exact: true }).press('Space')
      assert.equal(await field.getAttribute('type'), 'text')
      await page.getByRole('button', { name: 'Hide ' + label, exact: true }).click()
      assert.equal(await field.getAttribute('type'), 'password')
    }
  }
})
