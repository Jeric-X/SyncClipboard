import assert from 'node:assert/strict'
import { test } from 'node:test'
import { openPage, origin, restoreCachedPage, signedIn } from '../browser.mjs'

const active = { enabled: true, awaitingInitialization: false, issue: null }
const pendingSetup = { enabled: true, awaitingInitialization: true, issue: null }
const disabled = { enabled: false, awaitingInitialization: false, issue: null }

test('Encryption changes require a new sign-in password confirmation in both directions', async t => {
  let mode = disabled
  const attempts = []
  const page = await openPage(t, (method, path, change) => {
    if (path === '/api/account') return signedIn
    if (path !== '/api/account/encryption') return { status: 404 }
    if (method === 'GET') return { json: mode }
    attempts.push(change)
    if (change.currentPassword !== 'correct')
      return { status: 400, json: { code: 'incorrect_current_password' } }
    if (change.enabled === mode.enabled) return { status: 409, json: { code: 'encryption_changed' } }
    mode = change.enabled ? pendingSetup : disabled
    return { json: mode }
  })
  await page.goto(origin + 'settings/account')
  const enable = page.getByRole('button', { name: 'Enable encryption' })
  await enable.click()
  await page.getByText(/The server cannot recover the encryption password/).waitFor()
  await page.getByText(/permanently deletes/).waitFor()
  const password = page.getByLabel('Confirm with your server sign-in password')
  const submit = page.getByRole('button', { name: 'Delete data and enable' })
  assert(await submit.isDisabled())
  await password.fill('wrong')
  await submit.click()
  await page.getByText('Incorrect current password.').waitFor()
  assert.equal(await password.inputValue(), '')
  await password.fill('correct')
  await submit.click()
  await page.getByText(/Sync is paused until you set/).waitFor()
  await page.getByRole('button', { name: 'Disable encryption' }).click()
  assert.equal(await password.inputValue(), '')
  await password.fill('correct')
  await page.getByRole('button', { name: 'Delete data and disable' }).click()
  await enable.waitFor()
  assert.deepEqual(attempts, [
    { enabled: true, currentPassword: 'wrong' },
    { enabled: true, currentPassword: 'correct' },
    { enabled: false, currentPassword: 'correct' },
  ])
})

test('An interrupted switch is rechecked on page restoration and stale responses are ignored', async t => {
  let mode = disabled
  const page = await openPage(t, (_, path) => (path === '/api/account' ? signedIn : { json: mode }))
  await page.goto(origin + 'settings/account')
  await page.getByRole('button', { name: 'Enable encryption' }).click()
  await page.getByLabel('Confirm with your server sign-in password').fill('correct')
  const pending = Promise.withResolvers()
  await page.route('**/api/account/encryption', route => pending.resolve(route), { times: 1 })
  await page.getByRole('button', { name: 'Delete data and enable' }).click()
  const request = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', r => r === request.request())
  mode = active
  await restoreCachedPage(page)
  await cancelled
  await request.fulfill({ status: 400, json: { code: 'incorrect_current_password' } })
  await page.getByRole('button', { name: 'Disable encryption' }).waitFor()
  assert.equal(await page.getByRole('alert').count(), 0)
})

for (const enabled of [true, false]) {
  test(`A concurrent ${enabled ? 'enable' : 'disable'} requires a refresh and cannot trigger a second switch`, async t => {
    let current = !enabled
    const attempts = []
    const page = await openPage(t, (method, path, body) => {
      if (path === '/api/account') return signedIn
      if (path !== '/api/account/encryption') return { status: 404 }
      if (method === 'GET') return { json: current ? active : disabled }
      attempts.push(body)
      return { status: 409, json: { code: 'encryption_changed' } }
    })
    await page.goto(origin + 'settings/account')
    const action = on => page.getByRole('button', { name: on ? 'Enable encryption' : 'Disable encryption' })
    await action(enabled).click()
    const password = page.getByLabel('Confirm with your server sign-in password')
    await password.fill('correct')
    current = enabled
    await page
      .getByRole('button', { name: enabled ? 'Delete data and enable' : 'Delete data and disable' })
      .click()
    await page.getByText(/This request deleted no data/).waitFor()
    assert.equal(await password.count(), 0)
    await action(!enabled).click()
    assert.equal(await password.inputValue(), '')
    assert.deepEqual(attempts, [{ enabled, currentPassword: 'correct' }])
  })
}

