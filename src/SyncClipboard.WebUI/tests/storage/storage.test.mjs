import assert from 'node:assert/strict'
import { test } from 'node:test'
import { openPage, origin, restoreCachedPage, signedIn, unauthorized } from '../browser.mjs'

const owner = {
  ...signedIn.json,
  isOwner: true,
  userId: 'default_user',
  state: 'enabled',
  revision: 'a'.repeat(32),
}
const member = { ...owner, userName: 'other', isOwner: false, userId: 'stable-id' }
const admin = '/api/server/storage'
const target = '/api/users/stable-id/storage'
const targetLimits = target + '/limits'
const ownerStorage = '/api/users/default_user/storage'
const account = '/api/storage'
const usage = { usedBytes: 1024, activeHistoryCount: 5, state: 'ready', measuredAt: '2026-01-01T00:00:00Z' }
const effectiveLimits = { storageBytes: 2048, historyCount: 10 }
const inherited = {
  usage,
  effectiveLimits,
  defaults: effectiveLimits,
  overrides: { storageBytes: null, historyCount: null },
}

function row(page, id = member.userId) {
  return page.getByRole('listitem').filter({ hasText: id })
}

async function choose(page, name) {
  await row(page).getByRole('button').click()
  await page.getByRole('menuitem', { name, exact: true }).click()
}

test('Members can repair unavailable usage, without requesting any admin data', async t => {
  const paths = []
  let measured = false
  const page = await openPage(t, (method, path, body) => {
    paths.push(path)
    if (method === 'GET' && path === '/api/session') return { json: member }
    if (path === account + '/recalculate' && method === 'POST') {
      assert.deepEqual(body, {})
      measured = true
      return { json: { usage } }
    }
    if (path === account) return measured ? { json: { usage, effectiveLimits } } : { status: 503 }
    return { status: 404 }
  })
  await page.goto(origin + 'admin/storage')
  await page.waitForURL(origin + 'settings/history')
  await page.getByRole('link', { name: 'My storage' }).click()
  await page.getByText(/Usage is unavailable/).waitFor()
  await page.getByRole('button', { name: 'Recalculate usage' }).click()
  await page.getByText('1 KiB / 2 KiB').waitFor()
  assert.equal(await page.getByText('Edit account limits').count(), 0)
  assert.equal(await page.getByText('Server management').count(), 0)
  assert(!paths.some(path => path.startsWith('/api/server/') || path.startsWith('/api/users')))
})

test('Selected account, independent overrides, lower defaults and server totals are read back after writes', async t => {
  let limits = { instanceBytes: 4096, defaults: effectiveLimits }
  let overrides = { storageBytes: null, historyCount: 0 }
  let usedBytes = 1024
  const page = await openPage(t, (method, path, body) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: [member, owner] }
    if (path === admin) return { json: { ...limits, usage: { ...usage, usedBytes: usedBytes + 1024 } } }
    if (path === admin + '/limits' && method === 'PUT') return { json: (limits = body) }
    if (path === ownerStorage) return { json: inherited }
    if (path === target + '/recalculate' && method === 'POST') {
      assert.deepEqual(body, {})
      usedBytes = 3072
      return { json: { usage: { ...usage, usedBytes } } }
    }
    if (method === 'PUT' && path === targetLimits) return { json: (overrides = body) }
    if (method !== 'GET' || path !== target) return { status: 404 }
    return {
      json: {
        usage: { ...usage, usedBytes },
        defaults: limits.defaults,
        overrides,
        effectiveLimits: {
          storageBytes: overrides.storageBytes ?? limits.defaults.storageBytes,
          historyCount: overrides.historyCount ?? limits.defaults.historyCount,
        },
      },
    }
  })
  await page.setViewportSize({ width: 320, height: 640 })
  await page.goto(origin + 'admin/users')
  const click = name => page.getByRole('button', { name, exact: true }).click()
  await page.getByText('5 / 10').waitFor()
  await page.getByText('5 / Unlimited').waitFor()
  await choose(page, 'Recalculate usage')
  await page.getByText('3 KiB / 2 KiB').waitFor()
  await page.getByText('Over limit').waitFor()
  await choose(page, 'Edit account limits')
  await page.getByRole('dialog').getByText(member.userId).waitFor()
  const count = page.getByRole('textbox', { name: 'Record limit' })
  const dialog = page.getByRole('dialog')
  const bounds = await dialog.boundingBox()
  const save = dialog.getByRole('button', { name: 'Save limits' })
  const savePosition = await save.boundingBox()
  await count.fill('2147483648')
  await dialog.getByText('The record limit is too large.').waitFor()
  assert(await save.isDisabled())
  assert.deepEqual(await dialog.boundingBox(), bounds)
  assert.deepEqual(await save.boundingBox(), savePosition)
  await count.fill('0')
  await dialog.getByRole('alert').waitFor({ state: 'hidden' })
  assert.deepEqual(await save.boundingBox(), savePosition)
  await count.fill('')
  await page.getByRole('textbox', { name: 'Storage limit' }).fill('0')
  await page.getByText(/Lowering limits/).waitFor()
  assert.deepEqual(await save.boundingBox(), savePosition)
  await click('Save limits')
  await page.getByText('3 KiB / Unlimited').waitFor()
  assert.deepEqual(overrides, { storageBytes: 0, historyCount: null })
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  await click('Menu')
  await page.getByRole('link', { name: 'Storage and quotas' }).click()
  await page.getByText('4 KiB / 4 KiB').waitFor()
  await page.getByText('Limit reached').waitFor()
  await page.getByRole('heading', { name: 'Default limits per account' }).waitFor()
  await page.getByRole('textbox', { name: 'Server capacity' }).fill('3')
  await count.fill('4')
  await page.getByText(/Lowering limits/).waitFor()
  await page.getByText(/Current usage already/).waitFor()
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  await click('Save limits')
  await page.getByText('4 KiB / 3 KiB').waitFor()
  assert.deepEqual(limits, { instanceBytes: 3072, defaults: { storageBytes: 2048, historyCount: 4 } })
  await click('Menu')
  await page.getByRole('link', { name: 'Users' }).click()
  await page.getByText('5 / 4').waitFor()
})

