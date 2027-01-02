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

const users = '/api/users'
const owner = {
  ...signedIn.json,
  isOwner: true,
  userId: 'default_user',
  state: 'enabled',
  revision: 'a'.repeat(32),
}
const user = { ...owner, isOwner: false, userId: 'member', userName: '成员 / 🙂', revision: 'b'.repeat(32) }
const button = (root, name) => root.getByRole('button', { name, exact: true })

async function visit(t, respond, account = () => ({ json: owner })) {
  const page = await openPage(t, (method, path, body) => {
    if (method === 'GET' && path === '/api/session') return account()
    if (path.endsWith('/storage')) return { status: 503 }
    if (path.startsWith(users)) return respond(method, path, body)
    return { status: 404 }
  })
  await page.goto(origin + 'admin/users')
  return page
}

async function confirm(page, name, submit = name) {
  await page.getByRole('listitem').filter({ hasText: user.userId }).getByRole('button').click()
  await page.getByRole('menuitem', { name, exact: true }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByText(user.userName).waitFor()
  assert(await button(dialog, 'Cancel').evaluate(el => el === document.activeElement))
  await button(dialog, submit).click()
}

test('Direct entry and cached pages require a fully configured owner', async t => {
  let current = user
  let reads = 0
  const page = await visit(
    t,
    () => {
      reads++
      return { json: [owner, user] }
    },
    () => ({ json: current }),
  )
  await page.waitForURL('**/settings/history')
  assert.equal(await page.getByRole('link', { name: 'Users' }).count(), 0)
  current = { ...owner, passwordChangeRequired: true }
  await page.goto(origin + 'admin/users')
  await page.waitForURL('**/change-password')
  assert.equal(reads, 0)
  current = owner
  await page.goto(origin + 'admin/users')
  await page.getByText(user.userName).waitFor()
  current = user
  await restoreCachedPage(page)
  await page.waitForURL('**/settings/history')
  assert.equal(reads, 1)
  assert.equal(await page.getByRole('listitem').count(), 0)
})

test('Only the username is submitted and temporary passwords disappear on close and pagehide', async t => {
  const created = { ...user, passwordChangeRequired: true }
  const writes = []
  const page = await visit(t, (method, path, body) => {
    if (method === 'GET') return { json: writes.length ? [owner, created] : [owner] }
    writes.push([method, path, body])
    return { status: path === users ? 201 : 200, json: { user: created, temporaryPassword: 'test-only' } }
  })
  await page.getByText('Server owner').waitFor()
  const ownerActions = page.getByRole('listitem').getByRole('button')
  assert.equal(await ownerActions.count(), 1)
  await ownerActions.press('Enter')
  assert.deepEqual(await page.getByRole('menuitem').allInnerTexts(), [
    'Edit account limits',
    'Recalculate usage',
  ])
  await page.keyboard.press('Escape')
  await ownerActions.and(page.locator(':focus')).waitFor()
  await button(page, 'Create user').click()
  const dialog = page.getByRole('dialog')
  await dialog.getByRole('textbox').fill(user.userName)
  await button(dialog, 'Create user').click()
  await dialog.getByText('test-only').waitFor()
  await dialog.getByText(user.userId, { exact: true }).waitFor()
  assert.deepEqual(writes, [['POST', users, { userName: user.userName }]])
  await button(dialog, 'Close').click()
  assert.equal(await page.getByText('test-only').count(), 0)
  const createdRow = page.getByRole('listitem').filter({ hasText: user.userId })
  await createdRow.getByText('Password change required').waitFor()
  await confirm(page, 'Reset password')
  await dialog.getByText('test-only').waitFor()
  assert.equal(writes[1][1], users + '/member/reset-password')
  await restoreCachedPage(page)
  await page.getByText('Password change required').waitFor()
  assert.equal(await page.getByText('test-only').count(), 0)
  assert(!(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage]).includes('test-only'))))
})

test('Disable, enable and deletion use the confirmed version and track cleanup through a retry', async t => {
  let member = user
  let deletes = 0
  let failed = false
  const page = await visit(t, (method, path, body) => {
    if (method === 'GET') {
      if (failed) member = { ...member, deletionFailed: true }
      return { json: member ? [owner, member] : [owner] }
    }
    if (method === 'DELETE' && path === users + '/member') {
      deletes++
      failed = false
      member = deletes === 1 ? { ...member, state: 'deleting' } : null
      return { status: 202 }
    }
    if (method !== 'PATCH' || path !== users + '/member') return { status: 400 }
    assert.deepEqual(body, { state: member.state === 'enabled' ? 'disabled' : 'enabled' })
    member = { ...member, state: body.state, revision: 'c'.repeat(32) }
    return success
  })
  await confirm(page, 'Disable', 'Cancel')
  const patch = page.waitForRequest(r => r.method() === 'PATCH')
  await confirm(page, 'Disable')
  assert.equal((await patch).headers()['if-match'], '"' + user.revision + '"')
  await confirm(page, 'Enable')
  await confirm(page, 'Disable')
  const request = page.waitForRequest(r => r.method() === 'DELETE')
  await confirm(page, 'Delete permanently')
  assert.equal((await request).headers()['if-match'], '"' + 'c'.repeat(32) + '"')
  await page.getByText('Deleting…').waitFor()
  failed = true
  await page.getByText('Cleanup failed').waitFor({ timeout: 10000 })
  assert.equal(deletes, 1)
  await confirm(page, 'Retry cleanup', 'Delete permanently')
  await page.getByRole('list').getByText(user.userName).waitFor({ state: 'detached' })
  assert.equal(deletes, 2)
})

