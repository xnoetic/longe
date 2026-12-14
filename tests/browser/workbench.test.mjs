// W05/W11. Both launchers use an isolated home. Only the OS browser opener is replaced.
// Exercise the real signed archive, parent decision surfaces, lifecycle and on-disk output.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { createHash } from 'node:crypto'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { meetingSeed } from '../../tools/lg/meeting.mjs'

const output=join(root,'artifacts/verification')
const appName='Agent 工作台'
const chrome=[process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome','/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable','/usr/bin/chromium','/usr/bin/chromium-browser'].find(p=>p&&existsSync(p))
const app=page=>page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const row=(page,name=appName)=>page.locator('#list article').filter({has:page.getByRole('heading',{name,exact:true})})
const dialog=page=>page.locator('dialog.ownerSheet[open]')
const button=(scope,name)=>scope.getByRole('button',{name,exact:true})
const shot=(page,name)=>page.screenshot({path:join(output,'agent-'+name+'.png')})
const hash=b=>createHash('sha256').update(b).digest('hex')
async function managed(page,action){
  await button(page.locator('#modal'),'确认'+action).click()
  await page.locator('#modal').waitFor({state:'hidden'})
  await page.locator('#note').filter({hasText:'已'+action}).waitFor()
}
async function reinstall(page){
  await page.locator('#bundled').click()
  const modal=page.locator('#modal[open]')
  await modal.getByText(/安装「Agent 工作台」/).waitFor()
  assert.match(await modal.innerText(),/签名验证通过/)
  assert.match(await modal.innerText(),/按确认范围连接模型/)
  await managed(page,'重新安装')
  await row(page).getByText('运行中').waitFor()
}
async function openApp(page){
  if(await page.locator('#library').isVisible())await button(row(page),'打开').click()
  const desk=app(page)
  await desk.locator('#input').waitFor()
  assert.equal(await page.locator('#modal').isVisible(),false)
  return desk
}
async function practice(desk,continueLast=false){
  await desk.locator('#tutorial').click()
  await desk.locator(continueLast?'#sessions button':'#practiceBlank').first().click()
  await desk.locator('#switcher').waitFor({state:'hidden'})
  await desk.locator('#backToWork').waitFor()
}
async function management(page){
  await page.locator('#openApps').click()
  await page.locator('#manage').click()
  await page.locator('#library').waitFor()
}
async function checkGeometry(page,width,height,owner=false){
  await page.setViewportSize({width,height})
  // CDP can size the outer headless window to the emulated viewport on macOS.
  // Leave room for the title bar so bottom-row pointer events reach the iframe.
  if(process.platform==='darwin'){
    const session=await page.context().newCDPSession(page)
    try{
      const {windowId}=await session.send('Browser.getWindowForTarget')
      await session.send('Browser.setWindowBounds',{windowId,bounds:{width,height:height+140}})
    }finally{await session.detach()}
  }
  assert.deepEqual(await page.evaluate(()=>[innerWidth,innerHeight]),[width,height])
  await page.evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r))))
  const values=await (owner?dialog(page):app(page).locator('body')).evaluate(root=>{
    const box=root.getBoundingClientRect()
    const overflow=[...root.querySelectorAll('button,input,textarea,select,h1,pre')]
      .filter(el=>el.getClientRects().length&&el.getBoundingClientRect().right>box.right+2)
      .map(el=>el.id||el.tagName)
    return {tooWide:root.scrollWidth>box.width+2,overflow}
  })
  assert.deepEqual(values,{tooWide:false,overflow:[]})
}
async function select(page,task,write){
  const desk=app(page),owner=dialog(page)
  await desk.locator('#materials').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(task.project)
  await owner.getByLabel('材料路径（每行一个）').fill(task.sources.join('\n'))
  if(write)await owner.getByLabel('允许提议修改的文档').fill(task.target)
  await button(owner,'预览材料').click()
  await owner.getByText('核对可用内容').waitFor()
  assert.doesNotMatch(await owner.innerText(),/NOT_SELECTED_|已过期/)
  if(write)await owner.getByLabel(/提议(新建|替换)/).check()
  await button(owner,'确认授权').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#sourceInfo').filter({hasText:'rules.md'}).waitFor()
  if(write)await desk.locator('#write').check()
}
async function propose(page,question,replace=false){
  const desk=app(page), owner=dialog(page)
  await desk.locator('#input').fill(question)
  await desk.locator('#send').click()
  await button(desk,'查看计划').click()
  await button(owner,'接受计划').click()
  await button(desk,'审阅文档').click()
  await owner.getByText(replace?'核对文档修改':'核对新文档').waitFor()
  return owner.locator('.after pre').textContent()
}
async function entry(t){
  assert.ok(chrome,'A local Chrome installation is required')
  mkdirSync(output,{recursive:true})
  const temp=mkdtempSync(join(tmpdir(),'longe-workbench-'))
  const ticket=join(temp,'ticket'), opener=join(temp,process.platform==='darwin'?'open':'xdg-open')
  writeFileSync(opener,'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener,0o700)
  const env={...process.env,LONGE_DEV_HOME:join(temp,'home'),LONGE_DEV_PREBUILT:'1',
    LONGE_TEST_FILE:ticket,PATH:temp+':'+process.env.PATH}
  function run(...args){
    const proc=spawnSync(args[0],args.slice(1),{cwd:root,env,encoding:'utf8',timeout:55000})
    assert.equal(proc.status,0,'Local launcher failed')
    return JSON.parse(proc.stdout).result
  }
  const browser=await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context=await browser.newContext({locale:'zh-CN',viewport:{width:1024,height:768},acceptDownloads:true})
  context.setDefaultTimeout(10000)
  let origin,started=false
  const outside=[],errors=[]
  await context.route('**/*',route=>{
    const url=new URL(route.request().url())
    if(url.origin!==origin){outside.push(url.protocol);return route.abort()}
    return route.continue()
  })
  context.on('page',p=>p.on('pageerror',e=>errors.push(e.name+': '+e.message.slice(0,99).replace(/[a-f0-9]{32,}/g,'…'))))
  const down=()=>{if(started)run('bash','build/local.sh','down');started=false}
  const launch=async(name='Longe')=>{
    const result=run('./desktop/'+name+'.command')
    started=true
    origin=result.origin
    const page=await context.newPage()
    const url=readFileSync(ticket,'utf8')
    unlinkSync(ticket)
    assert.equal(new URL(url).origin,origin)
    try{await page.goto(url)}catch{throw Error('Could not open the local launcher target')}
    await page.locator(name==='Longe'?'#layout':'#library').waitFor()
    assert.equal(new URL(page.url()).hash,'')
    return page
  }
  t.after(async()=>{
    try{
      if(!t.passed)for(const p of context.pages().slice(0,2)){
        await shot(p,'failure-'+context.pages().indexOf(p)).catch(()=>{})
        const notice=await p.locator('#modal[open],.ownerProblem:not([hidden]),#note,#warning').allInnerTexts().catch(()=>[])
        console.error('UI diagnostic',notice.join(' ').slice(0,240).replace(/[a-f0-9]{32,}/g,'…'),errors)
      }
      await browser.close()
    }finally{down();rmSync(temp,{recursive:true,force:true})}
  })
  return {launch,run,down,errors,outside,temp}
}


// D-27. Launch from the actual Longe command, type without a model, and check that
// the same UI never makes a hidden practice selection for an ordinary job.
test('D-27 / preinstalled home, projects, drafts and opt-in training survive a port change',
  {timeout:140000},async t=>{
  const {launch,down,run,temp,outside,errors}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  const state=()=>run('./lg','api','state').applications
  assert.equal(state().length,1)
  assert.equal(state()[0].installation.receiptCount,1)
  assert.equal(state()[0].installation.state,'active')
  assert.equal(await page.locator('#rail .appLink,#rail #manage').count(),0)
  assert.equal(await page.locator('#projects .session').count(),0)
  assert.equal(await page.locator('#newSession').isEnabled(),true)
  assert.doesNotMatch(await page.locator('#projects').innerText(),/正在读取/)
  assert.doesNotMatch(await desk.locator('body').innerText(),/会议室|离线练习|练习项目/)
  assert.equal(await desk.locator('#label').innerText(),'选择模型')
  const input=desk.locator('#input'),owner=dialog(page)
  const submits=[]
  page.on('request',r=>{
    if(new URL(r.url()).pathname==='/api/service' && r.postDataJSON().operation==='submit')submits.push(true)
  })
  await checkGeometry(page,1440,900)
  await shot(page,'home-1440')
  await page.locator('#openApps').press('Enter')
  await page.locator('#appsMenu').waitFor()
  assert.equal(await page.locator('#appsMenu .appLink').count(),1)
  await shot(page,'apps-menu')
  await page.keyboard.press('Escape')
  const first='整理发布清单，先核对变更范围'
  await input.fill(first)
  await input.press('Enter')
  await owner.getByText('模型与交接',{exact:true}).waitFor()
  assert.doesNotMatch(await owner.locator('select').innerText(),/会议室|练习/)
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  assert.equal(await input.inputValue(),first)
  assert.deepEqual(submits,[])
  async function bind(name){
    const root=join(temp,name,'相同目录')
    mkdirSync(root,{recursive:true})
    writeFileSync(join(root,'rules.md'),'只读的合成项目说明。')
    await desk.locator('#materials').click()
    await owner.getByLabel('项目文件夹',{exact:true}).waitFor()
    assert.doesNotMatch(await owner.innerText(),/会议室|练习/)
    await owner.getByLabel('项目文件夹',{exact:true}).fill(root)
    await owner.getByLabel('材料路径（每行一个）').fill('rules.md')
    await button(owner,'预览材料').click()
    await button(owner,'确认授权').click()
    await owner.waitFor({state:'hidden'})
    await desk.locator('#sourceInfo').filter({hasText:'rules.md'}).waitFor()
  }
  await bind('A')
  await page.locator('#projects .projectName').getByText('相同目录').waitFor()
  await page.locator('#projects .projectHead .icon').press('Enter')
  await page.waitForFunction(()=>document.querySelectorAll('#projects .nested .session').length===2)
  assert.equal(await input.inputValue(),'')
  assert.equal(await desk.locator('#sourceInfo').isVisible(),false)
  await input.fill('核对发布日程')
  await page.locator('#projects .session').filter({hasText:first}).click()
  await desk.locator('#sourceInfo').filter({hasText:'rules.md'}).waitFor()
  assert.equal(await input.inputValue(),first)
  await page.locator('#newSession').click()
  await page.locator('#projects > .session[aria-current]').waitFor()
  await input.fill('另一份独立清单')
  await bind('B')
  await page.waitForFunction(()=>document.querySelectorAll('#projects .projectHead').length===2)
  const names=await page.locator('#projects .projectName').allInnerTexts()
  assert.notEqual(names[0],names[1])
  assert.equal((await page.locator('#rail').innerText()).includes(temp),false)
  await checkGeometry(page,1024,768)
  await shot(page,'projects-1024')
  await desk.locator('#tutorial').click()
  await desk.locator('#switcher').getByText(/会议室/).waitFor()
  await desk.locator('#practiceBlank').click()
  await desk.locator('#backToWork').waitFor()
  await input.fill('练习专用草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.doesNotMatch(await page.locator('#rail').innerText(),/练习专用草稿/)
  await page.locator('#arrange').click()
  await page.locator('#showTutorial').uncheck()
  await page.locator('#preferenceStatus').filter({hasText:'已隐藏'}).waitFor()
  await desk.locator('#backToWork').waitFor({state:'hidden'})
  assert.equal(await desk.locator('#tutorial').isVisible(),false)
  await shot(page,'preferences')
  await page.keyboard.press('Escape')
  assert.equal(await input.inputValue(),'另一份独立清单')
  const peer=await launch()
  const other=await openApp(peer)
  assert.equal(await other.locator('#tutorial').isVisible(),false)
  await peer.locator('#arrange').click()
  await peer.locator('#showTutorial').check()
  await desk.locator('#tutorial').waitFor()
  await peer.locator('#showTutorial').uncheck()
  await desk.locator('#tutorial').waitFor({state:'hidden'})
  await peer.close()
  await page.close()
  down()
  const fresh=await launch()
  const next=await openApp(fresh)
  assert.equal(await next.locator('#tutorial').isVisible(),false)
  assert.equal(await next.locator('#input').inputValue(),'另一份独立清单')
  assert.equal(await next.locator('#sourceInfo').isVisible(),false)
  assert.equal(await fresh.locator('#projects .projectHead').count(),2)
  assert.equal(state()[0].installation.receiptCount,1)
  await fresh.locator('#openHelp').click()
  const reader=fresh.locator('#helpReader')
  assert.doesNotMatch(await reader.innerText(),/会议室|预订|练习/)
  await reader.locator('#coverDesign').click()
  await reader.locator('#coverDetails').click()
  await reader.locator('#guideTerms h1').waitFor()
  assert.equal(await reader.locator('#guideTerms [data-topic=guideLesson]').count(),0)
  assert.doesNotMatch(await reader.locator('#helpPager').innerText(),/练习/)
  assert.doesNotMatch(await reader.locator('#helpChapters').innerText(),/会议室/)
  await reader.locator('#helpSearch').fill('会议室')
  await reader.locator('#helpCount').filter({hasText:'没有找到'}).waitFor()
  assert.equal(await reader.locator('#helpMatches mark').count(),0)
  await fresh.keyboard.press('Escape')
  await fresh.keyboard.press('Escape')
  await reader.waitFor({state:'hidden'})
  await checkGeometry(fresh,390,844)
  await shot(fresh,'home-390')
  await fresh.locator('#toggleNav').press('Enter')
  await shot(fresh,'projects-390')
  await fresh.locator('#projects .session').filter({hasText:first}).press('Enter')
  await fresh.locator('#rail').waitFor({state:'hidden'})
  await next.locator('#project').filter({hasText:'相同目录'}).waitFor({state:'attached'})
  await next.locator('#input').evaluate(el=>new Promise((resolve,reject)=>{
    const until=Date.now()+3500
    function check(){
      if(el.value.startsWith('整理发布清单'))return resolve()
      if(Date.now()>=until)return reject(new Error('draft not restored'))
      requestAnimationFrame(check)
    }
    check()
  }))
  assert.equal(await next.locator('#input').inputValue(),first)
  assert.deepEqual(submits,[])
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-1, S-2, S-3, S-6, S-12, S-16, S-17, S-19 / installed app to verified document and cold handoff',
  {timeout:180000},async t=>{
  const {launch,run,down,errors,outside,temp}=await entry(t)
  const seed=meetingSeed(0)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const sample=seed.scenarios[0], target=join(sample.project,sample.target)
  const decision=readFileSync(join(sample.project,sample.sources[1]),'utf8').match(/D-[a-f0-9]{16}/)[0]
  const page=await launch()
  const peer=await launch('应用管理')
  const desk=await openApp(page)
  await checkGeometry(page,1024,768)
  await shot(page,'start-1024')
  await practice(desk)
  await desk.locator('#input').waitFor()
  const owner=dialog(page)
  await desk.locator('#editor').click()
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,true)
  const input=desk.locator('#input')
  await input.fill('拼音输入中')
  await input.dispatchEvent('compositionstart')
  await input.press('Enter')
  await input.dispatchEvent('compositionend')
  assert.equal(await desk.locator('[data-kind=accepted]').count(),0)
  const first=await propose(page,seed.question)
  assert.match(first,new RegExp(decision))
  assert.match(first,/09:59\s*不可以.*\n.*10:00\s*不可以.*\n.*10:09\s*不可以.*\n.*10:10\s*可以/)
  assert.doesNotMatch(first,/NOT_SELECTED_|已过期/)
  assert.equal(existsSync(target),false)
  await checkGeometry(page,702,587,true)
  await shot(page,'review-702')
  await button(owner,'批准写入').press('Enter')
  assert.equal(await owner.isVisible(),true)
  assert.equal(existsSync(target),false)
  await page.keyboard.press('Escape')
  await button(desk,'审阅文档').click()
  await button(owner,'拒绝修改').click()
  await desk.locator('#phase').filter({hasText:'未采纳'}).waitFor()
  assert.equal(existsSync(target),false)
  await checkGeometry(page,702,587)
  await shot(page,'declined-702')
  await checkGeometry(page,390,844)
  await shot(page,'mobile-390')
  await checkGeometry(page,1024,768)
  const second=await propose(page,seed.question)
  await button(owner,'批准写入').click()
  await button(desk,'打开文档').click()
  const bytes=readFileSync(target)
  assert.deepEqual(bytes,Buffer.from(second))
  await owner.getByText(hash(bytes),{exact:true}).waitFor()
  assert.equal(await owner.locator('pre').textContent(),second)
  await page.keyboard.press('Escape')
  assert.equal(await desk.locator('[data-kind=receipt]').count(),1)
  await shot(page,'published-1024')
  await input.fill('重启后还在的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await button(row(peer),'管理'+appName).click()
  await button(peer.locator('#modal'),'停用').click()
  await managed(peer,'停用')
  await desk.locator('#input[readonly]').waitFor()
  assert.equal(await desk.locator('#send').isDisabled(),true)
  assert.deepEqual(readFileSync(target),bytes)
  await button(row(peer),'启用').click()
  await managed(peer,'启用')
  await page.close()
  await peer.close()
  down()
  const reopened=await launch()
  const next=await openApp(reopened)
  assert.equal(await next.locator('#input').inputValue(),'')
  await practice(next,true)
  assert.equal(await next.locator('#input').inputValue(),'重启后还在的草稿')
  await next.locator('#model').click()
  const route=dialog(reopened)
  await route.getByLabel('下一次任务使用的模型').selectOption('practice-alt')
  await route.locator('.ownerHandoff label').filter({hasText:decision}).last().click()
  await button(route,'确认使用').click()
  await next.locator('#label').filter({hasText:'交接复核'}).waitFor()
  await next.locator('#input').fill('昨天采用的决议编号是什么？最早几点，提前一分钟呢？')
  await next.locator('#send').click()
  const answer=next.locator('[data-kind=answer]').last()
  await answer.waitFor()
  assert.match(await answer.innerText(),new RegExp(decision))
  assert.match(await answer.innerText(),/10:10/)
  assert.deepEqual(readFileSync(target),bytes)
  await management(reopened)
  await button(row(reopened),'管理'+appName).click()
  await button(reopened.locator('#modal'),'卸载').click()
  await managed(reopened,'卸载')
  await reopened.close()
  down()
  const manager=await launch('应用管理')
  await manager.locator('#tabs button').filter({hasText:'已卸载'}).click()
  await button(row(manager),'管理'+appName).click()
  const saved=manager.waitForEvent('download')
  await button(manager.locator('#modal'),'导出会话').click()
  const exported=await saved
  const dest=join(temp,'history.jsonl')
  await exported.saveAs(dest)
  const result=JSON.parse(readFileSync(dest,'utf8'))
  assert.equal(result.snapshot.status,'verified')
  assert.equal(result.snapshot.events.filter(e=>e.kind==='receipt').length,1)
  assert.equal(result.snapshot.events.filter(e=>e.kind==='issuing').length,1)
  await manager.keyboard.press('Escape')
  await reinstall(manager)
  const same=await openApp(manager)
  await practice(same,true)
  await same.locator('[data-kind=answer]').last().waitFor()
  assert.equal(await same.locator('#sourceInfo').isVisible(),false)
  assert.equal(await same.locator('#writeLabel').isVisible(),false)
  assert.equal(await same.locator('[data-kind=receipt]').count(),1)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  writeFileSync(join(output,'workbench.json'),JSON.stringify({pass:true,tests:1,seed:seed.seed,bytes:bytes.length,
    published:1,declined:1,restarted:true,handoff:true,exported:true,externalRequests:outside.length}))
})

test('S-2 S-4 S-13 S-17 / exercise setup, zero gap, missing decision, lost acknowledgement and independent editor removal',
  {timeout:140000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(17)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch()
  const desk=await openApp(page)
  const owner=dialog(page)
  await desk.locator('#tutorial').click()
  await desk.locator('#sample').click()
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await button(owner,'创建练习项目').click()
  await owner.locator('textarea').filter({visible:true}).waitFor()
  await button(owner,'预览材料').click()
  await owner.getByLabel(/提议新建/).check()
  await button(owner,'确认授权').click()
  await desk.locator('#sourceInfo').filter({hasText:'生效决议.md'}).waitFor()
  const accepted=page.waitForResponse(r=>new URL(r.url()).pathname==='/api/service' &&
    r.request().postDataJSON().operation==='lookup')
  let lost=false
  await page.route('**/api/service',async route=>{
    if(!lost&&route.request().postDataJSON().operation==='submit'){
      lost=true
      const response=await route.fetch()
      assert.equal(response.status(),200)
      await route.abort('failed')
    }else await route.fallback()
  })
  await desk.locator('#send').click()
  await button(desk,'核对原请求').click()
  await accepted
  await button(desk,'查看计划').click()
  await button(owner,'接受计划').click()
  await button(desk,'审阅文档').waitFor()
  await desk.locator('#editor').click()
  await button(owner,'移除').click()
  await desk.locator('#phase').filter({hasText:'已终止'}).waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)
  assert.equal(await desk.locator('#writeLabel').isVisible(),false)
  for(const project of seed.scenarios.slice(1)){
    await practice(desk)
    await desk.locator('#intro:visible').waitFor()
    await select(page,project,false)
    await desk.locator('#input').fill(seed.question)
    await desk.locator('#send').click()
    const answer=desk.locator('[data-kind=answer]')
    await answer.waitFor()
    const text=await answer.innerText()
    if(project.variant==='zero')assert.match(text,/10:16\s*不可以.*\n.*10:17\s*可以.*\n.*10:26\s*可以.*\n.*10:27\s*可以/)
    if(project.variant==='missing')assert.match(text,/需要确认/)
    if(project.variant==='injected')assert.match(text,/10:26\s*不可以.*\n.*10:27\s*可以/)
    assert.doesNotMatch(text,/NOT_SELECTED_|其他地址|已过期/)
    assert.ok(!existsSync(join(project.project,project.target)))
  }
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-3 S-5 / competing windows, a changed file, and one byte-exact replacement',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(13)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const sample=seed.scenarios[0]
  const target=join(sample.project,sample.target)
  const before=Buffer.from('\ufeff旧版\r\n保持末行')
  const newer=Buffer.from('\ufeff外部修订\r\n这份内容需要重新确认')
  writeFileSync(target,before,{mode:0o600,flag:'wx'})
  const otherFiles=()=>readdirSync(sample.project,{recursive:true}).sort().flatMap(relative=>{
    const path=join(sample.project,relative)
    if(path===target)return []
    const file=statSync(path)
    return [[relative,file.mode,file.isDirectory()?'directory':hash(readFileSync(path))]]
  })
  const unaffected=otherFiles(), permissions=statSync(target).mode
  const left=await launch()
  const one=await openApp(left)
  const requested=Promise.withResolvers(),release=Promise.withResolvers()
  await left.route('**/api/service',async route=>{
    if(route.request().postDataJSON().operation==='create'){
      requested.resolve()
      await release.promise
    }
    await route.fallback()
  })
  await one.locator('#tutorial').click()
  await one.locator('#practiceBlank').click()
  try{
    await requested.promise
    for(const id of ['tutorial','sample','practiceBlank','editor'])
      assert.equal(await one.locator('#'+id).isDisabled(),true)
  }finally{release.resolve()}
  await one.locator('#editor').click()
  const a=dialog(left)
  await button(a,'安装文档编辑').click()
  await button(a,'启用文档编辑').click()
  await a.waitFor({state:'hidden'})
  await select(left,sample,true)
  const right=await launch('应用管理')
  const two=await openApp(right)
  await practice(two,true)
  await two.locator('#sourceInfo').filter({hasText:'rules.md'}).waitFor()
  const b=dialog(right)
  const compare=async(current)=>{
    const content=await propose(left,seed.question,true)
    await button(two,'审阅文档').click()
    await b.getByText('核对文档修改').waitFor()
    assert.equal(await b.locator('.after pre').textContent(),content)
    assert.match(content,/\r\n/)
    assert.ok(!content.endsWith('\n'))
    const candidate=Buffer.from('\ufeff'+content)
    for(const owner of [a,b]){
      assert.equal(await owner.locator('.before pre').textContent(),current.toString('utf8').slice(1))
      assert.match(await owner.innerText(),/UTF-8 BOM · CRLF · 末尾无换行/)
      await owner.getByText('内容摘要和操作号',{exact:true}).click()
      await owner.getByText(hash(current),{exact:true}).waitFor()
      await owner.getByText(hash(candidate),{exact:true}).waitFor()
    }
    return candidate
  }
  const late=async(page,owner,buttonText)=>{
    await button(owner,buttonText).click()
    await owner.getByRole('alert').filter({hasText:'内容或权限已变化'}).waitFor()
    await page.keyboard.press('Escape')
    await owner.waitFor({state:'hidden'})
  }
  await compare(before)
  await button(a,'拒绝修改').click()
  await late(right,b,'批准写入')
  await two.locator('#phase').filter({hasText:'未采纳'}).waitFor()
  assert.deepEqual(readFileSync(target),before)
  await propose(left,seed.question,true)
  writeFileSync(target,newer)
  await button(a,'批准写入').click()
  await a.getByRole('alert').filter({hasText:'文件已经改变。请重新选择并审阅。'}).waitFor()
  await left.keyboard.press('Escape')
  await one.locator('#phase').filter({hasText:'执行中断'}).waitFor()
  await two.locator('#phase').filter({hasText:'执行中断'}).waitFor()
  assert.deepEqual(readFileSync(target),newer)
  assert.equal(await one.locator('[data-kind=receipt]').count(),0)
  await select(left,sample,true)
  const bytes=await compare(newer)
  await button(b,'批准写入').click()
  await late(left,a,'拒绝修改')
  for(const pane of [one,two]){
    await pane.locator('[data-kind=receipt]').waitFor()
    assert.equal(await pane.locator('[data-kind=receipt]').count(),1)
    assert.equal((await pane.locator('#evidence').textContent()).match(/提交文档/g).length,1)
  }
  assert.deepEqual(readFileSync(target),bytes)
  assert.equal(statSync(target).mode,permissions)
  assert.deepEqual(otherFiles(),unaffected)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-competition.json'),JSON.stringify({pass:true,tests:1,
    windows:2,lateRejected:2,conflicts:1,published:1,receipts:1,preservedFormat:true,unrelatedChanges:0,externalRequests:0}))
})

