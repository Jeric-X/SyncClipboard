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
  waitForSession,
} from '../browser.mjs'

const defaults = {
  maxSavedHistoryCount: 1000,
  historyRetentionMinutes: 0,
  protectTaggedRecords: true,
  protectTitledRecords: true,
}

async function selectUnit(page, label) {
  await page.getByRole('combobox', { name: 'Time unit' }).click()
  await page.getByRole('option', { name: label, exact: true }).click()
}

async function historyPage(t, respond) {
  const page = await openPage(t, (method, path, data) => {
    if (method === 'GET' && path === '/api/session') return signedIn
    if (path === '/api/history/settings') return respond(method, data)
    return { status: 404 }
  })
  await page.goto(origin + 'settings')
  return {
    page,
    count: page.getByLabel('Record limit'),
    duration: page.getByLabel('Keep records for'),
    unit: page.getByRole('combobox', { name: 'Time unit' }),
    tagged: page.getByRole('switch', { name: 'Keep tagged records' }),
    titled: page.getByRole('switch', { name: 'Keep titled records' }),
    save: page.getByRole('button', { name: 'Save settings' }),
    undo: page.getByRole('button', { name: 'Undo changes' }),
  }
}

test('Limits, time units and independent protection switches round-trip', async t => {
  let stored = defaults
  const { page, count, duration, unit, tagged, titled, save, undo } = await historyPage(t, (method, data) => {
    if (method === 'GET') return { json: stored }
    if (method !== 'PUT') return { status: 405 }
    stored = data
    return success
  })
  async function commit(minutes) {
    await save.click()
    await page.getByRole('button', { name: 'Undo changes' }).waitFor({ state: 'detached' })
    assert(await save.isDisabled())
    assert.equal(stored.historyRetentionMinutes, minutes)
  }

  assert.equal(await count.inputValue(), '1000')
  assert.equal(page.url(), origin + 'settings/history')
  assert.equal(await duration.inputValue(), '0')
  assert.equal(await unit.innerText(), 'Days')
  assert(await save.isDisabled())
  await count.fill('0')
  await tagged.click()
  await duration.fill('7')
  assert.deepEqual(stored, defaults)
  await commit(10080)
  assert.deepEqual(stored, {
    ...defaults,
    maxSavedHistoryCount: 0,
    historyRetentionMinutes: 10080,
    protectTaggedRecords: false,
  })
  await titled.click()
  await count.fill('123')
  await selectUnit(page, 'Hours')
  await undo.click()
  assert.equal(await count.inputValue(), '0')
  assert.equal(await duration.inputValue(), '7')
  assert.equal(await unit.innerText(), 'Days')
  assert.equal(await titled.getAttribute('aria-checked'), 'true')
  assert.equal(await tagged.getAttribute('aria-checked'), 'false')
  await tagged.click()
  await titled.click()
  await duration.fill('13')
  for (const [label, factor] of [
    ['Minutes', 1],
    ['Hours', 60],
    ['Days', 1440],
  ]) {
    await selectUnit(page, label)
    await commit(13 * factor)
    await page.reload()
    assert.equal(await duration.inputValue(), '13')
    assert.equal(await unit.innerText(), label)
  }
  assert.equal(stored.protectTaggedRecords, true)
  assert.equal(stored.protectTitledRecords, false)
  await selectUnit(page, 'Minutes')
  await duration.fill('4294967295')
  await commit(4294967295)
  await page.reload()
  assert.equal(await duration.inputValue(), '4294967295')
  assert.equal(await unit.innerText(), 'Minutes')
  await duration.fill('0')
  await commit(0)
})

