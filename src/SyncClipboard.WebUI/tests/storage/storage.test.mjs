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
const admin = '/api/admin/storage'
const target = admin + '/users/stable-id'
const account = '/api/account/storage'
const usage = { usedBytes: 1024, activeHistoryCount: 5, state: 'ready', measuredAt: '2026-01-01T00:00:00Z' }
const effectiveLimits = { storageBytes: 2048, historyCount: 10 }

test('Members can repair unavailable usage, without requesting any admin data', async t => {
  const paths = []
  let measured = false
  const page = await openPage(t, (method, path, body) => {
    paths.push(path)
    if (path === '/api/account') return { json: member }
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
  assert(!paths.some(path => path.startsWith('/api/admin')))
})

test('Selected account, independent overrides, lower defaults and server totals are read back after writes', async t => {
  let limits = { instanceBytes: 4096, defaults: effectiveLimits }
  let overrides = { storageBytes: null, historyCount: 0 }
  let usedBytes = 1024
  const page = await openPage(t, (method, path, body) => {
    if (path === '/api/account') return { json: owner }
    if (path === '/api/admin/users') return { json: [member, owner] }
    if (path === admin) return { json: { ...limits, usage: { ...usage, usedBytes: usedBytes + 1024 } } }
    if (path === admin + '/limits' && method === 'PUT') return { json: (limits = body) }
    if (path === admin + '/users/default_user')
      return { json: { usage, effectiveLimits, overrides: { storageBytes: null, historyCount: null } } }
    if (path === target + '/recalculate' && method === 'POST') {
      assert.deepEqual(body, {})
      usedBytes = 3072
      return { json: { usage: { ...usage, usedBytes } } }
    }
    if (path !== target) return { status: 404 }
    if (method === 'PUT') return { json: (overrides = body) }
    return {
      json: {
        usage: { ...usage, usedBytes },
        overrides,
        effectiveLimits: {
          storageBytes: overrides.storageBytes ?? limits.defaults.storageBytes,
          historyCount: overrides.historyCount ?? limits.defaults.historyCount,
        },
      },
    }
  })
  await page.setViewportSize({ width: 320, height: 640 })
  await page.goto(origin + 'admin/storage')
  const select = page.getByRole('combobox', { name: 'Account' })
  const click = name => page.getByRole('button', { name }).click()
  assert.equal(await select.inputValue(), owner.userId)
  await select.selectOption(member.userId)
  await page.getByText('5 / Unlimited').waitFor()
  await click('Recalculate usage')
  await page.getByText('3 KiB / 2 KiB').waitFor()
  await page.getByText('4 KiB / 4 KiB').waitFor()
  await page.getByText('Over limit').waitFor()
  await page.getByText('Limit reached').waitFor()
  await click('Edit account limits')
  const count = page.getByRole('textbox', { name: 'Record limit' })
  await count.fill('2147483648')
  assert(await page.getByRole('button', { name: 'Save limits' }).isDisabled())
  await count.fill('')
  await page.getByRole('textbox', { name: 'Storage limit' }).fill('0')
  await page.getByText(/Lowering limits/).waitFor()
  await click('Save limits')
  await page.getByText('3 KiB / Unlimited').waitFor()
  assert.deepEqual(overrides, { storageBytes: 0, historyCount: null })
  await click('Edit server limits')
  await count.fill('4')
  await page.getByText(/Lowering limits/).waitFor()
  await page.getByText(/Current usage already/).waitFor()
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
  await click('Save limits')
  await page.getByText('5 / 4').waitFor()
  assert.deepEqual(limits, { instanceBytes: 4096, defaults: { storageBytes: 2048, historyCount: 4 } })
  assert.equal(await select.inputValue(), member.userId)
})

test('A cached page rechecks permissions and an expired recalculation cannot redirect a later page', async t => {
  let user = owner
  const page = await openPage(t, (_, path) => {
    if (path === '/api/account') return { json: user }
    if (path === '/api/admin/users') return { json: [owner] }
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
  await page.route('**/api/account/storage/recalculate', route => pending.resolve(route))
  await page.getByRole('button', { name: 'Recalculate usage' }).click()
  const route = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', request => request === route.request())
  await page.getByRole('link', { name: 'About' }).click()
  await page.getByRole('heading', { name: 'About' }).waitFor()
  await route.fulfill(unauthorized)
  await cancelled
  assert.equal(page.url(), origin + 'settings/about')
})

test('Loss of access during a save removes the previous admin data and controls', async t => {
  const page = await openPage(t, (method, path) => {
    if (path === '/api/account') return { json: owner }
    if (path === '/api/admin/users') return { json: [owner, member] }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'PUT') return { status: 403 }
    return { json: { usage, effectiveLimits, overrides: { storageBytes: null, historyCount: null } } }
  })
  await page.goto(origin + 'admin/storage')
  await page.getByRole('button', { name: 'Edit server limits' }).click()
  const capacity = page.getByRole('textbox', { name: 'Server capacity' })
  await capacity.fill('9007199254740992')
  const save = page.getByRole('button', { name: 'Save limits' })
  assert(await save.isDisabled())
  await capacity.fill('1')
  await save.click()
  await page.getByText(/Access denied/).waitFor()
  assert.equal(await page.getByRole('combobox', { name: 'Account' }).count(), 0)
  assert.equal(await page.getByText('Server usage').count(), 0)
  assert.equal(await save.count(), 0)
})

test('A stale account limit edit is rejected and only a new edit uses the replacement revision', async t => {
  let revision = 'b'.repeat(32)
  let count = null
  const page = await openPage(t, (method, path, body) => {
    if (path === '/api/account') return { json: owner }
    if (path === '/api/admin/users') return { json: [owner, { ...member, revision }] }
    if (path === admin) return { json: { usage, instanceBytes: 4096, defaults: effectiveLimits } }
    if (method === 'PUT' && path === target) {
      if (body.historyCount === 12) return { status: 412, json: { code: 'stale_revision' } }
      count = body.historyCount
      return { json: body }
    }
    return {
      json: {
        usage,
        effectiveLimits: { ...effectiveLimits, historyCount: count ?? 10 },
        overrides: { storageBytes: null, historyCount: count },
      },
    }
  })
  await page.goto(origin + 'admin/storage')
  await page.getByRole('combobox', { name: 'Account' }).selectOption(member.userId)
  const edit = page.getByRole('button', { name: 'Edit account limits' })
  const save = async value => {
    await page.getByRole('textbox', { name: 'Record limit' }).fill(value)
    const sent = page.waitForRequest(request => request.method() === 'PUT' && request.url().endsWith(target))
    await page.getByRole('button', { name: 'Save limits' }).click()
    return (await sent).headers()['if-match']
  }
  await edit.click()
  revision = 'c'.repeat(32)
  assert.equal(await save('12'), '"' + 'b'.repeat(32) + '"')
  await page.getByText(/The account changed/).waitFor()
  await page.reload()
  await page.getByRole('combobox', { name: 'Account' }).selectOption(member.userId)
  await page.getByText('5 / 10').waitFor()
  await edit.click()
  assert.equal(await save('15'), '"' + revision + '"')
  await page.getByText('5 / 15').waitFor()
})
