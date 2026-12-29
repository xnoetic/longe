import assert from 'node:assert/strict'
import { existsSync, mkdirSync, readFileSync } from 'node:fs'
import { chromium } from 'playwright-core'

const {port, tickets} = JSON.parse(readFileSync(0, 'utf8'))
assert.ok(Number.isInteger(port) && port > 0 && port < 65536)
assert.ok(tickets.length === 3 && tickets.every(t => /^[a-f0-9]{64}$/i.test(t)))
const origin = 'http://127.0.0.1:' + port
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable',
  '/opt/google/chrome/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(x => x && existsSync(x))
assert.ok(chrome)
const browser = await chromium.launch({executablePath:chrome, headless:true, args:['--disable-background-networking']})
// A-108. Independent stores intentionally miss each other's broadcast. Host CAS
// still has to preserve the winner when an older window queues two keystrokes.
let stage = 'launch'
let errors = 0
const size = {width:1400,height:860}
const control = '#projectPanelGrip'
const warning = '布局保存未确认，请核对后重试。'
const currentWidth = page => page.locator(control).evaluate(e => Number(e.getAttribute('aria-valuenow')))
const shows = (page,value) => page.waitForFunction(([selector,n]) =>
  Number(document.querySelector(selector)?.getAttribute('aria-valuenow')) === n, [control,value])
async function open(index) {
  const context = await browser.newContext({ viewport:size, colorScheme:'dark', reducedMotion:'reduce' })
  const page = await context.newPage()
  page.setDefaultTimeout(9000)
  page.on('pageerror', () => errors++)
  await context.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    errors++
    return route.abort()
  })
  stage = 'entry-' + index
  await page.goto(origin + '/apps?home#ticket=' + tickets[index], {waitUntil:'domcontentloaded'})
  stage = 'panel-' + index
  await page.locator('#openProjectPanel').click()
  stage = 'grip-' + index
  await page.locator(control).waitFor()
  stage = 'store-' + index
  assert.equal(await page.evaluate(() => localStorage.length), 0)
  return page
}
const pref = origin + '/api/preferences'
const saved = page => page.waitForResponse(r => r.url() === pref && r.request().method() === 'POST')
async function stored(page) {
  return page.evaluate(async () => {
    const res = await fetch('/api/preferences', {headers:{'X-Longe-Client':'ui',
      Authorization:'Bearer ' + sessionStorage.getItem('longe:session')}})
    const value = await res.json()
    return [value.revision, value.rightPanelWidth]
  })
}
try {
  const old = await open(0)
  const fresh = await open(1)
  stage = 'baseline'
  const before = await currentWidth(old)
  const initial = await stored(fresh)
  assert.equal(before, await currentWidth(fresh))
  stage = 'keyboard'
  const [receipt] = await Promise.all([saved(fresh), fresh.locator(control).press('ArrowLeft')])
  assert.ok(receipt.ok())
  const width = before + 24
  await shows(fresh,width)
  const committed = [initial[0]+1,width]
  assert.deepEqual(await stored(fresh), committed)
  stage = 'delayed-stale-save'
  let writes = 0, resume
  const release = new Promise(resolve => { resume = resolve })
  await old.route(pref, async route => {
    if (route.request().method() === 'POST' && ++writes === 1) await release
    await route.continue()
  })
  const grip = old.locator(control)
  const rejected = saved(old)
  try {
    await grip.press('ArrowRight')
    assert.equal(await currentWidth(old), before-24)
    await grip.press('ArrowRight')
    assert.equal(await currentWidth(old), before-48)
  } finally { resume() }
  assert.equal((await (await rejected).json()).code, 'STALE')
  stage = 'conflict-recovery'
  await old.locator('#note').filter({hasText:warning}).waitFor()
  await shows(old,width)
  assert.equal(writes,1)
  assert.equal(await grip.evaluate(e => document.activeElement === e),true)
  assert.deepEqual(await stored(fresh), committed)
  stage = 'narrow-overlay'
  await old.setViewportSize({width:390,height:790})
  await old.locator('#layout.rpOverlay').waitFor()
  assert.ok(!(await grip.isVisible()))
  await old.setViewportSize(size)
  await grip.waitFor()
  await shows(old,width)
  assert.equal(writes,1)
  stage = 'clear-storage'
  await old.evaluate(() => { localStorage.clear(); sessionStorage.clear() })
  await old.context().close()
  const clean = await open(2)
  stage = 'restore-new-store'
  await shows(clean,width)
  assert.deepEqual(await stored(clean), committed)
  stage = 'readback-failure'
  let reads = 0
  await clean.route(pref, route => {
    if (route.request().method() === 'GET') reads++
    return route.fulfill({status:409,json:{code:'READ_ONLY'}})
  })
  await clean.locator(control).press('ArrowRight')
  await clean.locator('#note').filter({hasText:warning}).waitFor()
  await shows(clean,width)
  assert.ok(reads > 0)
  assert.deepEqual(await stored(fresh), committed)
  stage = 'retry'
  await clean.unroute(pref)
  const [retry] = await Promise.all([saved(clean), clean.locator(control).press('ArrowRight')])
  assert.ok(retry.ok())
  await shows(clean,before)
  await clean.locator('#note').filter({hasText:warning}).waitFor({state:'hidden'})
  assert.deepEqual(await stored(fresh), [committed[0]+1,before])
  assert.equal(await clean.evaluate(() => localStorage.length),0)
  assert.equal(errors,0)
  console.log('A-108 OK')
} catch {
  // Never echo a page URL, request body, user data or navigation ticket.
  console.error('Layout ' + stage)
  process.exitCode = 1
} finally { await browser.close() }