test('Invalid numbers never save and retry preserves edits across server failures', async t => {
  let failed = true
  const writes = []
  const { page, count, duration, save } = await historyPage(t, (method, data) => {
    if (method === 'GET') return failed ? { status: 500 } : { json: defaults }
    writes.push(data)
    return { status: [400, 500, 204][writes.length - 1] }
  })
  await page.getByText(/Could not load/).waitFor()
  failed = false
  await page.getByRole('button', { name: 'Retry' }).click()
  await duration.waitFor()
  const durationPosition = await duration.boundingBox()
  for (const text of ['', '-1', '1.2', '1e3', '4294967296']) {
    await count.fill(text)
    assert(await save.isDisabled())
    assert.deepEqual(await duration.boundingBox(), durationPosition)
  }
  await count.fill('4294967295')
  await selectUnit(page, 'Hours')
  for (const text of ['', '-1', '1.2', '1e3', '71582789']) {
    await duration.fill(text)
    assert(await save.isDisabled())
  }
  assert.deepEqual(writes, [])
  await duration.fill('2')
  await save.click()
  await page.getByText(/server rejected/).waitFor()
  await save.click()
  await page.getByText(/Could not save/).waitFor()
  assert.equal(await duration.inputValue(), '2')
  await save.click()
  await page.getByRole('button', { name: 'Undo changes' }).waitFor({ state: 'detached' })
  assert.deepEqual(
    writes,
    Array(3).fill({ ...defaults, maxSavedHistoryCount: 4294967295, historyRetentionMinutes: 120 }),
  )
})

test('Undo reloads the committed settings after a lost save response', async t => {
  let stored = defaults
  const { page, count, save, undo } = await historyPage(t, () => ({ json: stored }))
  await count.fill('2')
  await page.route(
    '**/api/history/settings',
    route => {
      stored = route.request().postDataJSON()
      return route.abort()
    },
    { times: 1 },
  )
  await save.click()
  await page.getByText(/could not be confirmed/).waitFor()
  assert.equal(await count.inputValue(), '2')
  await count.fill('1000')
  await undo.click()
  await undo.waitFor({ state: 'detached' })
  assert.equal(await count.inputValue(), '2')
  assert(await save.isDisabled())
})

test('Undo after a timed-out save allows retrying a failed reload', { timeout: 15000 }, async t => {
  let offline = false
  const { page, count, save, undo } = await historyPage(t, () =>
    offline ? { status: 503 } : { json: defaults },
  )
  await count.fill('5')
  await page.clock.install()
  const pending = Promise.withResolvers()
  await page.route('**/api/history/settings', route => pending.resolve(route), { times: 1 })
  await save.click()
  const write = await pending.promise
  await page.clock.fastForward(60000)
  await page.getByText(/Request timed out/).waitFor()
  await write.abort()
  offline = true
  await undo.click()
  await page.getByText(/Could not load/).waitFor()
  offline = false
  await page.getByRole('button', { name: 'Retry' }).click()
  await page.getByRole('img', { name: 'Unsaved changes' }).waitFor({ state: 'detached' })
  assert.equal(await count.inputValue(), '1000')
  assert(await save.isDisabled())
})

test('Signing out cancels an unfinished history load', { timeout: 15000 }, async t => {
  let active = true
  const page = await openPage(t, (method, path) => {
    if (method === 'DELETE' && path === '/api/session') {
      active = false
      return success
    }
    return active ? signedIn : unauthorized
  })
  const pending = Promise.withResolvers()
  await page.route('**/api/history/settings', route => pending.resolve(route), { times: 1 })
  await page.goto(origin + 'settings/history')
  const read = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === read.request())
  await page.getByText('Loading history settings…').waitFor()
  await page.getByRole('button', { name: 'Sign out' }).click()
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
  await read.fulfill({ json: defaults })
  await cancelled
  assert.equal(page.url(), origin + 'login')
})

test('A failed sign-out during a history save keeps the draft and rechecks the interrupted write on undo', async t => {
  let stored = defaults
  const { page, count, save, undo } = await historyPage(t, () => ({ json: stored }))
  await count.fill('27')
  const pending = Promise.withResolvers()
  await page.route('**/api/history/settings', route => pending.resolve(route), { times: 1 })
  await save.click()
  const write = await pending.promise
  stored = write.request().postDataJSON()
  const cancelled = page.waitForEvent('requestfailed', r => r === write.request())
  page.once('dialog', dialog => dialog.accept())
  await page.getByRole('button', { name: 'Sign out' }).click()
  await cancelled
  await write.fulfill(success)
  await page.getByText(/Could not sign out/).waitFor()
  await page.getByText(/The save could not be confirmed/).waitFor()
  assert.equal(await count.inputValue(), '27')
  await undo.click()
  await undo.waitFor({ state: 'hidden' })
  assert.equal(await count.inputValue(), '27')
  assert(await save.isDisabled())
})