test('Stale versions and lost responses reload without replaying the operation', async t => {
  let reads = 0
  let writes = 0
  const page = await visit(t, method => {
    if (method === 'GET') {
      reads++
      return { json: [owner, user] }
    }
    writes++
    return { status: 412 }
  })
  await confirm(page, 'Disable')
  await page.getByText(/account changed/).waitFor()
  await page.route('**/member/reset-password', route => {
    writes++
    return route.abort()
  })
  await confirm(page, 'Reset password')
  await page.getByText(/result is unknown/).waitFor()
  await button(page, 'Create user').and(page.locator(':enabled')).waitFor()
  assert.equal(writes, 2)
  assert.equal(reads, 3)
})

test('Leaving cancels old reads and a revoked session cannot retain the list', async t => {
  let expired = false
  const page = await visit(
    t,
    () => (expired ? unauthorized : { json: [owner, user] }),
    () => (expired ? unauthorized : { json: owner }),
  )
  await page.getByText(user.userName).waitFor()
  const pending = Promise.withResolvers()
  await page.route('**/api/users', route => pending.resolve(route), { times: 1 })
  await page.reload({ waitUntil: 'domcontentloaded' })
  const read = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', r => r === read.request())
  await page.getByRole('link', { name: 'About' }).click()
  await cancelled
  await read.fulfill(unauthorized)
  await page.getByRole('heading', { name: 'About' }).waitFor()
  await page.goBack()
  await page.getByText(user.userName).waitFor()
  expired = true
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.waitForURL('**/login')
  assert.equal(await page.getByText(user.userName).count(), 0)
})

test('An in-flight reset cannot display credentials after restoring the page', async t => {
  const page = await visit(t, () => ({ json: [owner, user] }))
  const pending = Promise.withResolvers()
  await page.route('**/member/reset-password', route => pending.resolve(route))
  await confirm(page, 'Reset password')
  const write = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === write.request())
  await restoreCachedPage(page)
  await cancelled
  await write.fulfill({ json: { user, temporaryPassword: 'late-response' } })
  await button(page, 'Actions for ' + user.userName).waitFor()
  assert.equal(await page.getByRole('dialog').count(), 0)
  assert.equal(await page.getByText('late-response').count(), 0)
})

test('A forbidden write clears management data and rechecks the current role', async t => {
  let current = owner
  const page = await visit(
    t,
    method => {
      if (method === 'GET') return { json: [owner, user] }
      current = user
      return { status: 403 }
    },
    () => ({ json: current }),
  )
  await confirm(page, 'Disable')
  await page.waitForURL('**/settings/history')
  await page.getByRole('heading', { name: 'History' }).waitFor()
  assert.equal(await page.getByRole('link', { name: 'Users' }).count(), 0)
  assert.equal(await page.getByRole('listitem').count(), 0)
})

test(
  'Sign-out aborts the list immediately and a failed sign-out restores a fresh session and list',
  { timeout: 15000 },
  async t => {
    let checks = 0
    let reads = 0
    const page = await visit(
      t,
      () => ({ json: [owner, { ...user, userName: 'member-' + ++reads }] }),
      () => {
        checks++
        return { json: owner }
      },
    )
    await page.getByText('member-1').waitFor()
    const pending = Promise.withResolvers()
    const logout = Promise.withResolvers()
    await page.route('**/api/users', route => pending.resolve(route), { times: 1 })
    await routeOnce(page, 'DELETE', '**/api/session', route => logout.resolve(route))
    await page.reload({ waitUntil: 'domcontentloaded' })
    const read = await pending.promise
    const cancelled = page.waitForEvent('requestfailed', r => r === read.request())
    await button(page, 'Sign out').click()
    const request = await logout.promise
    await cancelled
    await read.fulfill(unauthorized)
    await request.fulfill({ status: 500 })
    await page.getByText(/Could not sign out/).waitFor()
    await page.getByText('member-2').waitFor()
    assert.equal(checks, 3)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText('member-3').waitFor()
  },
)