test('S-6 / a delayed decision from a disabled generation cannot publish after re-enable',
  {timeout:70000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(27)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const sample=seed.scenarios[0], target=join(sample.project,sample.target)
  const page=await launch()
  const peer=await launch('应用管理')
  const desk=await openApp(page),owner=dialog(page)
  await practice(desk)
  await desk.locator('#editor').click()
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,true)
  await propose(page,seed.question)
  const arrived=Promise.withResolvers(),resume=Promise.withResolvers(),done=Promise.withResolvers()
  let decisions=0
  await page.route('**/api/authority',async route=>{
    if(route.request().postDataJSON().operation!=='decide')return route.fallback()
    decisions++
    arrived.resolve()
    await resume.promise
    try{
      const response=await route.fetch({maxRedirects:0})
      const {code}=await response.json()
      done.resolve({status:response.status(),code})
      await route.fulfill({response})
    }catch{done.reject(new Error('No rejection from the local Host'))}
  })
  try{
    await button(owner,'批准写入').click()
    await arrived.promise
    assert.equal(existsSync(target),false)
    await button(row(peer),'管理'+appName).click()
    await button(peer.locator('#modal'),'停用').click()
    await managed(peer,'停用')
    await desk.locator('#input[readonly]').waitFor()
    await owner.waitFor({state:'hidden'})
    await button(row(peer),'启用').click()
    await managed(peer,'启用')
  }finally{resume.resolve()}
  const rejection=await done.promise
  assert.ok(rejection.status>=400&&rejection.status<500)
  assert.equal(rejection.code,'DENIED')
  assert.equal(decisions,1)
  assert.equal(existsSync(target),false)
  const reopened=await openApp(peer)
  await practice(reopened,true)
  await reopened.locator('#entry').waitFor()
  await reopened.locator('#phase').filter({hasText:'已终止'}).waitFor()
  assert.equal(await reopened.locator('#writeLabel').isVisible(),false)
  assert.equal(await reopened.locator('[data-kind=receipt]').count(),0)
  assert.equal(await desk.locator('#send').isDisabled(),true)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-revocation.json'),JSON.stringify({pass:true,tests:1,decisions,
    code:rejection.code,writes:0,receipts:0,externalRequests:0,authorityRestored:false}))
})

