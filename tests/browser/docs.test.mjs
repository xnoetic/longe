import { test } from 'node:test'
import assert from 'node:assert/strict'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { createRequire } from 'node:module'
import { pathToFileURL } from 'node:url'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const docs = join(root,'docs-site')
const resolve = createRequire(join(docs,'package.json')).resolve
const {preview} = await import(pathToFileURL(resolve('vite')).href)
const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))

test('Handbook: follow the real links, load Host and workbench diagrams and glossary', async t => {
  assert.ok(chrome,'System Chrome required')
  const site = await preview({ root:docs, configFile:false, logLevel:'error',
    preview:{host:'127.0.0.1',open:false,port:0} })
  t.after(() => site.close())
  const origin = 'http://127.0.0.1:' + site.httpServer.address().port
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  t.after(() => browser.close())
  const page = await browser.newPage({viewport:{width:1280,height:900},locale:'zh-CN',reducedMotion:'reduce'})
  const errors = []
  page.on('pageerror',e => errors.push(e.name))
  page.setDefaultTimeout(12000)
  await page.route('**/*',route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    errors.push('External request')
    return route.abort()
  })
  await page.goto(origin)
  const heading = text => page.getByRole('heading',{name:text,level:1,exact:true}).waitFor()
  await heading('Longe 开发手册')
  await page.locator('a[href="#/flows"]').filter({visible:true}).first().click()
  await heading('应用和案头的十一条路径')
  for (const [path,title] of [['desk','把用得上的应用留在案头'],['local-agent','把一段会话交给本机的 Codex'],
    ['startup','添加应用与故障恢复'],['retention','主动移除与再次添加'],['receipts','两个窗口同时管理'],
    ['runtime','运行时和独立应用管理'],['isolation','多应用契约与隔离'],['storage','空间不足与写满后的恢复'],['developer','本机打包与应用之间的依赖'],
    ['wiring','一款应用经用户同意调用另一款'],['background','一款应用的后台程序怎样起、答复和停'],['bundled','随 Longe 带来的应用怎样装上'],
    ['windows','把视图拆到独立系统窗口'],
    ['workbench','审阅并提交一份文档'],['skills','为一条消息选择技能'],['skill-library','把自己的技能收进技能库'],['liupei','用六辔查一件事的两面'],['liupei-agent','用六辔 Agent 把一件活做到成'],
    ['offer-material','应用交材料给 Agent'],['note-capture','把问答与划线收进拾页笔记'],['diff-write','经差异确认由 Agent 修改笔记与书稿'],['publish','书稿试排、受信确认与发布到灯下']]) {
    await page.locator('a[data-internal]').filter({hasText:title}).first().click()
    await heading(title)
    assert.equal(new URL(page.url()).hash,'#/flows/'+path)
    const diagrams = page.locator('figure[data-dg-diagram]')
    await diagrams.first().waitFor()
    const count = await diagrams.count()
    assert.ok(count >= (path === 'workbench' ? 6 : 1))
    for (let i = 0; i < count; i++) {
      await diagrams.nth(i).scrollIntoViewIfNeeded()
      await page.waitForFunction(index => {
        const stage = document.querySelectorAll('figure[data-dg-diagram]')[index]?.querySelector('.dg-stage')
        return Boolean(stage && (stage.querySelector('svg') || stage.querySelector('img')?.naturalWidth))
      }, i)
    }
    if (path === 'workbench') {
      await page.getByRole('heading',{name:'核对和停止项目命令'}).evaluate(el=>el.scrollIntoView({block:'start'}))
      await page.screenshot({path:join(root,'artifacts/verification/handbook-command.png'),animations:'disabled'})
      await page.getByRole('heading',{name:'搜索和取页前核对外发'}).evaluate(el=>el.scrollIntoView({block:'start'}))
      await page.screenshot({path:join(root,'artifacts/verification/handbook-web-authorization.png'),animations:'disabled'})
      await page.getByRole('heading',{name:'续聊时用了多少空间'}).evaluate(el=>el.scrollIntoView({block:'start'}))
      await page.screenshot({path:join(root,'artifacts/verification/handbook-input.png'),animations:'disabled'})
    }
    if (['startup','developer','workbench','skills','skill-library'].includes(path)) {
      const prefix = path === 'startup' ? 'handbook' : 'handbook-'+path
      await page.evaluate(() => window.scrollTo({top:0,behavior:'instant'}))
      assert.ok((await page.getByRole('heading',{level:1}).boundingBox()).y >= 56)
      await page.screenshot({path:join(root,`artifacts/verification/${prefix}.png`)})
      await page.setViewportSize({width:390,height:844})
      await page.evaluate(() => window.scrollTo({top:0,behavior:'instant'}))
      assert.ok((await page.getByRole('heading',{level:1}).boundingBox()).y >= 56)
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1))
      await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done()))))
      await page.screenshot({path:join(root,`artifacts/verification/${prefix}-mobile.png`),animations:'disabled'})
      await page.setViewportSize({width:1280,height:900})
    }
    await page.goBack()
    await heading('应用和案头的十一条路径')
  }
  await page.locator('a[data-internal]').filter({hasText:'术语'}).first().click()
  await heading('术语')
  await page.getByText('安装代次',{exact:true}).first().waitFor()
  await page.getByText('结果未知',{exact:true}).first().waitFor()
  assert.deepEqual(errors,[])
})
