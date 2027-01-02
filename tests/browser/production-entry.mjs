import assert from 'node:assert/strict'
import { existsSync, mkdirSync, readFileSync } from 'node:fs'
import { chromium } from 'playwright-core'

const {port, ticket} = JSON.parse(readFileSync(0, 'utf8'))
assert.ok(Number.isInteger(port) && port > 0 && port < 65536)
assert.ok(/^[a-f0-9]{64}$/i.test(ticket))
const origin = 'http://127.0.0.1:' + port
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable',
  '/opt/google/chrome/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(x => x && existsSync(x))
assert.ok(chrome)
const browser = await chromium.launch({executablePath:chrome, headless:true, args:['--disable-background-networking']})
try {
  const context = await browser.newContext({viewport:{width:390,height:780}, colorScheme:'dark', reducedMotion:'reduce'})
  const failures = []
  const reads = new Set()
  await context.route('**/*', route => {
    const req = route.request()
    const url = new URL(req.url())
    if (url.origin === origin && (req.method() === 'GET' || (req.method() === 'POST' && url.pathname === '/api/session')))
      return route.continue()
    failures.push('unexpected destination or write')
    return route.abort()
  })
  const page = await context.newPage()
  page.on('pageerror', () => failures.push('script error'))
  page.on('response', res => {
    const path = new URL(res.url()).pathname
    if (!res.ok()) {
      const route = /^\/(?:api\/[a-z/]+|[a-z-]+\.[a-z]+)$/.test(path) ? path : 'other'
      failures.push(route + ' ' + res.status())
    }
    else if (path.startsWith('/api/')) reads.add(path)
  })
  const shelf = page.waitForResponse(r => r.url() === origin + '/api/shelf', {timeout:15000})
  const [items] = await Promise.all([shelf, page.goto(origin + '/apps#ticket=' + ticket)])
  assert.equal(items.status(), 200)
  assert.deepEqual(await items.json(), [])
  await page.getByRole('status').filter({hasText:'还没有本机档案'}).waitFor({timeout:15000})
  assert.equal(page.url(), origin + '/apps')
  assert.equal(await page.getByRole('heading', {name:'应用管理', exact:true}).count(), 1)
  assert.equal(await page.locator('button:visible, a:visible').count(), 0)
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth))
  for (const key of ['session','state','preferences','rail/groups','remote','daemon','remote-bridge/hosts','shelf']) assert.ok(reads.has('/api/' + key), key)
  mkdirSync('artifacts/verification', {recursive:true})
  await page.screenshot({path:'artifacts/verification/production-empty-390.png'})
  if (failures.length) console.error('Probe ' + failures.join(', '))
  assert.deepEqual(failures, [])
  console.log('A-106 OK')
} finally { await browser.close() }
