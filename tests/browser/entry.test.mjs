import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const report = join(root,'artifacts/verification')
const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))

function launcher(dir, repo = root) {
  const ticketFile = join(dir,'launch-url')
  const env = { ...process.env, LONGE_DEV_HOME: join(dir,'profile'), LONGE_DEV_PREBUILT:'1',
    PATH:dir + ':' + process.env.PATH, LONGE_TEST_FILE: ticketFile }
  const opener = join(dir,'xdg-open')
  // This is the only test adapter. The host, login ticket, apps, frames and HTTP requests are real.
  writeFileSync(opener,'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener,0o700)
  function run(...args) {
    const proc = spawnSync(args[0],args.slice(1),{cwd:repo, env, encoding:'utf8', timeout:55000})
    assert.equal(proc.status,0,'Local launcher failed: ' + proc.stdout.slice(0,450))
    return JSON.parse(proc.stdout).result
  }
  function take() {
    const target = readFileSync(ticketFile,'utf8')
    unlinkSync(ticketFile)
    const url = new URL(target)
    assert.equal(url.hostname,'127.0.0.1')
    assert.ok(/^#ticket=[a-f0-9]{64}$/.test(url.hash))
    return target
  }
  return {run,take}
}
async function geometry(page, selector = 'body') {
  const result = await page.locator(selector).evaluate(node => {
    const view = node.ownerDocument.defaultView
    const width = view.innerWidth
    const visible = [...node.querySelectorAll('button,a,textarea,h1,dd,aside,form')]
      .filter(x => x.getClientRects().length && getComputedStyle(x).visibility !== 'hidden')
    return { width, scroll:node.ownerDocument.documentElement.scrollWidth,
      clipped:visible.filter(x => x.getBoundingClientRect().right > width + 2 ||
        x.getBoundingClientRect().left < -2).map(x => x.id || x.tagName) }
  })
  assert.ok(result.scroll <= result.width + 2, JSON.stringify(result))
  assert.deepEqual(result.clipped,[])
}
async function pageWithTicket(context,ticket,expected) {
  const page = await context.newPage()
  try { await page.goto(ticket) } catch { throw Error('Could not open the local launcher target') }
  await page.locator(expected).waitFor()
  assert.equal(new URL(page.url()).hash,'')
  return page
}
async function clickAction(page,name) {
  const action = page.locator('#actions').getByRole('button',{name,exact:true})
  await action.click()
  await page.locator('#confirmation[open]').waitFor()
}
async function confirm(page,name) {
  await clickAction(page,name)
  await page.locator('#confirm').click()
}
const text = (page,selector,expected) => page.waitForFunction(
  ([sel,needle]) => document.querySelector(sel)?.textContent.includes(needle),[selector,expected],{timeout:15000})
const workbench = page => page.frameLocator('#app')

test('S-1..S-4 / real browser and launcher, synthetic local data, no outside requests', {timeout:180000}, async t => {
  assert.ok(chrome,'The Linux worker needs a system Chrome or Chromium binary')
  mkdirSync(report,{recursive:true})
  const dir = mkdtempSync(join(tmpdir(),'longe-browser-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome, headless:true, args:['--disable-background-networking']})
  let running = false
  t.after(async () => {
    try { await browser.close() }
    finally {
      if (running) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })

  const started = run('./desktop/Longe.command')
  running = true
  const second = run('bash','build/local.sh','up')
  assert.equal(started.reused,false)
  assert.equal(second.reused,true)
  assert.equal(started.instance,second.instance)
  // The host forbids workers by CSP. Playwright's optional blocking shim itself tries to
  // access navigator.serviceWorker in the opaque editor, which Chrome correctly rejects.
  const context = await browser.newContext({viewport:{width:1440,height:900},locale:'zh-CN'})
  context.setDefaultTimeout(12000)
  const outside = [], errors = [], managementReads = []
  let origin = started.origin
  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) {
      outside.push(url.protocol)
      return route.abort()
    }
    return route.continue()
  })
  context.on('page', page => {
    page.on('pageerror', e => {
      // The fixture is synthetic. Exclude one-time URLs or credentials from diagnostics.
      const detail = [e.name,e.message,e.stack?.split('\n').slice(1,3).join(' ')].join(' ')
        .replace(/https?:\/\/[^\s)]+/g,'[local]').replace(/[a-fA-F0-9]{32,}/g,'[redacted]')
      if (!errors.includes(detail)) errors.push(detail)
    })
    page.on('request', request => {
      const path = new URL(request.url()).pathname
      if (new URL(page.url()).pathname === '/apps' && path === '/api/workbench') managementReads.push(path)
    })
  })
  const page = await pageWithTicket(context,take(),'#openPanel')
  const editor = workbench(page).locator('#draft')
  assert.equal(await page.locator('#app').getAttribute('sandbox'),'allow-scripts allow-forms')
  const policy = (await context.request.get(origin + '/')).headers()['content-security-policy']
  assert.match(policy,/form-action 'none'/)
  assert.match(policy,/worker-src 'none'/)
  await editor.waitFor()
  assert.equal(await editor.inputValue(),'')
  for (const [width,height] of [[1440,900],[1120,700],[820,900],[390,844],[320,640]]) {
    await page.setViewportSize({width,height})
    await geometry(page)
    await geometry(workbench(page))
    if (width === 1120 || width === 390)
      await page.screenshot({path:join(report,'workbench-'+width+'.png')})
    if (width === 390) {
      await workbench(page).locator('#menu').click()
      await workbench(page).locator('#fold').click()
      await workbench(page).locator('#menu').waitFor()
    }
  }
  await page.setViewportSize({width:1120,height:700})
  await editor.fill('第一章')
  const saved = page.waitForResponse(r => r.url() === origin + '/api/draft' && r.request().method() === 'POST')
  await workbench(page).locator('#save').click()
  assert.equal((await saved).status(),200)
  await workbench(page).getByText('已保存到本机',{exact:true}).waitFor()
  await page.reload()
  await workbench(page).locator('#draft:enabled').waitFor()
  assert.equal(await editor.inputValue(),'第一章')
  await page.locator('#openPanel').click()
  await page.keyboard.press('Escape')
  await page.locator('#openPanel:focus').waitFor()
  const pop = context.waitForEvent('page')
  await page.locator('#openPanel').click()
  await page.locator('#newWindow').click()
  const a = await pop
  await a.locator('#actions').getByText('打开工作台').waitFor()
  assert.equal(new URL(a.url()).pathname,'/apps')
  assert.equal(await a.locator('#app').getAttribute('srcdoc'),null)
  assert.equal(await editor.inputValue(),'第一章')

  for (const [width,height] of [[1120,700],[768,1024],[390,844],[320,640]]) {
    await a.setViewportSize({width,height})
    await geometry(a)
    if (width === 1120 || width === 390)
      await a.screenshot({path:join(report,'management-'+width+'.png'),fullPage:true})
  }
  await a.setViewportSize({width:1120,height:700})
  await a.locator('#diagnosticsTab').click()
  await a.locator('#check').click()
  await a.locator('#detailsTab').click()
  assert.equal(run('./lg','api','state').receiptCount,1)

  // Reach the exact A-27/A-28 snapshot through confirmed user actions. Never edit the registry.
  for (let generation = 2; generation <= 8; generation++) {
    await confirm(a,'停用')
    await text(a,'#heading','已停用')
    await confirm(a,'启用')
    await text(a,'#overview','第 ' + generation + ' 代')
  }
  await page.close()
  assert.equal(run('./desktop/Longe.command').reused,true)
  const current = await pageWithTicket(context,take(),'#openPanel')
  await workbench(current).locator('#draft:enabled').waitFor()
  assert.equal(await workbench(current).locator('#draft').inputValue(),'第一章')
  const atEight = run('./lg','api','state')
  assert.equal(atEight.generation,8)
  assert.equal(atEight.receiptCount,15)

  // Real independent views. Window B commits a stale choice after A loses the reply to its upgrade.
  assert.equal(run('./desktop/应用管理.command').reused,true)
  const b = await pageWithTicket(context,take(),'#details')
  for (const view of [a,b]) {
    await view.locator('#diagnosticsTab').click()
    await view.locator('#check').click()
    await view.locator('#detailsTab').click()
    await text(view,'#overview','第 8 代')
  }
  assert.deepEqual(run('./lg','api','state'),atEight)
  await clickAction(b,'停用')
  let sends = 0, id
  await a.route('**/api/actions',async route => {
    sends++
    id = route.request().postDataJSON().requestId
    const reply = await route.fetch()
    assert.equal(reply.status(),200)
    assert.equal((await reply.json()).phase,'applied')
    await route.abort('failed')
  })
  await confirm(a,'升级到 2.0')
  await a.locator('#actions').getByText('查询原请求').click()
  await text(a,'#feedback','已生效')
  assert.equal(sends,1)
  assert.equal(run('./lg','api','state').latest.requestId,id)
  await b.locator('#confirm').click()
  await text(b,'#feedback','重新核对')
  await text(b,'#appName','2.0')
  await text(b,'#overview','第 9 代')
  const atNine = run('./lg','api','state')
  assert.equal(atNine.generation,9)
  assert.equal(atNine.receiptCount,atEight.receiptCount+1)
  await a.unroute('**/api/actions')
  await b.close()
  await current.bringToFront()
  await current.locator('#expired').waitFor()
  await current.close()
  assert.equal(run('./desktop/Longe.command').reused,true)
  const upgraded = await pageWithTicket(context,take(),'#openPanel')
  await workbench(upgraded).locator('#draft:enabled').waitFor()
  assert.equal(await workbench(upgraded).locator('#count').textContent(),'3 字')
  await upgraded.close()

  await a.bringToFront()
  await clickAction(a,'卸载')
  assert.match(await a.locator('#impact').innerText(),/草稿/)
  await a.getByRole('button',{name:'取消'}).click()
  assert.equal(run('./lg','api','state').state,'active')
  await confirm(a,'卸载')
  await text(a,'#heading','已卸载')
  await a.screenshot({path:join(report,'removed-1120.png'),fullPage:true})
  const download = a.waitForEvent('download')
  await a.locator('#export').click()
  assert.equal(readFileSync(await (await download).path(),'utf8'),'第一章')
  assert.equal(await a.locator('#back').isVisible(),false)
  await a.close()
  let last, again
  for (let i = 0; i < 2; i++) {
    run('bash','build/local.sh','down')
    running = false
    again = run('./desktop/Longe.command')
    running = true
    origin = again.origin
    last = await pageWithTicket(context,take(),'#details')
    assert.equal(new URL(last.url()).pathname,'/apps')
    await text(last,'#heading','已卸载')
    if (i === 0) await last.close()
  }
  await confirm(last,'重新安装 1.0')
  await last.locator('#actions').getByText('打开工作台').click()
  await workbench(last).locator('#draft:enabled').waitFor()
  assert.equal(await workbench(last).locator('#draft').inputValue(),'第一章')
  const result = run('./lg','api','state')
  assert.equal(result.generation,10)
  assert.equal(result.receiptCount,18)
  assert.equal(context.serviceWorkers().length,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  assert.deepEqual(managementReads,[])
  const evidence = { pass:true, tests:1, chrome:browser.version(), firstProfileMs:started.ms,
    alreadyUpMs:second.ms,restartMs:again.ms, externalRequests:outside.length,
    managementAppLoads:managementReads.length, upgradeCalls:sends,
    observedGenerations:[atEight.generation,atNine.generation,result.generation],
    finalGeneration:result.generation, receipts:result.receiptCount }
  writeFileSync(join(report,'entry.json'),JSON.stringify(evidence,null,2)+'\n')
  console.log('entry evidence',JSON.stringify(evidence))
})

// S-2. Damage only an isolated copy. Exercise the same direct entry with an unready
// candidate, an unusable installed package, no viable fallback, and unreadable metadata.
test('S-2 / recover independently, keep the draft when both copies are unusable', {timeout:120000}, async t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-recovery-'))
  const repo = join(dir,'repo')
  const distro = 'host/Longe.Host/bin/Debug/net10.0'
  const {run,take} = launcher(dir,repo)
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context = await browser.newContext({viewport:{width:1120,height:700},locale:'zh-CN'})
  context.setDefaultTimeout(10000)
  let origin, running = false
  const outside = [], errors = []
  context.on('page',page => page.on('pageerror',e => errors.push(e.name)))
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  function stop() {
    if (running) run('bash','build/local.sh','down')
    running = false
  }
  t.after(async () => {
    try { await browser.close() }
    finally {
      stop()
      rmSync(dir,{recursive:true,force:true})
    }
  })
  async function open() {
    const info = run('./desktop/应用管理.command')
    running = true
    origin = info.origin
    const page = await pageWithTicket(context,take(),'#details')
    assert.equal(new URL(page.url()).pathname,'/apps')
    assert.equal(await page.locator('#app').getAttribute('srcdoc'),null)
    return page
  }
  for (const path of ['build','tools/lg','contracts','desktop','lg',distro,'host/Longe.Migrate/bin/Debug/net10.0']) {
    cpSync(join(root,path),join(repo,path),{recursive:true})
  }
  const registry = join(dir,'profile/registry.json')
  const draft = join(dir,'profile/workbench.json')
  const bundles = join(repo,distro,'packages')
  const recoveryPackage = join(bundles,'bundled.json')
  const trustedCopy = readFileSync(recoveryPackage)
  cpSync(join(root,'tests/fixtures/exits-before-ready.json'),join(bundles,'candidate.json'))

  // Start at the independent entry. The trial really exits before sending its ready signal.
  const start = await open()
  run('./lg','data','seed','--write')
  const originalDraft = readFileSync(draft)
  await confirm(start,'升级到 2.0')
  await text(start,'#feedback','未就绪')
  await text(start,'#appName','1.0')
  const preserved = run('./lg','api','state')
  assert.equal(preserved.latest.code,'NOT_READY')
  assert.equal(preserved.generation,1)
  assert.deepEqual(readFileSync(draft),originalDraft)
  await start.close()
  stop()

  // With two bad copies, users can still diagnose and export, never force activation.
  const copy = JSON.parse(readFileSync(registry))
  copy.active.html += '<!-- broken local copy -->'
  writeFileSync(registry,JSON.stringify(copy))
  cpSync(join(root,'tests/fixtures/cannot-migrate.json'),recoveryPackage)
  const rescue = await open()
  await text(rescue,'#heading','无法启动')
  await text(rescue,'#restricted','恢复不可用')
  assert.equal(await rescue.getByRole('button',{name:'恢复到 1.0'}).count(),0)
  const download = rescue.waitForEvent('download')
  await rescue.locator('#export').click()
  assert.equal(readFileSync(await (await download).path(),'utf8'),'第一章')
  const unchanged = readFileSync(registry)
  await rescue.locator('#diagnosticsTab').click()
  await rescue.locator('#check').click()
  await rescue.locator('#detailsTab').click()
  await text(rescue,'#heading','无法启动')
  assert.deepEqual(readFileSync(registry),unchanged)
  assert.deepEqual(readFileSync(draft),originalDraft)

  // A compatible local copy returning does not itself grant consent.
  writeFileSync(recoveryPackage,trustedCopy)
  await rescue.locator('#refresh').click()
  await rescue.getByRole('button',{name:'恢复到 1.0'}).waitFor()
  assert.equal(await rescue.locator('#actions button').first().textContent(),'恢复到 1.0')
  assert.equal(await rescue.locator('#actions .primary').textContent(),'恢复到 1.0')
  await text(rescue,'#feedback','原工作台副本')
  assert.deepEqual(readFileSync(registry),unchanged)
  for (const [width,height] of [[1120,700],[390,844]]) {
    await rescue.setViewportSize({width,height})
    await geometry(rescue)
    await rescue.screenshot({path:join(report,'recovery-'+width+'.png'),fullPage:true})
  }
  await confirm(rescue,'恢复到 1.0')
  await rescue.locator('#actions').getByText('打开工作台').click()
  const editor = workbench(rescue).locator('#draft:enabled')
  await editor.waitFor()
  assert.equal(await editor.inputValue(),'第一章')
  const restored = run('./lg','api','state')
  assert.equal(restored.generation,2)
  assert.equal(restored.latest.action,'restore')
  assert.deepEqual(readFileSync(draft),originalDraft)
  await rescue.close()
  stop()

  writeFileSync(registry,'{')
  const diagnostics = await open()
  await text(diagnostics,'#heading','无法读取')
  await geometry(diagnostics)
  await diagnostics.screenshot({path:join(report,'diagnostics-1120.png'),fullPage:true})
  assert.deepEqual(await diagnostics.locator('#actions button').allTextContents(),['重新检查'])
  assert.equal(await diagnostics.locator('#export').isEnabled(),true)
  await diagnostics.locator('#diagnosticsTab').click()
  await diagnostics.locator('#check').click()
  await text(diagnostics,'#facts','只读')
  assert.equal(readFileSync(registry,'utf8'),'{')
  assert.deepEqual(readFileSync(draft),originalDraft)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  assert.equal(context.serviceWorkers().length,0)
  const evidence = {pass:true,tests:1,refused:'NOT_READY',generation:restored.generation,
    preservedDraft:true,allowExport:true,readOnly:true,externalRequests:outside.length}
  writeFileSync(join(report,'recovery.json'),JSON.stringify(evidence,null,2)+'\n')
})