test('Editing a healthy account refreshes only its quota when another measurement is missing', async t => {
  const requests = []
  let quota = inherited
  const page = await openPage(t, (method, path, body) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: [owner, member] }
    requests.push([method, path])
    if (path === admin || path === ownerStorage) return { status: 503 }
    if (method === 'PUT' && path === targetLimits) {
      assert.deepEqual(body, { storageBytes: null, historyCount: 0 })
      quota = { ...quota, overrides: body, effectiveLimits: { storageBytes: 4096, historyCount: 0 } }
      return { json: body }
    }
    return method === 'GET' && path === target ? { json: quota } : { status: 404 }
  })
  await page.goto(origin + 'admin/users')
  await row(page, owner.userId).getByText('Usage unavailable').waitFor()
  await row(page).getByText('1 KiB / 2 KiB').waitFor()
  requests.length = 0
  quota = {
    usage: { ...usage, usedBytes: 5120 },
    defaults: { storageBytes: 4096, historyCount: 20 },
    overrides: { storageBytes: 8192, historyCount: null },
    effectiveLimits: { storageBytes: 8192, historyCount: 20 },
  }
  await choose(page, 'Edit account limits')
  const capacity = page.getByRole('textbox', { name: 'Storage limit' })
  assert.equal(await capacity.inputValue(), '8')
  assert.equal(await capacity.getAttribute('placeholder'), '4 KiB')
  await capacity.fill('')
  await page.getByRole('textbox', { name: 'Record limit' }).fill('0')
  await page.getByText(/Current usage already meets or exceeds/).waitFor()
  await page.getByRole('button', { name: 'Save limits' }).click()
  await row(page).getByText('5 KiB / 4 KiB').waitFor()
  await row(page).getByText('5 / Unlimited').waitFor()
  assert.deepEqual(requests, [
    ['GET', target],
    ['PUT', targetLimits],
    ['GET', target],
  ])
})

test('A cached page rechecks permissions and an expired recalculation cannot redirect a later page', async t => {
  let user = owner
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: user }
    if (path === '/api/users') return { json: [owner] }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (path === account) return { json: { usage, effectiveLimits } }
    return { status: 503 }
  })
  await page.goto(origin + 'admin/storage')
  await page.getByText('Server usage').waitFor()
  user = member
  await restoreCachedPage(page)
  await page.waitForURL(origin + 'settings/history')
  await page.getByRole('link', { name: 'My storage' }).click()
  const pending = Promise.withResolvers()
  await page.route('**/api/storage/recalculate', route => pending.resolve(route))
  await page.getByRole('button', { name: 'Recalculate usage' }).click()
  const route = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === route.request())
  await page.getByRole('link', { name: 'About' }).click()
  await page.getByRole('heading', { name: 'About' }).waitFor()
  await route.fulfill(unauthorized)
  await cancelled
  assert.equal(page.url(), origin + 'settings/about')
})