test('Reset clears the server data only after password confirmation and keeps encryption enabled for setup', async t => {
  let mode = active
  const attempts = []
  const page = await openPage(t, (method, path, body) => {
    if (path === '/api/account') return signedIn
    if (method === 'GET' && path === '/api/account/encryption') return { json: mode }
    if (method !== 'POST' || path !== '/api/account/encryption/reset') return { status: 404 }
    attempts.push(body)
    if (body.currentPassword !== 'login') return { status: 400, json: { code: 'incorrect_current_password' } }
    mode = pendingSetup
    return { json: mode }
  })
  await page.goto(origin + 'settings/account')
  const reset = page.getByRole('button', { name: 'Reset encryption password' })
  await reset.click()
  const dialog = page.getByRole('dialog')
  await dialog.getByText('owner').waitFor()
  await dialog.getByText(/permanently deletes/).waitFor()
  await dialog.getByText(/Encryption stays on/).waitFor()
  const password = dialog.getByLabel('Confirm with your server sign-in password')
  const confirm = dialog.getByRole('button', { name: 'Delete data and reset' })
  await password.fill('cancelled')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await reset.click()
  assert.equal(await password.inputValue(), '')
  assert(await confirm.isDisabled())
  await password.fill('incorrect')
  await confirm.click()
  await dialog.getByText('Incorrect current password.').waitFor()
  assert.equal(await password.inputValue(), '')
  await password.fill('login')
  await confirm.click()
  await page.getByText(/Encryption password reset/).waitFor()
  await page.getByText('Setup pending').waitFor()
  await page.getByText(/Syncing.*Edit Account Configuration.*Enable end-to-end encryption/).waitFor()
  assert.equal(await reset.count(), 0)
  assert.equal(await password.count(), 0)
  assert.deepEqual(attempts, [{ currentPassword: 'incorrect' }, { currentPassword: 'login' }])
  mode = active
  await page.getByRole('button', { name: 'Refresh' }).click()
  await reset.waitFor()
})

for (const { issue, enabled } of [
  { issue: 'pending', enabled: true },
  { issue: 'pending', enabled: false },
  { issue: 'invalid', enabled: true },
]) {
  test(`Reset for ${issue} configuration confirms encryption ${enabled ? 'on' : 'off'} in both languages`, async t => {
    let mode = { issue, enabled, awaitingInitialization: false }
    const attempts = []
    const page = await openPage(t, (method, path, body) => {
      if (path === '/api/account') return signedIn
      if (method === 'GET' && path === '/api/account/encryption') return { json: mode }
      if (method !== 'POST' || path !== '/api/account/encryption/reset') return { status: 404 }
      attempts.push(body)
      mode = enabled ? pendingSetup : disabled
      return { json: mode }
    })
    await page.goto(origin + 'settings/account')
    const section = page.getByRole('region', { name: 'End-to-end encryption' })
    const target = enabled
      ? /encryption will be on.*Set a new encryption password/
      : /encryption will be off.*plain text/
    await section
      .getByText(issue === 'pending' ? 'Cleanup pending' : 'Invalid configuration', { exact: true })
      .waitFor()
    await section.getByText(/Sync is paused/).waitFor()
    await section.getByText(target).waitFor()
    assert.equal(await section.getByRole('button').count(), 2)
    await section.getByRole('button', { name: 'Refresh' }).click()
    await section.getByRole('button', { name: 'Reset', exact: true }).click()
    const dialog = page.getByRole('dialog')
    await dialog.getByText(target).waitFor()
    await dialog.getByText(/permanently deletes/).waitFor()
    await dialog.getByRole('button', { name: 'Cancel' }).click()
    await page.getByRole('combobox', { name: 'Language, System' }).click()
    await page.getByRole('option', { name: '简体中文' }).click()
    const chinese = page.getByRole('region', { name: '端到端加密' })
    await chinese.getByText(issue === 'pending' ? '待清理' : '配置损坏', { exact: true }).waitFor()
    await chinese
      .getByText(issue === 'pending' ? /上次清理未完成，同步已暂停/ : /配置已损坏，同步已暂停/)
      .waitFor()
    const hint = enabled ? /重置后将开启加密.*重新设置加密密码/ : /重置后将关闭加密.*明文/
    await chinese.getByText(hint).waitFor()
    const reset = chinese.getByRole('button', { name: '重置', exact: true })
    await reset.click()
    await dialog.getByText(hint).waitFor()
    await dialog.getByText(/永久删除/).waitFor()
    const confirm = dialog.getByRole('button', { name: '清空服务器数据并重置' })
    assert(await confirm.isDisabled())
    await dialog.getByLabel('输入服务器登录密码确认').fill('login')
    await confirm.click()
    await page.getByText('重置完成，已清空服务器数据。').waitFor()
    await chinese.getByText(enabled ? '等待设置密码' : '未开启', { exact: true }).waitFor()
    await chinese.getByRole('button', { name: enabled ? '关闭加密' : '开启加密' }).waitFor()
    assert.equal(await reset.count(), 0)
    assert.deepEqual(attempts, [{ currentPassword: 'login' }])
  })
}