test('Leaving or signing out prompts before discarding unsaved changes', async t => {
  const { page, count, undo } = await historyPage(t, () => ({ json: defaults }))
  const account = page.getByRole('link', { name: 'Account and security' })
  let dialogs = 0
  page.on('dialog', async dialog => {
    assert.match(dialog.message(), /Discard unsaved changes/)
    if (++dialogs === 3) await dialog.accept()
    else await dialog.dismiss()
  })
  await count.fill('27')
  await page.getByRole('link', { name: 'SyncClipboard' }).click()
  assert.equal(await count.inputValue(), '27')
  assert.equal(dialogs, 0)
  await account.click()
  await page.getByRole('button', { name: 'Sign out' }).click()
  assert.equal(await count.inputValue(), '27')
  assert.equal(dialogs, 2)
  await account.click()
  await page.getByRole('heading', { name: 'Account and security' }).waitFor()
  await page.goBack()
  assert.equal(await count.inputValue(), '1000')
  await count.fill('20')
  await undo.click()
  await account.click()
  await page.getByRole('heading', { name: 'Account and security' }).waitFor()
  assert.equal(dialogs, 3)
})

test(
  'Only a pending history write warns that the server may still save changes',
  { timeout: 15000 },
  async t => {
    const { page, count, save } = await historyPage(t, () => ({ json: defaults }))
    await count.fill('7')
    const account = page.getByRole('link', { name: 'Account and security' })
    const messages = []
    page.on('dialog', async dialog => {
      messages.push(dialog.message())
      if (messages.length === 1) await dialog.accept()
      else await dialog.dismiss()
    })

    const signOut = Promise.withResolvers()
    await routeOnce(page, 'DELETE', '**/api/session', route => signOut.resolve(route))
    await page.getByRole('button', { name: 'Sign out' }).click()
    const logout = await signOut.promise
    await account.click()
    assert.match(messages[1], /Discard unsaved changes/)
    await logout.fulfill({ status: 500 })
    await page.getByText(/Could not sign out/).waitFor()

    const pending = Promise.withResolvers()
    await page.route('**/api/history/settings', route => pending.resolve(route), { times: 1 })
    await save.click()
    const write = await pending.promise
    assert.equal(await save.getAttribute('aria-busy'), 'true')
    assert(await save.isDisabled())
    await account.click()
    assert.match(messages[2], /Leave while saving/)
    await write.fulfill(success)
    await page.getByRole('button', { name: 'Undo changes' }).waitFor({ state: 'detached' })
  },
)

for (const outcome of ['401', 'network error']) {
  test(`Leaving history cancels the save and ignores a late ${outcome} after returning`, async t => {
    const { page, count, save } = await historyPage(t, () => ({ json: defaults }))
    await count.fill('27')
    await page.evaluate(() => {
      const fetch = window.fetch
      window.fetch = (url, options) => {
        if (options.method !== 'PUT') return fetch(url, options)
        // Simulate a response that still reaches the caller after cancellation.
        return new Promise((resolve, reject) => {
          window.finishSave = outcome => {
            if (outcome === '401') resolve(new Response(null, { status: 401 }))
            else reject(new TypeError('Network error'))
            return options.signal.aborted
          }
        })
      }
    })
    await save.click()
    page.once('dialog', dialog => dialog.accept())
    await page.getByRole('link', { name: 'Account and security' }).click()
    await page.getByRole('heading', { name: 'Account and security' }).waitFor()
    await page.goBack()
    await count.fill('42')
    assert(await page.evaluate(result => window.finishSave(result), outcome))
    assert.equal(await count.inputValue(), '42')
    assert.equal(await page.getByRole('alert').count(), 0)
    await count.fill('1000')
    assert(await save.isDisabled())
  })
}