test('A failed sign-out does not hide subsequent limit warnings', async t => {
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'DELETE' && path === '/api/session') return { status: 500 }
    return { status: 404 }
  })
  await page.goto(origin + 'admin/storage')
  const capacity = page.getByRole('textbox', { name: 'Server capacity' })
  await capacity.waitFor()
  await page.getByRole('button', { name: 'Sign out' }).click()
  const failure = page.getByText(/Could not sign out/)
  await failure.waitFor()
  await capacity.fill('1')
  const warning = page.getByText(/Current usage already meets or exceeds/)
  await warning.waitFor()
  assert(await failure.isVisible())
  await failure.waitFor({ state: 'hidden', timeout: 8000 })
  assert(await warning.isVisible())
})

test('Editing a failed save shows the warning for the new limit before retrying', async t => {
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'PUT' && path === admin + '/limits') return { status: 500 }
    return { status: 404 }
  })
  await page.goto(origin + 'admin/storage')
  const capacity = page.getByRole('textbox', { name: 'Server capacity' })
  await capacity.fill('8')
  await page.getByRole('button', { name: 'Save limits' }).click()
  await page.getByText(/Could not confirm the latest usage/).waitFor()
  await capacity.fill('1')
  await page.getByText(/Current usage already meets or exceeds/).waitFor()
})

test('Loss of access during a save removes the previous admin data and controls', async t => {
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: [owner, member] }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'PUT') return { status: 403 }
    return { json: inherited }
  })
  await page.goto(origin + 'admin/storage')
  const capacity = page.getByRole('textbox', { name: 'Server capacity' })
  const save = page.getByRole('button', { name: 'Save limits' })
  for (const invalid of ['', '-1', '2.5', 'text']) {
    await capacity.fill(invalid)
    await page.getByText('Enter a non-negative whole number.').waitFor()
    assert(await save.isDisabled())
  }
  await capacity.fill('9007199254740992')
  await page.getByText('The storage limit is too large.').waitFor()
  assert(await save.isDisabled())
  await capacity.fill('1')
  await save.click()
  await page.getByText(/Access denied/).waitFor()
  assert.equal(await page.getByText('Server usage').count(), 0)
  assert.equal(await save.count(), 0)
})

async function delayEditor(t) {
  let signedIn = true
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return signedIn ? { json: owner } : unauthorized
    if (path === '/api/users') return { json: [member] }
    if (path === target) return { json: inherited }
    if (method === 'DELETE' && path === '/api/session') {
      signedIn = false
      return { status: 204 }
    }
    return { status: 404 }
  })
  await page.goto(origin + 'admin/users')
  await row(page).getByText('5 / 10').waitFor()
  const pending = Promise.withResolvers()
  await page.route('**' + target, route => pending.resolve(route))
  await choose(page, 'Edit account limits')
  const read = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === read.request())
  return { page, read, cancelled }
}

test('Leaving the page cancels a delayed account limit read before the dialog opens', async t => {
  const { page, read, cancelled } = await delayEditor(t)
  await page.getByRole('link', { name: 'About' }).click()
  await cancelled
  await read.fulfill(unauthorized)
  await page.getByRole('heading', { name: 'About' }).waitFor()
  assert.equal(page.url(), origin + 'settings/about')
})

test('Signing out cancels a delayed account limit read before the dialog opens', async t => {
  const { page, read, cancelled } = await delayEditor(t)
  await page.getByRole('button', { name: 'Sign out' }).click()
  await cancelled
  await read.fulfill({ json: inherited })
  await page.waitForURL('**/login')
  await page.getByRole('button', { name: 'Sign in' }).waitFor()
  assert.equal(await page.getByRole('dialog').count(), 0)
})