test('An unreadable or inconsistent encryption status only offers a refresh', async t => {
  let response = { status: 403 }
  const page = await openPage(t, (_, path) => (path === '/api/account' ? signedIn : response))
  await page.goto(origin + 'settings/account')
  const section = page.getByRole('region', { name: 'End-to-end encryption' })
  const refresh = section.getByRole('button', { name: 'Refresh' })
  for (const next of [
    { json: { ...pendingSetup, issue: 'pending' } },
    { json: { ...active, issue: 'unknown' } },
    { json: active },
  ]) {
    await section.getByText(/Could not verify encryption status/).waitFor()
    assert.equal(await section.getByRole('button').count(), 1)
    response = next
    await refresh.click()
  }
  await section.getByText('Encrypted', { exact: true }).waitFor()
})

test('Leaving the account page cancels a pending reset and drops its result', async t => {
  const page = await openPage(t, (_, path) => (path === '/api/account' ? signedIn : { json: active }))
  await page.goto(origin + 'settings/account')
  await page.getByRole('button', { name: 'Reset encryption password' }).click()
  await page.getByLabel('Confirm with your server sign-in password').fill('current')
  const pending = Promise.withResolvers()
  await page.route('**/api/account/encryption/reset', route => pending.resolve(route), { times: 1 })
  await page.getByRole('button', { name: 'Delete data and reset' }).click()
  const request = await pending.promise
  const cancelled = page.waitForEvent('requestfailed', r => r === request.request())
  await restoreCachedPage(page)
  await cancelled
  await request.fulfill({ json: pendingSetup })
  await page.getByRole('button', { name: 'Reset encryption password' }).waitFor()
  assert.equal(await page.getByRole('dialog').count(), 0)
  assert.equal(await page.getByText('Setup pending').count(), 0)
})

for (const timeout of [false, true]) {
  test(`A ${timeout ? 'timed out' : 'dropped'} reset response refreshes the status without repeating the destructive request`, async t => {
    let mode = active
    let attempts = 0
    const page = await openPage(t, (_, path) => (path === '/api/account' ? signedIn : { json: mode }))
    await page.clock.install()
    await page.goto(origin + 'settings/account')
    const sent = Promise.withResolvers()
    await page.route('**/api/account/encryption/reset', route => {
      attempts++
      mode = pendingSetup
      sent.resolve(route)
      if (!timeout) return route.abort()
    })
    await page.getByRole('button', { name: 'Reset encryption password' }).click()
    await page.getByLabel('Confirm with your server sign-in password').fill('login')
    await page.getByRole('button', { name: 'Delete data and reset' }).click()
    const route = await sent.promise
    if (timeout) {
      await page.clock.fastForward(61000)
      await page.getByText(/The request timed out/).waitFor()
      await route.fulfill({ json: pendingSetup })
    } else {
      await page.getByText(/Could not confirm the result/).waitFor()
    }
    await page.getByText('Setup pending').waitFor()
    assert.equal(attempts, 1)
    assert.equal(await page.getByRole('dialog').count(), 0)
    mode = active
    await page.clock.fastForward(11000)
    await page.getByRole('button', { name: 'Reset encryption password' }).waitFor()
  })
}