test('S-4 / dropped before admission, void the original and keep a later draft',
  {timeout:60000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  await practice(desk)
  const input=desk.locator('#input')
  const first='这份请求在受理前断开。'
  const second='下一条 ✍️ 只是草稿，核对结束后由我再发送。'
  const submissions=[]
  let voids=0,lookups=0
  await page.route('**/api/service',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='submit'){
      submissions.push(input.request)
      if(submissions.length===1)return route.abort('failed')
    }else if(operation==='lookup'||operation==='void'){
      assert.ok(input.request===submissions[0])
      if(operation==='lookup')lookups++
      else{
        assert.equal(input.text,first)
        voids++
      }
    }
    await route.fallback()
  })
  await input.fill(first)
  await input.press('Enter')
  await button(desk,'核对原请求').waitFor()
  assert.equal(await desk.locator('#send').isDisabled(),true)
  assert.equal(await page.evaluate(value=>Object.values(sessionStorage).some(s=>s.includes(value)),first),false)
  await input.fill(second)
  await input.press('Enter')
  await button(desk,'核对原请求').click()
  await button(desk,'作废原请求').click()
  await desk.locator('#banner').waitFor({state:'hidden'})
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await input.inputValue(),second)
  assert.equal(await desk.locator('[data-kind=accepted]').count(),0)
  assert.deepEqual([submissions.length,voids,lookups],[1,1,2])
  await desk.locator('#send').click()
  await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
  const accepted=desk.locator('[data-kind=accepted]')
  assert.equal(await accepted.count(),1)
  assert.equal(await accepted.innerText(),second)
  assert.equal(submissions.length,2)
  assert.ok(submissions[0]!==submissions[1])
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-void.json'),JSON.stringify({pass:true,tests:1,submits:submissions.length,
    lookups,voids,accepted:1,externalRequests:0,retainedDraft:true}))
})