test('A capacity edit preserves the history limit changed before opening the dialog', async t => {
  let historyCount = 100
  let storageBytes = null
  const page = await openPage(t, (method, path, body) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: [member] }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'PUT' && path === targetLimits) {
      historyCount = body.historyCount
      storageBytes = body.storageBytes
      return { json: body }
    }
    if (method !== 'GET' || path !== target) return { status: 404 }
    return {
      json: {
        usage,
        defaults: effectiveLimits,
        effectiveLimits: { ...effectiveLimits, historyCount },
        overrides: { storageBytes, historyCount },
      },
    }
  })
  await page.setViewportSize({ width: 360, height: 650 })
  await page.goto(origin + 'admin/users')
  await row(page).getByText('5 / 100').waitFor()
  historyCount = 200
  await choose(page, 'Edit account limits')
  assert.equal(await page.getByRole('textbox', { name: 'Record limit' }).inputValue(), '200')
  await page.getByRole('textbox', { name: 'Storage limit' }).fill('3')
  const unit = page.getByRole('combobox', { name: 'Storage limit unit' })
  await unit.click()
  await page.getByRole('option', { name: 'MiB' }).waitFor()
  await page.keyboard.press('Escape')
  await page.getByRole('listbox').waitFor({ state: 'hidden' })
  assert(await page.getByRole('dialog').isVisible())
  await unit.click()
  await page.getByRole('option', { name: 'B', exact: true }).click()
  assert.equal(await unit.innerText(), 'B')
  await unit.click()
  await page.getByRole('option', { name: 'MiB' }).click()
  await page.getByRole('button', { name: 'Save limits' }).click()
  await page.getByRole('dialog').waitFor({ state: 'hidden' })
  assert.equal(historyCount, 200)
  assert.equal(storageBytes, 3 * 1024 * 1024)
})

test('A stale account limit edit is rejected and only a new edit uses the replacement revision', async t => {
  let revision = 'b'.repeat(32)
  let count = null
  const page = await openPage(t, (method, path, body) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: [owner, { ...member, revision }] }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'PUT' && path === targetLimits) {
      if (body.historyCount === 12) return { status: 412, json: { code: 'stale_revision' } }
      count = body.historyCount
      return { json: body }
    }
    return {
      json: {
        usage,
        defaults: effectiveLimits,
        effectiveLimits: { ...effectiveLimits, historyCount: count ?? 10 },
        overrides: { storageBytes: null, historyCount: count },
      },
    }
  })
  await page.goto(origin + 'admin/users')
  const save = async value => {
    await page.getByRole('textbox', { name: 'Record limit' }).fill(value)
    const sent = page.waitForRequest(
      request => request.method() === 'PUT' && request.url().endsWith(targetLimits),
    )
    await page.getByRole('button', { name: 'Save limits' }).click()
    return (await sent).headers()['if-match']
  }
  await choose(page, 'Edit account limits')
  revision = 'c'.repeat(32)
  assert.equal(await save('12'), '"' + 'b'.repeat(32) + '"')
  await page.getByText(/The account changed/).waitFor()
  await page.reload()
  await row(page).getByText('5 / 10').waitFor()
  await choose(page, 'Edit account limits')
  assert.equal(await save('15'), '"' + revision + '"')
  await row(page).getByText('5 / 15').waitFor()
})

test('Recalculation keeps the last measurement visible until the updated account is read', async t => {
  const read = Promise.withResolvers()
  let scanning = false
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: member }
    if (method === 'POST' && path === account + '/recalculate') {
      scanning = true
      return { json: {} }
    }
    if (path === account) return scanning ? read.promise : { json: { usage, effectiveLimits } }
    return { status: 404 }
  })
  await page.goto(origin + 'settings/storage')
  await page.getByText('1 KiB / 2 KiB').waitFor()
  const recalculate = page.getByRole('button', { name: 'Recalculate usage' })
  const refresh = page.waitForRequest('**/api/storage')
  await recalculate.click()
  await refresh
  assert(await recalculate.isDisabled())
  assert.equal(await recalculate.getAttribute('aria-busy'), 'true')
  assert(await page.getByText('1 KiB / 2 KiB').isVisible())
  read.resolve({ json: { usage: { ...usage, usedBytes: 512 }, effectiveLimits } })
  await page.getByText('512 B / 2 KiB').waitFor()
  assert(await recalculate.isEnabled())
})

