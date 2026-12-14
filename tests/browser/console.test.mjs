// S-5. The renderer, panels, assets, composition, HTTP and event stream are all the restored implementations.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { once } from 'node:events'
import { spawn, spawnSync } from 'node:child_process'
import { existsSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))

test('S-5 / real developer console, ten panels, live status and reconnect', { timeout:90000 }, async t => {
  assert.ok(chrome && ['linux','darwin'].includes(process.platform))
  const dll = join(root,'tests/Cordis.BrowserFixture/bin/Debug/net10.0/Cordis.BrowserFixture.dll')
  assert.ok(existsSync(dll))
  // Keep the local .NET globalization runtime, not the whole caller environment.
  const env = Object.fromEntries(['LANG','PATH','DOTNET_ROOT','HOME','TMPDIR',
    'LD_LIBRARY_PATH','DOTNET_ICU_VERSION_OVERRIDE','DOTNET_SYSTEM_GLOBALIZATION_INVARIANT',
    'DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU']
    .filter(key=>process.env[key]).map(key=>[key,process.env[key]]))
  // The test executable must not start a development console on incidental invocation.
  const blocked = spawnSync('dotnet',[dll],{cwd:root,env,encoding:'utf8',timeout:10000})
  assert.equal(blocked.status,2)
  assert.equal(blocked.stdout,'')
  env.LONGE_CONSOLE_FIXTURE = '1'
  const child = spawn('dotnet',[dll],{ cwd:root, env, stdio:['pipe','pipe','inherit'] })
  const exit = once(child,'exit')
  child.stdin.on('error', error => {
    if (error.code !== 'EPIPE') throw error
  })
  const deadline = setTimeout(()=>child.kill(),75000)
  let browser
  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (child.exitCode == null && child.signalCode == null && child.stdin.writable && !child.killed)
        child.stdin.end('stop\n')
      try { assert.deepEqual(await exit,[0,null]) }
      finally { clearTimeout(deadline) }
    }
  })
  let origin
  const output = createInterface({input:child.stdout})
  for await (const line of output) {
    if (line.startsWith('ready ')) { origin = new URL(line.slice(6)).origin;break }
  }
  assert.match(origin,/^http:\/\/127\.0\.0\.1:\d+$/)
  browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context = await browser.newContext({locale:'zh-CN',viewport:{width:1280,height:850}})
  const failures = []
  const scripts = new Set()
  let streams = 0, snapshots = 0
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) { failures.push('external request');return route.abort() }
    return route.continue()
  })
  const page = await context.newPage()
  page.setDefaultTimeout(12000)
  page.on('pageerror',error=>failures.push(error.message.slice(0,180)))
  page.on('response',r=>{
    const path = new URL(r.url()).pathname
    if (r.status() >= 400) failures.push([r.status(),path])
    if (path.endsWith('.js')) scripts.add(path)
    if (path === '/api/cordis/events' && r.status() === 200) streams++
    if (path === '/api/cordis/state' && r.status() === 200) snapshots++
  })
  try {
    await page.goto(origin+'/cordis',{waitUntil:'domcontentloaded'})
    const health = page.getByTestId('runtime-health')
    const stream = page.getByTestId('stream-status')
    await health.waitFor()
    await stream.locator('.cc-dot.ok').waitFor()
    assert.match(await page.locator('h1').innerText(), /Cordis 控制台/)
    assert.match(await health.innerText(),/supervisor/i)
    assert.equal(await page.locator('.cc-stat b').first().textContent(),'2/2')
    const tabs = page.locator('nav[aria-label="Console sections"] button')
    assert.equal(await tabs.count(),10)
    assert.equal(new Set(await tabs.allTextContents()).size,10)
    const shots = join(root,'artifacts/verification')
    await page.screenshot({path:join(shots,'cordis-console.png')})
    for (let n=0;n<10;n++) {
      await tabs.nth(n).click()
      assert.equal(await tabs.nth(n).getAttribute('aria-pressed'),'true')
      assert.equal(await tabs.locator('..').first().locator('[aria-pressed=true]').count(),1)
      await health.waitFor()
    }
    await page.reload({waitUntil:'domcontentloaded'})
    await health.waitFor()
    await stream.locator('.cc-dot.ok').waitFor()
    assert.equal([...scripts].filter(x=>x.startsWith('/cordis-assets/panels/')).length,9)
    assert.ok(streams >= 2 && snapshots >= 2,JSON.stringify({streams,snapshots}))
    // A-33. Use the trusted developer's actual controls, including preview, the
    // confirmation dialog and the observed HTTP receipt. No direct management calls.
    const tab = name => page.getByRole('navigation',{name:'Console sections'}).getByRole('button',{name})
    const changes = []
    async function apply(yaml,expected) {
      await tab(/^(组合|Composition)$/).click()
      const editor = page.getByLabel('YAML patch',{exact:true})
      await editor.fill(yaml)
      await page.getByRole('button',{name:/^(预览|Preview)$/}).click()
      await page.getByTestId('patch-preview').getByRole('heading',{name:/^(预览有效|Preview valid)$/}).waitFor()
      const applyButton = page.getByRole('button',{name:/^(应用补丁|Apply patch)$/})
      const confirmation = page.waitForEvent('dialog')
      const response = page.waitForResponse(r => new URL(r.url()).pathname === '/api/cordis/patch/apply')
      const click = applyButton.click()
      const dialog = await confirmation
      const expectedPrompt = dialog.type() === 'confirm' &&
        /^(将此补丁应用到正在运行的组合？|Apply this patch to the running composition\?)$/.test(dialog.message())
      if (!expectedPrompt) await dialog.dismiss()
      assert.ok(expectedPrompt)
      await dialog.accept()
      await click
      const receipt = await (await response).json()
      assert.equal(receipt.outcome,expected)
      assert.equal(receipt.disposalRequired,false)
      assert.ok(!changes.includes(receipt.updateId))
      changes.push(receipt.updateId)
      if (expected === 'rolledback') {
        await page.getByRole('alert').filter({hasText:/rolledback/}).waitFor()
        const fact = page.getByTestId('update-facts').locator('li').filter({hasText:receipt.updateId})
        await fact.filter({hasText:'rolledback'}).waitFor({state:'attached'})
      } else await page.getByRole('status').filter({hasText:/操作已收敛|Operation settled/}).waitFor()
      await page.locator('section:has(textarea[aria-label="YAML patch"]) button:enabled').first().waitFor()
      return receipt
    }
    async function services(present) {
      await tab(/^(服务|Services)$/).click()
      const list = page.locator('section').filter({has:page.getByRole('heading',{name:/^(已发布|Published)$/})})
      await list.waitFor()
      for (const key of ['SampleSource','SampleReader']) {
        const label = list.getByText(key,{exact:true})
        await label.waitFor({state:present ? 'visible' : 'detached'})
        assert.equal(await label.count(),present ? 1 : 0)
      }
    }
    async function incident(id) {
      await tab(/^(健康状态|Health)$/).click()
      const failure = page.locator('details').filter({hasText:id}).filter({hasText:'recoverable'})
      await failure.locator('summary').click()
      await failure.getByText(id,{exact:true}).waitFor()
      assert.match(await failure.innerText(),/previous composition was restored/)
      assert.equal(await failure.count(),1)
    }
    await apply('patches: [{insert: [{id: sample, name: sample-source}, {id: reader, name: sample-reader}]}]',
                'completed')
    await services(true)
    const rejected = await apply('patches: [{insert: [{id: conflict, name: sample-source}]}]','rolledback')
    await services(true)
    await incident(rejected.updateId)
    await page.reload({waitUntil:'domcontentloaded'})
    await stream.locator('.cc-dot.ok').waitFor()
    await incident(rejected.updateId)
    await page.screenshot({path:join(shots,'cordis-restored.png'),fullPage:true})
    await services(true)
    await apply('patches: [{id: sample, disabled: true}]','completed')
    await services(false)
    await apply('patches: [{id: sample, disabled: false}]','completed')
    await services(true)
    assert.ok(streams >= 3)
    assert.deepEqual(failures,[])
    writeFileSync(join(shots,'console-recovery.json'),JSON.stringify({pass:true,tests:1,
      sessions:streams,confirmed:changes.length,panels:await tabs.count(),duplicate:rejected.outcome,
      receiptMatched:true,incidentAfterReconnect:true,dependencyRestored:true,externalRequests:0})+'\n')
    console.log('Console: 10 panels, duplicate rollback, persistent incident, reconnect and rebind')
  } catch (error) {
    console.error('Console state',JSON.stringify({scripts:scripts.size,streams,snapshots,failures,
      text:(await page.locator('body').innerText()).slice(0,280)}))
    throw error
  }
})