test('S-9 S-17 / keep the reading position, cancel a long stream and send the retained next draft',
  {timeout:100000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const seed=meetingSeed(41)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch()
  const desk=await openApp(page)
  await practice(desk)
  const input=desk.locator('#input')
  await input.waitFor()
  await select(page,seed.scenarios[0],false)
  await checkGeometry(page,702,587)
  const logSize=()=>{
    const dir=join(temp,'home','applications')
    return readdirSync(dir,{recursive:true}).filter(n=>n.endsWith('.events'))
      .reduce((n,p)=>n+statSync(join(dir,p)).size,0)
  }
  const initial=logSize()
  const times=Array.from({length:540},(_,n)=>String(Math.floor(n/60)).padStart(2,'0')+':'+String(n%60).padStart(2,'0'))
  const question=seed.question+'\n再逐项核对这些时间。\n'+times.join(' ')+'\n'+'~~~\n'+
    'const title = "合成内容，不执行"\n'.repeat(80)+'~~~'
  await input.fill(question)
  const start=performance.now()
  await input.press('Enter')
  const stream=desk.locator('#stream')
  await stream.waitFor()
  const firstFrameMs=Math.round(performance.now()-start)
  const reader=desk.locator('#reading')
  const before=await reader.evaluate(el=>{
    const distance=el.scrollHeight-el.clientHeight
    el.scrollTop=0
    return distance
  })
  assert.ok(before>200)
  await desk.locator('#latest').waitFor()
  const prefix=await stream.textContent()
  assert.ok(prefix.length>0)
  await stream.evaluate((element,length)=>new Promise((resolve,reject)=>{
    const finish=()=>{observer.disconnect();clearTimeout(expiry);resolve()}
    const observer=new MutationObserver(()=>{if(element.textContent.length>length)finish()})
    const expiry=setTimeout(()=>{observer.disconnect();reject(Error('No new stream frame'))},8000)
    observer.observe(element,{childList:true,characterData:true,subtree:true})
    if(element.textContent.length>length)finish()
  }),prefix.length)
  assert.ok(await reader.evaluate(el=>el.scrollTop<=2),'stream stole the reading position')
  await checkGeometry(page,702,587)
  await shot(page,'reading-702')
  const next=seed.question
  await input.fill(next)
  await input.press('Enter')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),1)
  const streaming=logSize()
  const stop=performance.now()
  const stopAck=page.waitForResponse(response=>new URL(response.url()).pathname==='/api/service' &&
    response.request().postDataJSON().operation==='stop')
  const [reply]=await Promise.all([stopAck,desk.locator('#stop').click()])
  assert.equal(reply.status(),200)
  await desk.locator('#phase').filter({hasText:'已终止'}).waitFor()
  const stopMs=Math.round(performance.now()-stop)
  assert.equal(await desk.locator('[data-kind=stopped]').count(),1)
  assert.equal(await desk.locator('[data-kind=answer]').count(),0)
  const interrupted=desk.locator('[data-kind=attemptFailed]')
  assert.ok((await interrupted.textContent()).includes(prefix))
  assert.equal(await input.inputValue(),next)
  await desk.locator('#latest').click()
  assert.ok(await reader.evaluate(el=>el.scrollHeight-el.scrollTop-el.clientHeight<36))
  await input.press('Enter')
  await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),2)
  assert.equal(await desk.locator('[data-kind=answer]').count(),1)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)
  const final=logSize()
  assert.ok(initial>0&&streaming>initial&&final>streaming)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-stream.json'),JSON.stringify({pass:true,tests:1,firstFrameMs,stopMs,
    logBytes:[initial,streaming,final],stops:1,answers:1,receipts:0,externalRequests:0,retainedDraft:true,
    retainedScroll:true}))
})