test('Cache restoration cancels a pending save and reloads server values', { timeout: 15000 }, async t => {
  let stored = defaults
  const { page, count, save } = await historyPage(t, () => ({ json: stored }))
  await count.fill('27')
  const pending = Promise.withResolvers()
  await page.route('**/api/history/settings', route => pending.resolve(route), { times: 1 })
  await save.click()
  const write = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === write.request())
  stored = { ...defaults, maxSavedHistoryCount: 52 }
  await restoreCachedPage(page)
  await write.fulfill(unauthorized)
  await cancelled
  assert.equal(await count.inputValue(), '52')
  assert(await save.isDisabled())
})

test('Revocation during save returns to sign-in even with unsaved changes', async t => {
  let active = true
  const page = await openPage(t, (method, path) => {
    if (method === 'PUT') active = false
    if (!active) return unauthorized
    return method === 'GET' && path === '/api/session' ? signedIn : { json: defaults }
  })
  await page.goto(origin + 'settings/history')
  await page.getByLabel('Record limit').fill('7')
  await page.getByRole('button', { name: 'Save settings' }).click()
  await page.getByText(/session has expired/).waitFor()
})

test('Settings navigation keeps the shared controls while rechecking the session', async t => {
  const { page, count } = await historyPage(t, () => ({ json: defaults }))
  await count.click()
  assert.equal(await count.evaluate(el => getComputedStyle(el).outlineStyle), 'none')
  await page.keyboard.press('Tab')
  assert.equal(
    await page.getByLabel('Keep records for').evaluate(el => getComputedStyle(el).outlineStyle),
    'solid',
  )
  const navigation = await page.getByRole('navigation').elementHandle()
  const signOut = await page.getByRole('button', { name: 'Sign out' }).elementHandle()
  const pending = Promise.withResolvers()
  await routeOnce(page, 'GET', '**/api/session', route => pending.resolve(route))
  await page.getByRole('link', { name: 'Account and security' }).click()
  const check = await pending.promise
  assert(await navigation.isVisible())
  assert(await signOut.isVisible())
  assert.equal(await count.count(), 0)
  await check.fulfill(signedIn)
  await page.getByLabel('Current password', { exact: true }).waitFor()
  await page.goBack()
  await count.waitFor()
  assert(await navigation.isVisible())
  assert(await signOut.isVisible())
})

test('An old tab cannot replay a history draft after switching sign-ins', async t => {
  const conflict = { status: 409, json: { code: 'session_changed' } }
  let writes = 0
  const { page, count, save } = await historyPage(t, method => {
    if (method === 'GET') return { json: defaults }
    writes++
    return conflict
  })
  await count.fill('321')
  const write = page.waitForRequest(request => request.method() === 'PUT')
  await save.click()
  assert.equal((await write).headers()['x-syncclipboard-session'], 'login-one')
  await page.getByText(/sign-in has changed/).waitFor()
  assert.equal(await count.count(), 0)
  await routeOnce(page, 'GET', '**/api/session', route =>
    route.fulfill({
      json: { ...signedIn.json, userName: 'other' },
      headers: { 'X-SyncClipboard-Session': 'login-two' },
    }),
  )
  await page.getByRole('button', { name: 'Refresh' }).click()
  await page.getByText('other', { exact: true }).waitFor()
  assert.equal(await count.inputValue(), '1000')
  assert.equal(writes, 1)
})

test('Returning to a tab preserves drafts only for the same sign-in', async t => {
  const { page, count } = await historyPage(t, () => ({ json: defaults }))
  await count.fill('321')
  async function resume() {
    const checked = waitForSession(page)
    await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')))
    return checked
  }
  await resume()
  assert.equal(await count.inputValue(), '321')
  await routeOnce(page, 'GET', '**/api/session', route =>
    route.fulfill({ status: 409, json: { code: 'session_changed' } }),
  )
  const response = await resume()
  assert.equal(response.request().headers()['x-syncclipboard-session'], 'login-one')
  await page.getByText(/sign-in has changed/).waitFor()
  assert.equal(await count.count(), 0)
})
