import { mkdtemp, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { after, before } from 'node:test'
import { chromium } from 'playwright-core'
import { createServer } from 'vite'

let cacheDir
let browser
let server
let origin

before(async () => {
  cacheDir = await mkdtemp(join(tmpdir(), 'syncclipboard-vite-'))
  server = await createServer({ cacheDir, server: { host: '127.0.0.1', port: 0, hmr: false } })
  await server.listen()
  origin = server.resolvedUrls.local[0]
  browser = await chromium.launch({ channel: 'chrome' })
})

after(async () => {
  try {
    await browser?.close()
  } finally {
    await server?.close()
    if (cacheDir) await rm(cacheDir, { recursive: true, force: true })
  }
})

async function openPage(t, respond) {
  const page = await browser.newPage({ locale: 'en-US' })
  t.after(() => page.close())
  page.setDefaultTimeout(5000)
  await page.route('**/api/**', async route => {
    const request = route.request()
    if (request.method() !== 'GET' && request.headers()['x-syncclipboard-request'] !== '1') {
      return route.fulfill({ status: 403 })
    }
    const path = new URL(request.url()).pathname
    const response = await respond(request.method(), path, request.postDataJSON())
    const session = request.method() === 'GET' && path === '/api/session'
    return route.fulfill(session ? { headers: sessionHeaders, ...response } : response)
  })
  return page
}

const sessionHeaders = { 'X-SyncClipboard-Session': 'login-one' }
const signedIn = { headers: sessionHeaders, json: { userName: 'owner', passwordChangeRequired: false } }
const unauthorized = { status: 401 }
const success = { status: 204 }

// Playwright's times option counts every method on a shared URL.
async function routeOnce(page, method, endpoint, handle) {
  async function intercept(route) {
    if (route.request().method() !== method) return route.fallback()
    await page.unroute(endpoint, intercept)
    return handle(route)
  }
  await page.route(endpoint, intercept)
}

function waitForSession(page) {
  return page.waitForResponse(
    response => response.request().method() === 'GET' && new URL(response.url()).pathname === '/api/session',
  )
}

async function restoreCachedPage(page) {
  const checked = waitForSession(page)
  await page.evaluate(() => {
    window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))
  })
  await checked
}

export { openPage, origin, restoreCachedPage, routeOnce, signedIn, success, unauthorized, waitForSession }