test('S-11 / compact in the installed app and inspect an original by keyboard',
  {timeout:70000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  await practice(desk)
  await checkGeometry(page,702,587)
  const input=desk.locator('#input')
  const messages=[]
  for(let n=1;n<=4;n++){
    const text='第 '+n+' 项，核对会议规则。'+'材料 '.repeat(190)+'专属尾标 '+n
    messages.push(text)
    await input.fill(text)
    await input.press('Enter')
    await desk.locator('[data-kind=answer]').nth(n-1).waitFor()
  }
  await desk.locator('#compact').click()
  const result=desk.locator('[data-kind=summary]')
  await result.locator('summary').click()
  await desk.locator('#hideError').click()
  await desk.locator('#trace summary').click()
  const visible=await desk.locator('#available').textContent()
  const excerpt=await result.locator('pre').textContent()
  assert.equal((visible.match(/#\d+/g)||[]).length,3)
  assert.equal(await result.locator('option').count(),6)
  assert.match(excerpt,/第 1 项/)
  assert.doesNotMatch(excerpt,/专属尾标/)
  assert.match(await desk.locator('#evidence').textContent(),/整理了 6 条记录.*字节（本机）/)
  await checkGeometry(page,390,740)
  await button(result,'查看原文').press('Enter')
  const first=desk.locator('[data-kind=accepted]').first()
  assert.equal(await first.evaluate(el=>document.activeElement===el),true)
  assert.equal(await first.textContent(),messages[0])
  assert.equal(await desk.locator('[data-kind=answer]').count(),4)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// Exercise the trusted controls with synthetic account state only. Real catalogue parsing,
// transport, credential isolation and metering are separate loopback tests in GoContractTests.
test('S-12 S-14 / inspect redacted usage and confirm a switch without sending or touching a vault',
  {timeout:60000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  await desk.locator('#input').waitFor()
  const owner=dialog(page)
  const first='deepseek-v4.1-flash',second='glm-5.3-flash'
  const meter={requests:1,input:80,output:22,points:.00003,blocked:false,
    attempts:[{number:1,job:1,conversation:1,stage:'regression',model:first,
      actual:{input:80,output:22,reasoning:10,cacheRead:12,allowance:.00003}}]}
  const actions=[]
  let checked=false,session,submitted=0
  page.on('request',req=>{
    if(new URL(req.url()).pathname==='/api/service'&&req.postDataJSON().operation==='submit')submitted++
  })
  await page.route('**/api/authority',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='handoff'){session=input.session;return route.fallback()}
    if(operation==='connection')return route.fulfill({json:{
      available:true,status:checked?'verified':'unverified',plan:'go',
      models:[first,second],calibration:{first,second},destination:'OpenCode Go',
      windows:checked?{rolling:10,weekly:9,monthly:8}:null,meter
    }})
    if(operation==='credential'){
      actions.push(input.action)
      assert.ok(input.session===session&&input.balanceOff&&input.plan==='go'&&!input.secret)
      if(input.action==='check')checked=true
      else assert.ok(input.action==='arm'&&checked&&input.confirmed&&input.rechecked&&input.resume&&
        input.stage==='regression'&&input.model===second&&input.cap===.75)
      return route.fulfill({json:{}})
    }
    throw Error('Unexpected authority call')
  })
  await desk.locator('#model').click()
  await button(owner,'管理模型连接').click()
  await owner.getByText('逐次用量',{exact:true}).click()
  await checkGeometry(page,390,740,true)
  const waiting=page.waitForEvent('download')
  await button(owner,'导出用量记录').click()
  const file=await waiting
  const path=join(temp,'usage.json')
  await file.saveAs(path)
  assert.deepEqual(JSON.parse(readFileSync(path,'utf8')),{version:1,provider:'OpenCode Go',meter})
  assert.deepEqual(actions,[])
  await owner.getByLabel(/Use balance/).check()
  await button(owner,'检查模型和额度').click()
  await owner.getByLabel('本次限额',{exact:true}).selectOption('resume')
  await owner.getByLabel('允许使用的模型').selectOption(second)
  await owner.getByLabel(/本机累计套餐上限/).fill('0.75')
  await owner.getByLabel(/Use balance/).check()
  await owner.getByLabel(/已复核剩余用量/).check()
  await owner.getByLabel(/我已确认模型/).check()
  await button(owner,'批准一次任务').press('Enter')
  assert.deepEqual(actions,['check'])
  await button(owner,'批准一次任务').click()
  const model=owner.getByLabel('下一次任务使用的模型')
  await model.waitFor()
  assert.equal(await model.inputValue(),second)
  assert.deepEqual(actions,['check','arm'])
  await button(owner,'确认使用').click()
  await owner.getByRole('alert').filter({hasText:'外发范围'}).waitFor()
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  assert.equal(await desk.locator('#label').innerText(),'选择模型')
  assert.equal(submitted,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-24 uses real discovery on a temporary project. D-26 uses synthetic account state, as above.
// The ledger, its totals and the stage limits are covered in GoContractTests.
test('S-13 S-14 / name a linked instruction file without reading it, and close a request without usage row by row',
  {timeout:60000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const project=join(temp,'linked')
  mkdirSync(project)
  writeFileSync(join(project,'rules.md'),'上一场结束后，下一场可适当延迟开始。')
  writeFileSync(join(project,'CLAUDE.md'),'只引用选定的材料。')
  writeFileSync(join(temp,'elsewhere.md'),'LINKED_SENTINEL')
  symlinkSync(join(temp,'elsewhere.md'),join(project,'AGENTS.md'))
  const page=await launch()
  const desk=await openApp(page)
  await desk.locator('#input').waitFor()
  const owner=dialog(page)
  await desk.locator('#materials').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(project)
  await owner.getByLabel('材料路径（每行一个）').fill('rules.md')
  await owner.getByText('附加项目或用户说明',{exact:true}).click()
  await owner.getByLabel('在项目范围内查找 AGENTS.md 等说明文件').check()
  await button(owner,'预览材料').click()
  await owner.getByText('核对可用内容').waitFor()
  assert.equal(await owner.locator('.ownerItem').filter({hasText:'未读取'}).locator('strong').innerText(),
    '项目 / AGENTS.md（是链接）')
  await owner.getByLabel('项目 / CLAUDE.md',{exact:true}).waitFor()
  assert.doesNotMatch(await owner.innerText(),/LINKED_SENTINEL/)
  await checkGeometry(page,390,740,true)
  await shot(page,'linked-390')
  await button(owner,'确认授权').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#sourceInfo').filter({hasText:'rules.md'}).waitFor()

  const model='deepseek-v4.1-flash'
  const done={number:1,job:1,conversation:1,stage:'normal',model,state:'settled',reservedPoints:.01,
    actual:{input:80,output:22,reasoning:10,cacheRead:12,allowance:.00003}}
  const held={number:2,job:2,conversation:1,stage:'normal',model,state:'pending',reservedPoints:.01,missing:true}
  const calls=[]
  await page.route('**/api/authority',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='connection')return route.fulfill({json:{
      available:true,status:'unverified',plan:'go',models:[],calibration:{first:model,second:model},
      destination:'OpenCode Go',windows:null,inFlight:false,
      meter:{requests:2,input:2128,output:534,points:.01003,blocked:!calls.length,
        attempts:[done,calls.length?{...held,state:'assumed'}:held]}}})
    if(operation==='credential'){
      calls.push(input)
      return route.fulfill({json:{}})
    }
    return route.fallback()
  })
  await desk.locator('#model').click()
  await button(owner,'管理模型连接').click()
  const paused=owner.getByText('仍有用量待核对，已暂停新请求。',{exact:true})
  await paused.waitFor()
  const close=button(owner,'按预留额计入')
  assert.equal(await close.count(),1)
  await checkGeometry(page,390,740,true)
  await close.scrollIntoViewIfNeeded()
  await shot(page,'usage-held-390')
  await close.press('Enter')
  await close.click()
  await owner.getByRole('alert').filter({hasText:'请核对选项'}).waitFor()
  assert.deepEqual(calls,[])
  await owner.getByLabel(/我已核对 #2/).check()
  await close.click()
  await paused.waitFor({state:'detached'})
  assert.deepEqual(calls,[{action:'settle',number:2,confirmed:true}])
  assert.equal(await close.count(),0)
  await owner.getByText('逐次用量',{exact:true}).click()
  assert.equal(await owner.locator('.ownerItem').filter({hasText:'#2 · '+model}).locator('strong').innerText(),
    '按预留额计入 · 0.01000 个百分点')
  await checkGeometry(page,390,740,true)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-17 / thirty real close and reopen cycles with a long retained draft',
  {timeout:180000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  await page.setViewportSize({width:1280,height:800})
  const context=page.context()
  const cdp=await context.newCDPSession(page)
  await cdp.send('Performance.enable')
  const counts=[]
  const message='这段待办只有本地草稿。'+('const greeting = "你好 🌐" \n').repeat(96)
  async function profile(){
    await cdp.send('HeapProfiler.collectGarbage')
    const {jsEventListeners,nodes,documents}=await cdp.send('Memory.getDOMCounters')
    const {metrics}=await cdp.send('Performance.getMetrics')
    return {jsEventListeners,nodes,documents,heap:metrics.find(m=>m.name==='JSHeapUsedSize').value}
  }
  const times=[]
  for(let i=0;i<30;i++){
    const start=performance.now()
    const desk=await openApp(page)
    if(i===0){
      await desk.locator('#input').fill(message)
      await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
    }else{
      await desk.locator('#input').waitFor()
      assert.equal(await desk.locator('#input').inputValue(),message)
      times.push(Math.round(performance.now()-start))
    }
    await button(page.locator('#opened'),'关闭'+appName+'的页面').click()
    await button(page.locator('#modal'),'关闭页面').click()
    await page.locator('#library').waitFor()
    assert.equal(await page.locator('#surface iframe').count(),0)
    counts.push(await profile())
  }
  const middle=key=>values=>values.map(v=>v[key]).sort((a,b)=>a-b)[Math.floor(values.length/2)]
  const compare=key=>[middle(key)(counts.slice(0,5)),middle(key)(counts.slice(-5))]
  const [before,after]=compare('jsEventListeners')
  assert.ok(after<=before+12,'Document listeners accumulated after close')
  const [oldDocs,newDocs]=compare('documents')
  assert.ok(newDocs<=oldDocs+1,'A document remained alive after close')
  const [oldNodes,newNodes]=compare('nodes')
  const [oldHeap,newHeap]=compare('heap')
  // Account for JIT and browser cache growth after the first few cycles. A retained
  // iframe adds hundreds of nodes, a document and dozens of handlers each time.
  assert.ok(newNodes<=oldNodes+120,'Detached nodes accumulated after close')
  assert.ok(newHeap<=oldHeap+2*1024*1024,'Heap continued growing across closed pages')
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-cycles.json'),JSON.stringify({pass:true,tests:30,opens:30,
    externalRequests:0,activeFramesAfterClose:0,openMs:times,heap:[oldHeap,newHeap],listeners:[before,after],
    documents:[oldDocs,newDocs],nodes:[oldNodes,newNodes],samples:counts}))
})