test('A delayed server save keeps the same fields visible and prevents duplicate submission', async t => {
  let limits = { instanceBytes: 4096, defaults: effectiveLimits }
  const saved = Promise.withResolvers()
  const page = await openPage(t, (method, path, body) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === admin) return { json: { usage, ...limits } }
    if (method === 'PUT' && path === admin + '/limits') {
      limits = body
      return saved.promise
    }
    return { status: 404 }
  })
  await page.goto(origin + 'admin/storage')
  const capacity = page.getByRole('textbox', { name: 'Server capacity' })
  await capacity.fill('8')
  const save = page.getByRole('button', { name: 'Save limits' })
  const sent = page.waitForRequest('**/api/server/storage/limits')
  await save.click()
  await sent
  const cursor = () => save.evaluate(button => getComputedStyle(button).cursor)
  assert.equal(await cursor(), 'wait')
  assert.equal(await save.getAttribute('aria-busy'), 'true')
  assert(await save.isDisabled())
  assert(await capacity.isVisible())
  assert.equal(await capacity.inputValue(), '8')
  assert(await page.getByText('1 KiB / 4 KiB').isVisible())
  saved.resolve({ json: limits })
  await page.getByText('1 KiB / 8 KiB').waitFor()
  assert(await capacity.isEnabled())
  assert(await save.isDisabled())
  await save.hover()
  assert.equal(await cursor(), 'not-allowed')
  await capacity.fill('9')
  assert.equal(await cursor(), 'pointer')
})

test('A slow quota read does not hide other rows and is cancelled when the account disappears', async t => {
  const deleting = { ...member, userId: 'removed', state: 'deleting' }
  let users = [owner, member, deleting]
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: users }
    if (path === ownerStorage) return { json: inherited }
    return { status: 404 }
  })
  await page.addInitScript(() => {
    delete AbortSignal.any
  })
  const pending = Promise.withResolvers()
  await page.route('**' + target, route => pending.resolve(route))
  await page.goto(origin + 'admin/users')
  const first = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === first.request())
  await row(page, owner.userId).getByText('5 / 10').waitFor()
  users = [owner]
  await cancelled
  await first.fulfill(unauthorized)
  assert.equal(page.url(), origin + 'admin/users')
  assert.equal(await page.getByRole('listitem').count(), 1)
})

test('Recalculating unavailable usage shows progress on the affected account', async t => {
  const first = Promise.withResolvers()
  const scan = Promise.withResolvers()
  let ready = false
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return { json: [member] }
    if (path === target + '/recalculate' && method === 'POST') {
      ready = true
      return scan.promise
    }
    if (path === target && ready) return { json: inherited }
    if (path === target) return first.promise
    return { status: 404 }
  })
  await page.goto(origin + 'admin/users')
  const accountRow = row(page)
  const height = async () => (await accountRow.boundingBox()).height
  await accountRow.getByRole('status', { name: /Loading usage/ }).waitFor()
  const initial = await height()
  first.resolve({ status: 503 })
  await accountRow.getByText('Usage unavailable').waitFor()
  assert.equal(await height(), initial)
  const started = page.waitForRequest('**/recalculate')
  await choose(page, 'Recalculate usage')
  await started
  await accountRow.getByRole('status', { name: /Recalculating usage/ }).waitFor()
  assert.equal(await height(), initial)
  scan.resolve({ json: { usage } })
  await accountRow.getByText('5 / 10').waitFor()
  assert.equal(await height(), initial)
})

test('A temporary user list failure preserves a quota draft until deletion tracking recovers', async t => {
  const deleting = { ...member, userId: 'removing', userName: 'removed', state: 'deleting' }
  let list = { json: [member, deleting] }
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === '/api/users') return list
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (path === target) return { json: inherited }
    return { status: 404 }
  })
  await page.clock.install()
  await page.goto(origin + 'admin/users')
  await row(page).getByText('5 / 10').waitFor()
  await choose(page, 'Edit account limits')
  const count = page.getByRole('textbox', { name: 'Record limit' })
  await count.fill('71')
  list = { status: 503 }
  await page.clock.fastForward(3000)
  await page.getByText(/Could not update users/).waitFor()
  assert.equal(await count.inputValue(), '71')
  assert(await page.getByText('Deleting…').isVisible())
  list = { json: [member] }
  await page.clock.fastForward(3000)
  await page.getByText('Deleting…').waitFor({ state: 'detached' })
  assert.equal(await count.inputValue(), '71')
})