test('A lost sign-out response with an invalidated session returns to login without an expiry warning', async t => {
  let active = true
  const page = await visit(
    t,
    () => ({ json: [owner, user] }),
    () => (active ? { json: owner } : unauthorized),
  )
  await page.getByText(user.userName).waitFor()
  await routeOnce(page, 'DELETE', '**/api/session', route => {
    active = false
    return route.abort()
  })
  await button(page, 'Sign out').click()
  await button(page, 'Sign in').waitFor()
  assert.equal(await page.getByRole('alert').count(), 0)
})

test('All username forms reject invisible characters and surrounding whitespace but allow a migrated owner to keep their name', async t => {
  const legacyName = ' old\u200b name '
  const invalidNames = [
    ' alice',
    'alice\u3000',
    'a\u200bb',
    'a\u200db',
    'a\u2060b',
    '\u2800',
    'a\u2800b',
    '\u2065',
    'a\u17b4b',
    'a\ufff8b',
    'a\u{e0fff}b',
    'a\ufeffb',
    '\u115f',
    '\u1160',
    'a\u115fb',
    'a\u1160b',
    '\u3164',
    '\uffa0',
    'a\u3164b',
    'a\uffa0b',
    'a\u034fb',
    'a\uFE0Fb',
    'a\u{e0100}b',
  ]
  const writes = []
  let account = owner
  const page = await openPage(t, (method, path, data) => {
    if (method !== 'GET') {
      writes.push(data.userName)
      return { status: 400, json: { code: 'username_taken' } }
    }
    return { json: path === users ? [owner] : account }
  })
  async function rejected(input, save) {
    for (const name of invalidNames) {
      await input.fill(name)
      await save.click()
      await page.getByText(/invisible characters/).waitFor()
    }
    assert.deepEqual(writes, [])
  }
  await page.goto(origin + 'admin/users')
  await button(page, 'Create user').click()
  const dialog = page.getByRole('dialog')
  await rejected(dialog.getByRole('textbox'), button(dialog, 'Create user'))
  await page.goto(origin + 'settings/account')
  await button(page, 'Edit username').click()
  await rejected(dialog.getByRole('textbox'), button(dialog, 'Save username'))
  account = { ...owner, userName: legacyName, passwordChangeRequired: true }
  await page.goto(origin + 'change-password')
  const name = page.getByLabel('Username', { exact: true })
  await page.getByLabel('New password', { exact: true }).fill('new password')
  await page.getByLabel('Confirm new password', { exact: true }).fill('new password')
  const save = button(page, 'Save username and password')
  await rejected(name, save)
  await name.fill(legacyName)
  await save.click()
  await page.getByText('This username is already in use.').waitFor()
  assert.deepEqual(writes, [legacyName])
})

test('Account IDs distinguish visually identical usernames in the list and confirmation', async t => {
  const first = { ...user, userName: 'José', userId: 'jos' }
  const second = { ...user, userName: 'Jose\u0301', userId: 'jose' }
  const page = await visit(t, () => ({ json: [owner, first, second] }))
  const row = page.getByRole('listitem').filter({ has: page.getByText(second.userId, { exact: true }) })
  await row.getByRole('button').click()
  await page.getByRole('menuitem', { name: 'Reset password' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByText(second.userId, { exact: true }).waitFor()
  const request = page.waitForRequest(r => r.method() === 'POST')
  await button(dialog, 'Reset password').click()
  assert.equal(new URL((await request).url()).pathname, users + '/jose/reset-password')
})

test('A dropped or timed-out list update keeps existing users but revoked access clears them', async t => {
  const deleting = { ...user, state: 'deleting' }
  let list = { json: [owner, deleting] }
  const page = await openPage(t, (method, path) => {
    if (method === 'GET' && path === '/api/session') return { json: owner }
    if (path === users) return list
    return { status: 503 }
  })
  await page.clock.install()
  await page.goto(origin + 'admin/users')
  await page.getByText('Deleting…').waitFor()
  await page.route('**/api/users', route => route.abort(), { times: 1 })
  await page.clock.fastForward(3000)
  await page.getByText(/Could not update users/).waitFor()
  assert(await page.getByText(user.userName).isVisible())

  const pending = Promise.withResolvers()
  await page.route('**/api/users', route => pending.resolve(route), { times: 1 })
  await page.clock.fastForward(3000)
  const read = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === read.request())
  await page.clock.fastForward(60000)
  await cancelled
  await read.fulfill(unauthorized)
  assert(await page.getByText(user.userName).isVisible())
  assert.equal(await page.getByText(/Could not update users/).count(), 0)
  list = { status: 403 }
  await page.clock.fastForward(3000)
  await page.waitForURL('**/settings/history')
  assert.equal(await page.getByRole('listitem').count(), 0)
})
