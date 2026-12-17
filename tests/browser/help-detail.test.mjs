// S-6 / R-6 / A-32, A-34. Exercise the detail controller and the shared Host entry.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { mountHelpDetail } from '../../web/help-detail/index.js'

test('An already open shared reader selects a topic without opening another dialog',() => {
  const lesson = {id:'guideLesson'}, selected = []
  const reader = {
    matches:() => true, open:true, ownerDocument:{},
    querySelector:() => ({querySelectorAll:() => [lesson]}),
    showModal:() => assert.fail('Unexpected second dialog')
  }
  const detail = mountHelpDetail(reader,article => selected.push(article))
  assert.equal(detail.open('lesson'),true)
  assert.equal(detail.open('unknown'),false)
  assert.deepEqual(selected,[lesson])
})

test('S-6 / enter existing help details offline, return to the trigger and retain a draft',{timeout:120000},async t => {
  const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome','/Applications/Chromium.app/Contents/MacOS/Chromium',
    '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome','/usr/bin/chromium',
    '/usr/bin/chromium-browser'].find(file => file && existsSync(file))
  assert.ok(chrome,'System Chrome or Chromium required')
  const dir = mkdtempSync(join(tmpdir(),'longe-detail-'))
  const env = {...process.env, LONGE_DEV_HOME:join(dir,'profile'), LONGE_TEST_FILE:join(dir,'entry'),
    PATH:dir+':'+process.env.PATH}
  const run = (...args) => JSON.parse(execFileSync(args[0],args.slice(1),{cwd:root,env,encoding:'utf8'})).result
  let browser, host
  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (host) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  writeFileSync(join(dir,process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n',{mode:0o700})
  host = run('./desktop/应用管理.command')
  const url = new URL(readFileSync(env.LONGE_TEST_FILE,'utf8'))
  assert.equal(url.origin,host.origin)
  browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context = await browser.newContext({viewport:{width:1120,height:760},locale:'zh-CN',reducedMotion:'reduce'})
  const page = await context.newPage()
  page.setDefaultTimeout(8000)
  const issues = []
  await context.route('**/*',route => {
    if (new URL(route.request().url()).origin === host.origin) return route.continue()
    issues.push('outbound request')
    return route.abort()
  })
  page.on('pageerror',e => issues.push(e.name))
  try { await page.goto(url.href) } catch { throw Error('Local entry unavailable') }
  await page.locator('#first').waitFor()
  const reader = page.locator('#helpReader')
  assert.equal(new URL(page.url()).pathname,'/apps')
  const focused = async id => {
    const target = page.locator('#'+id)
    await target.waitFor({state:'visible'})
    await page.waitForFunction(expected => document.activeElement.id === expected,id)
    assert.equal(await target.evaluate(el => el === document.activeElement && !el.closest('[inert]')),true,id)
  }
  // D-40 / D-44. Tutorials are hidden by default; enable 显示教程 from 设置 before offline help-lesson checks.
  await page.locator('#openSettings').click()
  assert.equal(await page.locator('#showTutorial').isChecked(),false)
  await page.locator('#showTutorial').check()
  await page.locator('#preferenceStatus').filter({hasText:'已显示教程'}).waitFor()
  await page.keyboard.press('Escape')
  // Exercise the controller's explicit trigger and invalid inputs separately from the shipped UI below.
  const detail = await reader.evaluateHandle(async el => (await import('/help-detail/index.js')).mountHelpDetail(el))
  const open = (topic,gap) => detail.evaluate((api,[name,minutes]) => api.open(name,undefined,minutes),[topic,gap])
  const input = reader.getByRole('searchbox')
  const watch = () => issues.push('network request while reading')
  await context.setOffline(true)
  page.on('request',watch)
  assert.equal(await open('unknown'),false)
  assert.equal(await reader.isVisible(),false)
  const trigger = await page.locator('#runtime').elementHandle()
  assert.equal(await detail.evaluate((api,source) => api.open('terms',source,10),trigger),true)
  await reader.getByRole('heading',{name:'从用词到验收',level:1}).waitFor()
  await reader.locator('#guideTerms [data-topic="guideLesson"]').click()
  await reader.getByRole('heading',{name:'会议室练习',level:1}).waitFor()
  const rule = reader.locator('#helpRule')
  assert.match(await rule.textContent(),/10:10/)
  assert.equal(await open('terms',5),false)
  assert.equal(await reader.locator('#guideLesson').isVisible(),true)
  assert.match(await rule.textContent(),/10:10/)
  assert.equal(await open('lesson',0),true)
  assert.match(await rule.textContent(),/10:00/)
  assert.equal(await open('lesson',10),true)
  assert.match(await rule.textContent(),/10:10/)
  const at1009 = reader.locator('#helpTimes').getByRole('button',{name:/10:09/})
  await at1009.click()
  assert.match(await reader.locator('#helpReason').textContent(),/还差 1 分钟/)
  await input.fill('请求号')
  await input.press('Enter')
  assert.equal(await page.evaluate(() => document.activeElement.textContent),'查询结果')
  // S-6. Preserve the explicit trigger while visible. If the rail disappears during
  // reading, focus must land on the control that makes the rail available again.
  await detail.evaluate(api => api.close())
  await focused('runtime')
  assert.equal(await detail.evaluate((api,source) => api.open('terms',source,10),trigger),true)
  await page.setViewportSize({width:320,height:660})
  const rail = page.locator('#rail')
  await rail.waitFor({state:'hidden'})
  assert.equal(await page.locator('#runtime').isVisible(),false)
  await reader.locator('#helpMenu').click()
  for (const key of ['start','update','access','data','pending','agent','terms','lesson']) {
    assert.equal(await open(key),true)
    const article = reader.locator('article:visible')
    assert.equal((await article.getAttribute('id')).slice(5).toLowerCase(),key)
    assert.equal(await article.locator('h1').evaluate(h => h === document.activeElement),true)
    assert.equal(await reader.locator('#helpMenu').getAttribute('aria-expanded'),'false')
    assert.equal(await reader.locator('#helpReading').evaluate(n => n.scrollWidth <= n.clientWidth+1),true)
  }
  assert.match(await rule.textContent(),/10:10/)
  await detail.evaluate(api => api.close())
  await focused('toggleNav')
  assert.equal(new URL(page.url()).hash,'')
  page.off('request',watch)
  await context.setOffline(false)

  // R-22 (A-49, M4-22). The debug build starts with developer mode off; lg cannot turn it on.
  // Open it the way the owner does, in 应用管理, before lg signs with the local development key.
  await page.getByRole('switch',{name:'开发者模式',exact:true}).click()
  await page.locator('#modal').getByRole('button',{name:'打开开发者模式',exact:true}).click()
  await page.locator('#modal').waitFor({state:'hidden'})
  await page.locator('#developerBadge').waitFor()
  const [notes] = run('./lg','data','seed','--write').files
  const chooser = page.waitForEvent('filechooser')
  await page.locator('#first').click()
  await (await chooser).setFiles(notes)
  await page.locator('#modal').getByRole('button',{name:'确认安装',exact:true}).click()
  await page.locator('#list article').getByRole('button',{name:'打开',exact:true}).click()
  const app = page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
  await app.getByText('已打开',{exact:true}).waitFor()
  const editor = app.locator('textarea'), draft = '未保存的独立草稿'
  await editor.fill(draft)
  // Leaving the app frame refreshes Host state. As on desktop, focus the visible
  // launch button first, then require zero requests from opening help until return.
  await page.locator('#toggleNav').press('Enter')
  await rail.waitFor()
  const settingsBtn = page.getByRole('button',{name:'设置',exact:true})
  await settingsBtn.focus()
  await focused('openSettings')
  await context.setOffline(true)
  page.on('request',watch)
  await page.keyboard.press('Enter')
  await page.locator('#settingsPage').waitFor()
  const mobileNav = page.locator('#settingsPage .spMobileNavBtn')
  if (await mobileNav.isVisible()) await mobileNav.click()
  await page.locator('#settingsTab-help').click()
  const help = page.locator('#openHelp')
  await help.focus()
  await focused('openHelp')
  await page.keyboard.press('Enter')
  await focused('coverTitle')
  const cover = reader.locator('#helpCover')
  const button = name => reader.getByRole('button',{name,exact:true})
  await button('语义设计').press('Space')
  for (const [label,time,verdict] of [['无需间隔','10:00','允许'],['留出 10 分钟','10:10','拒绝']]) {
    await button(label).press('Enter')
    assert.equal(await reader.locator('#coverTime').textContent(),time+' 开始')
    assert.equal(await button('动效').getAttribute('aria-pressed'),'false')
    assert.equal(await cover.evaluate(el => el.getAnimations({subtree:true}).length),0)
    await button('查看详细帮助').press('Enter')
    assert.equal(await reader.locator('#guideTerms h1').evaluate(el => el === document.activeElement),true)
    await reader.locator('#guideTerms [data-topic="guideLesson"]').press('Enter')
    assert.equal(await reader.locator('#guideLesson h1').evaluate(el => el === document.activeElement),true)
    assert.equal(await rule.textContent(),'最早可以在 '+time+' 开始。')
    await at1009.press('Enter')
    assert.equal(await at1009.getAttribute('aria-pressed'),'true')
    assert.ok((await reader.locator('#helpReason').textContent()).startsWith('10:09 '+verdict+'。'))
    await button('返回简介').press('Enter')
    await focused('coverTitle')
    assert.equal(await button(label).getAttribute('aria-pressed'),'true')
  }
  await button('查看详细帮助').press('Enter')
  await input.fill(draft)
  await reader.getByText('没有找到匹配的内容').waitFor()
  await page.keyboard.press('Escape')
  await focused('helpSearch')
  await page.keyboard.press('Escape')
  await reader.waitFor({state:'hidden'})
  await focused('openHelp')
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await focused('openSettings')
  assert.equal(await rail.isVisible(),true)
  await page.keyboard.press('Escape')
  await rail.waitFor({state:'hidden'})
  await focused('toggleNav')
  assert.equal(await editor.inputValue(),draft)
  assert.equal(await app.getByRole('status').textContent(),'有修改未保存')
  assert.deepEqual(issues,[])
})
