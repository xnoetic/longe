// D-131, R-22/R-24. A new browser store for each launch of the same production profile.
import assert from 'node:assert/strict'
import { existsSync, mkdirSync, readFileSync } from 'node:fs'
import { chromium } from 'playwright-core'

const {port, ticket, fingerprint} = JSON.parse(readFileSync(0, 'utf8'))
assert.ok(Number.isInteger(port) && port > 0 && port < 65536)
assert.ok(/^[a-f0-9]{64}$/i.test(ticket))
const origin = 'http://127.0.0.1:' + port
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable',
  '/opt/google/chrome/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(x => x && existsSync(x))
assert.ok(chrome)
const browser = await chromium.launch({executablePath:chrome, headless:true, args:['--disable-background-networking']})
const sample = '正式档案里的随记样例'
let stage = 'launch'
try {
  const context = await browser.newContext({viewport:{width:1120,height:760}, locale:'zh-CN', reducedMotion:'reduce'})
  const page = await context.newPage()
  page.setDefaultTimeout(25000)
  let errors = 0
  page.on('pageerror', () => errors++)
  await context.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    errors++
    return route.abort()
  })
  const commits = []
  page.on('request', req => {
    const path = new URL(req.url()).pathname
    if (path === '/api/trial' || path === '/api/actions') commits.push(path)
  })
  const modal = page.locator('#modal[open]')
  const row = page.locator('#list article').filter({has:page.getByRole('heading', {name:'随记', exact:true})})
  const button = name => modal.getByRole('button', {name, exact:true})
  const noMode = async () => assert.doesNotMatch(await page.locator('body').innerText(), /开发者模式|本机开发者/)
  const response = (path, method) => page.waitForResponse(r => r.url() === origin + path && r.request().method() === method)
  async function pack(title) {
    const [res] = await Promise.all([response('/api/pack','POST'), page.locator('#pack').click()])
    await modal.locator('#heading').filter({hasText:title}).waitFor()
    await noMode()
    return res
  }
  async function preview(action) {
    const res = await pack(action === 'install' ? '安装「随记」' : '重装同一版本「随记」')
    assert.ok(res.ok())
    const {preview} = await res.json()
    assert.equal(preview.action, action)
    assert.equal(preview.publisher, '本机打包')
    assert.equal('developer' in preview, false)
    assert.match(preview.fingerprint, /^[a-f0-9]{64}$/)
    const fact = label => modal.locator('#body > dl').getByText(label, {exact:true}).locator('xpath=following-sibling::dd[1]')
    assert.equal(await fact('发布者').textContent(), '本机打包')
    assert.equal(await fact('发布者指纹').textContent(), preview.fingerprint)
    assert.ok((await modal.innerText()).includes('这份是在这台电脑上打包的，没有别人核过里面的内容。'))
    assert.deepEqual(commits, [])
    return preview.fingerprint
  }
  async function cancel() {
    await button('取消').click()
    await modal.waitFor({state:'hidden'})
    assert.deepEqual(commits, [])
  }
  stage = 'entry'
  const [state] = await Promise.all([response('/api/state','GET'), page.goto(origin + '/apps#ticket=' + ticket)])
  await page.locator('#pack:enabled').waitFor()
  await noMode()
  const saved = (await state.json()).applications.find(app => app.id === 'dev.longe.notes')
  if (!fingerprint) {
    assert.equal(saved, undefined)
    stage = 'refused-folder'
    assert.equal((await pack('无法打包')).ok(), false)
    assert.equal(await modal.getByRole('button',{name:/^确认/}).count(), 0)
    await cancel()
    stage = 'cancel-install'
    const publisher = await preview('install')
    mkdirSync('artifacts/verification', {recursive:true})
    await page.screenshot({path:'artifacts/verification/production-pack-review.png'})
    await cancel()
    assert.equal(await row.count(), 0)
    stage = 'confirm-install'
    assert.equal(await preview('install'), publisher)
    await button('确认安装').click()
    await page.locator('#note').filter({hasText:'「随记」已安装'}).waitFor()
    assert.deepEqual(commits, ['/api/trial','/api/actions'])
    stage = 'local-reader'
    const local = await pack('安装「本机阅读样例」')
    assert.equal((await local.json()).preview.fingerprint, publisher)
    await button('确认安装').click()
    await page.locator('#note').filter({hasText:'「本机阅读样例」已安装'}).waitFor()
    assert.deepEqual(commits, ['/api/trial','/api/actions','/api/trial','/api/actions'])
  } else {
    stage = 'restart'
    assert.equal(saved.installation.state, 'active')
    assert.equal(saved.installation.latest.action, 'install')
    assert.equal(saved.installation.latest.phase, 'applied')
    assert.equal(saved.installation.fingerprint, fingerprint)
    assert.equal(saved.installation.publisher, '本机打包')
    assert.equal('developer' in saved, false)
    stage = 'same-publisher'
    assert.equal(await preview('replace'), fingerprint)
    await cancel()
  }
  stage = 'open-note'
  await row.getByText('运行中').waitFor()
  await noMode()
  await row.getByRole('button',{name:'打开'}).click()
  const note = page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
  const editor = note.locator('textarea:enabled')
  await editor.waitFor()
  if (!fingerprint) {
    stage = 'save-note'
    await editor.fill(sample)
    await note.locator('#save').press('Enter')
    await note.getByText('已保存',{exact:true}).waitFor()
  } else {
    stage = 'read-note'
    assert.equal(await editor.inputValue(), sample)
    await page.screenshot({path:'artifacts/verification/production-pack-reopened.png'})
  }
  // A-143. Check both the first pack and the restored profile, with a real active caller.
  stage = 'unregistered-reader'
  await editor.click()
  const result = await editor.evaluate(() => window.Longe.openReference('longe://dengxia/shanlin-jia/v2:0-18'))
  assert.equal(result.code, 'APP_NOT_INSTALLED')
  assert.equal(result.requiredApp.packageId, 'ai.dengxia.reader')
  assert.equal(await page.locator('.appPane[aria-label="本机阅读样例"]').count(), 0)
  assert.ok(await editor.isVisible())
  assert.equal(errors, 0)
  console.log('A-53 OK')
} catch {
  // The handoff, URL, response bodies and local paths must stay out of diagnostics.
  console.error('Pack ' + stage)
  process.exitCode = 1
} finally { await browser.close() }
