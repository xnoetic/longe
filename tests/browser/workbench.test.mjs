// W05/W11. Both launchers use an isolated home. Only the OS browser opener is replaced.
// Exercise the real signed archive, parent decision surfaces, lifecycle and on-disk output.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { createHash } from 'node:crypto'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { meetingSeed } from '../../tools/lg/meeting.mjs'
import { liupeiAgentSeed, liupeiSeed } from '../../tools/lg/liupei.mjs'
import { solarTerm } from '../../web/season.js'
import { weekly } from '../../tools/lg/skills.mjs'

const output=join(root,'artifacts/verification')
const appName='Agent 工作台'
const chrome=[process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome','/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable','/usr/bin/chromium','/usr/bin/chromium-browser'].find(p=>p&&existsSync(p))
const app=page=>page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const row=(page,name=appName)=>page.locator('#list article').filter({has:page.getByRole('heading',{name,exact:true})})
const dialog=page=>page.locator('dialog.ownerSheet[open]')
// D-35, D-40. The pickers beside the composer, the configuration centre, and the Host's own drop-down.
const models=page=>page.locator('dialog.modelPicker[open]')
const access=page=>page.locator('dialog.accessPicker[open]')
const centre=page=>page.locator('#settingsPage:not([hidden]) .modelCentre.embedded, dialog.modelCentre[open]')
const sheet=page=>page.locator('dialog.uiDialog[open]').last()
async function clickBackdrop(page,box){
  const rect=await box.boundingBox()
  assert.ok(rect,'dialog bounding box missing')
  const x=rect.x>16?rect.x-10:rect.x+rect.width+10
  const y=rect.y>16?rect.y-10:rect.y+rect.height+10
  await page.mouse.click(x,y)
  await box.waitFor({state:'hidden'})
}
// Closed-M2 regression tests still exercise the Host's trusted editor/materials views without
// re-introducing legacy buttons onto the D-40 composer UI.
async function openHostView(desk,view){
  await desk.locator('#add:enabled').waitFor()
  await desk.locator('body').evaluate((_,v)=>{void window.present(v)},view)
}
async function pick(page,scope,label,text){
  await scope.getByRole('combobox',{name:new RegExp('^'+label+'：')}).click()
  await page.locator('.uiPopup:popover-open .uiOption').filter({hasText:text}).click()
}
/** A choice is ignored for a moment after the picker opens, so a double click cannot land on it. */
async function choose(page,text){
  await models(page).locator('.mpRow').filter({hasText:text}).waitFor()
  await page.waitForTimeout(300)
  await models(page).locator('.mpRow').filter({hasText:text}).click()
}
const button=(scope,name)=>scope.getByRole('button',{name,exact:true})
const fullTexts=owner=>owner.getByText('完整的原文和新文',{exact:true})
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
const pages=new WeakMap()
async function openEmbeddedLesson(page){
  if(!await page.locator('#settingsPage').isVisible()){
    await page.locator('#openSettings').click()
    await page.locator('#settingsPage').waitFor()
  }
  const mobileNav=page.locator('#settingsPage .spMobileNavBtn')
  if(await mobileNav.isVisible() && await page.locator('#settingsTab-help').isHidden()){
    await mobileNav.click()
  }
  await page.locator('#settingsTab-help').click()
  await page.locator('#helpReader.embeddedHelp').waitFor()
  if(await page.locator('#coverDetails').isVisible()){
    await page.locator('#coverDetails').click()
  }
  await page.locator('#helpChapters').getByRole('button',{name:'会议室练习'}).click()
  await page.locator('#guideLesson').waitFor()
}
async function startPracticeFromSettings(page,continueLast=false){
  await openEmbeddedLesson(page)
  const target=continueLast
    ? page.locator('#helpPracticeSessions .helpPracticeRow').first()
    : page.locator('#startWorkbenchPractice')
  await target.waitFor()
  await target.click()
  await page.locator('#settingsPage').waitFor({state:'hidden'})
}
async function setTheme(page,toDark){
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator(toDark?'#themeDark':'#themeLight').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
}
async function openRightTab(page,kind){
  const panel=page.locator('#projectPanel')
  if(!await panel.isVisible()){
    await page.locator('#openProjectPanel').click()
    await panel.waitFor()
  }
  const existing=panel.locator(`#panelTabs .rpTab[data-kind="${kind}"] [role=tab]`)
  if(await existing.count()){
    await existing.first().click()
    return panel
  }
  const emptyRow=panel.locator(`.rpEmptyRow[data-empty-kind="${kind}"]`)
  if(await emptyRow.isVisible()){
    await emptyRow.click()
    return panel
  }
  await panel.locator('#addPanelTab').click()
  await page.locator(`.rpAddMenu [data-add-kind="${kind}"]`).click()
  return panel
}
async function openApp(page){
  if(await page.locator('#library').isVisible())await button(row(page),'打开').click()
  const desk=app(page)
  pages.set(desk,page)
  await desk.locator('#input').waitFor()
  assert.equal(await page.locator('#modal').isVisible(),false)
  // A fresh sandboxed frame can paint before headless Chrome routes the pointer into it.
  // A click in that gap lands on the Host's iframe element and is lost.
  // Measure in the page: boundingBox() across the frame retains nodes on every call (S-17 counts them).
  const [x,y]=await page.evaluate(()=>{
    const box=document.querySelector('#surface .appPane[data-slot="main"]:not([hidden]) iframe').getBoundingClientRect()
    return [box.x+box.width/2,box.y+box.height/2]
  })
  for(let i=0;;i++){
    await page.mouse.move(x+i%2,y)
    if(await desk.locator('html').evaluate(el=>el.matches(':hover')))break
    assert.ok(i<100,'The application frame never received the pointer')
    await page.waitForTimeout(50)
  }
  await page.mouse.move(0,0)
  return desk
}
async function practice(desk,continueLast=false,exercise=false){
  const hostPage=pages.get(desk)
  if(continueLast||exercise){
    assert.ok(hostPage,'Expected host page for embedded Settings tutorial launcher')
    await startPracticeFromSettings(hostPage,continueLast)
  }else{
    await desk.locator('body').evaluate(()=>{void window.choose(null,{tutorial:true})})
  }
  await desk.locator('#backToWork').waitFor()
  await desk.locator('#model:enabled').waitFor()
}
// D-33. A loopback model, so an ordinary conversation can really send and finish.
// A message with 「慢」 keeps the reply open until release().
async function loopbackModel(t){
  const held=new Set(),bodies=[],lines=[]
  // S-40, S-41. One read, one change and one command, each in its own step. A test can set other steps.
  const tools={steps:[['read_file',{path:'notice.md'}],['edit_file',{path:'notice.md',old:'九点',new:'十点'}],
    ['run_command',{command:'grep -c 十点 notice.md'}]]}
  const server=createServer((req,res)=>{
    if(req.url==='/v1/models'){
      res.writeHead(200,{'content-type':'application/json'})
      res.end('{"data":[]}')
      return
    }
    let body=''
    req.setEncoding('utf8')
    req.on('data',d=>{body+=d})
    req.on('end',()=>{
      bodies.push(JSON.parse(body||'{}'))
      const part=value=>res.write('data: '+JSON.stringify(value)+'\n\n')
      const last=JSON.parse(body||'{}').messages?.at(-1)?.content||''
      res.writeHead(200,{'content-type':'text/event-stream'})
      // S-48. One shell line. Keep the whole request, to show that nothing else was in it.
      if(String(last).startsWith('Complete this shell command')){
        lines.push(body)
        part({choices:[{index:0,delta:{content:' --from-model'},finish_reason:'stop'}],usage:{prompt_tokens:9,completion_tokens:3}})
        return res.end('data: [DONE]\n\n')
      }
      const payload=JSON.parse(body||'{}')
      const messages=payload.messages||[],asked=messages.findLastIndex(m=>m.role==='user')
      const offered=new Set((payload.tools||[]).map(x=>x.function?.name))
      // D-45. A step runs only while its tool is offered.
      const work=tools.steps[(messages.length-asked-1)/2]
      if(String(messages[asked]?.content).includes('动手')&&work&&offered.has(work[0])){
        if(work[2])part({choices:[{index:0,delta:{content:work[2]}}]})
        part({choices:[{index:0,delta:{tool_calls:[{index:0,id:'call_'+messages.length,type:'function',
          function:{name:work[0],arguments:JSON.stringify(work[1])}}]}}]})
        part({choices:[{index:0,delta:{},finish_reason:'tool_calls'}],usage:{prompt_tokens:20,completion_tokens:4}})
        return res.end('data: [DONE]\n\n')
      }
      if(String(messages[asked]?.content).includes('分步')&&messages.length-asked<5){
        // Two steps with tools: a to-do list, then a question. The answer ends the task.
        const [name,args]=messages.length-asked===1?['update_todos',{items:[{text:'核对收件人',status:'in_progress'},
          {text:'写成通知',status:'pending'}]}]:['ask_user',{questions:[{question:'这份通知发给谁？',shortLabel:'收件人',options:[
            {label:'全体成员',detail:'每个人都会收到',counterexample:'可能打扰不相关的外围成员',recommended:true,recommendReason:'范围最全，不会漏人'},
            {label:'各组负责人',detail:'先由各组长转发确认',counterexample:'依赖二次转发，可能出现时间差'}]},
            {question:'还有什么必须写上？',shortLabel:'补充项'}]}]
        part({choices:[{index:0,delta:{tool_calls:[{index:0,id:'call_'+messages.length,type:'function',
          function:{name,arguments:JSON.stringify(args)}}]}}]})
        part({choices:[{index:0,delta:{},finish_reason:'tool_calls'}],usage:{prompt_tokens:20,completion_tokens:4}})
        return res.end('data: [DONE]\n\n')
      }
      const replyText=typeof tools.reply==='function'?tools.reply(messages,offered):tools.reply||'已记下。'
      part({choices:[{index:0,delta:{content:replyText}}]})
      const finish=()=>{
        held.delete(finish)
        part({choices:[{index:0,delta:{},finish_reason:'stop'}],usage:{prompt_tokens:20,completion_tokens:4}})
        res.end('data: [DONE]\n\n')
      }
      if(String(last).includes('慢'))held.add(finish)
      else finish()
    })
  })
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve))
  t.after(()=>new Promise(resolve=>{server.closeAllConnections();server.close(resolve)}))
  const baseURL=`http://127.0.0.1:${server.address().port}/v1`
  return {tools,release:()=>{for(const finish of [...held])finish()},waiting:()=>held.size,bodies,lines,async connect(page,more=[]){
    const desk=app(page),view=centre(page)
    await desk.locator('#model').click()
    await button(models(page),'添加模型提供方').or(button(models(page),'管理模型提供方')).click()
    await button(view,'添加提供方').first().click()
    await button(sheet(page),'没找到？添加自定义').click()
    await sheet(page).getByLabel('显示名称').fill('回环')
    await sheet(page).getByLabel('服务地址').fill(baseURL)
    await button(sheet(page),'添加').click()
    await view.getByRole('heading',{name:'回环'}).waitFor()
    await button(view,'编辑连接').click()
    await button(sheet(page),'高级设置（JSON）').click()
    await sheet(page).getByLabel('高级设置').fill(JSON.stringify({kind:'openai-compatible',api:'openai-completions',
      baseURL,displayName:'回环',models:[{id:'echo',name:'回环模型',contextWindow:131072,maxTokens:8192},...more]}))
    await button(sheet(page),'保存').click()
    await view.getByRole('switch',{name:'在选择器里显示 回环模型'}).waitFor()
    if(await page.locator('#settingsBack').isVisible())await page.locator('#settingsBack').click()
    else await button(view,'关闭模型提供方').click()
    await view.waitFor({state:'hidden'})
    await desk.locator('#model:enabled').waitFor()
  }}
}
/** Holds every matching call until release(), so a click can be placed while the page is still busy. */
async function hold(page,path,matches){
  let open,arrived
  const gate=new Promise(resolve=>{open=resolve}),held=new Promise(resolve=>{arrived=resolve})
  await page.route(url=>url.pathname==='/api/'+path,async route=>{
    if(matches(route.request().postDataJSON())){arrived();await gate}
    await route.fallback()
  })
  return {held,release:open}
}
async function expectSoon(check){
  for(let i=0;i<50&&!check();i++)await new Promise(r=>setTimeout(r,100))
  assert.ok(check())
}
async function say(page,text,wait=true){
  const desk=app(page)
  await desk.locator('#input').fill(text)
  if((await desk.locator('#label').innerText()).trim()!=='回环模型'||
    (await desk.locator('#effort').innerText()).includes('待确认')){
    await desk.locator('#model').click()
    await choose(page,'回环模型')
    await models(page).waitFor({state:'hidden'})
    await desk.locator('#label').filter({hasText:'回环模型'}).waitFor()
  }
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=accepted]').filter({hasText:text}).waitFor()
  if(wait)await desk.locator('#record [data-kind=answer]').last().waitFor()
}
async function management(page){
  await page.locator('#openApps').click()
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
  const values=await (owner===true?dialog(page):owner||app(page).locator('body')).evaluate(async root=>{
    // D-28. Restoring the project rail resizes the app after the Host's frames.
    // Measure after the timeline's own ResizeObserver, without filtering out bars.
    const track=root.querySelector('#timelineScroll')
    if(track?.clientWidth)await new Promise(done=>{
      const observer=new ResizeObserver(()=>{
        observer.disconnect()
        requestAnimationFrame(done)
      })
      observer.observe(track)
    })
    const box=root.getBoundingClientRect()
    const overflow=[...root.querySelectorAll('button,input,textarea,select,h1,pre')]
      // S-54. Draft attachments scroll sideways in their own strip, which is measured by its test.
      .filter(el=>!el.closest('#fileRail')&&el.getClientRects().length&&el.getBoundingClientRect().right>box.right+2)
      .map(el=>el.id||el.getAttribute('aria-label')?.slice(0,30)||el.className||el.tagName)
    return {tooWide:root.scrollWidth>box.width+2,overflow}
  })
  assert.deepEqual(values,{tooWide:false,overflow:[]})
}
async function select(page,task,write){
  const desk=app(page),owner=dialog(page)
  await openHostView(desk,'materials')
  await owner.getByLabel('项目文件夹',{exact:true}).fill(task.project)
  await owner.getByLabel('材料路径（每行一个）').fill(task.sources.join('\n'))
  if(write)await owner.getByLabel('允许提议修改的文档').fill(task.target)
  await button(owner,'预览材料').click()
  await owner.getByText('核对可用内容').waitFor()
  assert.doesNotMatch(await owner.innerText(),/NOT_SELECTED_|已过期/)
  if(write)await owner.getByLabel(/提议(新建|替换)/).check()
  await button(owner,'确认授权').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#model:enabled').waitFor()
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
async function entry(t,extra={},flags=[]){
  assert.ok(chrome,'A local Chrome installation is required')
  mkdirSync(output,{recursive:true})
  const temp=mkdtempSync(join(tmpdir(),'longe-workbench-'))
  const ticket=join(temp,'ticket'), opener=join(temp,process.platform==='darwin'?'open':'xdg-open')
  writeFileSync(opener,'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener,0o700)
  const env={...process.env,LONGE_DEV_HOME:join(temp,'home'),LONGE_DEV_PREBUILT:'1',
    LONGE_TEST_FILE:ticket,PATH:temp+':'+process.env.PATH,...extra}
  function run(...args){
    const proc=spawnSync(args[0],args.slice(1),{cwd:root,env,encoding:'utf8',timeout:55000})
    assert.equal(proc.status,0,'Local launcher failed')
    return JSON.parse(proc.stdout).result
  }
  const browser=await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking',...flags]})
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
    const url=readFileSync(ticket,'utf8')
    unlinkSync(ticket)
    const page=await context.newPage()
    if(process.platform==='darwin'){
      const session=await page.context().newCDPSession(page)
      try{
        const {windowId}=await session.send('Browser.getWindowForTarget')
        await session.send('Browser.setWindowBounds',{windowId,bounds:{width:1024,height:768+140}})
      }finally{await session.detach()}
    }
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
  return {launch,run,down,errors,outside,temp,context}
}


// M3 S-20/S-21, D-40. New-session skills recommendations + / grouped palette + one-shot chip.
test('S-20 S-21 / a skill belongs to one submission even if its reply is lost',
  {timeout:90000},async t=>{
  const {launch,down,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const rows=desk.locator('#skillSuggestions .skillRow'),chip=desk.locator('#skillChip')
  const input=desk.locator('#input')
  await rows.first().waitFor()
  assert.equal(await rows.count(),3)
  // D-48. Each skill says what to type, and leaving it restores the ordinary hint.
  const ordinary=await input.getAttribute('placeholder')
  for(const [label,hint] of [['定需求','说一句想要什么'],['挑漏洞','贴上方案'],['做验收','说要验收哪件事']]){
    await rows.filter({hasText:label}).click()
    await chip.filter({hasText:label}).waitFor()
    assert.ok((await input.getAttribute('placeholder')).startsWith(hint))
  }
  await button(desk,'改回普通对话').click()
  await chip.waitFor({state:'hidden'})
  assert.equal(await input.getAttribute('placeholder'),ordinary)
  await rows.filter({hasText:'定需求'}).click()
  await chip.filter({hasText:'定需求'}).waitFor()
  assert.equal(await rows.filter({hasText:'定需求'}).getAttribute('aria-pressed'),'true')
  assert.equal(await page.locator('#projects .session').count(),0)
  await shot(page,'skill-blank')
  await practice(desk,false,true)
  await chip.waitFor({state:'hidden'})
  assert.equal(await desk.locator('#skillSuggestions').isVisible(),false)
  await checkGeometry(page,390,760)
  const draft='上一场十点结束，按最小间隔给我验收样例。'
  await input.fill('/挑漏洞')
  await desk.locator('#suggestions .suggestHead').filter({hasText:'技能'}).waitFor()
  await desk.locator('#suggestions [role=option]').filter({hasText:'挑漏洞'}).waitFor()
  await input.press('Enter')
  await chip.filter({hasText:'挑漏洞'}).waitFor()
  await button(desk,'改回普通对话').click()
  await chip.waitFor({state:'hidden'})
  await input.fill('/做验收')
  await desk.locator('#suggestions [role=option]').filter({hasText:'做验收'}).waitFor()
  await input.press('Enter')
  await chip.filter({hasText:'做验收'}).waitFor()
  await input.fill(draft)
  assert.equal(await input.inputValue(),draft)
  await checkGeometry(page,390,760)
  await shot(page,'skill-narrow')
  const submissions=[]
  // R-13. An optimistic bubble is also data-kind=accepted. Only a journalled bubble
  // with a task id proves that the host has actually accepted this submission.
  const committed=desk.locator('#record [data-kind=accepted][data-task]:not([data-delivery-state])')
  await page.route('**/api/service',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='submit'){
      submissions.push(input.skill?.id??null)
      if(submissions.length===1){
        const response=await route.fetch()
        assert.equal(response.status(),200)
        return route.abort('failed')
      }
    }
    await route.fallback()
  })
  await desk.locator('#send').click()
  await button(desk,'核对原请求').click()
  await desk.locator('#record .skillNote').filter({hasText:'做验收 0.2.0'}).waitFor()
  await desk.locator('[data-kind=answer]').filter({hasText:'没有调用模型'}).waitFor()
  assert.match(await desk.locator('#record .skillNote').innerText(),/未使用教程/)
  await shot(page,'skill-recovered')
  const showing=await chip.isVisible()
  // R-13. An answer can be painted before the prior send has finished. Wait for both the
  // terminal status and the unlocked composer before pressing Enter on each successive turn.
  const sendNext=async text=>{
    await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
    await desk.locator('#model:enabled').waitFor()
    await input.fill(text)
    await desk.locator('#send:enabled').waitFor()
    await input.press('Enter')
  }
  await sendNext('只排两版会议卡，看看哪版更容易读。')
  await committed.nth(1).waitFor()
  assert.deepEqual(submissions,['longe-verify-result',null])
  assert.equal(showing,false)
  assert.equal(await desk.locator('#record .skillNote').count(),1)
  await desk.locator('[data-kind=answer]').nth(1).waitFor()
  await sendNext('为什么关窗后还在跑？')
  await committed.nth(2).waitFor()
  await desk.locator('[data-kind=answer]').nth(2).waitFor()
  await desk.locator('#model:enabled').waitFor()
  assert.equal(await desk.locator('#record .skillNote').count(),1)
  await input.fill('/挑漏洞')
  await desk.locator('#suggestions [role=option]').filter({hasText:'挑漏洞'}).waitFor()
  await input.press('Enter')
  await chip.filter({hasText:'挑漏洞'}).waitFor()
  await input.fill('请挑出这条规则的漏洞。')
  await desk.locator('#send:enabled').waitFor()
  const lastSend=await hold(page,'service',call=>call.operation==='submit'&&call.input.skill?.id==='longe-find-holes')
  try {
    await input.press('Enter')
    await desk.locator('#record [data-delivery-state=pending]').filter({hasText:'请挑出这条规则的漏洞。'}).waitFor()
    assert.equal(await committed.count(),3)
    assert.equal(await chip.isVisible(),true)
  } finally {lastSend.release()}
  await committed.nth(3).waitFor()
  await chip.waitFor({state:'hidden'})
  assert.equal(await chip.isVisible(),false)
  assert.deepEqual(submissions,['longe-verify-result',null,null,'longe-find-holes'])
  await desk.locator('[data-kind=answer]').nth(3).waitFor()
  const notes=await desk.locator('#record .skillNote').allTextContents()
  assert.equal(notes.length,2)
  await page.close()
  down()
  const reopened=await openApp(await launch())
  await practice(reopened,true)
  await reopened.locator('[data-kind=answer]').nth(3).waitFor()
  assert.deepEqual(await reopened.locator('#record .skillNote').allTextContents(),notes)
  assert.equal(await reopened.locator('#record [data-kind=accepted]').count(),4)
  assert.equal(await reopened.locator('#skillChip').isVisible(),false)
  assert.deepEqual([...errors,...outside],[])
})

// R-13. Selecting a skill inside an offline exercise cannot start a plan.
test('S-21 / an offline skill stays read-only even with an authorized document target',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(0),sample=seed.scenarios[0]
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const target=join(sample.project,sample.target)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,true)
  await desk.locator('#input').fill('/挑漏洞')
  await desk.locator('#suggestions [role=option]').filter({hasText:'挑漏洞'}).waitFor()
  await desk.locator('#input').press('Enter')
  await desk.locator('#skillChip').filter({hasText:'挑漏洞'}).waitFor()
  await desk.locator('#input').fill('请挑出最短间隔这条规则的漏洞。')
  await desk.locator('#send').click()
  await desk.locator('#record [data-kind=answer]').waitFor()
  assert.equal(existsSync(target),false)
  await desk.locator('.usageLink').first().click()
  const requests=desk.locator('#organizer .usageDetail')
  await requests.first().waitFor()
  const stages=await requests.allInnerTexts()
  await shot(page,'skill-readonly')
  assert.equal(stages.length,2)
  for(const stage of stages)assert.match(stage,/只读回答/)
  await clickBackdrop(page,desk.locator('#organizer'))
  await desk.locator('#input').fill(seed.question)
  await desk.locator('#send').click()
  await button(desk,'查看计划').waitFor()
  assert.equal(existsSync(target),false)
  assert.deepEqual([...errors,...outside],[])
})

// F-9, R-18 to R-20, D-38, D-40. Agent selector switches to 六辔 Agent (LiuPei Agent): free dialogue
// without a table, deterministic kernel on an attached dependency table, and backdrop-closing termCard.
test('S-33 S-34 / 六辔 keeps the useful path offline and lights terms only where a rule acted',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=liupeiSeed()
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch(),desk=await openApp(page)
  await practice(desk)
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()
  // D-40. Without a dependency table, 六辔 Agent still converses and guides table preparation.
  await desk.locator('#input').fill('先聊聊怎么把关系整理成依赖表')
  assert.equal(await desk.locator('#send').isDisabled(),false)
  await desk.locator('#send').click()
  await desk.locator('#record [data-kind=answer]').first().filter({hasText:/liupei-graph/}).waitFor()
  async function askWithTable(name){
    const chooser=page.waitForEvent('filechooser')
    await desk.locator('#add').click()
    await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
    await (await chooser).setFiles(join(seed.folder,name+'.md'))
    await desk.locator('#fileRail .file:not(.adding)').filter({hasText:name+'.md'}).waitFor()
    const before=await desk.locator('#record [data-kind=finding]').count()
    const beforeAnswers=await desk.locator('#record [data-kind=answer]').count()
    await desk.locator('#input').fill(seed.question)
    await desk.locator('#send').click()
    await desk.locator('#record [data-kind=finding]').nth(before).waitFor()
    await desk.locator('#record [data-kind=answer]').nth(beforeAnswers).waitFor()
    return desk.locator('#record [data-kind=finding]').nth(before)
  }
  const card=await askWithTable('keep-path')
  assert.equal(await card.getAttribute('data-route'),'entered')
  assert.match(await card.innerText(),/保留通路案/)
  assert.match(await card.innerText(),/未起卦、未装爻/)
  assert.deepEqual(await card.locator('.term').evaluateAll(list=>list.map(b=>b.dataset.term)),
    ['取用','用神','忌神','元神','成破救','回头克','循名验实'])
  assert.match(await desk.locator('#record .methodNote').filter({hasText:/事版 1/}).last().innerText(),/核心编排底座 事版 1/)
  await page.waitForTimeout(2600)
  for(const [width,height] of [[1024,768],[702,587]]){
    await checkGeometry(page,width,height)
    const bad=await card.evaluate(block=>{
      const box=block.getBoundingClientRect(),issues=[]
      const rows=[...block.querySelectorAll('.steps li')]
      for(const row of rows){
        const text=row.querySelector('p').getBoundingClientRect()
        const terms=[...row.querySelectorAll('.term')].map(t=>t.getBoundingClientRect())
        for(const r of terms){
          if(r.left<box.left-1||r.right>box.right+1)issues.push('term outside card')
          if(r.right>text.left+1&&r.left<text.right-1&&r.bottom>text.top+1&&r.top<text.bottom-1)issues.push('term over text')
        }
        terms.forEach((a,i)=>terms.slice(i+1).forEach(b=>{
          if(a.right>b.left+1&&b.right>a.left+1&&a.bottom>b.top+1&&b.bottom>a.top+1)issues.push('terms overlap')
        }))
      }
      for(const el of block.querySelectorAll('p,li,b,h3'))
        if(el.scrollWidth>el.clientWidth+1&&getComputedStyle(el).overflow!=='visible')issues.push('clipped '+el.tagName)
      return issues
    })
    assert.deepEqual(bad,[],width+'x'+height)
    await card.scrollIntoViewIfNeeded()
    await shot(page,'liupei-'+width)
  }
  await card.locator('.term[data-term=回头克]').click()
  assert.match(await desk.locator('#termCard').innerText(),/改完之后反过来损坏/)
  await clickBackdrop(page,desk.locator('#termCard'))
  // Trajectory shows run_liupei_harness (not read_material) with its wire schema.
  await desk.locator('#traceTab').click()
  const toolRow=desk.locator('#evidence tr.toolRow').first()
  await toolRow.waitFor()
  assert.match(await toolRow.innerText(),/run_liupei_harness/)
  await toolRow.click()
  await desk.locator('#detailTabs button').filter({hasText:'Schema'}).click()
  assert.match(await desk.locator('#detailBody').innerText(),/run_liupei_harness/)
  await desk.locator('#chatTab').click()
  // S-34. Decided by the plain criterion: no term lights.
  const plain=await askWithTable('ordinary')
  assert.equal(await plain.getAttribute('data-route'),'ordinary')
  assert.equal(await plain.locator('.term').count(),0)
  assert.equal(readdirSync(join(seed.folder,'docs')).length,0)
  // Switch back to Longe Agent mid-conversation via the toolbar slot.
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'Longe Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'Longe Agent'}).waitFor()
  assert.deepEqual([...errors,...outside],[])
})

// F-10, D-38, D-40, R-28 to R-32. Independent selectable 六辔 Agent via Cindy #agent menu:
// eight-step contract, five-class legislation closed set, contrast tie-break & toggle ablation,
// rollback gate, Name/Deed/Result verification, and research-only refusal in the signed workbench.
test('S-58 S-59 S-60 S-61 S-62 / 六辔 Agent 独立执行者、共同八步、立法闭集、对照平局与退路阻断',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=liupeiAgentSeed()
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch(),desk=await openApp(page)
  await practice(desk)

  // Default executor stays Longe Agent until explicitly switched.
  assert.equal(await desk.locator('#agentLabel').innerText(),'Longe Agent')
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()
  assert.match(await desk.locator('#liupeiControls summary').innerText(),/默认只读/)
  // LB75-002: rule switches stay collapsed by default.
  assert.equal(await desk.locator('#liupeiControls').evaluate(d=>d.open),false)

  async function runHarness(name,question=seed.question){
    const chooser=page.waitForEvent('filechooser')
    await desk.locator('#add').click()
    await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
    await (await chooser).setFiles(join(seed.folder,name+'.md'))
    await desk.locator('#fileRail .file:not(.adding)').filter({hasText:name+'.md'}).waitFor()
    const beforeFinding=await desk.locator('#record [data-kind=finding]').count()
    const beforeAnswer=await desk.locator('#record [data-kind=answer]').count()
    await desk.locator('#input').fill(question)
    await desk.locator('#send').click()
    await desk.locator('#record [data-kind=finding]').nth(beforeFinding).waitFor()
    await desk.locator('#record [data-kind=answer]').nth(beforeAnswer).waitFor()
    return desk.locator('#record [data-kind=finding]').nth(beforeFinding)
  }

  // S-58 & S-61: Read-only eight-step contract, legislation TongGuan, hypothesis isolation,
  // verified Name/Deed/Result, and solar-term terms.
  const card=await runHarness('legislation-tongguan')
  assert.equal(await card.getAttribute('data-route'),'entered')
  assert.equal(await card.getAttribute('data-verdict'),'passed')
  assert.match(await card.innerText(),/立法选类 · 通关/)
  assert.match(await card.innerText(),/退路核验：已验/)
  assert.match(await card.innerText(),/循名验实：通过/)
  await card.locator('.harnessAudit summary').click()
  assert.equal(await card.locator('.eightList li').count(),8)
  assert.match(await card.locator('.harnessAudit').innerText(),/假设区（不作已证事实）/)
  // Executor stays 六辔 Agent across turns (independent executor).
  assert.equal(await desk.locator('#agentLabel').innerText(),'六辔 Agent')
  await page.waitForTimeout(2600)
  for(const [width,height] of [[1024,768],[702,587]]){
    await checkGeometry(page,width,height)
    await card.scrollIntoViewIfNeeded()
    await shot(page,'liupei-agent-'+width)
  }
  await card.locator('.term[data-term=循名验实]').click()
  assert.match(await desk.locator('#termCard').innerText(),/先锁承诺范围/)
  await clickBackdrop(page,desk.locator('#termCard'))

  // Trajectory projects run_liupei_harness with its wire schema.
  await desk.locator('#traceTab').click()
  const toolRow=desk.locator('#evidence tr.toolRow').first()
  await toolRow.waitFor()
  assert.match(await toolRow.innerText(),/run_liupei_harness/)
  await toolRow.click()
  await desk.locator('#detailTabs button').filter({hasText:'Schema'}).click()
  assert.match(await desk.locator('#detailBody').innerText(),/run_liupei_harness/)
  await desk.locator('#chatTab').click()

  // S-59 & S-62: Contrast tie-break picks X when DualTieBreak is ON, falls back to Y when toggled OFF.
  const tieOn=await runHarness('contrast-tie','请比较这组对照格，选出先查项。')
  assert.match(await tieOn.innerText(),/首查对照 · 单查快照选择 X/)
  await desk.locator('#liupeiControls summary').click()
  await desk.locator('#liupeiControls input[data-toggle=dualTieBreak]').uncheck()
  const tieOff=await runHarness('contrast-tie','关闭双路平局排序后再查一次。')
  assert.match(await tieOff.innerText(),/首查对照 · 单查旧页过滤 Y/)
  await desk.locator('#liupeiControls input[data-toggle=dualTieBreak]').check()
  await desk.locator('#liupeiControls summary').click()

  // S-60: Unverified rollback reports 撤回未验 and keeps target untouched (zero writes).
  const targetFile=join(seed.folder,seed.target)
  const initialTarget=readFileSync(targetFile,'utf8')
  const blocked=await runHarness('rollback-unverified','核验退路未就绪时的表现。')
  assert.match(await blocked.innerText(),/退路核验：撤回未验/)
  assert.equal(readFileSync(targetFile,'utf8'),initialTarget)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)

  // S-62: Research-only traditional art is explicitly refused with zero lit terms.
  const refused=await runHarness('research-only','运行太乙。')
  assert.equal(await refused.getAttribute('data-route'),'research_only')
  assert.equal(await refused.locator('.term').count(),0)
  assert.deepEqual([...errors,...outside],[])
})

// F-11, D-46, D-47, D-79. 六辔 Agent takes a plain-language task: the seven topics are refused without a
// model call, the card is confirmed on the trusted page, probes stay read-only, and the delivery card's
// basis and badge come from the program.
test('S-66 S-72 S-76 / 六辔 Agent 白话办事：不入术、约定卡确认与交付卡',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  // The demo data of `./lg data seed liupei-agent`: bind the folder as the project, ask in plain words.
  const seed=liupeiAgentSeed()
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const rules=join(seed.folder,seed.plain.rules),text=readFileSync(rules,'utf8')
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  await addFolder(page,seed.folder)
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()
  // The switch is saved to the session after the label changes; a snapshot in between may redraw both.
  await desk.locator('#input[placeholder*="约定卡"]').waitFor()

  // S-66, R-34 §1. A seven-topic question is refused before any model call.
  const asked=model.bodies.length
  await say(page,'这只股票要不要加仓？')
  assert.match(await desk.locator('#record [data-kind=answer]').last().innerText(),/投资方面的事/)
  assert.equal(model.bodies.length,asked)

  // S-72. The card goes to the trusted page; it can be accepted or returned with advice, never just refused.
  model.tools.steps=[['stage_liupei_snapshot',{factors:[{id:'gap',name:'最小间隔'}],
    relations:[{id:'r1',from:'gap',to:'goal',effect:'hinders',claim:'最小间隔挡着十点零九分开下一场'}],
    covenant:{goal:'说清十点零九分能不能开下一场',target:'docs/rooms.md',scope:['只读 docs'],
      acceptance:['给出能或不能'],protect:['不改规则文件'],budget:4,readings:['r1']}}]]
  await say(page,'动手：'+seed.plain.task,false)
  await desk.locator('#confirm').filter({hasText:'核对约定卡'}).waitFor()
  await page.locator('#projects .sessionRow').getByText('约定卡待确认').waitFor()
  await desk.locator('#confirm').click()
  await owner.getByText('说清十点零九分能不能开下一场',{exact:true}).waitFor()
  // The key reading names both ends, as the kernel will use it.
  await owner.getByText('「最小间隔」妨碍「说清十点零九分能不能开下一场」：最小间隔挡着十点零九分开下一场').waitFor()
  await owner.getByText(/不批准任何写入/).waitFor()
  assert.equal(await button(owner,'拒绝计划').count(),0)
  await shot(page,'liupei-covenant')
  await button(owner,'接受').click()
  await owner.waitFor({state:'hidden'})

  // S-76, R-43. The model wrote only the result; the basis, what is uncertain and the badge are the program's.
  const card=desk.locator('#record [data-kind=answer]').last()
  await card.filter({hasText:'仍待核实'}).waitFor()
  const delivered=await card.innerText()
  for(const part of ['结果','依据','还不确定','下一步','人定'])assert.ok(delivered.includes(part),part)
  assert.match(await card.locator('.methodNote').innerText(),/六辔 Agent/)
  await shot(page,'liupei-delivery')
  // R-34 §2. Read probes only, whatever the access mode; nothing was written.
  const offered=new Set(model.bodies.flatMap(b=>(b.tools||[]).map(x=>x.function?.name)))
  assert.ok(offered.has('stage_liupei_snapshot'))
  for(const name of ['run_command','write_file','edit_file','propose_document'])assert.ok(!offered.has(name),name)
  assert.equal(readFileSync(rules,'utf8'),text)
  assert.deepEqual([...errors,...outside],[])
})

// D-27. Launch from the actual Longe command, type without a model, and check that
// the same UI never makes a hidden practice selection for an ordinary job.
test('D-27 / preinstalled home, projects, drafts and opt-in training survive a port change',
  {timeout:140000},async t=>{
  const {launch,down,run,temp,outside,errors}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  const state=()=>run('./lg','api','state').applications.filter(item=>item.name===appName)
  assert.equal(state().length,1)
  assert.equal(state()[0].installation.receiptCount,1)
  assert.equal(state()[0].installation.state,'active')
  assert.equal(await page.locator('#rail .appLink').count(),0)
  assert.equal(await page.locator('#projects .session').count(),0)
  assert.equal(await page.locator('#newSession').isEnabled(),true)
  assert.doesNotMatch(await page.locator('#projects').innerText(),/正在读取/)
  assert.doesNotMatch(await desk.locator('body').innerText(),/会议室|离线练习|练习项目/)
  assert.equal(await desk.locator('#label').innerText(),'选择模型')
  assert.equal(await desk.locator('#mode').innerText(),'默认权限')
  // D-67. Tutorial button never appears in the main/workbench top-right header.
  assert.equal(await desk.locator('#tutorial').count(),0)
  assert.equal(await page.locator('#workbar #openHelp, #workbar #tutorial').count(),0)
  const input=desk.locator('#input'),owner=dialog(page)
  const submits=[]
  page.on('request',r=>{
    if(new URL(r.url()).pathname==='/api/service' && r.postDataJSON().operation==='submit')submits.push(true)
  })
  await checkGeometry(page,1440,900)
  await shot(page,'home-1440')
  // The top entry goes straight to 应用管理. Applications open from the band, which steps aside there.
  await page.locator('#openApps').press('Enter')
  await page.locator('#library').waitFor()
  assert.equal(await page.locator('#deskband').isVisible(),false)
  // S-46. The second application is installed without a prompt even if management opens immediately.
  await page.locator('#list article').getByRole('heading',{name:'技能库',exact:true}).waitFor({timeout:30000})
  await shot(page,'apps-menu')
  await openApp(page)
  assert.equal(await page.locator('#deskband').isVisible(),true)
  const first='整理发布清单，先核对变更范围'
  await input.fill(first)
  await input.press('Enter')
  await models(page).getByText('还没有可用模型',{exact:true}).waitFor()
  assert.doesNotMatch(await models(page).innerText(),/会议室|练习/)
  await clickBackdrop(page,models(page))
  assert.equal(await input.inputValue(),first)
  assert.deepEqual(submits,[])
  async function bind(name){
    const root=join(temp,name,'相同目录')
    mkdirSync(root,{recursive:true})
    writeFileSync(join(root,'rules.md'),'只读的合成项目说明。')
    await desk.locator('#chooseProject').click()
    await desk.locator('#menu [role=menuitem]').filter({hasText:'添加项目…'}).click()
    await owner.getByLabel('项目文件夹',{exact:true}).waitFor()
    assert.doesNotMatch(await owner.innerText(),/会议室|练习/)
    await owner.getByLabel('项目文件夹',{exact:true}).fill(root)
    await button(owner,'添加项目').click()
    await owner.waitFor({state:'hidden'})
    await desk.locator('#projectLabel').filter({hasText:'相同目录'}).waitFor()
  }
  await bind('A')
  await page.locator('#projects .projectName').getByText('相同目录').waitFor()
  await input.fill(first)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  // D-33. Nothing was sent, so there is no history row. The one open now is a placeholder,
  // and starting again in the same project returns to it with its draft.
  const rows=page.locator('#projects .session'),blank=page.locator('#projects .blankSession')
  const addHere=page.locator('#projects .projectHead.currentProject .projectAdd')
  await addHere.waitFor({state:'attached'})
  const addA=await addHere.getAttribute('data-ref')
  await blank.filter({hasText:'草稿'}).waitFor()
  await addHere.press('Enter')
  assert.equal(await input.inputValue(),first)
  assert.deepEqual([await rows.count(),await blank.count()],[0,1])
  await page.locator('#newSession').click()
  await page.locator('#projects .chatHead.currentProject').waitFor()
  assert.equal(await input.inputValue(),first)
  assert.deepEqual([await rows.count(),await blank.count()],[0,1])
  assert.equal(await page.locator('#projects .projectHead').count(),1)
  await bind('B')
  await page.waitForFunction(()=>document.querySelectorAll('#projects .projectHead').length===2)
  await input.fill('另一份独立清单')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  const addB=await addHere.getAttribute('data-ref')
  assert.notEqual(addA,addB)
  assert.equal(await input.inputValue(),'另一份独立清单')
  const startIn=ref=>page.locator(`#projects [data-ref="${ref}"]`).press('Enter')
  await startIn(addA)
  await page.locator(`#projects .projectHead.currentProject [data-ref="${addA}"]`).waitFor({state:'attached'})
  await desk.locator('#toast').filter({hasText:'已找回'}).waitFor()
  assert.equal(await input.inputValue(),first)
  await startIn(addB)
  await page.locator(`#projects .projectHead.currentProject [data-ref="${addB}"]`).waitFor({state:'attached'})
  assert.equal(await input.inputValue(),'另一份独立清单')
  assert.deepEqual([await rows.count(),await blank.count()],[0,1])
  const names=await page.locator('#projects .projectName').allInnerTexts()
  assert.notEqual(names[0],names[1])
  assert.equal((await page.locator('#rail').innerText()).includes(temp),false)
  await checkGeometry(page,1024,768)
  await shot(page,'projects-1024')
  // D-67. Help & Tutorial embeds directly inside Settings (no top-right #tutorial button, no #showTutorial switch).
  await startPracticeFromSettings(page,false)
  await desk.locator('#backToWork').waitFor()
  await desk.locator('#model:enabled').waitFor()
  await input.fill('练习专用草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.doesNotMatch(await page.locator('#rail').innerText(),/练习专用草稿/)
  await desk.locator('#backToWork').click()
  await desk.locator('#backToWork').waitFor({state:'hidden'})
  assert.equal(await desk.locator('#tutorial').count(),0)
  assert.equal(await input.inputValue(),'另一份独立清单')
  const peer=await launch()
  const other=await openApp(peer)
  assert.equal(await other.locator('#tutorial').count(),0)
  await peer.locator('#openSettings').click()
  await peer.locator('#settingsPage').waitFor()
  assert.equal(await peer.locator('#showTutorial').count(),0)
  await shot(peer,'preferences')
  await peer.keyboard.press('Escape')
  await peer.close()
  await page.close()
  down()
  const fresh=await launch()
  const next=await openApp(fresh)
  assert.equal(await next.locator('#tutorial').count(),0)
  assert.equal(await next.locator('#input').inputValue(),'另一份独立清单')
  assert.equal(await fresh.locator('#projects .projectHead').count(),2)
  assert.equal(state()[0].installation.receiptCount,1)
  await fresh.locator('#openSettings').click()
  await fresh.locator('#settingsPage').waitFor()
  await fresh.locator('#settingsTab-help').click()
  const reader=fresh.locator('#helpReader.embeddedHelp')
  await reader.waitFor()
  await reader.locator('#coverDesign').click()
  await reader.locator('#coverDetails').click()
  await reader.locator('#guideTerms h1').waitFor()
  await reader.locator('#guideTerms [data-topic=guideLesson]').click()
  await reader.locator('#guideLesson h1').waitFor()
  await reader.locator('#helpPracticeSessions .helpPracticeRow').first().waitFor()
  await reader.locator('#helpSearch').fill('会议室')
  await reader.locator('#helpMatches mark').first().waitFor()
  await fresh.keyboard.press('Escape')
  await fresh.keyboard.press('Escape')
  await fresh.locator('#settingsPage').waitFor({state:'hidden'})
  await reader.waitFor({state:'hidden'})
  await fresh.locator('#settingsPage').waitFor({state:'hidden'})
  await checkGeometry(fresh,390,844)
  await shot(fresh,'home-390')
  await fresh.locator('#toggleNav').press('Enter')
  await shot(fresh,'projects-390')
  await fresh.locator(`#projects [data-ref="${addA}"]`).press('Enter')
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
  await openHostView(desk,'editor')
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
  // D-40. Model picker carries visible conversation history automatically without a checkbox.
  assert.equal(await models(reopened).getByRole('checkbox').count(),0)
  await choose(reopened,'交接复核')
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
  // D-40 / D-67. Starting practice from Settings → 帮助与教程 sets up the local practice project without modals.
  await startPracticeFromSettings(page,false)
  await desk.locator('#backToWork').waitFor()
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.match(await desk.locator('#input').inputValue(),/会议室规则/)
  await desk.locator('#send').click()
  await desk.locator('[data-kind=answer]').filter({hasText:/最少留空 10 分钟/}).waitFor()
  // Closed-M2 exercise: plan revision (S-39), lost admission recovery (S-4), and independent editor removal.
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,seed.scenarios[0],true)
  await desk.locator('#input').fill(seed.question)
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
  // S-39. Advice is a new round of planning, so the plan has to be confirmed again.
  await button(owner,'按意见修改').click()
  await owner.getByRole('alert').waitFor()
  await owner.getByLabel('修改意见',{exact:true}).fill('先列出决议编号')
  await button(owner,'按意见修改').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('[data-kind=revisePlan]').filter({hasText:'先列出决议编号'}).waitFor()
  await desk.locator('[data-kind=plan]').nth(1).waitFor()
  assert.equal(await desk.locator('[data-kind=approvedPlan]').count(),0)
  await button(desk,'查看计划').click()
  await button(owner,'接受计划').click()
  await button(desk,'审阅文档').waitFor()
  await openHostView(desk,'editor')
  await button(owner,'移除').click()
  await desk.locator('#phase').filter({hasText:'已终止'}).waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)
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
  await startPracticeFromSettings(left,false)
  try{
    await requested.promise
    assert.equal(await one.locator('#backToWork').isDisabled(),true)
  }finally{release.resolve()}
  await one.locator('#backToWork').waitFor()
  await one.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await one.locator('#model:enabled').waitFor()
  await practice(one)
  await openHostView(one,'editor')
  const a=dialog(left)
  await button(a,'安装文档编辑').click()
  await button(a,'启用文档编辑').click()
  await a.waitFor({state:'hidden'})
  await select(left,sample,true)
  const right=await launch('应用管理')
  const two=await openApp(right)
  await practice(two,true)
  await two.locator('#model:enabled').waitFor()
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
      // S-41. What goes and what comes is listed first. The two full texts open in place.
      const original=current.toString('utf8').slice(1)
      assert.equal((await owner.locator('.changeLine.gone>span').allTextContents()).join('\n'),original)
      assert.equal(await owner.locator('.changeLine.came').count(),content.split('\n').length)
      assert.equal(await owner.locator('.before pre').isVisible(),false)
      await fullTexts(owner).click()
      await owner.locator('.before pre').waitFor()
      await owner.locator('.after pre').waitFor()
      assert.equal(await owner.locator('.before pre').textContent(),original)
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
    await pane.locator('#traceTab').click()
    await pane.locator('#evidence tr.toolRow').last().click()
    await pane.locator('#detailTabs').getByRole('tab',{name:'记录'}).click()
    assert.equal((await pane.locator('#detailBody').textContent()).match(/提交文档/g).length,1)
    await pane.locator('#chatTab').click()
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
  await openHostView(desk,'editor')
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
    const dir=join(temp,'home')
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
  await desk.locator('#contextRing').click()
  await desk.locator('#contextPanel:popover-open #compactAction').click()
  await desk.locator('#toast').filter({hasText:'已整理上下文'}).waitFor()
  const result=desk.locator('[data-kind=summary]')
  await result.locator('summary').click()
  await openRightTab(page,'info')
  const visible=await page.locator('#rpAvailableHistory').textContent()
  const excerpt=await result.locator('pre').textContent()
  assert.equal((visible.match(/#\d+/g)||[]).length,3)
  assert.match(excerpt,/第 1 项/)
  assert.doesNotMatch(excerpt,/专属尾标/)
  await page.locator('#collapseProjectPanel').click()
  await desk.locator('#traceTab').click()
  assert.match(await desk.locator('#evidence').textContent(),/整理了 6 条记录.*字节（本机）/)
  await desk.locator('#chatTab').click()
  await checkGeometry(page,390,740)
  await button(result,'查看整理前的 6 条记录').press('Enter')
  assert.equal(await desk.locator('#menu [role=menuitem]').count(),6)
  await desk.locator('#menu [role=menuitem]').first().press('Enter')
  const first=desk.locator('[data-kind=accepted]').first()
  assert.equal(await first.evaluate(el=>document.activeElement===el),true)
  assert.equal(await first.textContent(),messages[0])
  assert.equal(await desk.locator('[data-kind=answer]').count(),4)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-24 uses real discovery on a temporary project.
test('S-13 / name a linked instruction file without reading it',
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
  await openHostView(desk,'materials')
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
  await desk.locator('#projectLabel').filter({hasText:'linked'}).waitFor()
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


test('D-27 / simultaneous first launch, deliberate disable and removal never revive the workbench',
  {timeout:150000},async t=>{
  const {launch,down,run,errors,outside}=await entry(t)
  const [left,right]=await Promise.all([launch(),launch()])
  await Promise.all([app(left).locator('#input').waitFor(),app(right).locator('#input').waitFor()])
  const installation=()=>{
    const found=run('./lg','api','state').applications.filter(item=>item.name===appName)
    assert.equal(found.length,1)
    return found[0].installation
  }
  assert.equal(installation().receiptCount,1)
  assert.equal(installation().generation,1)
  assert.equal(installation().state,'active')
  await right.close()
  await management(left)
  async function change(page,action){
    await button(row(page),'管理'+appName).click()
    await button(page.locator('#modal'),action).click()
    await managed(page,action)
  }
  async function restartTwice(page,expected){
    const original=installation()
    assert.equal(original.state,expected)
    for(let i=0;i<2;i++){
      await page.close()
      down()
      page=await launch()
      await page.locator('#library').waitFor()
      assert.equal(await page.locator('#surface iframe').count(),0)
      assert.deepEqual(installation(),original)
      assert.equal(await page.locator('#rail .appLink').count(),0)
    }
    return page
  }
  await change(left,'停用')
  const disabled=await restartTwice(left,'disabled')
  await change(disabled,'卸载')
  const removed=await restartTwice(disabled,'removed')
  await removed.locator('#bundled').click()
  await button(removed.locator('#modal'),'取消').click()
  assert.equal(installation().state,'removed')
  await reinstall(removed)
  assert.equal(installation().state,'active')
  assert.equal(installation().generation,2)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-29 / S-1. The calendar uses local dates. No network or system clock edits.
// The reference days are from https://www.hko.gov.hk/en/gts/time/calendar/text/files/T2026e.txt
test('D-29 / local term boundaries, including spring rain and the previous winter solstice',()=>{
  const starts=[5,20,4,18,5,20,5,20,5,21,5,21,7,23,7,23,7,23,8,23,7,22,7,22]
  for (const [index,day] of starts.entries()) {
    const month=index>>1
    assert.equal(solarTerm(new Date(2026,month,day-1,23,59)).index,(index+23)%24)
    assert.equal(solarTerm(new Date(2026,month,day)).index,index)
  }
  assert.equal(solarTerm(new Date(2027,0,1)).dates,'2026.12.22 – 2027.01.04')
  assert.equal(solarTerm(new Date(2026,1,18)).name,'雨水')
  assert.equal(solarTerm(new Date(2024,1,29)).name,'雨水')
})

test('D-29 / the seasons yield to work and navigation keeps the same signed document',
  {timeout:90000},async t=>{
  // The prints below are compared byte for byte. On a GPU canvas the same strokes can round
  // differently, depending on where Chrome cuts them into submissions. A CPU canvas has one result.
  const {launch,errors,outside}=await entry(t,{},['--disable-accelerated-2d-canvas'])
  const page=await launch(),desk=await openApp(page)
  const input=desk.locator('#input'),trigger=page.locator('#termTop')
  const dial=page.locator('#seasonDial'),wheel=page.locator('#termWheel'),rail=page.locator('#rail')
  await checkGeometry(page,1536,960)
  await trigger.waitFor()
  assert.equal(await desk.locator('style[data-longe-home]').count(),1)
  // Host S-6 / D-44. Small chips keep a 44px target, including one extended by ::after.
  assert.deepEqual(await page.evaluate(()=>['#opened .placeName','#opened .icon','#newSession','#termTop','#openUsage','#runtime','#openSettings']
    .filter(selector=>{
      const el=document.querySelector(selector),box=el.getBoundingClientRect()
      const x=box.x+box.width/2,y=box.y+box.height/2
      return box.width<44||[-21,21].some(dy=>!el.contains(document.elementFromPoint(x,y+dy)))
    })),[])
  const date=async (year,month,day)=>{
    await page.clock.setFixedTime(new Date(year,month-1,day,12))
    await page.evaluate(()=>window.dispatchEvent(new Event('focus')))
    return trigger.textContent()
  }
  const paper=()=>desk.locator('body').evaluate(async body=>{
    // Wait for this short transition alone. Other animations can be endless.
    const fades=body.getAnimations({subtree:true}).filter(a=>a.effect.target===body &&
      a.effect.pseudoElement==='::before' && a.transitionProperty==='opacity')
    await Promise.allSettled(fades.map(a=>a.finished))
    return getComputedStyle(body,'::before').opacity
  })
  assert.equal(await date(2026,12,21),'大雪')
  assert.equal(await paper(),'0')
  await shot(page,'season-day')
  // A filter on an opaque plate is visually indistinguishable from paint.
  // Check the continuous scene, the real backing, and its translucent tint.
  const optics=()=>page.evaluate(()=>{
    const byId=id=>document.getElementById(id)
    const panes=[['workbar'],['rail','::before'],['horizon']].map(([id,pseudo])=>{
      const style=getComputedStyle(byId(id),pseudo)
      return [style.backdropFilter,style.backgroundColor,style.boxShadow]
    })
    return {panes,ground:byId('terrain').getClientRects().length>0}
  })
  const glass=await optics()
  assert.ok(glass.ground)
  for (const [filter,tint,shadow] of glass.panes) {
    assert.match(filter,/blur\(/)
    assert.ok(tint.includes(' / ') || tint.startsWith('rgba('),tint)
    assert.match(shadow,/inset/)
  }
  await page.emulateMedia({forcedColors:'active'})
  const solid=await optics()
  assert.ok(!solid.ground && solid.panes.every(([filter])=>filter==='none'))
  await page.emulateMedia({forcedColors:'none'})
  assert.equal((await optics()).ground,true)
  assert.equal(await date(2026,12,22),'冬至')
  assert.equal(await date(2027,1,1),'冬至')
  assert.equal(await date(2026,2,18),'雨水')
  const picture=locator=>locator.evaluate(canvas=>{
    const copy=document.createElement('canvas')
    copy.width=120;copy.height=40
    copy.getContext('2d').drawImage(canvas,0,0,120,40)
    return copy.toDataURL()
  })
  // While a print dissolves, its fading copy follows the live canvas.
  const horizon=page.locator('#horizon canvas').first()
  // Preserve the sky, ridgelines and round sun on short, wide displays.
  for (const [width,height] of [[2160,760],[1536,960]]) {
    await checkGeometry(page,width,height)
    const {width:w,height:h}=await horizon.boundingBox()
    assert.ok(h>0 && h<height*.29 && Math.abs(w/h-5)<.02)
  }
  const original=await picture(horizon)
  // D-34. The entry is bare lettering in the top-left corner, with no icon or date.
  const railPrint=page.locator('#railPainting'),railOriginal=await picture(railPrint)
  await trigger.hover()
  assert.deepEqual(await trigger.evaluate(el=>{
    const {writingMode,backgroundColor,backgroundImage,boxShadow,borderStyle}=getComputedStyle(el)
    return [el.children.length,writingMode,backgroundColor,backgroundImage,boxShadow,borderStyle]
  }),[0,'horizontal-tb','rgba(0, 0, 0, 0)','none','none','none'])
  // The whole window follows the dial: rail lettering, rail print and horizon.
  const tone=()=>page.locator('#layout').evaluate(el=>el.style.getPropertyValue('--tone'))
  const springTone=await tone()
  const borrowed=async name=>{
    await page.locator('#layout[data-term="'+name+'"]').waitFor()
    assert.equal(await page.locator('#dialName').textContent(),name)
    // The corner keeps the day's own term. The dial only previews.
    assert.equal(await trigger.textContent(),'雨水')
    assert.match(await wheel.getAttribute('aria-valuetext'),new RegExp('^'+name+' \\d{4}\\.'))
  }
  const restored=async()=>{
    await dial.waitFor({state:'hidden'})
    await page.locator('#layout[data-term="雨水"]').waitFor()
    assert.equal(await trigger.textContent(),'雨水')
    assert.equal(await picture(horizon),original)
    assert.equal(await picture(railPrint),railOriginal)
    assert.equal(await tone(),springTone)
    assert.equal(await trigger.evaluate(el=>el===document.activeElement),true)
  }
  await trigger.click()
  await borrowed('雨水')
  assert.equal(await page.locator('.valleyMist').isVisible(),false)
  assert.equal(await page.locator('#termRing g').count(),24)
  const disc=await wheel.evaluate(async el=>{
    await Promise.allSettled(el.getAnimations().map(a=>a.finished))
    const {x,y,width,height}=el.getBoundingClientRect()
    return {x:x+width/2,y:y+height/2,width,height}
  })
  assert.ok(Math.abs(disc.x-768)<1 && Math.abs(disc.y-480)<1 && Math.abs(disc.width-disc.height)<1)
  // A full turn with D visits every term once and reaches next year's 雨水.
  const year='惊蛰 春分 清明 谷雨 立夏 小满 芒种 夏至 小暑 大暑 立秋 处暑 白露 秋分 寒露 霜降 立冬 小雪 大雪 冬至 小寒 大寒 立春 雨水'.split(' ')
  const horizons=new Set(),rails=new Set()
  for(const name of year) {
    await page.keyboard.press('d')
    await borrowed(name)
    horizons.add(await picture(horizon))
    rails.add(await picture(railPrint))
  }
  assert.deepEqual(await page.evaluate(()=>[document.querySelectorAll('#terrain').length,
    document.querySelectorAll('#railPainting').length]),[1,1])
  assert.equal(horizons.size,24)
  assert.equal(rails.size,24)
  assert.match(await page.locator('#dialDates').textContent(),/^2027\./)
  for(const [key,name] of [['ArrowRight','惊蛰'],['ArrowLeft','雨水'],['a','立春'],['A','大寒']]) {
    await page.keyboard.press(key)
    await borrowed(name)
  }
  assert.notEqual(await tone(),springTone)
  // Reopening right after closing snaps directly to today without unwinding prior turns.
  await page.keyboard.press('Escape')
  await trigger.click()
  assert.equal(await page.locator('#termRing').evaluate(el=>el.getAnimations().length),0)
  await borrowed('雨水')
  await page.keyboard.press('Escape')
  await restored()
  // Dragging the ring anticlockwise brings later terms up. Letting go outside
  // the disc ends the drag and does not count as a click on the page.
  const spot=(degrees,reach=.42)=>[disc.x+disc.width*reach*Math.sin(degrees*Math.PI/180),
    disc.y-disc.width*reach*Math.cos(degrees*Math.PI/180)]
  await trigger.click()
  await page.mouse.move(...spot(60))
  await page.mouse.down()
  for(let at=55;at>=-30;at-=5) await page.mouse.move(...spot(at))
  await borrowed(year[5])
  await page.mouse.move(...spot(-30,.62))
  await page.mouse.up()
  await borrowed(year[5])
  // A plain click brings the clicked name up, three places on.
  await page.mouse.click(...spot(45))
  await borrowed(year[8])
  // Anywhere off the disc closes it, without pressing what lies beneath.
  // D-34. Keep the disc centred while its exit fade runs under allow-discrete.
  const closingCenters=dial.evaluate(el=>new Promise(resolve=>{
    const w=el.querySelector('#termWheel'),centers=[]
    const sample=()=>{
      const {x,y,width,height}=w.getBoundingClientRect()
      if (width>0 && height>0) centers.push([x+width/2,y+height/2])
    }
    el.addEventListener('close',()=>{
      sample()
      requestAnimationFrame(()=>{ sample();resolve(centers) })
    },{once:true})
  }))
  const manage=await page.locator('#barBrand').boundingBox()
  await page.mouse.click(manage.x+manage.width/2,manage.y+manage.height/2)
  const centers=await closingCenters
  assert.ok(centers.length>=2 && centers.every(([x,y])=>Math.abs(x-disc.x)<1 && Math.abs(y-disc.y)<1),JSON.stringify({disc,centers}))
  await restored()
  assert.equal(await page.locator('#library').isVisible(),false)
  // The day can turn while the dial is open. The new day's term wins.
  await trigger.click()
  await page.keyboard.press('d')
  await borrowed('惊蛰')
  assert.equal(await date(2026,4,5),'清明')
  await dial.waitFor({state:'hidden'})
  assert.equal(await trigger.textContent(),'清明')
  assert.equal(await date(2026,2,18),'雨水')
  assert.equal(await picture(horizon),original)
  await setTheme(page,true)
  await desk.locator('html[data-theme=dark]').waitFor()
  assert.notEqual(await picture(horizon),original)
  assert.equal(await trigger.textContent(),'雨水')
  await trigger.click()
  for(let i=0;i<14;i++) await page.keyboard.press('ArrowRight')
  await borrowed('秋分')
  await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations===1).map(a=>a.finished)))
  await shot(page,'season-preview')
  await page.keyboard.press('Escape')
  await dial.waitFor({state:'hidden'})
  await setTheme(page,false)
  await desk.locator('html[data-theme=light]').waitFor()
  // D-37. Typing in a new session keeps the landscape behind the frosted composer.
  await input.fill('返回时保留这一行草稿。')
  assert.equal(await paper(),'0')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await desk.locator('#skillSuggestions .skillRow').filter({hasText:'定需求'}).click()
  await desk.locator('#skillChip').filter({hasText:'定需求'}).waitFor()
  assert.equal(await paper(),'1')
  const frame=await page.locator('#surface iframe').elementHandle()
  const geometry=()=>page.evaluate(()=>[
    ...['rail','workbar','barBrand','arrange','openApps'].map(id=>document.getElementById(id)),
    ...document.querySelectorAll('#opened .place')
  ].map(el=>{
    const rect=el.getBoundingClientRect()
    return [rect.x,rect.y,rect.width,rect.height]
  }))
  const before=await geometry()
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
  assert.deepEqual(await geometry(),before)
  assert.equal(await frame.isVisible(),false)
  assert.equal(await rail.evaluate(r=>r.offsetWidth),280)
  // With the two panes on the same side the separator belongs in the
  // gap. On opposite sides, the outer edges line up with the toolbar.
  await page.locator('#toggleSide').click()
  const sideEdges=()=>page.evaluate(()=>{
    const rect=id=>document.getElementById(id).getBoundingClientRect()
    const bar=rect('workbar'),head=rect('sideHead'),choices=rect('sideChoices')
    const rail=rect('rail'),grip=rect('navGrip')
    return {aligned:head.left===choices.left && head.width===choices.width,
      right:bar.right-head.right,gap:head.left-rail.right,grip:grip.x+grip.width/2-rail.right}
  })
  const moveSide=async dock=>{
    await page.locator('#arrange').click()
    await page.locator('#sidePosition [data-dock='+dock+']').click()
    await page.keyboard.press('Escape')
  }
  const right=await sideEdges()
  assert.ok(right.aligned && right.right===0)
  await moveSide('left')
  const left=await sideEdges()
  assert.ok(left.aligned && left.gap>0 && left.grip===left.gap/2)
  await moveSide('right')
  await page.locator('#hideSide').click()
  assert.deepEqual(await geometry(),before)
  // Reversals are synchronous. An old transition must neither receive input
  // nor hide the final page. Re-selecting the same page should do nothing.
  const reverse=()=>page.evaluate(async()=>{
    const host=document.querySelector('#barBrand')
    const tab=()=>document.querySelector('#opened .placeName').click()
    tab();await Promise.resolve()
    host.click()
    tab();await Promise.resolve()
    const pane=document.querySelector('.appPane:not([hidden])')
    const [animation]=pane.getAnimations()
    tab();await Promise.resolve()
    return {
      retained:animation && pane.getAnimations()[0]===animation,
      visible:document.querySelectorAll('.appPane:not([hidden])').length,
      moves:animation?.effect.getKeyframes().some(f=>f.transform && f.transform!=='none'),
      old:document.getElementById('library').getAnimations().length
    }
  })
  assert.deepEqual(await reverse(),{retained:true,visible:1,moves:true,old:0})
  await page.emulateMedia({reducedMotion:'reduce'})
  assert.deepEqual(await reverse(),{retained:true,visible:1,moves:false,old:0})
  assert.ok(await frame.isVisible())
  assert.equal(await input.inputValue(),'返回时保留这一行草稿。')
  assert.ok(await desk.locator('#skillChip').isVisible())
  assert.equal(await page.locator('#workbar>.locationLine').count(),0)
  const checkFanFit=()=>page.evaluate(()=>{
    const fan=document.getElementById('termFan').getBoundingClientRect()
    const name=document.getElementById('dialName').getBoundingClientRect()
    const range=document.createRange()
    range.selectNodeContents(document.getElementById('dialDates'))
    const dates=range.getBoundingClientRect()
    const cx=fan.left+fan.width/2,cy=fan.top+fan.height/2,r=fan.width/2
    const inside=[[dates.left,dates.top],[dates.right,dates.top],[dates.left,dates.bottom],[dates.right,dates.bottom]]
      .every(([x,y])=>Math.hypot(x-cx,y-cy)<=r+0.5)
    return {vertical:name.height>name.width*1.4,inside,separated:dates.top>name.bottom}
  })
  // Compact landscape keeps vertical lettering and fits the widest cross-year date (冬至).
  await page.setViewportSize({width:900,height:520})
  await trigger.click()
  await page.keyboard.press('a');await page.keyboard.press('a');await page.keyboard.press('a');await page.keyboard.press('a')
  await borrowed('冬至')
  assert.deepEqual(await checkFanFit(),{vertical:true,inside:true,separated:true})
  await page.keyboard.press('Escape')
  await dial.waitFor({state:'hidden'})
  await page.setViewportSize({width:980,height:340})
  // The corner entry does not depend on how much room the rail has left.
  assert.equal(await trigger.isVisible(),true)
  assert.ok(await page.locator('#navigator').evaluate(n=>n.scrollHeight<=n.clientHeight+1))
  // The narrowest bar has no room for the entry. The dial itself still fits.
  await page.setViewportSize({width:500,height:844})
  await trigger.click()
  await dial.waitFor()
  await page.setViewportSize({width:390,height:844})
  await trigger.waitFor({state:'hidden'})
  const small=await wheel.boundingBox()
  assert.ok(small.x>0 && small.x+small.width<390 && Math.abs(small.y+small.height/2-422)<1)
  await page.keyboard.press('a');await page.keyboard.press('a');await page.keyboard.press('a');await page.keyboard.press('a')
  await borrowed('冬至')
  assert.deepEqual(await checkFanFit(),{vertical:true,inside:true,separated:true})
  await page.keyboard.press('Escape')
  await dial.waitFor({state:'hidden'})
  await page.locator('#toggleNav').click()
  await rail.waitFor()
  await page.keyboard.press('Escape')
  await rail.waitFor({state:'hidden'})
  assert.deepEqual([errors,outside],[[],[]])
})

// R-23, D-96. Two conversations in the rail. Opening one ends with the workbench asking the Host for the
// keyboard. The snapshot can be held, so a test decides what the person has done by then.
async function twoConversations(t,second){
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await model.connect(page)
  const rail=page.locator('#projects'),input=desk.locator('#input')
  const target=name=>rail.locator('.sessionRow').filter({hasText:name})
  await say(page,'甲的交接安排')
  await page.locator('#newSession').click()
  await rail.locator('.blankSession').waitFor()
  await say(page,second,false)
  await target(second).waitFor()
  const settled=async()=>{
    await desk.locator('#model').waitFor()
    await desk.locator('#input:not([readonly])').waitFor()
    // One more call on the same port comes back after the Host has answered the request for the keyboard.
    await desk.locator('body').evaluate(()=>window.list())
  }
  return {page,desk,rail,input,target,errors,outside,settled,
    menu:page.locator('#projectMenu:popover-open'),
    // Runs the action that opens a conversation, and returns what lets the reading finish.
    async opening(name,action){
      const read=await hold(page,'service',call=>call.operation==='snapshot')
      await action()
      await read.held
      return async()=>{
        read.release()
        await desk.locator('#title').filter({hasText:name}).waitFor({state:'attached'})
        await settled()
      }
    },
    focused:()=>page.evaluate(()=>{
      const el=document.activeElement
      return el.getAttribute('aria-label')||el.querySelector('.truncate')?.textContent||el.id||el.tagName
    }),
    async tab(name,key='Tab'){
      for(let i=0;i<40;i++){
        await page.keyboard.press(key)
        if(await this.focused()===name)return
      }
      assert.fail('The keyboard never reached '+name)
    }}
}

test('R-23 D-96 / a click hands the keyboard to the composer, unless the rail is worked from the keyboard since',
  {timeout:90000},async t=>{
  const {page,desk,rail,input,target,menu,opening,focused,settled,errors,outside}=await twoConversations(t,'乙的核对清单')
  const click=name=>()=>target(name).locator('.session').click()
  // The row's menu button has the keyboard, and Enter has not been pressed yet.
  let finish=await opening('甲的交接安排',click('甲的交接安排'))
  await page.keyboard.press('Tab')
  assert.equal(await focused(),'管理会话「甲的交接安排」')
  await finish()
  assert.equal(await focused(),'管理会话「甲的交接安排」')
  await page.keyboard.press('Enter')
  await menu.getByRole('menuitem',{name:'归档',exact:true}).waitFor()
  await page.keyboard.press('Escape')
  await menu.waitFor({state:'hidden'})
  // The menu is already open.
  finish=await opening('乙的核对清单',click('乙的核对清单'))
  await page.keyboard.press('Tab')
  await page.keyboard.press('Enter')
  await menu.waitFor()
  await finish()
  assert.ok(await menu.evaluate(el=>el.contains(document.activeElement)))
  await page.keyboard.press('End')
  await page.keyboard.press('Enter')
  await target('乙的核对清单').waitFor({state:'hidden'})
  // R-23. Archiving removes the row before resumeWork finishes choosing the previous
  // conversation. Check the hand-off before starting the separate keyboard scenario.
  await desk.locator('#title').filter({hasText:'甲的交接安排'}).waitFor({state:'attached'})
  await settled()
  assert.equal(await input.inputValue(),'')
  // Typing starts before the reading ends. A space presses the row again, which is still not working the rail.
  await page.locator('#newSession').click()
  await rail.locator('.blankSession').waitFor()
  await settled()
  finish=await opening('甲的交接安排',click('甲的交接安排'))
  await page.keyboard.type('a b')
  await finish()
  await desk.locator('#input:focus').waitFor()
  await page.keyboard.type('接着写')
  assert.equal(await input.inputValue(),'接着写')
  // The conversation is open already.
  await page.locator('#title').evaluate(el=>el.focus())
  assert.notEqual(await focused(),'IFRAME')
  await target('甲的交接安排').locator('.session').click()
  await desk.locator('#input:focus').waitFor()
  await page.keyboard.type('。')
  assert.equal(await input.inputValue(),'接着写。')
  assert.deepEqual([errors,outside],[[],[]])
})

test('R-23 D-96 / a conversation opened from the keyboard leaves the keyboard in the rail and never sends its draft',
  {timeout:90000},async t=>{
  const two=await twoConversations(t,'乙要分步整理')
  const {page,desk,rail,input,target,opening,focused,settled,errors,outside}=two
  await desk.locator('#ask .askRow').first().waitFor()
  await target('甲的交接安排').locator('.session').click()
  await desk.locator('#title').filter({hasText:'甲的交接安排'}).waitFor({state:'attached'})
  await settled()
  await input.fill('还没想好的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  // Waiting for an answer. The question must not take the keyboard either, or Enter would answer it.
  await rail.locator('#findSessions').waitFor({state:'hidden'})
  const search=async text=>{
    await page.keyboard.press((process.platform==='darwin'?'Meta':'Control')+'+Alt+KeyK')
    await rail.locator('#findSessions:focus').waitFor()
    await page.keyboard.type(text)
    await rail.locator('.sessionRow').filter({hasText:text}).waitFor()
    await page.waitForFunction(()=>document.querySelectorAll('#projects .sessionRow').length===1)
  }
  await search('分步')
  let finish=await opening('乙要分步整理',()=>page.keyboard.press('Enter'))
  await finish()
  await desk.locator('#ask .askRow').first().waitFor()
  assert.equal(await focused(),'乙要分步整理')
  // From row to row, then Enter once more on the conversation that is now open.
  await two.tab('甲的交接安排','Shift+Tab')
  finish=await opening('甲的交接安排',()=>page.keyboard.press('Enter'))
  await finish()
  assert.equal(await focused(),'甲的交接安排')
  await page.keyboard.press('Enter')
  await settled()
  assert.equal(await focused(),'甲的交接安排')
  await page.keyboard.press('Enter')
  await settled()
  assert.equal(await input.inputValue(),'还没想好的草稿')
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),1)
  // A new conversation is opened from the keyboard in the same way.
  await two.tab('newSession','Shift+Tab')
  await page.keyboard.press('Enter')
  await rail.locator('.blankSession').waitFor()
  await settled()
  assert.equal(await focused(),'newSession')
  // Moving #agent between #scope and #agentSlot must not steal focus back from the rail.
  await desk.locator('#agent').focus()
  await page.locator('#newSession').focus()
  await two.tab('甲的交接安排')
  finish=await opening('甲的交接安排',()=>page.keyboard.press('Enter'))
  await finish()
  assert.equal(await focused(),'甲的交接安排')
  // Opening a conversation from the rail with the keyboard while viewing management stays in the rail.
  await page.locator('#openApps').click()
  await page.locator('#library').waitFor()
  await two.tab('甲的交接安排')
  await page.keyboard.press('Enter')
  await page.locator('#library').waitFor({state:'hidden'})
  await settled()
  assert.equal(await focused(),'甲的交接安排')
  await page.keyboard.press('Enter')
  await settled()
  assert.equal(await input.inputValue(),'还没想好的草稿')
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),1)
  // Pressing Enter in an empty search closes the search box and keeps the keyboard on the opened row.
  await page.keyboard.press((process.platform==='darwin'?'Meta':'Control')+'+Alt+KeyK')
  await rail.locator('#findSessions:focus').waitFor()
  await page.keyboard.press('Enter')
  await rail.locator('#findSessions').waitFor({state:'hidden'})
  await settled()
  assert.equal(await focused(),'甲的交接安排')
  assert.equal(await input.inputValue(),'还没想好的草稿')
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),1)
  // Searching past the five-row quota keeps the keyboard on the opened row instead of dropping to body.
  for(const text of ['丙一','丙二','丙三','丙四','丙五']){
    await page.locator('#newSession').click()
    await rail.locator('.blankSession').waitFor()
    await say(page,text)
    await target(text).waitFor()
  }
  await page.locator('#newSession').click()
  await rail.locator('.blankSession').waitFor()
  await target('甲的交接安排').waitFor({state:'hidden'})
  await search('交接安排')
  finish=await opening('甲的交接安排',()=>page.keyboard.press('Enter'))
  await rail.locator('#findSessions').waitFor({state:'hidden'})
  await finish()
  assert.equal(await focused(),'甲的交接安排')
  assert.equal(await input.inputValue(),'还没想好的草稿')
  // In a narrow window the rail folds away. The keyboard waits on the button that brings it back.
  await checkGeometry(page,390,844)
  await page.locator('#toggleNav').press('Enter')
  await two.tab('丙五')
  finish=await opening('丙五',()=>page.keyboard.press('Enter'))
  await page.locator('#rail').waitFor({state:'hidden'})
  await finish()
  assert.equal(await page.evaluate(()=>document.activeElement.id),'toggleNav')
  // Narrow window + management -> opening from the keyboard drawer also lands on #toggleNav.
  await page.locator('#openApps').click()
  await page.locator('#library').waitFor()
  await page.locator('#toggleNav').press('Enter')
  await two.tab('乙要分步整理')
  finish=await opening('乙要分步整理',()=>page.keyboard.press('Enter'))
  await page.locator('#rail').waitFor({state:'hidden'})
  await page.locator('#library').waitFor({state:'hidden'})
  await finish()
  await desk.locator('#ask .askRow').first().waitFor()
  assert.equal(await page.evaluate(()=>document.activeElement.id),'toggleNav')
  assert.deepEqual([errors,outside],[[],[]])
})

test('D-28 / real classic rail, project controls, search, bulk organization and a restored draft',
  {timeout:115000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  const rail=page.locator('#projects'),list=rail.locator('.sessionRow')
  const input=desk.locator('#input')
  const menu=page.locator('#projectMenu:popover-open')
  const item=(scope,name)=>scope.getByRole('menuitem',{name,exact:true})
  const setting=async name=>{
    await button(rail,'视图选项').click()
    await menu.getByRole('menuitemradio',{name,exact:true}).click()
  }
  const target=name=>list.filter({hasText:name})
  async function manage(name,action){
    await target(name).locator('.rowMenu').press('Enter')
    await item(menu,action).click()
  }
  async function rename(text){
    await desk.locator('#organizer input').fill(text)
    await desk.locator('#organizer input').press('Enter')
    await desk.locator('#organizer').waitFor({state:'hidden'})
  }
  await page.locator('#layout.classic').waitFor()
  const [topBar,frame,railBox]=await Promise.all([page.locator('#workbar').boundingBox(),desk.locator('#header').boundingBox(),
    page.locator('#rail').boundingBox()])
  assert.ok(topBar.y+topBar.height<=frame.y && topBar.y+topBar.height<=railBox.y)
  assert.ok(topBar.x<=railBox.x+12 && topBar.width>=railBox.width+frame.width)
  assert.equal(railBox.width,280)
  await page.locator('#opened .placeName').filter({hasText:'Agent 工作台'}).waitFor()
  await shot(page,'classic-blank')
  const folder=join(temp,'样例仓库')
  mkdirSync(folder)
  writeFileSync(join(folder,'README.md'),'NOT_SELECTED_FILE')
  await button(rail,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await rail.locator('.projectName').filter({hasText:'样例仓库'}).waitFor()
  await model.connect(page)
  await say(page,'明天的交接安排')
  await input.fill('下一条草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await rail.locator('.projectMore').click()
  await item(menu,'重命名项目').click()
  await rename('交付组')
  await rail.locator('.projectName').filter({hasText:'交付组'}).waitFor()
  await desk.locator('#project').filter({hasText:'交付组'}).waitFor()
  await manage('明天的交接安排','重命名')
  await rename('核对清单')
  await manage('核对清单','标记为未读')
  await target('核对清单').locator('.unread').waitFor()
  await manage('核对清单','置顶')
  await target('核对清单').locator('.session svg').first().waitFor()
  await rail.locator('.projectAdd').click()
  await rail.locator('.blankSession').waitFor()
  assert.equal(await list.count(),1)
  await say(page,'第二个会话的问题')
  await target('第二个会话').waitFor()
  assert.equal(await rail.locator('.blankSession').count(),0)
  await shot(page,'classic-projects')
  await button(rail,'搜索会话').click()
  const find=rail.locator('#findSessions')
  await find.fill('不存在')
  await rail.getByText('未找到会话',{exact:true}).waitFor()
  await find.fill('第二')
  await find.fill('交接安排')
  await target('核对清单').waitFor()
  assert.equal(await list.count(),1)
  await find.press('Enter')
  await desk.locator('#title').filter({hasText:'核对清单'}).waitFor({state:'attached'})
  assert.equal(await input.inputValue(),'下一条草稿')
  await target('核对清单').locator('.unread').waitFor({state:'hidden'})
  await manage('核对清单','归档')
  await target('核对清单').waitFor({state:'hidden'})
  await setting('仅显示已归档')
  await target('核对清单').locator('.session').click()
  await desk.locator('#project').filter({hasText:'已归档'}).waitFor({state:'attached'})
  await desk.locator('#input[readonly]').waitFor()
  await manage('核对清单','恢复会话')
  await desk.locator('#input:not([readonly])').waitFor()
  await setting('单列表')
  assert.equal(await rail.locator('.projectHead').count(),0)
  await button(rail,'多选会话').click()
  await button(rail,'全选').click()
  await rail.getByText('已选 2',{exact:true}).waitFor()
  await button(rail,'操作').click()
  await item(menu,'取消置顶').click()
  await button(desk.locator('#organizer'),'取消置顶').click()
  await desk.locator('#toast').filter({hasText:'2 / 2'}).waitFor()
  await setting('按项目')
  await rail.locator('.projectMore').click()
  await item(menu,'从项目列表移除').click()
  await button(desk.locator('#organizer'),'移除分组').click()
  await rail.locator('.projectHead').waitFor({state:'hidden'})
  await manage('核对清单','恢复项目分组')
  await rail.locator('.projectName').filter({hasText:'交付组'}).waitFor()
  // Rail session actions must keep focus in the rail rather than jumping to the hidden classic title.
  assert.notEqual(await page.evaluate(()=>document.activeElement?.id),'title')
  await setTheme(page,true)
  await desk.locator('html[data-theme=dark]').waitFor()
  await shot(page,'classic-dark')
  await setTheme(page,false)
  await desk.locator('html[data-theme=light]').waitFor()
  const nested=join(folder,'private-ancestor','审校组')
  mkdirSync(nested,{recursive:true})
  await button(rail,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(nested)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await rail.locator('.projectName').filter({hasText:'审校组'}).waitFor()
  await say(page,'确认最后审校人')
  await target('确认最后审校人').waitFor()
  await setting('按项目树')
  const outer=rail.locator('.projectName').filter({hasText:'交付组'})
  const child=rail.locator('.nested .projectHead[data-level="1"]').filter({hasText:'审校组'})
  await child.waitFor()
  assert.doesNotMatch(await rail.innerText(),/private-ancestor/)
  await shot(page,'classic-tree')
  await outer.click()
  await child.waitFor({state:'hidden'})
  await button(rail,'搜索会话').click()
  await find.fill('最后审校人')
  await target('确认最后审校人').waitFor()
  await find.press('Enter')
  await child.waitFor()
  assert.equal(await outer.getAttribute('aria-expanded'),'true')
  await setting('按项目')
  assert.equal(await rail.locator('.nested .projectHead').count(),0)
  await checkGeometry(page,390,844)
  await page.locator('#toggleNav').click()
  await button(rail,'视图选项').click()
  await menu.getByRole('menuitemradio',{name:'按项目',exact:true}).press('Escape')
  assert.equal(await page.locator('#rail').isVisible(),true)
  await page.keyboard.press('Escape')
  await page.close()
  down()
  const fresh=await launch()
  const next=await openApp(fresh)
  await fresh.locator('.projectName').filter({hasText:'交付组'}).waitFor()
  await button(fresh.locator('#projects'),'视图选项').click()
  await fresh.getByRole('menuitemradio',{name:'按项目树',exact:true}).click()
  await fresh.locator('.nested .projectHead').filter({hasText:'审校组'}).waitFor()
  await fresh.locator('.session').filter({hasText:'核对清单'}).click()
  await next.locator('#project').filter({hasText:'交付组'}).waitFor()
  assert.equal(await next.locator('#input').inputValue(),'下一条草稿')
  assert.equal(readFileSync(join(folder,'README.md'),'utf8'),'NOT_SELECTED_FILE')
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('D-33 / only sent conversations are listed, with the classic quota, order, marks, undo and keys',
  {timeout:150000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  const rail=page.locator('#projects'),list=rail.locator('.sessionRow'),blank=rail.locator('.blankSession')
  const input=desk.locator('#input'),target=name=>list.filter({hasText:name})
  const titles=()=>list.locator('.truncate').allInnerTexts()
  const mod=process.platform==='darwin'?'Meta':'Control'
  const start=page.locator('#newSession')
  await blank.waitFor()
  assert.equal(await list.count(),0)
  await model.connect(page)
  // Pressing it again and again leaves nothing behind.
  for(let i=0;i<4;i++)await start.click()
  await input.fill('先放在这里的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  for(let i=0;i<3;i++)await start.click()
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.deepEqual([await list.count(),await blank.count()],[0,1])
  // Choosing a project carries the text there instead of hiding it.
  const folder=join(temp,'周报')
  mkdirSync(folder)
  await button(rail,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await rail.locator('.projectHead.currentProject').waitFor()
  assert.equal(await input.inputValue(),'')
  await start.click()
  await rail.locator('.chatHead.currentProject').waitFor()
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  // S-54. An attachment moves with the text, content included.
  const note=desk.locator('#fileRail .file:not(.adding)')
  await input.evaluate(el=>{
    const data=new DataTransfer()
    data.items.add(new File(['周五前交齐'],'提醒.txt',{type:'text/plain'}))
    el.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
  })
  await note.waitFor()
  await desk.locator('#chooseProject').click()
  await desk.locator('#menu').getByRole('menuitem',{name:'周报'}).click()
  await rail.locator('.projectHead.currentProject').waitFor()
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  await note.locator('.fileOpen').click()
  await desk.locator('#viewer').getByText('周五前交齐').waitFor()
  await page.keyboard.press('Escape')
  await start.click()
  await rail.locator('.chatHead.currentProject').waitFor()
  assert.equal(await input.inputValue(),'')
  assert.equal(await note.count(),0)
  assert.equal(await list.count(),0)
  // An unsent draft is not a search result.
  await button(rail,'搜索会话').click()
  await rail.locator('#findSessions').fill('先放在')
  await rail.getByText('未找到会话',{exact:true}).waitFor()
  await page.keyboard.press('Escape')
  for(let i=1;i<=7;i++){
    await say(page,'第 '+i+' 件事')
    await target('第 '+i+' 件事').waitFor()
    await start.click()
    await blank.waitFor()
  }
  assert.deepEqual(await titles(),[7,6,5,4,3].map(i=>'第 '+i+' 件事'))
  await shot(page,'sessions-quota')
  assert.equal(await rail.locator('.chatHead').evaluate(chat=>!!(chat.compareDocumentPosition(
    document.querySelector('#projects .projectHead'))&Node.DOCUMENT_POSITION_PRECEDING)),true)
  await button(rail,'展开其余 2 个会话').click()
  assert.equal(await list.count(),7)
  await button(rail,'收起').click()
  assert.equal(await list.count(),5)
  // A task finishing out of sight leaves a mark until its conversation is opened.
  await say(page,'慢慢整理',false)
  await target('慢慢整理').getByText('执行中').waitFor()
  await start.click()
  await blank.waitFor()
  while(!model.waiting())await new Promise(resolve=>setTimeout(resolve,50))
  model.release()
  await target('慢慢整理').locator('.unread').waitFor({timeout:9000})
  await target('慢慢整理').locator('.session').click()
  await target('慢慢整理').locator('.unread').waitFor({state:'hidden'})
  // Two presses of Escape stop the task. One does not.
  await say(page,'再慢一点',false)
  await desk.locator('#stop').waitFor()
  await input.press('Escape')
  await desk.locator('#toast').filter({hasText:'再按一次 Esc'}).waitFor()
  assert.ok(await desk.locator('#stop').isVisible())
  await input.press('Escape')
  await desk.locator('#phase').filter({hasText:'已终止'}).waitFor()
  // Archive needs no dialog and can be undone.
  await target('第 7 件事').locator('.rowMenu').press('Enter')
  await page.locator('#projectMenu').getByRole('menuitem',{name:'归档',exact:true}).click()
  await target('第 7 件事').waitFor({state:'hidden'})
  const overlap=await desk.locator('#toast').evaluate(toast=>{
    const a=toast.getBoundingClientRect(),b=document.getElementById('composer').getBoundingClientRect()
    return a.bottom>b.top&&a.top<b.bottom
  })
  assert.equal(overlap,false)
  await shot(page,'sessions-undo')
  await button(desk.locator('#toast'),'撤销').click()
  await desk.locator('#toast').filter({hasText:'已恢复会话'}).waitFor()
  await target('第 7 件事').waitFor()
  // A double click renames, also when the first click switches conversation.
  await target('第 6 件事').locator('.session').dblclick()
  await desk.locator('#organizer input').fill('   ')
  assert.equal(await button(desk.locator('#organizer'),'保存').isDisabled(),true)
  await desk.locator('#organizer input').fill('改过的名字')
  assert.equal(await button(desk.locator('#organizer'),'保存').isDisabled(),false)
  await desk.locator('#organizer input').press('Enter')
  await target('改过的名字').waitFor()
  // Dragging freezes the order on screen, then keeps it across a restart.
  const before=await titles()
  await target(before[2]).locator('.session').dragTo(target(before[0]).locator('.session'),{targetPosition:{x:60,y:3}})
  const moved=[before[2],before[0],before[1],...before.slice(3)]
  await page.waitForFunction(first=>document.querySelector('#projects .sessionRow .truncate').textContent===first,moved[0])
  assert.deepEqual(await titles(),moved)
  // The same keys work from the page and from the rail.
  await input.focus()
  await page.keyboard.press(mod+'+Alt+KeyK')
  await rail.locator('#findSessions:focus').waitFor()
  await page.keyboard.press('Escape')
  await button(rail,'视图选项').click()
  await page.locator('#projectMenu').getByRole('menuitemradio',{name:'仅显示已归档',exact:true}).click()
  await rail.locator('.emptyNav').filter({hasText:'暂无归档会话'}).waitFor()
  await start.click()
  await blank.waitFor()
  await target(moved[0]).locator('.session').click()
  await blank.waitFor({state:'hidden'})
  await page.keyboard.press(mod+'+Alt+KeyN')
  await blank.waitFor()
  await input.focus()
  await page.keyboard.press(mod+'+Slash')
  await desk.locator('#organizer').getByText('分叉会话').waitFor()
  await shot(page,'sessions-keys')
  await page.keyboard.press(mod+'+Slash')
  await desk.locator('#organizer').waitFor({state:'hidden'})
  await page.close()
  down()
  const fresh=await launch(),next=await openApp(fresh)
  await fresh.locator('#projects .sessionRow').nth(4).waitFor()
  // The open row is listed beside the quota of five.
  assert.deepEqual((await fresh.locator('#projects .sessionRow .truncate').allInnerTexts()).slice(0,5),moved.slice(0,5))
  await fresh.locator('#projects .projectAdd').press('Enter')
  await next.locator('#toast').filter({hasText:'已找回'}).waitFor()
  assert.equal(await next.locator('#input').inputValue(),'先放在这里的草稿')
  assert.deepEqual([errors,outside],[[],[]])
})

// R-12. The stop button works as soon as the message is accepted, and Escape has to work with it.
// The page is then still finishing the send, so hold its next read of the list to stay in that moment.
test('S-36 / two presses of Escape stop a task from the moment the stop button can be used',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  const input=desk.locator('#input'),stop=desk.locator('#stop:enabled'),phase=desk.locator('#phase')
  const hint=desk.locator('#toast').filter({hasText:'再按一次 Esc'})
  const stops=[]
  await page.route('**/api/service',route=>{
    const sent=route.request().postDataJSON()
    if(sent.operation==='stop')stops.push(sent.input.task)
    return route.fallback()
  })
  const sending=async text=>{
    let submitted=false
    const read=await hold(page,'service',sent=>{
      if(sent.operation==='submit')submitted=true
      return submitted&&sent.operation==='list'
    })
    await say(page,text,false)
    await read.held
    await stop.waitFor()
    // Settings stay locked until the send has finished, so this is the moment under test.
    assert.equal(await desk.locator('#permissions').isDisabled(),true)
    return read
  }
  await say(page,'先记一件事')
  await stop.waitFor({state:'hidden'})
  // Both presses arrive before the send has finished.
  let read=await sending('慢慢写第一份')
  await input.press('Shift+Escape')
  assert.equal(await hint.isVisible(),false)
  await input.press('Escape')
  await hint.waitFor()
  assert.ok(await stop.isVisible())
  assert.deepEqual(stops,[])
  await input.press('Escape')
  await expectSoon(()=>stops.length===1)
  read.release()
  await phase.filter({hasText:'已终止'}).waitFor()
  await stop.waitFor({state:'hidden'})
  // The first press arrives before the send has finished and the second one after it.
  read=await sending('慢慢写第二份')
  await input.press('Escape')
  await hint.waitFor()
  read.release()
  await desk.locator('#permissions:enabled').waitFor()
  assert.ok(await stop.isVisible())
  assert.equal(stops.length,1)
  await input.press('Escape')
  await phase.filter({hasText:'已终止'}).waitFor()
  assert.equal(new Set(stops).size,2)
  // A question waits for an answer. Escape neither answers it nor stops the task.
  read=await sending('分步写一份通知')
  read.release()
  await desk.locator('#ask').getByText('这份通知发给谁？').waitFor()
  await input.press('Escape')
  await input.press('Escape')
  assert.equal(await hint.isVisible(),false)
  assert.ok(await stop.isVisible())
  assert.equal(stops.length,2)
  assert.deepEqual([errors,outside],[[],[]])
})

// R-25. The page refuses nothing it can take a moment later. Each case holds one read, so the paste
// always lands while the page is still settling.
test('S-54 / files pasted while the page is settling wait for it and stay with that conversation',
  {timeout:90000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  const rail=page.locator('#projects'),start=page.locator('#newSession'),input=desk.locator('#input')
  const files=desk.locator('#fileRail .file:not(.adding)'),adding=desk.locator('#fileRail .adding')
  const ready=desk.locator('#add:enabled'),current=()=>desk.locator('body').evaluate(()=>session)
  const stored=[]
  await page.route('**/api/service',route=>{
    const sent=route.request().postDataJSON()
    if(sent.operation==='attach')stored.push([sent.input.session,sent.input.name])
    return route.fallback()
  })
  const paste=name=>input.evaluate((el,name)=>{
    const data=new DataTransfer()
    data.items.add(new File(['周五前交齐'],name,{type:'text/plain'}))
    el.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
  },name)
  await input.fill('先放在这里的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  const chat=await current(),folder=join(temp,'周报')
  mkdirSync(folder)
  await button(rail,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await rail.locator('.projectHead.currentProject').waitFor()
  await ready.waitFor()
  const project=await current()
  assert.notEqual(project,chat)
  // The old conversation is still on screen. Its file must not turn up in the one that opens next.
  let read=await hold(page,'service',sent=>sent.operation==='list')
  await start.click()
  await read.held
  await paste('留在原处.txt')
  await adding.filter({hasText:'留在原处.txt'}).waitFor()
  read.release()
  await ready.waitFor()
  await desk.locator('#toast').filter({hasText:'未添加完的附件没有保留'}).waitFor()
  assert.equal(await current(),chat)
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.deepEqual([await files.count(),await adding.count(),stored],[0,0,[]])
  // The new conversation is on screen, and the page is still reading the list behind it.
  await rail.locator('.projectAdd').press('Enter')
  await rail.locator('.projectHead.currentProject').waitFor()
  await ready.waitFor()
  assert.equal(await current(),project)
  let opened=false
  read=await hold(page,'service',sent=>{
    if(sent.operation==='snapshot'&&sent.input.session===chat)opened=true
    return opened&&sent.operation==='list'
  })
  await start.click()
  await read.held
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.equal(await desk.locator('#add').isDisabled(),true)
  await paste('提醒.txt')
  await adding.filter({hasText:'提醒.txt'}).waitFor()
  assert.deepEqual(stored,[])
  read.release()
  await files.filter({hasText:'提醒.txt'}).waitFor()
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.deepEqual(stored,[[chat,'提醒.txt']])
  // A file pasted during a send belongs to the next message, not to the one on its way.
  let submitted=false
  read=await hold(page,'service',sent=>{
    if(sent.operation==='submit')submitted=true
    return submitted&&sent.operation==='list'
  })
  await say(page,'慢慢整理一下',false)
  await read.held
  await paste('下一条.txt')
  await adding.filter({hasText:'下一条.txt'}).waitFor()
  read.release()
  await files.filter({hasText:'下一条.txt'}).waitFor()
  assert.equal(await files.count(),1)
  assert.deepEqual(stored[1],[chat,'下一条.txt'])
  const sent=desk.locator('#record [data-kind=accepted]')
  assert.deepEqual([await sent.getByText('提醒.txt').count(),await sent.getByText('下一条.txt').count()],[1,0])
  await expectSoon(()=>model.waiting()===1)
  model.release()
  await desk.locator('#record [data-kind=answer]').waitFor()
  // Two rapid pastes while settling must keep FIFO order and share the real room budget
  // (waiting entries from the second paste must not eat the first batch's room).
  let batchSubmitted=false
  read=await hold(page,'service',sent=>{
    if(sent.operation==='submit')batchSubmitted=true
    return batchSubmitted&&sent.operation==='list'
  })
  const pasteMany=names=>input.evaluate((el,names)=>{
    const data=new DataTransfer()
    for(const name of names)data.items.add(new File(['周五前交齐'],name,{type:'text/plain'}))
    el.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
  },names)
  await say(page,'慢慢再整理一轮',false)
  await read.held
  await pasteMany(['批1-1.txt','批1-2.txt','批1-3.txt','批1-4.txt','批1-5.txt','批1-6.txt'])
  await pasteMany(['批2-1.txt','批2-2.txt','批2-3.txt','批2-4.txt','批2-5.txt','批2-6.txt'])
  await adding.filter({hasText:'批2-6.txt'}).waitFor()
  read.release()
  await desk.locator('#banner').filter({hasText:'批2-5.txt'}).waitFor()
  await desk.locator('#banner').filter({hasText:'批2-6.txt'}).waitFor()
  await files.nth(9).waitFor()
  await adding.first().waitFor({state:'detached'})
  assert.equal(await files.count(),10)
  const kept=(await files.locator('.fileFacts b').allTextContents()).sort()
  assert.deepEqual(kept,['批1-1.txt','批1-2.txt','批1-3.txt','批1-4.txt','批1-5.txt','批1-6.txt',
    '批2-1.txt','批2-2.txt','批2-3.txt','批2-4.txt'])
  await expectSoon(()=>model.waiting()===1)
  model.release()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

test('S-44 S-38 / a running task shows its to-do list, asks and continues with the answer',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  await say(page,'分步写一份通知',false)
  const ask=desk.locator('#ask'),send=button(ask,'回答并继续')
  await ask.getByText('这份通知发给谁？').waitFor()
  await ask.locator('.askCounter').filter({hasText:'反例'}).first().waitFor()
  await desk.locator('#todoCount').filter({hasText:'待办 0/2'}).waitFor()
  await desk.locator('#todoNow').filter({hasText:'核对收件人'}).waitFor()
  await page.locator('#projects .sessionRow').getByText('等你回答').waitFor()
  // No approval is offered for a question, and an incomplete answer cannot be sent.
  assert.equal(await desk.locator('#confirm').isVisible(),false)
  assert.equal(await send.isDisabled(),true)
  // D-87. Single-select in stepper mode picks option 2 and auto-advances to question 2.
  await ask.getByText('各组负责人').click()
  assert.equal(await send.isDisabled(),true)
  await ask.getByText('还有什么必须写上？').waitFor()
  await ask.locator('textarea:visible').fill('写上集合时间')
  assert.equal(await send.isDisabled(),false)
  await button(ask,'全部展开').click()
  await ask.getByText('这份通知发给谁？').waitFor()
  await desk.locator('#todos summary').click()
  await shot(page,'question')
  await button(ask,'分步查看').click()
  await ask.locator('.askStep').first().click()
  await ask.getByText('这份通知发给谁？').waitFor()
  await checkGeometry(page,702,587)
  assert.equal(await send.isVisible(),true)
  // The way to stop the task stays inside the window beside an open question.
  assert.equal(await desk.locator('#stop').evaluate(b=>b.getBoundingClientRect().bottom<=innerHeight),true)
  await shot(page,'question-702')
  // With the list folded, the question takes the room back and the stop button still stays inside.
  await desk.locator('#todos summary').click()
  assert.equal(await desk.locator('#stop').evaluate(b=>b.getBoundingClientRect().bottom<=innerHeight),true)
  assert.equal(await ask.evaluate(el=>el.querySelector('.askRow').getBoundingClientRect().bottom<=
    el.querySelector('.askBody').getBoundingClientRect().bottom+1),true)
  await shot(page,'question-702-folded')
  await desk.locator('#todos summary').click()
  await checkGeometry(page,390,844)
  assert.equal(await desk.locator('body').evaluate(b=>b.scrollWidth<=b.clientWidth),true)
  await shot(page,'question-390')
  await checkGeometry(page,1360,820)
  await send.click()
  await desk.locator('[data-kind=answered].interviewReceipt').filter({hasText:'各组负责人'}).waitFor()
  await desk.locator('#stop').waitFor({state:'hidden'})
  assert.equal(await ask.isVisible(),false)
  assert.equal(await desk.locator('[data-kind=answer]').count(),1)
  // The unfinished list says so instead of pretending the work is complete.
  await desk.locator('#todoNow').filter({hasText:'仍有未完成的项'}).waitFor()
  await shot(page,'question-answered')
  assert.deepEqual([errors,outside],[[],[]])
})

// After a resize, headless Chrome on macOS keeps a window lower than the page. Clicks below it miss the frame.
async function fitWindow(page){
  if(process.platform!=='darwin')return
  const session=await page.context().newCDPSession(page)
  const {windowId}=await session.send('Browser.getWindowForTarget'),{width,height}=page.viewportSize()
  // The outer height includes about 88 pixels that the page does not get.
  await session.send('Browser.setWindowBounds',{windowId,bounds:{width,height:height+120}})
  await session.detach()
}
// S-54 to S-57, R-25. Real pictures through paste, drop and the file chooser, in the sandboxed page.
test('S-54 S-55 S-56 S-57 / pictures and text files stay with the draft, reach a model that can see, and stay readable',
  {timeout:240000},async t=>{
  const app1=(jpeg,text)=>Buffer.concat([jpeg.subarray(0,2),Buffer.from([0xff,0xe1,0,text.length+2]),Buffer.from(text),jpeg.subarray(2)])
  const {launch,down,errors,outside,temp}=await entry(t)
  const page=await launch(),model=await loopbackModel(t)
  await openApp(page)
  await model.connect(page,[{id:'eyes',name:'看图模型',contextWindow:131072,maxTokens:8192,input:['text','image'],maxImageDimension:4096}])
  const desk=app(page)
  const rail=desk.locator('#fileRail'),cards=rail.locator('.file:not(.adding)'),notice=desk.locator('#message')
  const draw=(width,height,type)=>page.evaluate(([width,height,type])=>{
    const canvas=document.createElement('canvas'),c=canvas.getContext('2d')
    canvas.width=width;canvas.height=height
    c.fillStyle='#f4efe6';c.fillRect(0,0,width,height)
    c.fillStyle='#b5281c';c.fillRect(width*.1,height*.15,width*.35,height*.3)
    c.fillStyle='#286247';c.fillRect(width*.5,height*.55,width*.4,height*.25)
    return canvas.toDataURL(type).split(',')[1]
  },[width,height,type]).then(text=>Buffer.from(text,'base64'))
  const hand=(kind,files,text)=>desk.locator('#input').evaluate((input,[kind,files,text])=>{
    const data=new DataTransfer()
    for(const [name,type,body] of files)data.items.add(new File([Uint8Array.from(atob(body),c=>c.charCodeAt(0))],name,{type}))
    if(text)data.setData('text/plain',text)
    if(kind==='paste')input.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
    else for(const name of kind)input.dispatchEvent(new DragEvent(name,{dataTransfer:data,bubbles:true,cancelable:true}))
  },[kind,files.map(([name,type,body])=>[name,type,Buffer.from(body).toString('base64')]),text])
  const route=async(name)=>{
    await desk.locator('#model').click()
    await choose(page,name)
    await models(page).waitFor({state:'hidden'})
  }
  const settled=async count=>{
    await cards.nth(count-1).waitFor()
    await cards.nth(count).waitFor({state:'detached'})
    await desk.locator('#fileRail:not(:has(.adding))').waitFor()
    assert.equal(await cards.count(),count)
  }
  // S-54. Paste a screenshot, choose a log, then drop a photo that still carries its origin.
  const shotFile=await draw(900,600,'image/png')
  await desk.locator('#input').fill('对照截图和日志，哪里不一致？')
  await hand('paste',[['截图.png','image/png',shotFile]])
  await settled(1)
  await rail.locator('img').waitFor()
  const chooser=page.waitForEvent('filechooser')
  await desk.locator('#add').click()
  await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
  writeFileSync(join(temp,'run.log'),'09:59 等待\n10:10 开始\n')
  await (await chooser).setFiles(join(temp,'run.log'))
  await settled(2)
  await hand(['dragenter'],[['x.png','image/png',shotFile]])
  await desk.getByText('松开即可添加').waitFor()
  await shot(page,'attachments-drop')
  const photo=app1(await draw(2600,1900,'image/jpeg'),'Exif\0\0SECRET_PLACE')
  await hand(['drop'],[['照片.jpg','image/jpeg',photo]])
  await settled(3)
  assert.equal(await desk.locator('#dropHint').isVisible(),false)
  assert.match(await cards.nth(2).innerText(),/照片\.jpg[\s\S]*已处理/)
  assert.match(await cards.nth(2).locator('.fileOpen').getAttribute('title'),/已缩小，并去除附加信息/)
  assert.equal(await desk.locator('#input').inputValue(),'对照截图和日志，哪里不一致？')

  // S-57. Each refusal names its reason. Words and earlier attachments stay.
  await hand(['drop'],[['压缩包.png','image/png','PK\u0003\u0004\u0000zip'],['坏图.png','image/png',shotFile.subarray(0,400)],
    ['空.txt','text/plain',''],['长.log','text/plain','x'.repeat(300*1024)]])
  await notice.filter({hasText:'长.log'}).waitFor()
  const reasons=await notice.innerText()
  assert.match(reasons,/「压缩包\.png」只支持/)
  assert.match(reasons,/「坏图\.png」内容为空或不完整/)
  assert.match(reasons,/「空\.txt」内容为空/)
  assert.match(reasons,/「长\.log」超出上限/)
  await settled(3)
  await button(desk,'关闭').first().click()
  // A document program offers words and a picture. The words are what was copied.
  await hand('paste',[['image.png','image/png',shotFile]],'表格里的文字')
  await settled(3)

  // The original opens from the keyboard and Escape returns to it.
  const viewer=desk.locator('#viewer')
  await cards.first().locator('.fileOpen').press('Enter')
  await viewer.locator('img').waitFor()
  assert.deepEqual(await viewer.locator('img').evaluate(i=>[i.naturalWidth,i.naturalHeight]),[900,600])
  await shot(page,'attachments-viewer')
  await page.keyboard.press('Escape')
  await viewer.waitFor({state:'hidden'})
  assert.equal(await cards.first().locator('.fileOpen').evaluate(b=>b===document.activeElement),true)
  await cards.nth(1).locator('.fileOpen').click()
  await viewer.getByText('10:10 开始').waitFor()
  await button(viewer,'关闭预览').click()

  // S-55. A model that cannot see is explained before sending. Nothing is dropped silently.
  await route('回环模型')
  await desk.getByText('当前模型不支持图片，请换用支持图片的模型或移除图片。').waitFor()
  assert.equal(await desk.locator('#send').isDisabled(),true)
  for(const [width,height] of [[1440,900],[702,587],[390,844]]){
    await checkGeometry(page,width,height)
    const box=await desk.locator('#composer').evaluate(c=>{
      const all=['#fileRail','#fileNote','#input','#buttons'].map(q=>c.querySelector(q).getBoundingClientRect())
      return {order:all.every((b,i)=>!i||b.top>=all[i-1].bottom-1),inside:all.every(b=>b.left>=c.getBoundingClientRect().left-1&&b.right<=c.getBoundingClientRect().right+1),
        visible:c.getBoundingClientRect().bottom<=innerHeight+1}
    })
    assert.deepEqual(box,{order:true,inside:true,visible:true})
    assert.equal(await rail.getByRole('button',{name:/^移除 /}).count(),3)
    await shot(page,'attachments-draft-'+width)
  }
  await page.setViewportSize({width:1024,height:768})
  // S-54. A restart keeps the draft and its attachments, not only the words.
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await page.reload()
  await page.locator('#layout').waitFor()
  await openApp(page)
  await settled(3)
  assert.equal(await desk.locator('#input').inputValue(),'对照截图和日志，哪里不一致？')
  await cards.nth(2).locator('img').waitFor()
  await route('看图模型')
  await desk.locator('#fileNote').waitFor({state:'hidden'})
  assert.equal(model.bodies.length,0)
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').waitFor()
  assert.equal(await rail.isVisible(),false)
  const content=model.bodies[0].messages.findLast(m=>m.role==='user').content
  assert.match(content[0].text,/哪里不一致？\n\n附件「run\.log」\n```\n09:59 等待\n10:10 开始\n```$/)
  const pictures=content.filter(p=>p.type==='image_url').map(p=>p.image_url.url.split(',').map((x,i)=>i?Buffer.from(x,'base64'):x))
  assert.deepEqual(pictures.map(p=>p[0]),['data:image/png;base64','data:image/jpeg;base64'])
  assert.deepEqual(pictures[0][1],shotFile)
  assert.equal(pictures[1][1].includes('SECRET_PLACE'),false)
  assert.ok(pictures[1][1].length<3584*1024)

  // S-56. The conversation and the trajectory show the same three attachments.
  const mine=desk.locator('#record [data-kind=accepted] .file')
  assert.equal(await mine.count(),3)
  assert.match(await mine.first().innerText(),/截图\.png\s+\d+ (B|KB)/)
  await mine.first().locator('img').waitFor()
  for(const [width,height] of [[1440,900],[702,587]]){
    await checkGeometry(page,width,height)
    await desk.locator('#record [data-kind=accepted]').evaluate(e=>e.scrollIntoView({block:'start'}))
    await mine.nth(2).locator('img').waitFor()
    assert.equal(await mine.first().locator('.fileFace').evaluate(f=>f.firstElementChild.clientHeight<=f.clientHeight),true)
    await shot(page,'attachments-chat-'+width)
  }
  await desk.locator('#traceTab').click()
  const line=desk.locator('#evidence tr').filter({hasText:'哪里不一致'}).first()
  assert.equal(await line.locator('.file').count(),3)
  await line.locator('img').first().waitFor()
  await shot(page,'attachments-trace-702')
  await line.locator('.fileOpen').first().click()
  await viewer.locator('img').waitFor()
  await button(viewer,'关闭预览').click()
  await page.setViewportSize({width:1440,height:900})
  await line.locator('.tag').click()
  await desk.locator('#detailBody').getByText(/image\/png · /).waitFor()
  await shot(page,'attachments-trace-1440')
  await desk.locator('#chatTab').click()
  await page.setViewportSize({width:1024,height:768})
  await fitWindow(page)

  // A picture alone is a message too. Removing one deletes only that one.
  await hand('paste',[['一.png','image/png',shotFile],['二.gif','image/gif',Buffer.from('R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7','base64')]])
  await settled(2)
  assert.match(await cards.nth(1).locator('.fileOpen').getAttribute('title'),/动图只取第一帧/)
  await button(cards.first(),'移除 一.png').click()
  await settled(1)
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(JSON.stringify(model.bodies[1].messages).split('"image_url":{').length-1,3)

  // R-10, R-25. Another model gets the words and the names, never the pictures.
  await route('回环模型',true)
  await desk.locator('#input').fill('换个模型总结')
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').nth(2).waitFor()
  const last=JSON.stringify(model.bodies[2].messages)
  assert.equal(last.includes('base64'),false)
  assert.match(last,/附件未转交：截图\.png、run\.log、照片\.jpg/)
  // S-56, D-39. Delete one sent picture from a branch. The original conversation shows it too.
  const sentCard=name=>desk.locator('#record [data-kind=accepted] .file').filter({hasText:name})
  await sentCard('截图.png').locator('.fileOpen').click()
  await viewer.locator('img').waitFor()
  await button(viewer,'删除内容').click()
  assert.equal(await button(viewer,'取消').evaluate(b=>b===document.activeElement),true)
  for(const [width,height] of [[1440,900],[702,587],[390,844]]){
    await checkGeometry(page,width,height)
    assert.equal(await viewer.evaluate(v=>{
      const box=v.getBoundingClientRect(),rows=['.row','#eraseAsk','#viewerBody'].map(q=>v.querySelector(q).getBoundingClientRect())
      return rows.every((r,i)=>r.height>0&&r.left>=box.left&&r.right<=box.right+1&&(!i||r.top>=rows[i-1].bottom-1))&&
        box.top>=0&&box.bottom<=innerHeight&&v.querySelector('#eraseYes').getBoundingClientRect().right<=box.right
    }),true)
    await shot(page,'attachments-erase-'+width)
  }
  await page.setViewportSize({width:1024,height:768})
  await button(viewer,'取消').click()
  assert.equal(await desk.locator('#eraseAsk').isVisible(),false)
  await page.keyboard.press('Escape')
  await viewer.waitFor({state:'hidden'})
  await sentCard('截图.png').locator('.fileOpen').waitFor()
  const origin=await desk.locator('#title').innerText()
  await button(desk.locator('#record'),'在新对话中分支').last().click()
  await desk.locator('#title').filter({hasText:'分支'}).waitFor()
  await sentCard('截图.png').locator('.fileOpen').click()
  await button(viewer,'删除内容').click()
  await button(viewer,'删除').click()
  await viewer.waitFor({state:'hidden'})
  await sentCard('截图.png').getByText('内容已删除').waitFor()
  assert.equal(await sentCard('截图.png').locator('button').count(),0)
  assert.equal(await sentCard('run.log').locator('.fileOpen').count(),1)
  await page.locator('#projects').getByText(origin,{exact:true}).first().click()
  await desk.locator('#title').filter({hasText:/^(?!.*分支)/}).waitFor()
  await sentCard('截图.png').getByText('内容已删除').waitFor()
  await sentCard('照片.jpg').scrollIntoViewIfNeeded()
  await sentCard('照片.jpg').locator('img').waitFor()
  for(const [width,height] of [[1440,900],[702,587]]){
    await checkGeometry(page,width,height)
    await desk.locator('#record [data-kind=accepted]').first().evaluate(e=>e.scrollIntoView({block:'start'}))
    await shot(page,'attachments-erased-'+width)
  }
  await desk.locator('#traceTab').click()
  await desk.locator('#evidence tr').filter({hasText:'哪里不一致'}).first().getByText('内容已删除').waitFor()
  await shot(page,'attachments-erased-trace-702')
  await desk.locator('#chatTab').click()
  await page.setViewportSize({width:1024,height:768})
  // The journal on disk holds references only, and the content is private to the owner.
  const files=readdirSync(join(temp,'home'),{recursive:true}).map(f=>join(temp,'home',f)).filter(f=>statSync(f).isFile())
  const stored=files.filter(f=>f.includes('/attachments/')),journals=files.filter(f=>f.endsWith('.events'))
  assert.equal(stored.length,4)
  assert.equal(stored.filter(f=>statSync(f).size===0).length,1)
  for(const f of stored)assert.equal(statSync(f).mode&0o777,0o600)
  for(const f of journals)assert.ok(statSync(f).size<96*1024)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  down()
})

// D-33, R-24. A project with folded content, links, a large folder and awkward files.
function fileProject(temp){
  const folder=join(temp,'样例项目'),outside=join(temp,'outside')
  const put=(name,body)=>{mkdirSync(join(folder,name,'..'),{recursive:true});writeFileSync(join(folder,name),body)}
  mkdirSync(outside,{recursive:true})
  writeFileSync(join(outside,'outside-secret.md'),'OUTSIDE_TEXT')
  put('src/app/main.ts','// 入口\nexport const limit = 42\nconst name = "会议室"\n')
  put('src/app/page 2.ts','export {}\n')
  put('src/app/page 10.ts','export {}\n')
  put('docs/会议室 说明.md','# 会议室说明\n\n先看 **规则** 和 [链接](https://example.com/away)。\n\n![远程图](https://example.com/pixel.png)\n\n'+
    '<script>window.hacked=1</script>\n\n- 第一项\n  - 内层\n- [x] 完成\n\n| 时间 | 可否 |\n| --- | --- |\n| 10:00 | 否 |\n\n```js\nconst a = 1\n```\n')
  put('docs/pixel.png',Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==','base64'))
  put('docs/archive.zip',Buffer.from([80,75,3,4,0,0,0,0]))
  put('docs/long.log','a'.repeat(2*1024*1024+1))
  put('node_modules/lib/main.ts','x')
  put('.gitignore','*.tmp\n')
  put('scratch.tmp','x')
  for(let i=0;i<420;i++)put('many/file-'+i+'.txt','')
  symlinkSync(outside,join(folder,'away'))
  return {folder,put}
}
async function addFolder(page,folder){
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
}
test('S-50 S-51 / the file list opens one level at a time, refreshes, searches and previews without running anything',
  {timeout:110000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const {folder,put}=fileProject(temp)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await checkGeometry(page,1360,820)
  const panel=await openRightTab(page,'files')
  const filesPane=panel.locator('#filesPane')
  await filesPane.getByText('还没有关联项目').waitFor()
  await button(filesPane,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  const inTree=name=>filesPane.locator('.rpFileTree [role=treeitem]').filter({hasText:name})
  const names=()=>filesPane.locator('.rpFileTree .rpFileName').allTextContents()
  await inTree('docs').waitFor()
  assert.deepEqual(await names(),['docs','many','src','.gitignore','away'])
  await inTree('src').click()
  await inTree('app').waitFor()
  await inTree('app').click()
  await inTree('main.ts').waitFor()
  assert.deepEqual(await names(),['docs','many','src','app','main.ts','page 2.ts','page 10.ts','.gitignore','away'])
  await shot(page,'files-tree')

  // A refresh keeps what is open and shows what is new.
  put('src/app/new.ts','x')
  await button(filesPane,'重新读取').click()
  await inTree('new.ts').waitFor()
  assert.equal(await inTree('app').first().getAttribute('aria-expanded'),'true')
  await filesPane.getByRole('button',{name:/^显示忽略的内容/}).click()
  await inTree('node_modules').waitFor()
  await inTree('scratch.tmp').waitFor()
  assert.equal(await inTree('.git').filter({hasNotText:'.gitignore'}).count(),0)
  await button(filesPane,'收起忽略的内容').click()
  await inTree('node_modules').waitFor({state:'detached'})

  // Links are named, never opened. The keyboard walks the same rows.
  assert.equal(await inTree('away').getAttribute('aria-disabled'),'true')
  await inTree('away').click({force:true})
  assert.equal(await owner.count(),0)
  assert.ok(!(await filesPane.innerText()).includes('outside-secret'))
  await inTree('src').focus()
  await page.keyboard.press('ArrowLeft')
  await inTree('main.ts').waitFor({state:'detached'})
  await page.keyboard.press('ArrowUp')
  await page.keyboard.press('ArrowRight')
  await inTree('file-0.txt').waitFor()
  assert.equal(await inTree('file-').count(),300)
  await filesPane.getByRole('button',{name:/^再显示 120 项/}).click()
  await inTree('file-419.txt').waitFor()
  assert.equal(await inTree('file-').count(),420)
  await inTree('many').click()
  await inTree('file-0.txt').waitFor({state:'detached'})

  const search=filesPane.locator('#rpFileSearch'),found=filesPane.locator('.rpFileFound')
  await search.fill('main')
  await found.first().waitFor()
  assert.deepEqual(await found.locator('.rpFileName>span').allInnerTexts(),['main.ts'])
  await shot(page,'files-search')
  await search.press('Enter')
  await owner.getByRole('heading',{name:'main.ts'}).waitFor()
  assert.equal(await owner.locator('.fileCode pre').last().textContent(),'// 入口\nexport const limit = 42\nconst name = "会议室"\n')
  assert.equal(await owner.locator('.code-comment').innerText(),'// 入口')
  assert.deepEqual(await owner.locator('.code-word').allInnerTexts(),['export','const','const'])
  await shot(page,'files-code')
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await search.fill('app')
  await found.filter({hasText:/^app/}).click()
  await inTree('main.ts').waitFor()
  assert.equal(await search.inputValue(),'')
  await search.fill('没有这个')
  await filesPane.getByText(/^没有匹配的文件/).waitFor()
  await search.press('Escape')
  await inTree('docs').waitFor()
  assert.equal(await panel.isVisible(),true)

  await inTree('docs').click()
  await inTree('说明.md').click()
  await owner.locator('.fileProse h3').filter({hasText:'会议室说明'}).waitFor()
  const prose=owner.locator('.fileProse')
  assert.match(await prose.innerText(),/<script>window\.hacked=1<\/script>/)
  assert.equal(await prose.locator('a,script,img,iframe').count(),0)
  assert.equal(await prose.locator('td').first().innerText(),'10:00')
  assert.equal(await prose.locator('li li').innerText(),'内层')
  assert.equal(await page.evaluate(()=>window.hacked),undefined)
  await shot(page,'files-markdown')
  await button(owner,'查看原文').click()
  assert.match(await owner.locator('.fileCode').innerText(),/!\[远程图\]/)
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await inTree('pixel.png').click()
  const picture=owner.locator('.fileImage img')
  await picture.waitFor()
  assert.equal(await picture.evaluate(async img=>{await img.decode();return img.naturalWidth}),1)
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  for(const [name,why] of [['archive.zip',/二进制文件/],['long.log',/文件过大.*2\.0 MB/]]){
    await inTree(name).click()
    await owner.getByText(why).waitFor()
    assert.equal(await owner.locator('.fileCode').count(),0)
    await page.keyboard.press('Escape')
    await owner.waitFor({state:'hidden'})
  }

  // The owner's usual small pane.
  await checkGeometry(page,702,587)
  await shot(page,'files-tree-702')
  await inTree('说明.md').click()
  await prose.waitFor()
  await checkGeometry(page,702,587,true)
  await shot(page,'files-markdown-702')
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-51 S-52 S-53 / a mention carries only a place, and a missing folder explains itself',
  {timeout:110000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t)
  const {folder}=fileProject(temp)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await addFolder(page,folder)
  await model.connect(page)
  await say(page,'先记下交接安排')
  await button(page.locator('#projects'),'在「样例项目」新建会话').press('Enter')
  await desk.locator('#intro').waitFor()
  await desk.locator('#projectLabel').filter({hasText:'样例项目'}).waitFor()
  const input=desk.locator('#input'),option=desk.locator('#suggestions [role=option]')
  await input.fill('看看 @mai')
  await option.filter({hasText:'main.ts'}).waitFor()
  await shot(page,'files-mention')
  await input.press('Enter')
  assert.equal(await input.inputValue(),'看看 @src/app/main.ts ')
  // Tab walks into folders, Enter takes the place. A name with a space is quoted.
  await input.pressSequentially('@doc')
  await option.filter({hasText:'docs/'}).first().waitFor()
  await input.press('Tab')
  await option.filter({hasText:'会议室 说明.md'}).waitFor()
  assert.equal(await input.inputValue(),'看看 @src/app/main.ts @docs/')
  await input.pressSequentially('会议')
  await desk.locator('#suggestions [aria-selected=true]').filter({hasText:'会议室 说明.md'}).waitFor()
  await input.press('Enter')
  assert.equal(await input.inputValue(),'看看 @src/app/main.ts @"docs/会议室 说明.md" ')
  // The same menu still quotes another conversation.
  await input.pressSequentially('@')
  await option.filter({hasText:'src/'}).first().waitFor()
  await option.filter({hasText:'对话摘录'}).first().waitFor()
  assert.equal(await option.filter({hasText:'选择材料'}).count(),0)
  await input.press('Escape')
  await input.press('Backspace')
  const rpanel=await openRightTab(page,'files')
  const tree=rpanel.locator('#filesPane .rpFileTree [role=treeitem]')
  await tree.filter({hasText:'src'}).hover()
  await rpanel.getByRole('button',{name:'引用 src',exact:true}).click()
  const text='看看 @src/app/main.ts @"docs/会议室 说明.md" @src/ '
  await page.waitForFunction(()=>true)
  assert.equal(await input.inputValue(),text)
  await page.locator('#collapseProjectPanel').click()
  await say(page,text)
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'下载会话日志'}).click()
  const download=page.waitForEvent('download')
  await button(owner,'下载 JSON').click()
  const log=readFileSync(await (await download).path(),'utf8')
  assert.ok(log.includes('@src/app/main.ts'))
  assert.doesNotMatch(log,/入口|limit = 42|window\.hacked/)
  // Contents are only for the owner's page. The sandboxed page cannot ask for them.
  const signed=desk.locator('body')
  assert.equal(await signed.evaluate(()=>Longe.service('preview',{session,node:'0'.repeat(32)}).catch(e=>e.message)),'DENIED')
  assert.equal(await signed.evaluate(()=>Longe.service('files',{session,node:'src/app'}).catch(e=>e.message)),'BAD_INPUT')

  await page.close()
  down()
  const fresh=await launch(),next=await openApp(fresh),sheet=dialog(fresh),files=fresh.locator('#filesPane')
  await fresh.locator('#projects .session').first().click()
  await next.locator('#record [data-kind=accepted]').first().waitFor()
  await openRightTab(fresh,'files')
  // D-87. Bound project folders survive restarts without re-prompting.
  await files.locator('[role=treeitem]').filter({hasText:'src'}).waitFor()
  // Moving the folder away on disk immediately explains itself and allows re-selecting the real folder.
  renameSync(folder,folder+'-搬走')
  await button(files,'重新读取').click()
  await files.getByText(/不在原来的位置/).waitFor()
  assert.equal(await files.locator('[role=treeitem]').count(),0)
  await shot(fresh,'files-closed')
  await button(files,'选择目录').click()
  await sheet.getByLabel('项目文件夹',{exact:true}).fill(join(temp,'outside'))
  await button(sheet,'使用这个文件夹').click()
  await sheet.getByText(/一个会话只关联一个项目/).waitFor()
  await shot(fresh,'files-choose')
  renameSync(folder+'-搬走',folder)
  await sheet.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(sheet,'使用这个文件夹').click()
  await sheet.waitFor({state:'hidden'})
  await files.locator('[role=treeitem]').filter({hasText:'src'}).waitFor()
  renameSync(folder,folder+'-搬走')
  await button(files,'重新读取').click()
  await files.getByText(/不在原来的位置/).waitFor()
  renameSync(folder+'-搬走',folder)
  await button(files,'重新读取').click()
  await files.locator('[role=treeitem]').filter({hasText:'src'}).waitFor()
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-40 S-41 S-43 / project tools default to ask, support Cindy 4 tiers before and after binding, and rebind folder on restart',
  {timeout:150000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t)
  const folder=join(temp,'通知项目')
  mkdirSync(folder)
  const file=join(folder,'notice.md')
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  let page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  let owner=dialog(page)
  const mode=desk.locator('#mode')
  const pickMode=async id=>{
    await desk.locator('#permissions').click()
    await access(page).locator(`.apRow[data-mode="${id}"]`).click()
    await access(page).waitFor({state:'hidden'})
  }
  // D-40. Even before binding a project, the permission trigger defaults to 默认权限 and switches cleanly.
  await mode.filter({hasText:'默认权限'}).waitFor()
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode=plan]').waitFor()
  assert.equal(await access(page).locator('.apRow').count(),4)
  await clickBackdrop(page,access(page))
  await pickMode('plan')
  await mode.filter({hasText:'计划模式'}).waitFor()
  await pickMode('ask')
  await mode.filter({hasText:'默认权限'}).waitFor()
  const chooseFolder=async name=>{
    await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
    await button(owner,name).click()
    await owner.waitFor({state:'hidden'})
  }
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByText(/默认使用「默认权限」/).waitFor()
  await shot(page,'project-default')
  await chooseFolder('添加项目')
  await mode.filter({hasText:'默认权限'}).waitFor()
  // D-40. 允许编辑 (acceptEdits) runs project file reads & edits directly, asking only on commands.
  await pickMode('acceptEdits')
  await mode.filter({hasText:'允许编辑'}).waitFor()
  await say(page,'动手改通知',false)
  await desk.locator('#reason').filter({hasText:'grep'}).waitFor()
  assert.equal(readFileSync(file,'utf8'),'# 通知\n\n上午十点集合。\n')
  await desk.locator('#confirm').click()
  await owner.getByText('没有沙箱').waitFor()
  await button(owner,'批准运行').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  // 完全访问 (full) runs reads, edits and commands directly without asking.
  await pickMode('full')
  await mode.filter({hasText:'完全访问'}).waitFor()
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  await say(page,'再动手全放行',false)
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(readFileSync(file,'utf8'),'# 通知\n\n上午十点集合。\n')
  // Every call is listed. Opening one shows the change or the output.
  const fullTurn=desk.locator('#record details.turnActions').filter({hasText:'3 次工具调用'}).last()
  await fullTurn.locator('> summary').click()
  const calls=fullTurn.locator('.callItem')
  assert.equal(await calls.count(),3)
  await calls.nth(1).locator('summary').click()
  await calls.nth(1).locator('.added').filter({hasText:'上午十点集合。'}).waitFor()
  await calls.nth(2).locator('summary').click()
  await calls.nth(2).locator('pre').filter({hasText:/^1$/}).waitFor()
  await calls.nth(2).getByText('退出码 0').waitFor()
  await shot(page,'project-full')
  await checkGeometry(page,702,587)
  await shot(page,'project-full-702')
  await checkGeometry(page,1360,820)
  // Switch back to 默认权限 (ask) via the Host's Cindy-style 4-tier popover.
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode=ask]').waitFor()
  await shot(page,'project-modes')
  await access(page).locator('.apRow[data-mode=ask]').click()
  await access(page).waitFor({state:'hidden'})
  await mode.filter({hasText:'默认权限'}).waitFor()
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  await say(page,'再动手一次',false)
  await desk.locator('#confirm').filter({hasText:'核对操作'}).waitFor()
  await page.locator('#projects .sessionRow').getByText('等你批准').waitFor()
  assert.match(readFileSync(file,'utf8'),/九点/)
  await desk.locator('#confirm').click()
  await owner.locator('.changeLine.gone').filter({hasText:'上午九点集合。'}).waitFor()
  await owner.locator('.changeLine.came').filter({hasText:'上午十点集合。'}).waitFor()
  await shot(page,'project-approve')
  await fullTexts(owner).click()
  await owner.locator('.after pre').filter({hasText:'上午十点集合。'}).waitFor()
  await button(owner,'批准写入').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#reason').filter({hasText:'grep'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/十点/)
  await desk.locator('#confirm').click()
  await owner.getByText('没有沙箱').waitFor()
  await button(owner,'拒绝').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answer]').nth(2).waitFor()
  // D-49, S-21. A skill works in the mode of the conversation. The default mode still asks for each change.
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  await desk.locator('#input').fill('/定需求')
  await desk.locator('#suggestions [role=option]').filter({hasText:'定需求'}).waitFor()
  await desk.locator('#input').press('Enter')
  await desk.locator('#skillChip').filter({hasText:'定需求'}).waitFor()
  assert.match(await desk.locator('#skillChip').getAttribute('title'),/能不能改文件看当前的访问权限/)
  await say(page,'动手把集合时间定下来',false)
  await desk.locator('#confirm').filter({hasText:'核对操作'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/九点/)
  await shot(page,'skill-approve')
  await desk.locator('#confirm').click()
  await owner.locator('.changeLine.came').filter({hasText:'上午十点集合。'}).waitFor()
  await fullTexts(owner).click()
  await owner.locator('.after pre').filter({hasText:'上午十点集合。'}).waitFor()
  await button(owner,'批准写入').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#reason').filter({hasText:'grep'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/十点/)
  await desk.locator('#confirm').click()
  await owner.getByText('没有沙箱').waitFor()
  await button(owner,'拒绝').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answer]').nth(3).waitFor()
  assert.match(await desk.locator('#record .skillNote').innerText(),/定需求 0\.2\.0/)
  await shot(page,'skill-written')
  // D-87. Both mode and bound project folder survive a restart without re-prompting.
  await page.close()
  down()
  page=await launch();desk=await openApp(page);owner=dialog(page)
  await page.locator('#projects .sessionRow').filter({hasText:'动手改通知'}).locator('button').first().click()
  // The mode label reads 默认权限 before the session arrives, so wait for its record first.
  await desk.locator('#record [data-kind=answer]').nth(3).waitFor()
  await desk.locator('#mode').filter({hasText:'默认权限'}).waitFor()
  assert.equal(await desk.locator('#permissions').getAttribute('data-stale-folder'),'')
  // Only when the folder is genuinely moved on disk does restart mark it stale until re-selected.
  await page.close()
  down()
  renameSync(folder,folder+'-away')
  page=await launch();desk=await openApp(page);owner=dialog(page)
  await page.locator('#projects .sessionRow').filter({hasText:'动手改通知'}).locator('button').first().click()
  await desk.locator('#permissions[data-stale-folder=true]').waitFor()
  await desk.locator('#mode').filter({hasText:'默认权限'}).waitFor()
  renameSync(folder+'-away',folder)
  await desk.locator('#permissions').click()
  await access(page).getByRole('button',{name:'重新选择项目文件夹…'}).click()
  await chooseFolder('使用这个文件夹')
  await desk.locator('#permissions[data-stale-folder=""]').waitFor()
  await desk.locator('#mode').filter({hasText:'默认权限'}).waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

// D-45, R-22, S-41, S-42. Live permission switching during streaming and approval waits,
// immediate effect on pending approvals, review quick-switch approve, and right-panel trigger.
test('D-45 / permission can be changed anytime during active tasks and takes effect immediately',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'随时改权项目')
  mkdirSync(folder)
  const file=join(folder,'notice.md')
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  const owner=dialog(page),mode=desk.locator('#mode')
  const pickMode=async id=>{
    await desk.locator('#permissions').click()
    await access(page).locator(`.apRow[data-mode="${id}"]`).click()
    await access(page).waitFor({state:'hidden'})
  }
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await mode.filter({hasText:'默认权限'}).waitFor()

  // 1) Switch permissions while a task is actively streaming.
  await say(page,'慢慢等一下',false)
  await desk.locator('#stop').waitFor({state:'visible'})
  await desk.locator('#permissions:enabled').waitFor()
  assert.equal(await desk.locator('#stop').isVisible(),true)
  // The task is accepted first. Its request reaches the model a moment later.
  await expectSoon(()=>model.waiting()===1)
  await desk.locator('#permissions').click()
  await access(page).locator('.apNote').filter({hasText:'切换后立即生效，后续操作按新权限执行。'}).waitFor()
  await access(page).locator('.apRow[data-mode=acceptEdits]').click()
  await access(page).waitFor({state:'hidden'})
  await mode.filter({hasText:'允许编辑'}).waitFor()
  model.release()
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  await mode.filter({hasText:'允许编辑'}).waitFor()

  // 2) Waiting on approval: switching via #permissions immediately unblocks allowed actions.
  await pickMode('ask')
  await say(page,'动手改一次',false)
  await desk.locator('#reason').filter({hasText:'notice.md'}).waitFor()
  assert.equal(await desk.locator('#permissions').isDisabled(),false)
  await desk.locator('#permissions').click()
  await access(page).locator('.apNote').filter({hasText:'切换后立即生效，当前待审操作随之放行或拒绝。'}).waitFor()
  await shot(page,'d45-access-popover-waiting')
  await access(page).locator('.apRow[data-mode=acceptEdits]').click()
  await access(page).waitFor({state:'hidden'})
  await mode.filter({hasText:'允许编辑'}).waitFor()
  // Pending edit executed immediately and task advanced to command approval.
  await desk.locator('#reason').filter({hasText:'grep'}).waitFor()
  assert.equal(readFileSync(file,'utf8'),'# 通知\n\n上午十点集合。\n')
  // Upgrading to full while waiting on command immediately executes it and finishes the turn.
  await pickMode('full')
  await mode.filter({hasText:'完全访问'}).waitFor()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()

  // 3) Review modal quick-switch buttons: 允许编辑并批准 & 完全访问并批准 (with Enter guard & dark/compact shots).
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  await pickMode('ask')
  await say(page,'动手用弹窗快捷切',false)
  await desk.locator('#reason').filter({hasText:'notice.md'}).waitFor()
  await desk.locator('#confirm').click()
  await owner.getByRole('heading',{name:'核对文件修改'}).waitFor()
  await button(owner,'允许编辑并批准').waitFor()
  // Enter on confirm quick-switch button must not trigger approval.
  await button(owner,'允许编辑并批准').focus()
  await button(owner,'允许编辑并批准').press('Enter')
  assert.equal(await owner.isVisible(),true)
  assert.match(readFileSync(file,'utf8'),/九点/)
  await shot(page,'d45-review-edit-light')
  await button(owner,'允许编辑并批准').click()
  await owner.waitFor({state:'hidden'})
  await mode.filter({hasText:'允许编辑'}).waitFor()
  await desk.locator('#reason').filter({hasText:'grep'}).waitFor()
  assert.equal(readFileSync(file,'utf8'),'# 通知\n\n上午十点集合。\n')
  // Switch to real dark theme via Host Appearance & Layout before checking command review & dark popover.
  await setTheme(page,true)
  await desk.locator('#confirm').click()
  await owner.getByRole('heading',{name:'核对命令'}).waitFor()
  await button(owner,'完全访问并批准').waitFor()
  await page.waitForTimeout(180)
  await shot(page,'d45-review-cmd-dark')
  await checkGeometry(page,702,587)
  await shot(page,'d45-review-cmd-702')
  await checkGeometry(page,1360,820)
  await button(owner,'完全访问并批准').click()
  await owner.waitFor({state:'hidden'})
  await mode.filter({hasText:'完全访问'}).waitFor()
  assert.equal(await desk.locator('#permissions').getAttribute('data-access'),'full')
  await desk.locator('#record [data-kind=answer]').nth(2).waitFor()

  // 4) Downgrading to 计划模式 via right-panel 会话详情 immediately rejects pending edit and keeps file intact.
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  await pickMode('ask')
  await say(page,'动手但中途切计划',false)
  await desk.locator('#reason').filter({hasText:'notice.md'}).waitFor()
  const infoPanel=await openRightTab(page,'info')
  await button(infoPanel,'切换权限').click()
  await page.waitForTimeout(120)
  await shot(page,'d45-access-popover-dark')
  await access(page).locator('.apRow[data-mode=plan]').click()
  await access(page).waitFor({state:'hidden'})
  await mode.filter({hasText:'计划模式'}).waitFor()
  await desk.locator('#record [data-kind=answer]').nth(3).waitFor()
  assert.equal(readFileSync(file,'utf8'),'# 通知\n\n上午九点集合。\n')
  assert.deepEqual([errors,outside],[[],[]])
})

// S-41. The owner does not read code, and a table row can run past a thousand characters.
test('S-41 / the change in a long file is marked where it is, and both full texts stay at hand',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'决议项目'),file=join(folder,'notice.md')
  mkdirSync(folder)
  const kept='每次改动都写明原因和日期，改前改后都要能查到。'.repeat(24)
  const lines=Array.from({length:330},(_,i)=>`| D-${i+1} | 第 ${i+1} 条照旧执行。 |`)
  lines[199]='| D-200 | '+kept+'第 1203 条办理，每次都要提前说明白。上午九点集合，照着以前定下来的办法执行，见 D-36 的说明。'+kept+' |'
  lines[200]='| D-201 | '+kept+' |'
  const before=lines.join('\n')+'\n',after=before.replace('九点','十点')
  writeFileSync(file,before)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t),answers=desk.locator('#record [data-kind=answer]')
  await checkGeometry(page,1360,820)
  await model.connect(page)
  await addFolder(page,folder)
  const side=mark=>owner.locator('.changeLine.'+mark)
  const review=async(text,title='核对文件修改')=>{
    await say(page,text,false)
    await desk.locator('#confirm').filter({hasText:'核对操作'}).click()
    await owner.getByRole('heading',{name:title,exact:true}).waitFor()
  }
  const decide=async(name,done)=>{
    await button(owner,name).click()
    await owner.waitFor({state:'hidden'})
    if(done)await answers.nth(done-1).waitFor()
  }
  const inView=line=>line.evaluate(el=>{
    const box=el.getBoundingClientRect(),view=el.closest('.ownerBody').getBoundingClientRect()
    return box.top>=view.top&&box.bottom<=view.bottom&&box.left>=view.left&&box.right<=view.right
  })
  await review('动手改通知')
  await owner.getByText('加 1 行，删 1 行',{exact:true}).waitFor()
  await owner.getByRole('heading',{name:'原文第 197 行起',exact:true}).waitFor()
  assert.equal(await owner.locator('.ownerChange').count(),1)
  assert.equal(await owner.locator('.changeLine').count(),8)
  assert.match(await owner.locator('.changeLine').nth(5).innerText(),/^\| D-201 \| .{80,90}…$/)
  for(const dark of [false,true]){
    await page.evaluate(on=>document.querySelector('#layout').classList.toggle('dark',on),dark)
    for(const [width,height] of [[1024,768],[390,844]]){
      await checkGeometry(page,width,height,true)
      for(const [mark,name,tag,word] of [['gone','删','del','九'],['came','加','ins','十']]){
        assert.equal(await side(mark).count(),1)
        assert.ok((await side(mark).innerText()).startsWith(name))
        assert.deepEqual(await side(mark).locator(tag).allInnerTexts(),[word])
        assert.ok(await inView(side(mark).locator(tag)),`${word} is out of view at ${width}`)
      }
      await shot(page,`change-${width}${dark?'-dark':''}`)
    }
  }
  await page.evaluate(()=>document.querySelector('#layout').classList.remove('dark'))
  assert.equal(await owner.locator('.before pre').isVisible(),false)
  // What stays the same is folded. It opens in place, and the line then reads exactly as in the file.
  for(const [mark,text] of [['gone',before],['came',after]]){
    const folds=side(mark).getByRole('button',{name:/^…没改的 \d+ 字…$/}),line=side(mark).locator('span')
    assert.equal(await folds.count(),2)
    // A number is never cut in two. Half of D-36 would read as another decision.
    assert.match(await line.textContent(),
      /^\| D-200 \| 每次改动都写明原因和…没改的 \d+ 字… 条办理，每次都要提前说明白。上午[九十]点集合，照着以前定下来的办法执行，见 …没改的 \d+ 字…$/)
    await folds.first().press('Enter')
    assert.ok(await line.evaluate(el=>el===document.activeElement))
    await folds.click()
    assert.equal(await line.textContent(),text.split('\n')[199])
  }
  await checkGeometry(page,390,844,true)
  await fullTexts(owner).click()
  for(const [pane,text] of [['.before pre',before],['.after pre',after]]){
    await owner.locator(pane).waitFor()
    assert.equal(await owner.locator(pane).textContent(),text)
  }
  await checkGeometry(page,390,844,true)
  await checkGeometry(page,1360,820)
  assert.equal(readFileSync(file,'utf8'),before)
  await decide('批准写入')
  await desk.locator('#reason').filter({hasText:'grep'}).waitFor()
  assert.equal(readFileSync(file,'utf8'),after)
  await desk.locator('#confirm').click()
  await decide('拒绝',1)

  // Two places far apart. One of them differs only in a space nobody can see.
  const read=['read_file',{path:'notice.md'}]
  const twice=lines.with(1,'| D-2 | 改为每周执行。 |').with(320,lines[320]+' ').join('\n')+'\n'
  writeFileSync(file,before)
  model.tools.steps=[read,['write_file',{path:'notice.md',content:twice}]]
  await review('动手改两处')
  await owner.getByText('加 2 行，删 2 行',{exact:true}).waitFor()
  assert.deepEqual(await owner.locator('.ownerChange h3').allInnerTexts(),['原文第 1 行起','原文第 318 行起'])
  assert.equal(await side('came').last().locator('ins').innerText(),'空格')
  assert.equal(await owner.locator('.changeLine').filter({hasText:'第 150 条'}).count(),0)
  await shot(page,'change-twice')
  await decide('批准写入',2)
  assert.equal(readFileSync(file,'utf8'),twice)

  // The same text again is said to be the same.
  model.tools.steps=[read,['write_file',{path:'notice.md',content:twice}]]
  await review('动手原样再写一次')
  await owner.getByText('没有变化，写入后与原文相同',{exact:true}).waitFor()
  assert.equal(await owner.locator('.changeLine').count(),0)
  await decide('拒绝',3)

  // Too much to list. The page counts what is missing and opens the full texts.
  const many='上午九点集合。\n'.repeat(2600)
  writeFileSync(file,many)
  model.tools.steps=[read,['edit_file',{path:'notice.md',old:'九点',new:'十点',all:true}]]
  await review('动手全部改掉')
  await owner.getByText('加 2600 行，删 2600 行',{exact:true}).waitFor()
  assert.equal(await owner.getByText('改动太长，这里没有列全，还有 3200 行改动没有列出。',{exact:true}).count(),2)
  assert.deepEqual([await side('gone').count(),await side('came').count()],[1000,1000])
  assert.deepEqual((await owner.locator('.changeLine b').allTextContents()).slice(0,4),['删','加','删','加'])
  await shot(page,'change-partial')
  await button(owner,'打开完整的原文和新文').first().click()
  assert.ok(await fullTexts(owner).evaluate(el=>el===document.activeElement&&el.parentElement.open))
  assert.ok(await inView(fullTexts(owner)))
  assert.equal(await owner.locator('.after pre').textContent(),many.replaceAll('九点','十点'))
  await decide('拒绝',4)
  assert.equal(readFileSync(file,'utf8'),many)

  // A new file has nothing to compare with. Its full text is there at once.
  const fresh='# 新通知\n\n上午十点集合。\n'
  model.tools.steps=[['write_file',{path:'new.md',content:fresh}]]
  await review('动手新建一份','核对新文件')
  await owner.locator('.after pre').waitFor()
  assert.equal(await owner.locator('.after pre').textContent(),fresh)
  assert.equal(await owner.locator('.ownerChange').count()+await fullTexts(owner).count(),0)
  await decide('批准写入',5)
  assert.equal(readFileSync(join(folder,'new.md'),'utf8'),fresh)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-35. A new provider without models has its list read by itself. Saving must not be lost to that.
test('S-37 / saving a connection waits for the model list that is being read',
  {timeout:60000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  const list=await hold(page,'authority',call=>call.operation==='provider'&&call.input?.action==='discover')
  await Promise.all([model.connect(page),(async()=>{
    await list.held
    await sheet(page).locator('button:disabled').filter({hasText:'保存'}).waitFor()
    list.release()
  })()])
  assert.deepEqual([errors,outside],[[],[]])
})

// R-12. The rail is in the Host's document, so it can be clicked while the page is still busy.
test('S-40 / 「添加项目」 waits for a page that is still settling, and opens once',
  {timeout:90000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t),rail=page.locator('#projects')
  const folders=['甲项目','乙项目'].map(name=>join(temp,name))
  for(const folder of folders)mkdirSync(folder)
  await checkGeometry(page,1360,820)
  const add=button(rail,'添加项目')
  // The Host posts the click at once. A round trip through the frame shows that the page has it.
  const during=async(busy,then)=>{
    const read=await hold(page,'service',call=>call.operation==='snapshot')
    await busy()
    await read.held
    await then()
    await desk.locator('html').evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r))))
    assert.equal(await owner.count(),0)
    read.release()
  }
  const opens=async()=>{
    await owner.getByRole('heading',{name:'添加项目',exact:true}).waitFor()
    await owner.getByText('默认权限').waitFor()
  }
  const once=async()=>{
    await button(owner,'取消').click()
    await desk.locator('#model:enabled').waitFor()
    await page.waitForTimeout(300)
    assert.equal(await owner.count(),0)
  }
  await model.connect(page)
  // The view has closed, but its result is still being read.
  await desk.locator('#model').click()
  await during(()=>choose(page,'回环模型'),()=>add.click())
  await opens()
  await once()
  // A double click asks for one view. At a person's pace its second half lands on the open view's backdrop.
  await add.dblclick()
  await opens()
  await once()
  const spot=await add.boundingBox(),at=[spot.x+spot.width/2,spot.y+spot.height/2]
  await page.mouse.click(...at)
  await opens()
  await page.mouse.down({clickCount:2})
  await page.mouse.up({clickCount:2})
  await page.waitForTimeout(300)
  assert.equal(await owner.count(),1)
  await once()
  await say(page,'先记一句')
  await add.dblclick()
  await opens()
  // The same holds right after a project was added. The second one gets its own conversation.
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folders[0])
  await during(()=>button(owner,'添加项目').click(),()=>add.click())
  await opens()
  await once()
  // Switching conversations is the other busy moment.
  const spoken=rail.locator('.sessionRow').filter({hasText:'先记一句'}).locator('.session')
  await during(()=>spoken.click(),()=>add.click())
  await opens()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folders[1])
  // The newest request wins. Wait first, or the rail takes this and the last click for a double click.
  await page.waitForTimeout(450)
  await during(()=>button(owner,'添加项目').click(),async()=>{await add.click();await spoken.click()})
  await desk.locator('#title').filter({hasText:'先记一句'}).waitFor()
  await page.waitForTimeout(300)
  assert.equal(await owner.count(),0)
  for(const name of ['甲项目','乙项目'])await rail.locator('.projectName').filter({hasText:name}).waitFor()
  // A view closed during its first read does not hold back the next request.
  const read=await hold(page,'authority',call=>call.operation==='editor')
  await openHostView(desk,'editor')
  await read.held
  await button(owner,'关闭').click()
  await owner.waitFor({state:'detached'})
  await openHostView(desk,'editor')
  await owner.waitFor()
  read.release()
  await button(owner,'关闭').click()
  await owner.waitFor({state:'detached'})
  // D-33. Another window saved the rail first. Its view wins once, then this window saves again.
  let revision=0,refused=0,saved=0
  await page.route('**/api/rail',async route=>{
    const sent=route.request().postDataJSON()
    if(!sent){
      const response=await route.fetch(),view=await response.json()
      return route.fulfill({response,json:{...view,revision:revision=Math.max(revision,view.revision+5)}})
    }
    if(!refused||sent.revision!==revision){refused++;revision=Math.max(revision,sent.revision+5);return route.fulfill({status:409,json:{code:'STALE'}})}
    saved++
    return route.fulfill({json:{...sent,revision:++revision}})
  })
  const grouping=async name=>{
    await button(rail,'视图选项').click()
    await page.getByRole('menuitemradio',{name,exact:true}).click()
  }
  await grouping('单列表')
  await expectSoon(()=>refused===1)
  await page.waitForTimeout(300)
  await grouping('按项目树')
  await expectSoon(()=>saved===1)
  assert.equal(refused,1)
  await page.unroute('**/api/rail')
  assert.deepEqual([errors,outside],[[],[]])
})

test('D-28 / two real local turns, calls, inspection, receipts and a bounded fork survive restart',
  {timeout:125000},async t=>{
  const {launch,down,errors,outside}=await entry(t)
  const seed=meetingSeed(0),sample=seed.scenarios[0]
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const target=join(sample.project,sample.target)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await checkGeometry(page,1360,820)
  const input=desk.locator('#input')
  const tab=(name)=>desk.locator('#detailTabs').getByRole('tab',{name,exact:true})
  const evidence=desk.locator('#evidence'),detail=desk.locator('#detailBody')
  const records=desk.locator('#record')
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,false)
  await input.fill('@ru')
  await desk.locator('#suggestions [role=option]').filter({hasText:'rules.md'}).waitFor()
  await input.press('Tab')
  assert.equal(await input.inputValue(),'@'+sample.sources[0]+' ')
  await input.fill('已有草稿内容')
  await desk.locator('#add').click()
  await desk.locator('#menu').getByRole('menuitem',{name:'添加图片或文件…'}).waitFor()
  await desk.locator('#menu').getByRole('menuitem',{name:'使用技能或指令 (/)'}).waitFor()
  assert.equal(await input.inputValue(),'已有草稿内容')
  await page.keyboard.press('Escape')
  await input.fill('/file')
  await desk.locator('#suggestions [role=option][aria-selected=true]').filter({hasText:'/file'}).waitFor()
  await input.press('Enter')
  await page.locator('#panelTabs .rpTab[data-kind="files"] [role=tab][aria-selected="true"]').waitFor()
  await page.locator('#filesPane .rpFileTree [role=treeitem]').first().waitFor()
  await page.locator('#collapseProjectPanel').click()
  await input.fill('整理材料中的关键时间点')
  await input.press('Enter')
  await records.locator('[data-kind=answer]').waitFor()
  await records.locator('[data-rating=up]').first().click()
  await records.locator('[data-rating=up][aria-pressed=true]').waitFor()
  await select(page,sample,true)
  const content=await propose(page,seed.question)
  await button(owner,'批准写入').click()
  await records.locator('[data-kind=receipt]').waitFor()
  assert.deepEqual(readFileSync(target),Buffer.from(content))
  const digest=hash(readFileSync(target))
  const draft='未发送的下一项，请保留'
  await input.fill(draft)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await desk.locator('#jump button').first().click()
  await shot(page,'classic-two-turns')
  await desk.locator('.turnActions').last().locator('summary').click()
  await desk.locator('.turnActions .toolLink:visible').last().click()
  await desk.locator('#traceTab[aria-selected=true]').waitFor()
  await desk.locator('#inspect').waitFor()
  await shot(page,'classic-tool')
  await tab('参数').click()
  assert.match(await detail.innerText(),/target/)
  await tab('结果').click()
  assert.match(await detail.textContent(),new RegExp(digest))
  await tab('Schema').click()
  assert.match(await detail.innerText(),/propose_document/)
  const group=detail.locator('.jsonFields details').first()
  await group.locator('summary').first().press('Enter')
  assert.equal(await group.evaluate(el=>el.open),false)
  await group.locator('summary').first().press('Space')
  assert.equal(await group.evaluate(el=>el.open),true)
  await button(detail,'原文').click()
  const schema=JSON.parse(await detail.locator('pre').innerText())
  assert.equal(schema.function.name,'propose_document')
  await button(detail,'原文').click()
  assert.equal(await detail.locator('.jsonFields').isVisible(),true)
  await tab('计时').click()
  assert.match(await detail.innerText(),/总时长/)
  await tab('记录').click()
  assert.equal((await detail.innerText()).match(/提交文档/g).length,1)
  await desk.locator('#closeInspect').click()
  await evidence.locator('tr.toolRow').last().click()
  assert.equal(await desk.locator('#inspect').isVisible(),true)
  await desk.locator('#closeInspect').click()
  assert.equal(await evidence.locator('.turnStart').count(),2)
  assert.ok(await evidence.locator('tr.toolRow').count()>=2)
  const requestCount=await desk.locator('#blocks .assistant').count()
  assert.ok(requestCount>=2)
  await desk.locator('#calls').click()
  assert.equal(await evidence.locator('tr.toolRow').count(),0)
  await desk.locator('#calls').click()
  await desk.locator('#turns').click()
  assert.equal(await evidence.locator('tr.toolRow').count(),0)
  assert.equal(await evidence.locator('.turnStart').count(),2)
  await desk.locator('#turns').click()
  await desk.locator('#duration').click()
  await desk.locator('#duration[aria-pressed=true]').waitFor()
  await shot(page,'classic-trajectory')
  await desk.locator('#blocks .assistant').first().press('Enter')
  await tab('选项').click()
  assert.match(await detail.innerText(),/estimatedInput/)
  await tab('系统提示词').click()
  assert.ok((await detail.innerText()).length>20)
  await tab('用量').click()
  assert.match(await detail.innerText(),/字节/)
  assert.doesNotMatch(await detail.innerText(),/NaN|undefined|Infinity/)
  await tab('计时').click()
  assert.match(await detail.innerText(),/首段文本延迟/)
  await shot(page,'classic-request')
  const find=desk.locator('#searchTrace')
  await find.fill('read_material')
  assert.ok(await evidence.locator('mark').count()>=1)
  await find.press('Enter')
  assert.match(await desk.locator('#found').innerText(),/^1\//)
  await desk.locator('#nextHit').click()
  assert.match(await desk.locator('#found').innerText(),/^2\//)
  await desk.locator('#prevHit').click()
  await evidence.locator('.toolRow').first().press('Enter')
  await tab('Schema').click()
  assert.match(await detail.innerText(),/read_material/)
  await shot(page,'classic-search')
  await find.fill('NO_SUCH_EVENT_42')
  assert.equal(await evidence.locator('tr').count(),0)
  await find.press('Escape')
  assert.equal(await evidence.locator('.turnStart').count(),2)
  await checkGeometry(page,390,844)
  await evidence.locator('tr.toolRow').first().press('Enter')
  await desk.locator('#inspect').waitFor()
  await checkGeometry(page,390,844)
  await shot(page,'classic-inspect-390')
  await page.keyboard.press('Escape')
  await desk.locator('#inspect').waitFor({state:'hidden'})
  await checkGeometry(page,1360,820)
  await desk.locator('#chatTab').click()
  assert.equal(await input.inputValue(),draft)
  await openRightTab(page,'info')
  await page.locator('#panelTabs .rpTab[data-kind="info"] [role=tab][aria-selected="true"]').waitFor()
  const count=async key=>page.locator('#infoPane .rpPair').filter({hasText:key}).locator('span').last().innerText()
  assert.equal(await count('审批请求'),'2')
  assert.equal(await count('有文件改动的轮次'),'1')
  assert.equal(await count('模型请求'),String(requestCount))
  await shot(page,'classic-details')
  await openRightTab(page,'results')
  assert.match(await page.locator('#resultsPane').innerText(),new RegExp(digest))
  await button(page.locator('#resultsPane'),'查看回执').click()
  await records.locator('[data-kind=receipt] details[open]').waitFor()
  await page.locator('#collapseProjectPanel').click()
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'反馈',exact:true}).click()
  await desk.locator('#organizer textarea').fill('仅保存在本机的反馈')
  await button(desk.locator('#organizer'),'保存反馈').click()
  await desk.locator('#toast').filter({hasText:'已保存'}).waitFor()
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'下载会话日志'}).click()
  const download=page.waitForEvent('download')
  await button(owner,'下载 JSON').click()
  const log=JSON.parse(readFileSync(await (await download).path(),'utf8'))
  assert.equal(log.events.filter(e=>e.item.kind==='accepted').length,2)
  assert.equal(log.events.filter(e=>e.item.kind==='receipt').length,1)
  assert.equal(log.events.filter(e=>e.item.kind==='modelIntent').length,requestCount)
  assert.doesNotMatch(JSON.stringify(log),/未发送的下一项|NOT_SELECTED_/)
  await records.locator('.branch:visible').first().click()
  await desk.locator('#title').filter({hasText:'分支'}).waitFor()
  assert.equal(await input.inputValue(),'')
  assert.equal(await records.locator('[data-kind=accepted]').count(),1)
  assert.equal(await records.locator('[data-kind=receipt]').count(),0)
  await input.fill('@')
  const quote=desk.locator('#suggestions [role=option]').filter({hasText:'对话摘录'})
  await quote.first().click()
  await desk.locator('#organizer .excerpt summary').first().click()
  await button(desk.locator('#organizer'),'插入这段原文').first().click()
  assert.match(await input.inputValue(),/引用《.*》.*\n> /)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await page.locator('#projects .session').count(),0)
  await page.close()
  down()
  const fresh=await launch(),next=await openApp(fresh)
  await practice(next,true)
  await next.locator('#title').filter({hasText:'分支'}).waitFor()
  assert.match(await next.locator('#input').inputValue(),/引用/)
  await next.locator('#traceTab').click()
  assert.equal(await next.locator('#evidence .turnStart').count(),1)
  assert.equal(hash(readFileSync(target)),digest)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  writeFileSync(join(output,'workbench-classic.json'),JSON.stringify({pass:true,tests:1,turns:2,requests:requestCount,
    receipts:1,externalRequests:0,observedAfterRestart:true,inheritedTurns:1,inheritedGrants:0}))
})

// S-11, S-12 (#309, #311). The signed workbench and real Host send exactly two requests to a local fixture.
test('S-11 S-12 / context ring mirrors admission and the trace shows host time without editing the question',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page),model=await loopbackModel(t)
  const input='今天处理哪些工作？'
  await model.connect(page)
  await say(page,input)
  const ring=desk.locator('#contextRing'),panel=desk.locator('#contextPanel:popover-open')
  await desk.locator('#contextPct').filter({hasText:/约/}).waitFor()
  await ring.click()
  await panel.getByText('本地估算',{exact:true}).waitFor()
  await shot(page,'input-estimate')
  await page.keyboard.press('Escape')
  await panel.waitFor({state:'hidden'})
  await say(page,'接着核对日期。')
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(model.bodies.length,2)
  const sent=model.bodies[0].messages
  assert.match(sent.at(-2).content,/longe-runtime/)
  assert.doesNotMatch(sent.at(-2).content,/bash|arm64|x64/)
  assert.ok(sent.at(-1).content.endsWith(input))
  assert.deepEqual(model.bodies[1].messages.slice(0,sent.length),sent)
  assert.doesNotMatch(await ring.innerText(),/约/)
  await ring.click()
  await panel.getByText('提供方用量与新增估算',{exact:true}).waitFor()
  const parts=panel.getByRole('group',{name:'上下文构成'})
  for(const label of ['固定前缀','历史','工具输出','附件','新增内容'])await parts.getByText(label,{exact:true}).waitFor()
  const expected=await desk.locator('body').evaluate(()=>{
    const event=events.findLast(e=>e.item.kind==='modelIntent').item.options
    return {used:event.estimatedInput,limit:event.effectiveMaxInput,output:event.effectiveMaxTokens}
  })
  assert.equal(expected.limit,Math.min(Math.floor(131072*0.9),131072-16384))
  assert.equal(expected.output,model.bodies[1].max_tokens)
  assert.ok((await panel.innerText()).includes(expected.output.toLocaleString()+' token'))
  assert.ok((await panel.innerText()).includes(expected.used.toLocaleString()+' / '+expected.limit.toLocaleString()))
  assert.equal((await parts.innerText()).replaceAll(',','').match(/\d+/g).map(Number).reduce((a,b)=>a+b),expected.used)
  for(const [w,h,dark] of [[1024,768,false],[702,587,true]]){
    await setTheme(page,dark)
    await checkGeometry(page,w,h)
    if(!await panel.isVisible())await ring.click()
    await panel.waitFor()
    assert.ok(await panel.evaluate(p=>p.scrollWidth-p.clientWidth<=2 && p.getBoundingClientRect().bottom<=innerHeight))
    await shot(page,'input-parts-'+w)
  }
  await page.keyboard.press('Escape')
  await desk.locator('#traceTab').click()
  await desk.locator('#evidence').getByText(/运行时上下文/).first().waitFor()
  await shot(page,'input-clock')
  assert.equal(model.bodies.length,2)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

/* S-10. Feed a reversed delivery order to the installed renderer. This fixture
 * intercepts list and snapshot only. It is neither a provider nor a runner test. */
test('S-10 S-17 / ordinary conversation replay joins calls by identity and renders inert Markdown',
  {timeout:65000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='c'.repeat(32),workspace='d'.repeat(32)
  const title='核对周三的发布安排'
  const sources=['release.md','review.md'].map((name,i)=>({id:String(i+1).repeat(32),name,digest:hash(name)}))
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2026,11,1,4,0,0,history.length*100)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'回放模型',external:true,capacity:8000,estimatedInput:800,
    instruction:'根据用户选择的两份材料核对计划。',tools:['read_material']}
  const request=(task,step)=>{record('modelIntent',task,step,{model:'replay',options});record('dispatch',task,step)}
  const settle=(task,step)=>record('settled',task,step,{code:'PROVIDER',timing:{elapsedMs:450,firstTextMs:150},
    usage:{input:120,output:60,reasoning:10,cacheRead:30,write5m:0,write1h:0}})
  const first='1/1/first',next='2/1/second',retry='1/1/retry',end='1/2/last'
  record('accepted','a',null,{text:'请把发布和复核时间整理成表格。',sources})
  request('a',first)
  settle('a',first)
  const keys=[first+'/0/read-0',first+'/1/read-1']
  for(const [i,key] of keys.entries())record('tool','a',key,{sources:[sources[i]],text:'读取 '+sources[i].name})
  for(const key of keys)record('toolStarted','a',key)
  for(const i of [1,0])record('toolResult','a',keys[i],{text:i?'复核人已确认':'发布表已确认',sources:[sources[i]]})
  request('a',next)
  settle('a',next)
  record('answer','a',next,{phase:'completed',text:[
    '### 周三的安排','','| 时间 | 阶段 |','| --- | --- |','| 14:00 | 起草 |','| 15:00 | 复核 |',
    '| 16:00 | 送审 |','','**还需确认** 谁负责最后审阅。','',
    '~~~','<span>只作为文本</span>','~~~'].join('\n').replaceAll('~~~',String.fromCharCode(96).repeat(3))})
  record('accepted','b',null,{text:'最晚几点开始复核？'})
  // Two attempts of one step. A missing usage report is neither free nor a new step.
  request('b',retry)
  record('attemptFailed','b',retry,{code:'SERVER',text:''})
  record('retry','b',retry,{code:'SERVER',text:'等待 0.5 秒后再试。'})
  request('b',end)
  settle('b',end)
  record('answer','b',end,{phase:'completed',text:'最晚在 **15:00** 开始复核，给送审留出一小时。'})
  const summary={session,title,workspace,project:'发布计划',seq:history.length,model:'replay',label:'回放模型',
    draft:'',draftVersion:0,available:[],busy:false,readOnly:false,phase:'completed',hasTurns:true,external:true,
    updated:new Date().toISOString(),sources:[],unresolved:[],through:history.length}
  let unexpected=0
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary,history:history.slice(input.after)}})
    unexpected++
    return route.abort()
  })
  const page=await launch(),desk=await openApp(page)
  await desk.locator('#record [data-kind=answer]').last().waitFor()
  await checkGeometry(page,1360,820)
  assert.equal(await desk.locator('#record table tr').count(),4)
  assert.equal(await desk.locator('#record .codebox pre').innerText(),'<span>只作为文本</span>')
  assert.equal(await desk.locator('#record .codebox pre span').count(),0)
  // D-40. Cindy-style context ring opens popover with usage, progress and compact button.
  await desk.locator('#contextRing').click()
  const ctx=desk.locator('#contextPanel:popover-open')
  await ctx.waitFor()
  assert.match(await ctx.innerText(),/540 tok.*1 次用量未报告.*25%/)
  assert.match(await ctx.innerText(),/2 轮 · 3 步.*200 tok/)
  await desk.locator('#record').click({position:{x:10,y:10}})
  await ctx.waitFor({state:'hidden'})
  await openRightTab(page,'info')
  const info=page.locator('#infoPane')
  const number=key=>info.locator('.rpPair').filter({hasText:key}).locator('span').last().innerText()
  assert.equal(await number('模型请求'),'4')
  assert.equal(await number('有文件改动的轮次'),'0')
  assert.equal(await number('已报告的输入'),'360 tok')
  assert.equal(await number('已报告的输出'),'180 tok')
  assert.equal(await number('缓存命中率'),'25%')
  await page.locator('#collapseProjectPanel').click()
  await desk.locator('#record [data-kind=answer]').first().scrollIntoViewIfNeeded()
  await shot(page,'classic-replay-chat')
  await desk.locator('.usageLink').first().click()
  const summaryBox=desk.locator('#organizer')
  assert.match(await summaryBox.innerText(),/360 tok/)
  assert.match(await summaryBox.innerText(),/180 tok/)
  assert.match(await summaryBox.innerText(),/60 tok/)
  assert.equal(await summaryBox.locator('.usageDetail').count(),2)
  await summaryBox.locator('.usageDetail').first().click()
  assert.match(await desk.locator('#detailBody').innerText(),/120 tok/)
  await desk.locator('#closeInspect').click()
  await desk.locator('#chatTab').click()
  await desk.locator('#chatTab').press('ArrowRight')
  const tools=desk.locator('#evidence .toolRow')
  assert.equal(await tools.count(),2)
  const tab=name=>desk.locator('#detailTabs').getByRole('tab',{name,exact:true})
  for(const i of [0,1]){
    await tools.nth(i).press('Enter')
    await tab('结果').click()
    const body=await desk.locator('#detailBody').textContent()
    assert.ok(body.includes(i?'复核人已确认':'发布表已确认'))
    assert.ok(body.includes(sources[i].digest)&&!body.includes(sources[1-i].digest))
  }
  await shot(page,'classic-replay-call')
  await desk.locator('#closeInspect').click()
  await desk.locator('#blocks .assistant').nth(1).press('Enter')
  await tab('概述').click()
  await button(desk.locator('#detailBody'),'在对话中查看').click()
  assert.equal(await desk.locator('#record [data-kind=answer]').first().evaluate(el=>el===document.activeElement),true)
  assert.equal(unexpected,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

/* R-3, R-12 / S-6, S-8, S-9. Verify attempt end records render cleanly in both conversation and trajectory. */
test('S-6 S-8 S-9 / stopped without text, not-started and unknown attempts render cleanly in chat and trace',
  {timeout:65000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='e'.repeat(32),workspace='f'.repeat(32)
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2026,11,1,5,0,0,history.length*100)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'回放模型',external:false,capacity:8000,estimatedInput:200,
    instruction:'只读回答。',tools:[]}
  const request=(task,step)=>{record('modelIntent',task,step,{model:'practice',options});record('dispatch',task,step)}
  record('accepted','a',null,{text:'首帧前停止'})
  request('a','1/1/silent')
  record('stopping','a','1/1/silent',{phase:'stopping',code:'USER_STOP',text:'正在停止。'})
  record('attemptFailed','a','1/1/silent',{code:'CANCELLED',text:''})
  record('stopped','a','1/1/silent',{phase:'stopped',text:'已终止。'})
  record('accepted','b',null,{text:'流式后停止'})
  request('b','1/1/partial')
  record('stopping','b','1/1/partial',{phase:'stopping',code:'USER_STOP',text:'正在停止。'})
  record('attemptFailed','b','1/1/partial',{code:'CANCELLED',text:'已收到的半句'})
  record('stopped','b','1/1/partial',{phase:'stopped',text:'已终止。'})
  record('accepted','c',null,{text:'发出前失败'})
  request('c','1/1/refuse')
  record('modelInterrupted','c','1/1/refuse',{code:'MODEL_NOT_STARTED',text:''})
  record('failed','c','1/1/refuse',{phase:'failed',code:'INTERRUPTED',text:'执行中断。'})
  record('accepted','d',null,{text:'发出后断开'})
  request('d','1/1/fault')
  record('modelInterrupted','d','1/1/fault',{code:'MODEL_OUTCOME_UNKNOWN',text:'断前片段'})
  record('failed','d','1/1/fault',{phase:'failed',code:'INTERRUPTED',text:'执行中断。'})
  record('accepted','e',null,{text:'服务拒绝'})
  request('e','1/1/rejected')
  record('attemptFailed','e','1/1/rejected',{code:'MODEL_ERROR',text:''})
  record('failed','e','1/1/rejected',{phase:'failed',code:'MODEL_ERROR',text:'执行中断。'})
  const summary={session,title:'请求收尾回放',workspace,project:'测试项目',seq:history.length,model:'practice',label:'回放模型',
    draft:'',draftVersion:0,available:[],busy:false,readOnly:false,phase:'failed',hasTurns:true,external:false,
    updated:new Date().toISOString(),sources:[],unresolved:[],through:history.length}
  let unexpected=0
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary,history:history.slice(input.after)}})
    unexpected++
    return route.abort()
  })
  const page=await launch(),desk=await openApp(page)
  await desk.locator('#record [data-kind=failed]').last().waitFor()
  // Text already received stays in view; empty CANCELLED stays silent. A refused request without a retry is explained once.
  assert.equal(await desk.locator('#record [data-kind=attemptFailed]').count(),2)
  assert.equal(await desk.locator('#record [data-kind=attemptFailed]:visible').count(),1)
  assert.equal(await desk.locator('#record pre:visible').filter({hasText:'模型服务拒绝了这次请求'}).count(),1)
  assert.ok((await desk.locator('#record [data-kind=attemptFailed]').first().innerText()).includes('已收到的半句'))
  assert.ok((await desk.locator('#record [data-kind=attemptFailed]').last().innerText()).includes('模型服务拒绝了这次请求'))
  const transcript=await desk.locator('#record').innerText()
  assert.ok(!transcript.includes('无法确认结果'))
  assert.ok(transcript.includes('执行已中断。'))
  await desk.locator('#traceTab').click()
  const bars=desk.locator('#blocks .assistant')
  assert.equal(await bars.count(),5)
  const expected=[
    ['已停止','已停止本次请求。'],
    ['已停止','已停止本次请求。'],
    ['尚未发送','请求尚未发送。'],
    ['结果未知','请求已发出，结果未知。'],
    ['','模型服务拒绝了这次请求'],
  ]
  for(const [i,[phase,reason]] of expected.entries()){
    await bars.nth(i).click()
    const detail=await desk.locator('#detailBody').innerText()
    assert.ok(detail.includes(phase),`bar ${i} missing phase ${phase}: ${detail}`)
    assert.ok(detail.includes(reason),`bar ${i} missing reason ${reason}: ${detail}`)
  }
  assert.equal(unexpected,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

/* R-9 / S-14. The history grows between polls, as it does while a provider is unreachable. */
test('S-14 / retries stay on one closed line that updates in place and replays the same way',
  {timeout:65000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='a'.repeat(32),workspace='b'.repeat(32)
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2026,11,1,6,0,0,history.length*100)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'回放模型',external:true,capacity:8000,estimatedInput:200,instruction:'只读回答。',tools:[]}
  const request=(task,step)=>{record('modelIntent',task,step,{model:'replay',options});record('dispatch',task,step)}
  const refuse=(task,step,text='')=>{request(task,step);record('attemptFailed',task,step,{code:'TRANSPORT',text})}
  const wait=(task,step,code='TRANSPORT')=>record('retry',task,step,{code,text:'等待 '+step.split('/')[1]+' 秒后再试。'})
  const settle=(task,step)=>record('settled',task,step,{code:'PROVIDER',timing:{elapsedMs:450},usage:{input:120,output:60}})
  let busy=true,unexpected=0
  const summary=()=>({session,title:'重试回放',workspace,project:'测试项目',seq:history.length,model:'replay',label:'回放模型',
    draft:'',draftVersion:0,available:[],busy,readOnly:false,phase:busy?'running':'failed',hasTurns:true,external:true,
    updated:new Date().toISOString(),sources:[],unresolved:[],through:history.length})
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary()]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary(),history:history.slice(input.after)}})
    unexpected++
    return route.abort()
  })
  record('accepted','a',null,{text:'你好'})
  refuse('a','1/1/x');wait('a','1/1/x')
  const page=await launch(),desk=await openApp(page)
  const folds=desk.locator('#record .retries'),line=folds.locator('summary'),pre=desk.locator('#record pre:visible')
  await line.filter({hasText:'连不上模型服务，正在重试（第 1 次）'}).waitFor()
  const height=(await folds.first().boundingBox()).height,quiet=await pre.count()
  for(const n of [2,3,4]){refuse('a',`1/${n}/x`);wait('a',`1/${n}/x`)}
  await line.filter({hasText:'正在重试（第 4 次）'}).waitFor()
  assert.equal(await folds.count(),1)
  assert.equal((await folds.first().boundingBox()).height,height,'More attempts must not take more room')
  assert.equal(await pre.count(),quiet)
  await shot(page,'retries-running')

  // Opened by hand, it stays open while attempts keep arriving.
  await line.click()
  assert.equal(await folds.locator('[data-kind=attemptFailed]:visible').count(),4)
  refuse('a','1/5/x');wait('a','1/5/x')
  await line.filter({hasText:'正在重试（第 5 次）'}).waitFor()
  assert.equal(await folds.first().evaluate(el=>el.open),true)
  await line.click()

  // The step got its reply and went on to a tool. Nothing is being retried any more.
  request('a','1/6/x');settle('a','1/6/x')
  await line.filter({hasText:/^已重试 5 次$/}).waitFor()
  record('answer','a','1/6/x',{phase:'completed',text:'你好，有什么可以帮你？'})

  // A cut-off reply is kept in view until the next attempt replaces it; the end states its reason once.
  record('accepted','b',null,{text:'再试一次'})
  refuse('b','1/1/y','只收到半句')
  await pre.filter({hasText:'只收到半句'}).waitFor()
  wait('b','1/1/y')
  await folds.nth(1).locator('summary').filter({hasText:'正在重试（第 1 次）'}).waitFor()
  assert.equal(await pre.filter({hasText:'只收到半句'}).count(),0)
  refuse('b','1/2/y')
  record('failed','b','1/2/y',{phase:'failed',code:'TRANSPORT',text:'执行中断。'})
  busy=false
  await desk.locator('#record [data-kind=failed]').waitFor()
  const look=async()=>({lines:await line.allInnerTexts(),open:await folds.evaluateAll(all=>all.map(x=>x.open)),
    causes:await pre.filter({hasText:'连不上模型服务'}).count()})
  const live=await look()
  assert.deepEqual(live,{lines:['已重试 5 次','已重试 1 次'],open:[false,false],causes:1})
  await shot(page,'retries-ended')

  // A cold start reads the same record. The trace still has one bar per request.
  await page.reload()
  const again=await openApp(page)
  await again.locator('#record [data-kind=failed]').waitFor()
  assert.deepEqual(await look(),live)
  await desk.locator('#traceTab').click()
  assert.equal(await desk.locator('#blocks .assistant').count(),8)
  assert.equal(unexpected,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('D-35 S-37 / configure providers, build a route, choose beside the composer and switch on failure',
  {timeout:90000},async t=>{
  const asked=[]
  const fake=createServer((req,res)=>{
    if(req.url==='/v1/models'){
      res.writeHead(200,{'content-type':'application/json'})
      res.end(JSON.stringify({data:Array.from({length:10},(_,i)=>({id:`local-model-${String(i+1).padStart(2,'0')}`}))}))
      return
    }
    let text=''
    req.setEncoding('utf8')
    req.on('data',d=>{text+=d}).on('end',()=>{
      const {model}=JSON.parse(text)
      asked.push(model)
      if(model==='local-model-01'){res.writeHead(429,{'content-type':'application/json'});res.end('{}');return}
      res.writeHead(200,{'content-type':'text/event-stream'})
      const send=o=>res.write('data: '+JSON.stringify({id:'x',model,...o})+'\n\n')
      send({choices:[{index:0,delta:{role:'assistant',content:'回复来自 '+model}}]})
      send({choices:[{index:0,delta:{},finish_reason:'stop'}]})
      send({choices:[],usage:{prompt_tokens:40,completion_tokens:6,total_tokens:46}})
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve=>fake.listen(0,'127.0.0.1',resolve))
  t.after(()=>new Promise(resolve=>fake.close(resolve)))
  const baseUrl=`http://127.0.0.1:${fake.address().port}/v1`

  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page), view=centre(page)
  const natives=()=>page.evaluate(()=>[...document.querySelectorAll('select,input')]
    .filter(e=>e.matches('select')||!['text','password','file'].includes(e.type)).length)
  const settled=()=>page.locator('#settingsPage:not([hidden]) .modelCentre.embedded:not([aria-busy]), dialog.modelCentre[open]:not([aria-busy])').waitFor()

  await checkGeometry(page,1024,768)
  // The centre opens from the empty picker. A local service needs no key, and its list is read at once.
  await desk.locator('#model').click()
  await button(models(page),'添加模型提供方').click()
  await button(view,'添加提供方').first().click()
  await sheet(page).getByLabel('搜索提供方').fill('LM Studio')
  await sheet(page).locator('.mcChoice').click()
  await sheet(page).getByLabel('服务地址').fill(baseUrl)
  await button(sheet(page),'添加').click()
  await view.getByText('服务还提供 10 个').waitFor()
  await view.getByLabel('搜索模型').fill('local-model-0')
  for(const n of ['01','02']){
    const toggle=view.getByRole('switch',{name:'在选择器里显示 local-model-'+n})
    assert.equal(await toggle.getAttribute('aria-checked'),'false')
    await toggle.click()
    await settled()
  }
  assert.match(await view.innerText(),/已显示 2 \/ 2/)

  // D-66. Visibility and admission are separate: disabling moves the row out of the visible list,
  // toggling another model's visibility preserves its visibility override, and one click re-enables it.
  const first=view.locator('.mcModel',{hasText:'local-model-01'})
  await button(first,'停用模型 local-model-01').click()
  await page.getByRole('menuitem',{name:'停用此模型'}).click()
  await view.getByText('已停用 1',{exact:true}).waitFor()
  assert.equal(await first.getByRole('switch').count(),0)
  const secondToggle=view.getByRole('switch',{name:'在选择器里显示 local-model-02'})
  await secondToggle.click()
  await settled()
  await secondToggle.click()
  await settled()
  await button(first,'启用模型 local-model-01').click()
  const restored=first.getByRole('switch',{name:'在选择器里显示 local-model-01'})
  await restored.waitFor()
  assert.equal(await restored.getAttribute('aria-checked'),'true')

  // A custom provider, its advanced settings and its retry budget (R-9).
  await button(view,'添加提供方').click()
  await button(sheet(page),'没找到？添加自定义').click()
  await sheet(page).getByLabel('显示名称').fill('本地思考')
  await sheet(page).getByLabel('服务地址').fill(baseUrl)
  await button(sheet(page),'添加').click()
  await view.getByRole('heading',{name:'本地思考'}).waitFor()
  await button(view,'编辑连接').click()
  await button(sheet(page),'高级设置（JSON）').click()
  await sheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind:'openai-compatible',api:'openai-completions',baseURL:baseUrl,displayName:'本地思考',
    models:[{id:'think-1',name:'Think One',contextWindow:131072,maxTokens:16384,
      reasoningEfforts:['off','low','high'],defaultReasoningEffort:'high'}]
  }))
  await button(sheet(page),'保存').click()
  await view.getByRole('switch',{name:'在选择器里显示 Think One'}).waitFor()
  await button(view,'编辑连接').click()
  await pick(page,sheet(page),'自动重试','最多 2 次')
  await button(sheet(page),'保存').click()
  await sheet(page).waitFor({state:'hidden'})
  await button(view,'编辑连接').click()
  assert.equal(await sheet(page).getByRole('combobox',{name:/^自动重试：/}).innerText(),'最多 2 次')
  assert.equal(await natives(),0)
  await page.keyboard.press('Escape')
  await checkGeometry(page,1120,760,view)
  await shot(page,'providers-1120')
  await checkGeometry(page,390,740,view)
  await shot(page,'providers-390')
  await checkGeometry(page,1120,760,view)

  // R-21. A route in strict order: the preview names the first source without sending anything.
  await view.locator('.mcRailTop button').click()
  await button(view,'新建路由').click()
  await view.getByLabel('路由名称').fill('日常任务')
  await view.getByLabel('路由名称').press('Enter')
  for(const n of ['01','02']){
    await settled()
    await pick(page,view,'添加模型','local-model-'+n)
    await view.locator('.mcCandidate').filter({hasText:'local-model-'+n}).waitFor()
  }
  await pick(page,view,'选法','按顺序用')
  await settled()
  await button(view,'看看会选谁').click()
  await view.locator('.mcRow.picked').filter({hasText:'local-model-01'}).waitFor()
  assert.deepEqual(asked,[])
  await view.locator('.mcPane').evaluate(e=>{e.scrollTop=0})
  await checkGeometry(page,390,740,view)
  await shot(page,'route-390')
  await checkGeometry(page,1120,760,view)
  await shot(page,'route-1120')
  await page.locator('#settingsBack').click()
  await view.waitFor({state:'hidden'})

  // S-37. Choosing is one click. The refused source is replaced, and the conversation says so.
  await desk.locator('#model').click()
  await models(page).locator('.mpRow').first().waitFor()
  await shot(page,'model-select-1120')
  await choose(page,'日常任务')
  await models(page).waitFor({state:'hidden'})
  await desk.locator('#label').filter({hasText:'日常任务'}).waitFor()
  await desk.locator('#input').fill('说一句话')
  await desk.locator('#send').click()
  await desk.locator('[data-kind=answer]').filter({hasText:'回复来自 local-model-02'}).waitFor()
  assert.deepEqual(asked,['local-model-01','local-model-02'])
  await desk.getByText(/local-model-01.*改用 local-model-02/).waitFor()
  // S-37 / R-21: The trajectory tab also records the automatic source switch.
  await desk.locator('#traceTab').click()
  await desk.locator('#trace').getByText(/local-model-01.*改用 local-model-02/).waitFor()
  await desk.locator('#chatTab').click()

  // Each conversation keeps its own model. The last choice and its effort start the next one.
  await desk.locator('#model').click()
  await models(page).getByLabel('搜索模型').fill('think')
  await choose(page,'Think One')
  await models(page).waitFor({state:'hidden'})
  await desk.locator('#model').click()
  await pick(page,models(page),'推理强度','低')
  await page.locator('dialog.modelPicker[open]:not([aria-busy])').waitFor()
  await clickBackdrop(page,models(page))
  await desk.locator('#effort').filter({hasText:'低'}).waitFor()
  await page.locator('#newSession').click()
  await desk.locator('#effort').filter({hasText:'低'}).waitFor()
  assert.equal(await desk.locator('#label').innerText(),'Think One')
  assert.deepEqual(asked.length,2)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-33, S-45 to S-49. A real zsh on a real pseudo-terminal, with a configuration made for the test.
function shellHome(t){
  const zsh=['/bin/zsh','/usr/bin/zsh'].find(existsSync)
  assert.ok(zsh,'zsh is required for the terminal checks')
  const folder=mkdtempSync(join(tmpdir(),'longe-shell-'))
  t.after(()=>rmSync(folder,{recursive:true,force:true}))
  // S-45. Inherited VISUAL/EDITOR can select vi mode, where Escape turns subsequent typing into commands.
  writeFileSync(join(folder,'.zshrc'),"bindkey -e\nHISTFILE=$ZDOTDIR/history\nHISTSIZE=100\nSAVEHIST=100\nPROMPT='> '\n")
  writeFileSync(join(folder,'history'),'echo status-done\necho one two three\n')
  return {SHELL:zsh,ZDOTDIR:folder}
}
async function addProject(page,folder){
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
}
const dock=page=>page.locator('#projectPanel')
const termTabs=page=>dock(page).locator('#panelTabs .rpTab[data-kind="terminal"]')
const screen=page=>dock(page).locator('.terminalScreen:not([hidden]) .xterm-rows')
// The renderer pads rows with blanks and splits them by colour. Read whole rows.
const lines=page=>screen(page).evaluate(rows=>[...rows.children].map(r=>r.textContent.replace(/\u00a0/g,' ').trimEnd()).filter(Boolean))
async function sees(page,text,what='screen'){
  let now=[]
  for(let i=0;i<150;i++){
    now=await lines(page).catch(()=>[])
    if(now.some(line=>typeof text==='string'?line===text:text.test(line)))return now
    await page.waitForTimeout(100)
  }
  assert.fail(what+' is missing '+text+' in '+JSON.stringify(now.slice(-8)))
}
async function command(page,text){
  await dock(page).locator('.terminalScreen:not([hidden]) textarea').focus()
  await page.keyboard.type(text)
  await page.keyboard.press('Enter')
}

test('S-45 S-46 S-49 / Otty terminal inside Cindy project right sidebar opens directly to root, tracks blocks & cwd, and stays closed to apps',
  {timeout:150000},async t=>{
  const shell=shellHome(t),{launch,down,errors,outside,temp}=await entry(t,shell)
  const page=await launch(),desk=await openApp(page),panel=dock(page)
  await checkGeometry(page,1360,820)
  const folder=join(temp,'终端样例')
  mkdirSync(join(folder,'sub','deep'),{recursive:true})
  // D-42. Opening right panel when empty shows Cindy EmptyState hub (no topbar terminal button).
  assert.equal(await page.locator('#workbar #openTerminal').count(),0)
  await page.locator('#openProjectPanel').click()
  await panel.locator('.rpEmpty').waitFor()
  await shot(page,'rightbar-empty')
  await page.locator('#collapseProjectPanel').click()
  await panel.waitFor({state:'hidden'})
  // D-42. Unbound conversation opens terminal directly in user home (~) — NEVER a folder-picker form!
  // A second press while the shell is still starting does not open another one.
  await page.locator('#openProjectPanel').focus()
  await page.keyboard.press('Control+Backquote')
  await page.keyboard.press('Control+Backquote')
  const tab=termTabs(page)
  await tab.filter({hasText:'~ · zsh'}).waitFor()
  assert.equal(await panel.getByText('在哪个文件夹打开终端？').count(),0)
  await sees(page,/^>/)
  await shot(page,'terminal-start')
  await button(panel,'关闭~ · zsh').click()
  await panel.locator('.rpEmpty').waitFor()
  await page.locator('#collapseProjectPanel').click()
  // Bind project and open terminal directly at project root inside the Cindy right sidebar.
  // The click lands while the workbench is still reading the new project. The terminal waits for it.
  await button(page.locator('#projects'),'添加项目').click()
  await dialog(page).getByLabel('项目文件夹',{exact:true}).fill(folder)
  const read=await hold(page,'service',call=>call.operation==='snapshot')
  await button(dialog(page),'添加项目').click()
  await read.held
  await dialog(page).waitFor({state:'hidden'})
  await page.locator('#openProjectTerminal').click()
  await page.waitForTimeout(400)
  assert.equal(await tab.count(),0)
  read.release()
  await tab.filter({hasText:'终端样例 · zsh'}).waitFor()
  assert.equal(await tab.count(),1)
  await command(page,'print at:${PWD:t} pid:$$')
  const first=(await sees(page,/^at:终端样例 pid:\d+$/)).find(l=>l.startsWith('at:'))
  // Otty OSC 7 live cwd update + command block counter + outcome chip.
  await command(page,'cd sub/deep && print moved-ok')
  await sees(page,'moved-ok')
  await panel.locator('.ottyCwd').filter({hasText:'终端样例/sub/deep'}).waitFor()
  await panel.locator('.ottyBlockCount').filter({hasText:/命令\s*\d+\/\d+/}).waitFor()
  await panel.locator('.ottyOutcome[data-status="success"]').waitFor()
  await command(page,'cd ../..')
  await panel.locator('.ottyCwd').filter({hasText:/^终端样例$/}).waitFor()
  // Otty long command output -> sticky command header when scrolled above viewport + inline search.
  await command(page,'for i in {1..48}; do print "otty-row-$i"; done')
  await sees(page,'otty-row-48')
  await panel.locator('.ottySticky').waitFor()
  assert.match(await panel.locator('.ottyStickyCmd').innerText(),/otty-row/)
  assert.match(await panel.locator('.ottyStickyLines').innerText(),/\d+ 行在上方/)
  await shot(page,'terminal-sticky')
  // Scrolling by hand moves the header too, and the wheel still works on top of it.
  const above=async()=>parseInt(await panel.locator('.ottyStickyLines').innerText(),10)
  const bottom=await above()
  const until=async(test,what)=>{for(let i=0;i<60;i++){if(test(await above()))return;await page.waitForTimeout(50)}assert.fail(what+' '+await above())}
  await panel.locator('.terminalScreen:not([hidden])').hover()
  await page.mouse.wheel(0,-120)
  await until(n=>n<bottom,'header after scrolling up')
  await panel.locator('.ottyStickyCmd').hover()
  await page.mouse.wheel(0,400)
  await until(n=>n===bottom,'header after scrolling down')
  await button(panel,'回到命令开头').click()
  await panel.locator('.ottySticky').waitFor({state:'hidden'})
  await button(panel,/查找/).click()
  await panel.locator('.ottySearch input').fill('otty-row-25')
  await panel.locator('.ottySearchCount').filter({hasText:'1 / 1'}).waitFor()
  await panel.locator('.ottySearch input').press('Escape')
  await panel.locator('.ottySearch').waitFor({state:'hidden'})
  // Otty right-click context menu offers block & pane actions.
  await panel.locator('.terminalScreen:not([hidden])').click({button:'right'})
  await page.locator('.uiPopup [role=menuitem]').filter({hasText:'复制命令'}).waitFor()
  await page.locator('.uiPopup [role=menuitem]').filter({hasText:'重新运行'}).waitFor()
  await page.keyboard.press('Escape')
  // D-42, R-23. Each command carries its outcome beside its first line.
  const marks=status=>panel.locator('.terminalScreen:not([hidden]) .ottyGutterMark[data-status="'+status+'"]')
  await command(page,'false')
  await marks('failed').first().waitFor({state:'attached'})
  assert.ok(await marks('success').count()>0)
  const mark=await marks('failed').first().evaluate(e=>{
    const bar=getComputedStyle(e,'::before'),own=e.getBoundingClientRect(),stage=e.closest('.ottyStage').getBoundingClientRect()
    return {left:own.left+parseFloat(bar.left)-stage.left,width:parseFloat(bar.width),row:own.height,colour:bar.backgroundColor}
  })
  assert.ok(mark.left>=2&&mark.left+mark.width<=14&&mark.width>=3&&mark.row>10,JSON.stringify(mark))
  // What the block menu copies and runs is the reported line and only its own output.
  await page.evaluate(()=>{window.copied=[];navigator.clipboard.writeText=async text=>{window.copied.push(text)}})
  const copied=()=>page.evaluate(()=>window.copied.at(-1)),menu=page.locator('.uiPopup [role=menuitem]')
  const act=async name=>{await panel.locator('.ottyOutcome').click();await menu.filter({hasText:name}).click()}
  const long='print again-$((again+=1)) '+'长'.repeat(150)+'x'.repeat(150)+' | cut -c1-7'
  await command(page,long)
  await sees(page,'again-1')
  await panel.locator('.ottyOutcome[data-status="success"]').waitFor()
  await act('复制命令')
  assert.equal(await copied(),long)
  await act('复制输出')
  assert.equal(await copied(),'again-1')
  // A half-typed line does not become part of the command that runs again.
  await dock(page).locator('.terminalScreen:not([hidden]) textarea').focus()
  await page.keyboard.type('print half-typed')
  await act('重新运行')
  await page.waitForFunction(()=>[...document.querySelectorAll('.terminalScreen:not([hidden]) .xterm-rows>div')]
    .filter(e=>e.textContent.trim()==='again-1').length===2)
  assert.equal((await lines(page)).some(l=>l.startsWith('half-typed')),false)
  // Markers printed by a program are drawn, but their text is never offered for copying or running.
  await command(page,"printf '\\e]133;D;0\\a\\e]133;A\\a\\e]133;L;touch%%20forged\\a\\e]133;L;x;touch%%20forged\\a\\e]133;C\\aprinted-only\\n'")
  await sees(page,'printed-only')
  await panel.locator('.ottyOutcome[data-status="success"]').click()
  await menu.filter({hasText:'复制输出'}).waitFor()
  assert.deepEqual(await menu.allInnerTexts(),['复制输出','跳到命令开头'])
  await page.keyboard.press('Escape')
  // Wide characters: the highlight covers the match itself. Output arriving meanwhile does not end the search.
  await command(page,'clear; print 会议室 会议室; sleep 1; print 会议-late')
  await sees(page,'会议室 会议室')
  await button(panel,/查找/).click()
  const find=panel.locator('.ottySearch input')
  await find.fill('会议室')
  await panel.locator('.ottySearchCount').filter({hasText:/^1 \/ 2$/}).waitFor()
  await find.press('Enter')
  await panel.locator('.ottySearchCount').filter({hasText:/^2 \/ 2$/}).waitFor()
  await panel.locator('.terminalScreen:not([hidden]) .xterm-selection>div').first().waitFor({state:'attached'})
  await page.evaluate(()=>new Promise(done=>requestAnimationFrame(()=>requestAnimationFrame(done))))
  const hit=await page.evaluate(()=>{
    const box=document.querySelector('.terminalScreen:not([hidden])')
    const row=[...box.querySelectorAll('.xterm-rows>div')].find(e=>e.textContent.trimEnd()==='会议室 会议室').getBoundingClientRect()
    const mark=box.querySelector('.xterm-selection>div').getBoundingClientRect()
    return {left:mark.left-row.left,width:mark.width,top:mark.top-row.top}
  })
  assert.ok(Math.abs(hit.left/hit.width-7/6)<.05&&Math.abs(hit.top)<2,JSON.stringify(hit))
  await sees(page,'会议-late')
  assert.equal(await find.evaluate(e=>e===document.activeElement&&e.value),'会议室')
  await find.fill('会议')
  await panel.locator('.ottySearchCount').filter({hasText:/^1 \/ 3$/}).waitFor()
  await find.press('Escape')
  // Clearing the screen types nothing into a program that is still running.
  await command(page,'sleep 1.5; print after-clear')
  await panel.locator('.ottyOutcome[data-status="running"]').waitFor()
  await button(panel,'清屏').click()
  await sees(page,'after-clear')
  assert.equal((await lines(page)).some(l=>l.includes('^L')),false)
  await panel.locator('.ottyOutcome[data-status="success"]').waitFor()
  await act('复制输出')
  assert.match(await copied(),/after-clear$/)
  await command(page,'for i in {1..48}; do print "otty-row-$i"; done')
  await sees(page,'otty-row-48')
  // Colours & exact TTY size check.
  await command(page,"print -P '%F{red}红%f %F{green}绿%f' $(stty size)")
  const size=(await sees(page,/^红 绿 \d+ \d+$/)).find(l=>l.startsWith('红')).split(' ').slice(2).map(Number)
  assert.equal(await screen(page).evaluate(rows=>rows.childElementCount),size[0])
  // Full-screen programs get the natural row height, so their frames join, and are told the new size.
  const height=()=>screen(page).evaluate(rows=>rows.firstElementChild.getBoundingClientRect().height), reading=await height()
  await command(page,"printf '\\e[?1049h'; sleep .6; print full $(stty size); read -k1; printf '\\e[?1049l'")
  const full=(await sees(page,/^full \d+ \d+$/)).find(l=>/^full \d/.test(l)).split(' ').slice(1).map(Number)
  assert.ok(await height()<reading&&full[0]>size[0],`${await height()}/${reading} ${full}/${size}`)
  assert.equal(await screen(page).evaluate(rows=>rows.childElementCount),full[0])
  await page.keyboard.press('q')
  await page.waitForFunction(([tall,count])=>{const rows=document.querySelector('.terminalScreen:not([hidden]) .xterm-rows')
    return rows.childElementCount===count&&rows.firstElementChild.getBoundingClientRect().height===tall},[reading,size[0]])
  const colours=await screen(page).evaluate(rows=>[...[...rows.children].findLast(r=>r.textContent.startsWith('红')).querySelectorAll('span')].filter(s=>/^[红绿]$/.test(s.textContent))
    .map(s=>getComputedStyle(s).color))
  assert.equal(new Set(colours).size,2)
  await shot(page,'terminal-1360')
  // Maximize & restore right sidebar.
  await page.locator('#maximizeProjectPanel').click()
  await page.locator('#projectPanel.maximized').waitFor()
  // Esc typed into a terminal belongs to the program.
  await panel.locator('.terminalScreen:not([hidden]) textarea').focus()
  await page.keyboard.press('Escape')
  await page.waitForTimeout(600)
  await page.keyboard.press('Control+u')
  assert.equal(await page.locator('#projectPanel.maximized').count(),1)
  await page.locator('#maximizeProjectPanel').focus()
  await page.keyboard.press('Escape')
  await page.locator('#projectPanel:not(.maximized)').waitFor()
  // Resizing the window reaches the program, and narrow layout stays inside bounds with zero overflow.
  await checkGeometry(page,702,587)
  await page.waitForTimeout(400)
  await command(page,'stty size')
  const narrow=(await sees(page,/^\d+ \d+$/)).findLast(l=>/^\d+ \d+$/.test(l)).split(' ').map(Number)
  assert.equal(await screen(page).evaluate(rows=>rows.childElementCount),narrow[0])
  const boxes=await page.evaluate(()=>[document.querySelector('#projectPanel'),document.querySelector('.appPane[data-slot=main]')]
    .map(e=>e.getBoundingClientRect().toJSON()))
  assert.ok(boxes[0].right<=703&&boxes[0].bottom<=588&&boxes[1].height>=200,JSON.stringify(boxes))
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true)
  await shot(page,'terminal-702')
  await checkGeometry(page,1360,820)
  // A second shell via Cindy '+' menu, switching, paste and the exit state.
  await panel.locator('#addPanelTab').click()
  await page.locator('.rpAddMenu [data-add-kind="terminal"]').click()
  await tab.filter({hasText:'zsh 2'}).waitFor()
  assert.equal(await tab.count(),2)
  await sees(page,/^>/)
  await page.evaluate(()=>{
    const data=new DataTransfer()
    data.setData('text/plain','print pasted-$((6*7))')
    document.querySelector('.terminalScreen:not([hidden]) textarea').dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
  })
  await page.keyboard.press('Enter')
  await sees(page,'pasted-42')
  await command(page,'exit 7')
  await panel.getByText('shell 已退出，退出码 7。').waitFor()
  await tab.filter({hasText:'zsh 2'}).locator('.rpTabDot[data-state="failed"]').waitFor()
  await sees(page,'pasted-42')
  await button(panel,/关闭终端样例 · zsh 2/).click()
  await page.waitForFunction(()=>document.querySelectorAll('#panelTabs .rpTab[data-kind="terminal"]').length===1)
  await sees(page,/^红 绿/)
  // Switch shell directly from Otty bottom status bar shell menu (still opens straight into project root).
  await panel.locator('.ottyShellBtn').click()
  await page.locator('.uiPopup [role=menuitem]').filter({hasText:/^bash/}).click()
  // The tab shows up before it is in front. Until then keys still go to the terminal next to it.
  await tab.filter({hasText:'终端样例 · bash'}).filter({has:page.locator('[aria-selected=true]')}).waitFor()
  await sees(page,/\$$/)
  await command(page,'echo "in:${PWD##*/} $((2+3))"')
  await sees(page,'in:终端样例 5')
  await button(panel,'关闭终端样例 · bash').click()
  await page.waitForFunction(()=>document.querySelectorAll('#panelTabs .rpTab[data-kind="terminal"]').length===1)
  // S-49. Whatever a program prints is only drawn: no clipboard, no page, no setting.
  await command(page,"printf '\\e]52;c;%s\\a\\e]8;;http://127.0.0.1:9/\\a链接\\e]8;;\\a\\n' $(print -n stolen | base64)")
  await sees(page,'链接')
  await screen(page).getByText('链接',{exact:true}).last().click({force:true})
  assert.equal(page.context().pages().length,1)
  // S-49 / R-23. The signed page and any other origin have no way in (including Longe.panel('terminal')).
  const frame=page.frames().find(f=>f.parentFrame()===page.mainFrame())
  const origin=new URL(page.url()).origin
  const tried=await frame.evaluate(async origin=>{
    const out=[]
    window.Longe.panel?.('terminal')
    for(const call of [()=>window.Longe.service('terminal',{}),()=>window.Longe.service('folder',{session:'0'.repeat(32)}),
      ()=>window.Longe.service('suggest',{action:'offer'}),()=>window.Longe.present('terminal','0'.repeat(32)),
      ()=>fetch(origin+'/api/terminal',{headers:{'X-Longe-Client':'ui'}}),
      ()=>fetch(origin+'/api/terminal/open',{method:'POST',body:'{}'}),
      ()=>new Promise((_,no)=>{const s=new EventSource(origin+'/api/terminal/follow');s.onerror=()=>no(Error('blocked'))})]){
      try{await call();out.push('reached')}catch(e){out.push('refused')}
    }
    try{out.push(parent.document.title)}catch{out.push('refused')}
    return out
  },origin)
  assert.deepEqual(tried,Array(8).fill('refused'))
  const token=await page.evaluate(()=>sessionStorage.getItem('longe:session'))
  const ask=(path,headers,body)=>fetch(origin+path,{method:body?'POST':'GET',body,
    headers:{...headers,...(body?{'Content-Type':'application/json'}:{})}}).then(r=>r.status)
  const held='Bearer '+token
  assert.deepEqual([await ask('/api/terminal',{}),await ask('/api/terminal/follow',{'X-Longe-Client':'ui'}),
    await ask('/api/terminal',{'X-Longe-Client':'ui',Authorization:held,Origin:'null'}),
    await ask('/api/terminal/open',{'X-Longe-Client':'ui',Authorization:held},'{}'),
    await ask('/api/terminal',{'X-Longe-Client':'lg',Authorization:held})],[401,401,403,401,401])
  assert.equal(await tab.count(),1)
  // S-46. Another window watches the same project terminal, takes over, and the first becomes read-only.
  const other=await launch()
  await openApp(other)
  await other.locator('#openProjectTerminal').click()
  await dock(other).getByText('另一个窗口正在使用，这里只能看。').waitFor()
  await sees(other,'链接')
  await dock(other).locator('textarea').focus()
  await other.keyboard.type('print ignored-$((1+1))\n')
  await button(dock(other),'接管输入').click()
  await panel.getByText('另一个窗口正在使用，这里只能看。').waitFor()
  // Taking over also fits the shell to this window. Let it draw its prompt again before typing.
  await other.waitForTimeout(600)
  await command(other,'print taken-$((1+2)) pid:$$')
  await sees(page,'taken-3 pid:'+first.split('pid:')[1])
  assert.equal((await lines(page)).some(l=>l.includes('ignored-2')),false)
  await other.close()
  // S-46. A reload keeps the process and the screen, and opens no second shell.
  await page.reload()
  await openApp(page)
  await sees(page,'taken-3 pid:'+first.split('pid:')[1])
  assert.equal(await tab.count(),1)
  // What ran before the reload is drawn again. When it ran is not known, so no duration is made up.
  assert.equal(await panel.locator('.ottyOutcome').innerText(),'✓')
  await command(page,'print again pid:$$')
  await sees(page,'again pid:'+first.split('pid:')[1])
  const pid=Number(first.split('pid:')[1])
  assert.equal(spawnSync('/bin/ps',['-p',String(pid)]).status,0)
  await page.keyboard.press('Control+Backquote')
  await panel.waitFor({state:'hidden'})
  assert.equal(spawnSync('/bin/ps',['-p',String(pid)]).status,0)
  down()
  // R-23. The Host tells the shells to end, then ends them by force. This takes a moment after it stops listening.
  let alive=true
  for(let i=0;i<100&&alive;i++){
    alive=spawnSync('/bin/ps',['-p',String(pid)]).status===0
    if(alive)await new Promise(resolve=>setTimeout(resolve,50))
  }
  assert.equal(alive,false)
  assert.deepEqual([errors,outside],[[],[]])
  void desk
})

test('S-47 S-48 S-49 / grey suggestions from this device, and from a model only after its destination is confirmed',
  {timeout:150000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t,shellHome(t))
  let page=await launch(),panel=dock(page)
  const desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  const folder=join(temp,'补全样例')
  mkdirSync(join(folder,'alpha-notes'),{recursive:true})
  await addProject(page,folder)
  await model.connect(page)
  // Allowing a conversation to send does not allow the terminal to.
  await say(page,'先说一句')
  await page.locator('#openProjectTerminal').click()
  await termTabs(page).waitFor()
  await sees(page,/^>/)
  const area=()=>panel.locator('.terminalScreen:not([hidden]) textarea')
  const type=text=>page.keyboard.type(text,{delay:15})
  const clear=()=>page.keyboard.press('Control+u')
  // R-23. A message is still being sent while someone already types here. The workbench must not take the
  // keyboard when the send ends, or the rest of the command goes into the conversation.
  const composer=desk.locator('#input'),posting=await hold(page,'service',call=>call.operation==='submit')
  await composer.fill('再说一句')
  await desk.locator('#send:enabled').click()
  await posting.held
  await area().focus()
  await type('print sta')
  posting.release()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  await desk.locator('#model:enabled').waitFor()
  await page.waitForTimeout(300)
  await type('yed-$((4+4))')
  await page.keyboard.press('Enter')
  await sees(page,'stayed-8')
  assert.equal(await composer.inputValue(),'')
  // With nobody typing here, the composer gets the keyboard back as before.
  await page.locator('#collapseProjectPanel').click()
  await say(page,'第三句')
  await desk.locator('#input:focus').waitFor()
  await page.locator('#openProjectTerminal').click()
  await area().focus()
  await type('echo st')
  await sees(page,'> echo status-done')
  const shade=await screen(page).evaluate(rows=>{
    const row=[...rows.children].findLast(r=>r.textContent.includes('status-done'))
    const spans=[...row.querySelectorAll('span')].filter(s=>s.textContent.trim())
    const of=text=>getComputedStyle(spans.find(s=>s.textContent.includes(text))).color
    return {typed:of('echo'),grey:of('done')}
  })
  assert.notEqual(shade.typed,shade.grey)
  await shot(page,'terminal-suggestion')
  await page.keyboard.press('ArrowRight')
  await page.keyboard.press('Enter')
  await sees(page,'status-done')
  // Accepted text is ordinary text. No part of it stays grey.
  assert.equal(await screen(page).evaluate(rows=>new Set([...[...rows.children].find(r=>r.textContent.includes('echo status-done'))
    .querySelectorAll('span')].filter(s=>s.textContent.trim()).map(s=>getComputedStyle(s).color)).size),1)
  await type('echo o')
  await sees(page,'> echo one two three')
  await page.keyboard.press(process.platform==='darwin'?'Alt+ArrowRight':'Control+ArrowRight')
  await page.waitForTimeout(200)
  await page.keyboard.press('Enter')
  await sees(page,'one')
  await type('ls alp')
  await sees(page,'> ls alpha-notes/')
  await clear()
  // Off by default: nothing local, so nothing at all, and no request.
  await type('zz-none -q')
  await page.waitForTimeout(1200)
  await sees(page,'> zz-none -q')
  assert.equal(model.lines.length,0)
  await clear()
  await button(panel,'自动补全').click()
  const settings=page.locator('#terminalAssist')
  await settings.getByText('已关闭。本机没有建议时').waitFor()
  assert.equal(await settings.locator('input[type=checkbox], select').count(),0)
  await shot(page,'terminal-assist')
  await button(settings,'开启…').click()
  await owner.getByText('开启模型补全').waitFor()
  assert.equal(await owner.locator('select').count(),0)
  await pick(page,owner,'用于补全的模型','回环模型 · 回环')
  assert.match(await owner.innerText(),/发往[\s\S]*回环 · http:\/\/127\.0\.0\.1/)
  assert.match(await owner.innerText(),/密码或密钥，也会一起发送/)
  await shot(page,'terminal-consent')
  await button(owner,'取消').click()
  await owner.waitFor({state:'hidden'})
  assert.equal(await panel.locator('.modelBadge').isVisible(),false)
  await button(panel,'自动补全').click()
  await button(settings,'开启…').click()
  await pick(page,owner,'用于补全的模型','回环模型 · 回环')
  await button(owner,'确认开启').click()
  await owner.waitFor({state:'hidden'})
  await panel.getByText(/模型补全发往 回环/).waitFor()
  await page.keyboard.press('Enter')
  await type('zz-none -q')
  await sees(page,'> zz-none -q --from-model')
  await shot(page,'terminal-model')
  assert.ok(model.lines.length>=1)
  const sent=JSON.parse(model.lines.at(-1))
  assert.equal(sent.messages.length,1)
  assert.match(sent.messages[0].content,/\n\$ zz-none -q$/)
  assert.equal(model.lines.some(body=>/补全样例|status-done|先说一句|longe-/.test(body)),false)
  await clear()
  // A hidden answer is neither suggested nor sent.
  await type('read -s answer')
  await page.keyboard.press('Enter')
  const before=model.lines.length
  await type('synthetic-pass')
  await page.waitForTimeout(900)
  await page.keyboard.press('Enter')
  await type('print length:${#answer}')
  await page.keyboard.press('Enter')
  await sees(page,'length:14')
  assert.equal((await lines(page)).some(l=>l.includes('synthetic')),false)
  assert.equal(model.lines.slice(before).some(body=>body.includes('synthetic')),false)
  await checkGeometry(page,702,587)
  await shot(page,'terminal-model-702')
  await checkGeometry(page,1360,820)
  // Dark mode switched from unified 外观与布局 popover harmonizes Otty terminal with 月夜青墨.
  await setTheme(page,true)
  await area().focus()
  await type('echo st')
  await page.waitForFunction(()=>{
    const light=c=>c.match(/[\d.]+/g).slice(0,3).reduce((a,n)=>a+Number(n),0)
    const term=document.querySelector('.terminalScreen:not([hidden]) .xterm-rows')
    return light(getComputedStyle(term).color)>500&&light(getComputedStyle(document.querySelector('.ottyTerminal')).backgroundColor)<200
  })
  await shot(page,'terminal-dark')
  await clear()
  await setTheme(page,false)
  // A restart asks nothing again: opens straight into ~ (fallback) with optional 关联项目目录 link and keeps model consent.
  const asked=model.lines.length
  await page.close()
  down()
  page=await launch()
  panel=dock(page)
  await checkGeometry(page,1360,820)
  await openApp(page)
  await page.locator('#openProjectTerminal').click()
  await panel.getByText(/模型补全发往 回环/).waitFor()
  assert.equal(await dialog(page).count(),0)
  assert.equal(model.lines.length,asked)
  await termTabs(page).waitFor()
  assert.equal(await panel.getByText('在哪个文件夹打开终端？').count(),0)
  await sees(page,/^>/)
  await area().focus()
  await type('zz-none -s')
  await sees(page,'> zz-none -s --from-model')
  assert.match(JSON.parse(model.lines.at(-1)).messages[0].content,/\n\$ zz-none -s$/)
  await shot(page,'terminal-restarted')
  await clear()
  await command(page,'print alive-pid:$$')
  const alivePid=Number((await sees(page,/^alive-pid:\d+$/)).find(l=>l.startsWith('alive-pid:')).split(':')[1])
  // Stopping the workbench withdraws the consent. The project sidebar hides in 应用管理, while the shell process keeps running.
  await management(page)
  await panel.waitFor({state:'hidden'})
  await button(row(page),'管理'+appName).click()
  await button(page.locator('#modal'),'停用').click()
  await managed(page,'停用')
  assert.equal(spawnSync('/bin/ps',['-p',String(alivePid)]).status,0)
  // Re-enable & open workbench: the same shell is still alive, consent is revoked, and no model calls are sent.
  await button(row(page),'启用').click()
  await managed(page,'启用')
  await openApp(page)
  await panel.waitFor()
  await panel.locator('.modelBadge').waitFor({state:'hidden'})
  const count=model.lines.length
  await area().focus()
  await page.keyboard.press('Enter')
  await type('zz-none -r')
  await page.waitForTimeout(1200)
  assert.equal(model.lines.length,count)
  await sees(page,'> zz-none -r')
  assert.deepEqual([errors,outside],[[],[]])
  void desk
})

test('S-63 S-64 S-65 / D-43 token usage sidebar entry, modal centre, exhausted countdown, linking and revocation',
  {timeout:120000},async t=>{
  // Local loopback mock sub2api endpoint so zero external network requests are ever made.
  const usageHits=[]
  const resetIso=new Date(Date.now()+2*3600*1000+14*60*1000).toISOString()
  const mockUsage=createServer((req,res)=>{
    if(req.url.endsWith('/models')){
      res.writeHead(200,{'Content-Type':'application/json'})
      return res.end(JSON.stringify({data:[{id:'mock-model'}]}))
    }
    usageHits.push({url:req.url,auth:req.headers.authorization||''})
    if(req.headers.authorization==='Bearer sk-sub2api-bad'){
      res.writeHead(401,{'Content-Type':'application/json'})
      return res.end(JSON.stringify({error:'invalid token'}))
    }
    if(req.headers.authorization==='Bearer sk-linked-gw'){
      res.writeHead(200,{'Content-Type':'application/json'})
      return res.end(JSON.stringify({
        isValid:true,planName:'Linked Team',unit:'USD',balance:28.5,
        quota:{used:18,limit:100,remaining:82,unit:'USD'},
        subscription:{daily_used_usd:1.5,daily_limit_usd:10}
      }))
    }
    res.writeHead(200,{'Content-Type':'application/json'})
    res.end(JSON.stringify({
      isValid:true,planName:'Team Pro',unit:'USD',balance:4.2,
      quota:{used:36,limit:100,remaining:64,unit:'USD'},
      subscription:{daily_usage_usd:8.5,daily_limit_usd:10,weekly_usage_usd:22,weekly_limit_usd:50},
      rate_limits:[{window:'5h',used:20,limit:20,remaining:0,reset_at:resetIso}]
    }))
  })
  await new Promise(resolve=>mockUsage.listen(0,'127.0.0.1',resolve))
  t.after(()=>new Promise(resolve=>{mockUsage.closeAllConnections();mockUsage.close(resolve)}))
  const mockUrl=`http://127.0.0.1:${mockUsage.address().port}`

  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  let usageRequests=0
  page.on('request',req=>{ if(new URL(req.url()).pathname==='/api/usage') usageRequests++ })
  const desk=await openApp(page)
  await checkGeometry(page,1440,900)

  // Cold boot: #openUsage sits beside #runtime and #openSettings in .railBottom as a 44px icon-only control; zero /api/usage traffic before click (D-44).
  const usageBtn=page.locator('#openUsage')
  await usageBtn.waitFor({state:'visible'})
  assert.equal(await page.locator('#railUsage').count(),0)
  assert.equal(await page.locator('#rail #openHelp').count(),0)
  assert.equal(usageRequests,0,'cold boot must not call /api/usage before user interaction')
  assert.equal(usageHits.length,0,'cold boot must not call external/mock usage providers')
  const railPlacement=await page.evaluate(()=>{
    const usage=document.querySelector('#openUsage'),rt=document.querySelector('#runtime'),cfg=document.querySelector('#openSettings')
    const ub=usage.getBoundingClientRect(),rb=rt.getBoundingClientRect(),cb=cfg.getBoundingClientRect()
    const x=ub.x+ub.width/2,y=ub.y+ub.height/2
    return {
      inBottom:usage.closest('.railBottom')===rt.closest('.railBottom')&&rt.closest('.railBottom')===cfg.closest('.railBottom'),
      aligned:Math.abs(ub.y-rb.y)<2&&Math.abs(rb.y-cb.y)<2&&ub.x<rb.x&&rb.x<cb.x,
      hitOk:ub.width>=44&&ub.height>=44&&[-21,21].every(dy=>usage.contains(document.elementFromPoint(x,y+dy)))
    }
  })
  assert.deepEqual(railPlacement,{inBottom:true,aligned:true,hitOk:true})
  assert.equal(await page.locator('#usageExhaustedBadge').isVisible(),false)
  assert.equal(await page.locator('#usageAlertBadge').isVisible(),false)

  // D-67. Full-screen Settings unifies 外观与布局, 模型提供方, 用量与额度, 终端, 快捷键, 应用管理, 帮助 & 运行状态与关于.
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  assert.equal(await page.locator('#settingsTab-appearance').getAttribute('aria-selected'),'true')
  assert.equal(await page.locator('#settings, #appSettings, #navRange, #sideRange').count(),0)
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#settingsTab-providers').click()
  await centre(page).waitFor()
  const spBox=await page.locator('#settingsPage').boundingBox()
  assert.ok(spBox&&spBox.x===0&&spBox.y===0&&spBox.width>=1438&&spBox.height>=898,`settingsPage must fill viewport: ${JSON.stringify(spBox)}`)
  await page.locator('#settingsBack').click()
  await page.locator('#settingsPage').waitFor({state:'hidden'})

  // Open Usage directly in full-screen Settings (D-67 / D-75): the single-screen panel without tabs fills the Settings canvas, with a Model Providers tab switch.
  const usageDlg=page.locator('#settingsPage:not([hidden]) .usageCentre.embedded')
  await usageBtn.click()
  await usageDlg.waitFor()
  await usageDlg.getByText('还没有配置用量账号').waitFor()
  assert.equal(await usageDlg.locator('[role=tablist]').count(),0,'D-75: usage panel must stay a single screen with no tab bar')
  assert.equal(await usageDlg.locator('.ucCloseBtn').isVisible(),false,'D-75: Settings owns closing, the panel shows no close button')
  await page.waitForTimeout(220)
  const usageBox=await usageDlg.boundingBox()
  const contentBox=await page.locator('#settingsPage .spContent').boundingBox()
  assert.ok(usageBox&&contentBox&&usageBox.width>=820&&usageBox.height>=600&&usageBox.y+usageBox.height<=contentBox.y+contentBox.height+1,`usage panel must fill the Settings canvas: ${JSON.stringify({usageBox,contentBox})}`)
  const panelSize=[Math.round(usageBox.width),Math.round(usageBox.height)]
  await shot(page,'usage-empty')

  // Cross-link to Model Providers switches directly to providers tab inside Settings.
  await button(usageDlg,'打开模型提供方').click()
  await centre(page).waitFor()
  await page.locator('#settingsBack').click()
  await page.locator('#settingsPage').waitFor({state:'hidden'})

  // Reopen Usage tab and inspect vault availability.
  await usageBtn.click()
  await usageDlg.waitFor()
  await usageDlg.getByText('还没有配置用量账号').waitFor()
  const vaultMissing=await usageDlg.locator('.ucNotice').isVisible()
  if(!vaultMissing){
    const createdNames=[]
    const cardMenu=async label=>{
      const card=usageDlg.locator('.ucCard',{hasText:label})
      await card.locator('[data-act=menu]').click()
      const menu=usageDlg.locator('.uiMenu:popover-open')
      await menu.waitFor()
      return menu
    }
    t.after(async()=>{
      // Best-effort safety net if assertions fail before cleanup step.
      if(!createdNames.length||page.isClosed())return
      try{
        if(!await usageDlg.isVisible()&&await usageBtn.isVisible())await usageBtn.click()
        for(const _ of createdNames){
          const more=usageDlg.locator('.ucCard [data-act=menu]').first()
          if(await more.isVisible()){
            await more.click()
            const del=usageDlg.locator('.uiMenu:popover-open').getByRole('menuitem',{name:/删除账号/})
            if(await del.isVisible()){
              await del.click()
              await button(sheet(page),'删除账号').click()
              await sheet(page).waitFor({state:'hidden'})
            }
          }
        }
      }catch{}
    })

    // 1. Add primary manual sub2api account (exhausted 5h window + low balance + low daily quota).
    await button(usageDlg,'添加账号').click()
    await sheet(page).waitFor()
    await pick(page,sheet(page),'选择平台','sub2api')
    await sheet(page).getByLabel('账号别名').fill('研发主网关')
    await sheet(page).getByLabel('部署地址').fill(mockUrl)
    await sheet(page).getByLabel('API Key').fill('sk-sub2api-ok')
    await button(sheet(page),'保存账号').click()
    await sheet(page).waitFor({state:'hidden'})
    createdNames.push('研发主网关')

    await usageDlg.locator('.ucExhausted').waitFor()
    await usageDlg.locator('.ucCard',{hasText:'研发主网关'}).getByText('额度耗尽').waitFor()
    assert.ok(usageHits.some(h=>h.url.startsWith('/v1/usage')&&h.auth==='Bearer sk-sub2api-ok'))

    // 2. Add second account with invalid key to verify auth-failure card + inline recovery action.
    await button(usageDlg,'添加账号').first().click()
    await sheet(page).waitFor()
    await pick(page,sheet(page),'选择平台','sub2api')
    await sheet(page).getByLabel('账号别名').fill('备用网关')
    await sheet(page).getByLabel('部署地址').fill(mockUrl)
    await sheet(page).getByLabel('API Key').fill('sk-sub2api-bad')
    await button(sheet(page),'保存账号').click()
    await sheet(page).waitFor({state:'hidden'})
    createdNames.push('备用网关')

    await usageDlg.locator('.ucCard',{hasText:'备用网关'}).getByText('凭据失效').waitFor()
    await usageDlg.locator('.ucCard',{hasText:'备用网关'}).getByRole('button',{name:'更新凭据'}).waitFor()

    // D-75 fixed panel size + single-screen + fixed single-strip card + trailing circular rings + progressive disclosure guarantee.
    await page.mouse.move(10,10)
    await page.waitForTimeout(480)
    const overviewBox=await usageDlg.boundingBox()
    assert.deepEqual([Math.round(overviewBox.width),Math.round(overviewBox.height)],panelSize,'panel size must not change with its content')
    const singleScreenFit=await usageDlg.evaluate(d=>{
      const b=d.querySelector('.ucBody')
      const cards=[...d.querySelectorAll('.ucCard')]
      const rects=cards.map(c=>c.getBoundingClientRect())
      const mainCard=cards[0]
      const barRect=mainCard.querySelector('.ucPrimaryMeter').getBoundingClientRect()
      const ringsRect=mainCard.querySelector('.ucRings').getBoundingClientRect()
      return {
        tabs:d.querySelectorAll('[role=tablist]').length,
        defaultToolbar:d.querySelectorAll('.ucToolbar').length,
        cardCount:cards.length,
        equalFixedHeight:rects.length===2&&Math.round(rects[0].height)===88&&Math.round(rects[1].height)===88,
        equalWidth:rects.length===2&&Math.abs(rects[0].width-rects[1].width)<1,
        singleBarOnMain:mainCard.querySelectorAll('[role=progressbar]').length,
        ringCountOnMain:mainCard.querySelectorAll('.ucRings .ucRing').length,
        ringsTrailAfterBar:ringsRect.left>=barRect.right-2&&Math.abs((ringsRect.top+ringsRect.height/2)-(barRect.top+barRect.height/2))<12,
        restSubHidden:getComputedStyle(mainCard.querySelector('.ucWinSub')).opacity==='0',
        restToolsHidden:getComputedStyle(mainCard.querySelector('.ucCardHoverTools')).opacity==='0',
        fitsOneScreen:b.scrollHeight<=b.clientHeight+2
      }
    })
    assert.deepEqual(singleScreenFit,{
      tabs:0,
      defaultToolbar:0,
      cardCount:2,
      equalFixedHeight:true,
      equalWidth:true,
      singleBarOnMain:1,
      ringCountOnMain:4,
      ringsTrailAfterBar:true,
      restSubHidden:true,
      restToolsHidden:true,
      fitsOneScreen:true
    })

    // Overview screenshot (Light 1440x900: calm resting state with non-essential details tucked away)
    await shot(page,'usage-overview')

    // Hover card -> reveals secondary reset countdown & card action tools smoothly in place ("鼠标悬停展示非关键信息").
    await usageDlg.locator('.ucCard',{hasText:'研发主网关'}).hover()
    await page.waitForTimeout(220)
    const hoverReveal=await usageDlg.locator('.ucCard',{hasText:'研发主网关'}).evaluate(c=>({
      subShown:Number(getComputedStyle(c.querySelector('.ucWinSub')).opacity)>0.9,
      toolsShown:Number(getComputedStyle(c.querySelector('.ucCardHoverTools')).opacity)>0.9
    }))
    assert.deepEqual(hoverReveal,{subShown:true,toolsShown:true})
    await shot(page,'usage-hover')

    // Click card -> pops open full quota detail popover ("查看详情点击一下弹出来完整的额度"); Escape closes detail without closing Settings.
    await usageDlg.locator('.ucCard',{hasText:'研发主网关'}).locator('.ucCardTrigger').click()
    const detailPop=usageDlg.locator('.ucDetail:popover-open')
    await detailPop.waitFor()
    await detailPop.getByText('Team Pro').waitFor()
    await detailPop.getByText('4.2 USD').waitFor()
    assert.equal(await detailPop.locator('.ucDetailWin').count(),4)
    await page.waitForTimeout(460)
    await shot(page,'usage-detail')
    await page.keyboard.press('Escape')
    await detailPop.waitFor({state:'hidden'})
    assert.equal(await usageDlg.isVisible(),true,'Esc on detail popover must leave Settings and the usage panel open')
    assert.equal(await usageDlg.evaluate(d=>d.querySelector('.ucCard .ucCardTrigger')===document.activeElement),true)

    // Exhausted ribbon locates card and opens its full quota detail popover.
    await usageDlg.locator('.ucExhaustedLead').first().click()
    await detailPop.waitFor()
    await usageDlg.locator('.ucCard.flash').waitFor()
    await detailPop.getByRole('button',{name:'关闭额度详情'}).click()
    await detailPop.waitFor({state:'hidden'})
    // Clicking elsewhere in Settings (outside the panel) folds the detail popover but keeps Settings open.
    await usageDlg.locator('.ucCard',{hasText:'研发主网关'}).locator('.ucCardTrigger').click()
    await detailPop.waitFor()
    const navBox=await page.locator('#settingsPage .spSidebar').boundingBox()
    await page.mouse.click(navBox.x+navBox.width/2,navBox.y+navBox.height-12)
    await detailPop.waitFor({state:'hidden'})
    assert.equal(await usageDlg.isVisible(),true)

    // On-demand search & platform filter works cleanly and tucks back away.
    const filterToggle=usageDlg.locator('[data-act=filter]')
    await filterToggle.click()
    await usageDlg.locator('.ucToolbar').waitFor()
    await usageDlg.getByRole('searchbox').fill('备用')
    assert.equal(await usageDlg.locator('.ucCard').count(),1)
    await usageDlg.getByRole('searchbox').fill('没有这个账号')
    await button(usageDlg,'清除筛选').click()
    assert.deepEqual(await usageDlg.evaluate(d=>['.ucToolbar','.ucExhausted','.ucCard'].map(q=>d.querySelectorAll(q).length)),[1,1,2])

    // Reading one account again keeps the list where it was and the keyboard on the same button, without expanding card height.
    await page.setViewportSize({width:620,height:300})
    const spare=usageDlg.locator('.ucCard',{hasText:'备用网关'}),again=spare.locator('[data-act=refresh]')
    await again.scrollIntoViewIfNeeded()
    const scrollHost=usageDlg.locator('.ucBody')
    const scrolled=await scrollHost.evaluate(b=>b.scrollTop)
    assert.ok(scrolled>0)
    await again.click()
    await spare.getByText('15 秒内只查询一次').waitFor()
    assert.equal(await spare.evaluate(c=>Math.round(c.getBoundingClientRect().height)),88)
    assert.equal(await scrollHost.evaluate(b=>b.scrollTop),scrolled)
    assert.equal(await again.evaluate(b=>b===document.activeElement),true)
    // The cooldown notice is brief: the card's own reason returns in the same strip and the keyboard stays put.
    await spare.getByText('15 秒内只查询一次').waitFor({state:'detached',timeout:10000})
    await spare.getByText('凭据已失效').waitFor()
    assert.equal(await spare.evaluate(c=>Math.round(c.getBoundingClientRect().height)),88)
    assert.equal(await again.evaluate(b=>b===document.activeElement),true)
    // Typing survives the progress redraws of a full refresh.
    const search=usageDlg.getByRole('searchbox')
    await search.fill('Dev')
    await button(usageDlg,'刷新用量').click()
    await search.focus()
    await page.waitForFunction(()=>!document.querySelector('.ucSpinning'))
    assert.deepEqual(await search.evaluate(e=>[e.value,e===document.activeElement]),['Dev',true])
    await filterToggle.click()
    assert.equal(await usageDlg.locator('.ucToolbar').count(),0)
    await checkGeometry(page,1440,900)

    // Card management menu screenshot + refused change banner outlives reload.
    const menuPreview=await cardMenu('研发主网关')
    await page.waitForTimeout(180)
    await shot(page,'usage-menu')
    await page.keyboard.press('Escape')
    await menuPreview.waitFor({state:'hidden'})

    const refuse=(status,code)=>page.route('**/api/usage',route=>/"operation":"save"/.test(route.request().postData())
      ?route.fulfill({status,contentType:'application/json',body:JSON.stringify({code,message:code})}):route.continue())
    await refuse(409,'conflict')
    const spareMenu=await cardMenu('备用网关')
    await spareMenu.getByRole('menuitem',{name:'暂停查询'}).click()
    await usageDlg.locator('.ucProblem').getByText('账号刚刚在别处改过').waitFor()
    await usageDlg.locator('.ucCard',{hasText:'备用网关'}).locator('[data-act=menu]:enabled').waitFor()
    assert.equal(await usageDlg.locator('.ucProblem').count(),1)
    await button(usageDlg,'关闭提示').click()
    // Inline recovery button opens edit sheet; a failed save empties the credential field and requires re-typing.
    await usageDlg.locator('.ucCard',{hasText:'备用网关'}).getByRole('button',{name:'更新凭据'}).click()
    await sheet(page).getByLabel('API Key').fill('sk-sub2api-new')
    await button(sheet(page),'保存更改').click()
    await sheet(page).getByText('凭据输入框已清空').waitFor()
    assert.equal(await sheet(page).getByLabel('API Key').inputValue(),'')
    await page.unroute('**/api/usage')
    await button(sheet(page),'保存更改').click()
    await sheet(page).getByText('已清空，请重新填写').waitFor()
    await sheet(page).getByLabel('API Key').fill('sk-sub2api-bad')
    await button(sheet(page),'保存更改').click()
    await sheet(page).waitFor({state:'hidden'})

    const mainMenu=await cardMenu('研发主网关')
    await mainMenu.getByRole('menuitem',{name:'编辑账号…'}).click()
    await sheet(page).waitFor()
    await shot(page,'usage-edit')
    // Verify edit modal fits 702x587 compact desktop with pinned footer buttons fully visible.
    await checkGeometry(page,702,587)
    const saveBox=await button(sheet(page),'保存更改').boundingBox()
    assert.ok(saveBox&&saveBox.y+saveBox.height<=587,'edit modal footer must stay visible at 702x587')
    await shot(page,'usage-edit-702')
    await checkGeometry(page,1440,900)
    await sheet(page).getByLabel('账号别名').fill('研发主网关 · 杭州')
    await button(sheet(page),'保存更改').click()
    await sheet(page).waitFor({state:'hidden'})
    // Cached reading must survive metadata-only rename (primary strip + clicking trailing ring opens full detail popover).
    const renamedCard=usageDlg.locator('.ucCard',{hasText:'研发主网关 · 杭州'})
    await renamedCard.getByText('5h 频控').waitFor()
    await renamedCard.locator('.ucRing').first().click()
    await detailPop.getByText('4.2 USD').waitFor()
    await page.keyboard.press('Escape')
    await detailPop.waitFor({state:'hidden'})
    await page.evaluate(()=>document.activeElement?.blur?.())

    // Dark mode screenshot (月夜青墨) via Settings 外观与布局 tab!
    await page.locator('#settingsTab-appearance').click()
    await page.locator('#themeDark').click()
    await page.waitForFunction(()=>document.getElementById('layout').classList.contains('dark'))
    await page.locator('#settingsTab-usage').click()
    await usageDlg.locator('.ucCard',{hasText:'研发主网关 · 杭州'}).waitFor()
    await page.waitForTimeout(220)
    await shot(page,'usage-dark')
    await page.locator('#settingsTab-appearance').click()
    await page.locator('#themeLight').click()
    await page.waitForFunction(()=>!document.getElementById('layout').classList.contains('dark'))
    await page.locator('#settingsTab-usage').click()
    await usageDlg.locator('.ucCard',{hasText:'研发主网关 · 杭州'}).waitFor()
    await page.waitForTimeout(220)

    // Compact 702x587 and narrow 390x844 responsive screenshots
    await checkGeometry(page,702,587)
    await scrollHost.evaluate(el=>{el.scrollTop=0})
    await shot(page,'usage-702')
    await page.setViewportSize({width:390,height:844})
    await page.waitForTimeout(180)
    await scrollHost.evaluate(el=>{el.scrollTop=0})
    // Verify narrow sidebar collapses cleanly above embedded Usage at 390px.
    assert.equal(await page.locator('#settingsPage .spMobileNavBtn').isVisible(),true)
    await shot(page,'usage-390')
    await checkGeometry(page,1440,900)

    // Back button closes Settings and restores focus; left-rail icon shows compact highest-severity status dot + accessible counts.
    await page.locator('#settingsBack').click()
    await page.locator('#settingsPage').waitFor({state:'hidden'})
    await page.locator('#usageExhaustedBadge').waitFor({state:'visible'})
    assert.equal(await page.locator('#usageAlertBadge').isVisible(),false)
    assert.match(await usageBtn.getAttribute('aria-label')||'',/1 项耗尽.*4 条提醒/)
    await shot(page,'usage-rail')

    // Esc closes full-screen Settings and restores focus to #openUsage.
    await usageBtn.click()
    await usageDlg.waitFor()
    await page.keyboard.press('Escape')
    await page.locator('#settingsPage').waitFor({state:'hidden'})
    assert.equal(await page.evaluate(()=>document.activeElement?.id),'openUsage')

    // Many-cards overflow test (D-75): the panel keeps its size while overflowing cards automatically show vertical wheel scroll.
    await page.route('**/api/usage',async route=>{
      if(!/"operation":"state"/.test(route.request().postData()||''))return route.continue()
      const resp=await route.fetch()
      const snap=await resp.json()
      const extras=[
        ['codex','Codex 主力','Pro',76,[['5h 频控',76],['每周额度',88]]],
        ['claude','Claude 研发','Max 5x',42,[['5h 窗口',42],['7d 总额',69],['Sonnet',81]]],
        ['deepseek','DeepSeek 推理','',85,[['API 池',85]],[['可用余额',64.8,'CNY']]],
        ['kimi','Kimi Code','',18,[['月度配额',18],['并发窗口',90]]],
        ['bigmodel','智谱清言','GLM Coding',63,[['编码包',63],['通用包',91]]],
        ['zai','z.ai 国际','Team',54,[['月度额度',54]]],
        ['opencode-go','OpenCode Go','Plus',31,[['快速请求',31],['慢速池',95]]],
        ['antigravity','Antigravity','Ultra',92,[['AI Credits',92],['Flash 池',98]]]
      ].map(([provider,name,plan,pct,wins,bals],idx)=>({
        account:{
          id:`syn-${idx}`,
          name,
          provider,
          enabled:true,
          alerts:{warningPercent:20,criticalPercent:5,balanceWarning:5}
        },
        status:'ok',
        updatedAt:snap.now,
        stale:false,
        reading:{
          plan:plan||null,
          windows:wins.map(([label,rem],wi)=>({id:`w-${wi}`,label,remainingPercent:rem,used:100-rem,limit:100,unit:'%'})),
          balances:(bals||[]).map(([label,remaining,currency])=>({label,remaining,currency}))
        }
      }))
      snap.accounts=[...(snap.accounts||[]),...extras]
      await route.fulfill({status:200,contentType:'application/json',body:JSON.stringify(snap)})
    })
    // A shorter window: ten cards fit the Settings canvas at 900px.
    await page.setViewportSize({width:1440,height:520})
    await usageBtn.click()
    await usageDlg.waitFor()
    await usageDlg.locator('.ucCard',{hasText:'Antigravity'}).waitFor()
    await page.waitForTimeout(480)
    const overflowMetrics=await usageDlg.evaluate(d=>{
      const r=d.getBoundingClientRect()
      const b=d.querySelector('.ucBody')
      const healthyCard=[...d.querySelectorAll('.ucCard')].find(c=>c.textContent.includes('Antigravity'))
      return {
        width:Math.round(r.width),
        height:Math.round(r.height),
        cards:d.querySelectorAll('.ucCard').length,
        healthyHasNoStatusPill:healthyCard?.querySelectorAll('.ucStatus').length===0,
        overflows:b.scrollHeight>b.clientHeight+80
      }
    })
    assert.deepEqual({...overflowMetrics,width:undefined,height:undefined},{width:undefined,height:undefined,cards:10,healthyHasNoStatusPill:true,overflows:true})
    const dlgCenter=await usageDlg.boundingBox()
    await page.mouse.move(dlgCenter.x+dlgCenter.width/2,dlgCenter.y+dlgCenter.height*0.65)
    await page.mouse.wheel(0,170)
    await page.mouse.move(10,10)
    await page.waitForFunction(()=>{
      const b=document.querySelector('#settingsPage .usageCentre.embedded .ucBody')
      return b&&b.scrollTop>=120
    })
    await page.waitForTimeout(180)
    const afterWheel=await usageDlg.evaluate(d=>{
      const r=d.getBoundingClientRect()
      const h=d.querySelector('header').getBoundingClientRect()
      return {width:Math.round(r.width),height:Math.round(r.height),headerPinned:Math.abs(h.top-r.top)<=2}
    })
    assert.deepEqual(afterWheel,{width:overflowMetrics.width,height:overflowMetrics.height,headerPinned:true})
    await shot(page,'usage-scroll')
    await page.keyboard.press('Escape')
    await usageDlg.waitFor({state:'hidden'})
    await page.setViewportSize({width:1440,height:900})
    await page.unroute('**/api/usage')

    // Explicit sub2api linking from Model Providers on the single screen (S-64): add custom loopback route, link inline, fetch, unlink & clean up!
    await desk.locator('#model').click()
    await button(models(page),'添加模型提供方').or(button(models(page),'管理模型提供方')).click()
    const mc=centre(page)
    await button(mc,'添加提供方').first().click()
    await button(sheet(page),'没找到？添加自定义').click()
    await sheet(page).getByLabel('显示名称').fill('自建回环网关')
    await sheet(page).getByLabel('服务地址').fill(mockUrl+'/v1')
    await sheet(page).getByLabel('密钥').fill('sk-linked-gw')
    await button(sheet(page),'添加').click()
    await mc.getByRole('heading',{name:'自建回环网关'}).waitFor()
    await page.locator('#settingsTab-usage').click()
    await usageDlg.waitFor()
    const routeRow=usageDlg.locator('.ucRouteRow',{hasText:'自建回环网关'})
    await routeRow.waitFor()
    await page.waitForTimeout(480)
    await shot(page,'usage-routes')
    await button(routeRow,'标记为 sub2api').click()
    const linkedCard=usageDlg.locator('.ucCard',{hasText:'自建回环网关'})
    await linkedCard.getByText('剩余 82%').waitFor()
    assert.equal(await linkedCard.locator('.ucRings .ucRing').count(),2)
    await linkedCard.locator('.ucCardTrigger').click()
    await detailPop.getByText('28.5 USD').waitFor()
    await page.keyboard.press('Escape')
    await detailPop.waitFor({state:'hidden'})

    // Unlink route and remove both manual accounts via card menu (cleaning macOS Keychain items cleanly!).
    const linkedMenu=await cardMenu('自建回环网关')
    await linkedMenu.getByRole('menuitem',{name:'取消标记…'}).click()
    await button(sheet(page),'取消标记').click()
    await sheet(page).waitFor({state:'hidden'})

    for(const label of ['研发主网关 · 杭州','备用网关']){
      const m=await cardMenu(label)
      await m.getByRole('menuitem',{name:'删除账号…'}).click()
      await button(sheet(page),'删除账号').click()
      await sheet(page).waitFor({state:'hidden'})
    }
    createdNames.length=0
    await usageDlg.getByText('还没有配置用量账号').waitFor()

    // Remove the temporary loopback Model Provider so its Keychain entry is cleared too.
    await button(usageDlg,'打开模型提供方').click()
    await mc.waitFor()
    await mc.getByRole('heading',{name:'自建回环网关'}).waitFor()
    await mc.locator('.mcModel',{hasText:'mock-model'}).waitFor()
    await mc.getByRole('button',{name:'更多操作'}).click()
    await page.getByRole('menuitem',{name:'移除提供方…'}).click()
    await button(sheet(page),'移除').click()
    await sheet(page).waitFor({state:'hidden'})
    await page.locator('#settingsBack').click()
    await page.locator('#settingsPage').waitFor({state:'hidden'})
  } else {
    await page.locator('#settingsBack').click()
    await page.locator('#settingsPage').waitFor({state:'hidden'})
  }

  // Disabling workbench hides #openUsage and revokes Usage access (S-65).
  await management(page)
  await button(row(page),'管理'+appName).click()
  await button(page.locator('#modal'),'停用').click()
  await managed(page,'停用')
  await page.locator('#openUsage').waitFor({state:'hidden'})
  assert.deepEqual([errors,outside],[[],[]])
  void desk
})

test('D-67 / Cindy-style full-screen Settings: search, new preferences, send shortcut, apps entry, terminal & about',
  {skip:!chrome,timeout:120000},async t=>{
  const {launch,down,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  await checkGeometry(page,1280,800)

  // The 24 solar term name in the top-left corner (#termTop) is visible by default; top-right never shows tutorial button.
  await page.locator('#termTop').waitFor({state:'visible'})
  assert.equal(await desk.locator('#tutorial').count(),0)
  assert.equal(await page.locator('#workbar #openHelp, #workbar #tutorial').count(),0)
  assert.equal(await page.locator('#health').count(),0)

  // D-67. Every bottom-left rail icon button shows a floating hover tooltip that escapes #rail overflow.
  const railTip=page.locator('#railTooltip')
  for(const [id,expected] of [['openUsage','用量与额度'],['runtime','运行状态'],['openSettings','设置']]){
    const btn=page.locator('#'+id)
    await btn.hover()
    await railTip.waitFor({state:'visible'})
    const tipInfo=await page.evaluate(btnId=>{
      const tip=document.getElementById('railTooltip'),b=document.getElementById(btnId)
      const r=tip.getBoundingClientRect()
      return {
        text:tip.textContent,
        described:b.getAttribute('aria-describedby'),
        inViewport:r.left>=4&&r.right<=window.innerWidth-4&&r.top>=4&&r.bottom<=window.innerHeight-4
      }
    },id)
    assert.ok(tipInfo.text.includes(expected),`${id} tooltip expected ${expected}, got ${tipInfo.text}`)
    assert.equal(tipInfo.described,'railTooltip')
    assert.equal(tipInfo.inViewport,true,`Tooltip clipped for ${id}`)
  }
  await page.mouse.move(640,400)
  await railTip.waitFor({state:'hidden'})

  // D-67. Clicking bottom-left #runtime opens a modal without replacing the workbench; backdrop click dismisses it.
  await page.locator('#runtime').click()
  const rtDialog=page.locator('#runtimeDialog')
  await rtDialog.waitFor()
  assert.equal(await desk.locator('#input').isVisible(),true)
  await shot(page,'runtime-modal-light')
  await page.mouse.click(8,8)
  await rtDialog.waitFor({state:'hidden'})
  assert.equal(await page.evaluate(()=>document.activeElement?.id),'runtime')

  // Open via global shortcut Cmd+, / Ctrl+, and keep live workbench draft untouched.
  const input=desk.locator('#input')
  await input.fill('设置验证草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await page.locator('#openSettings').focus()
  await page.keyboard.press(process.platform==='darwin'?'Meta+,':'Control+,')
  const sp=page.locator('#settingsPage')
  await sp.waitFor()
  await shot(page,'settings-general-light')

  // D-67, M15 #331, #310. Check the complete navigation, including the trusted accounts page and web access.
  assert.deepEqual(await sp.locator('.spNavItem[role=tab]').evaluateAll(items => items.map(item => item.dataset.tab)),[
    'general','appearance','providers','web','usage','terminal','shortcuts','apps','accounts','help','about'
  ])
  assert.equal(await sp.locator('#settingsTab-web').isVisible(),true)
  assert.equal(await sp.evaluate(root=>[...root.querySelectorAll('select,input')]
    .filter(e=>e.matches('select')||!['text','password','file'].includes(e.type)).length),0)

  // Global search box: filter, keyboard select & jump-to-setting highlight.
  const search=sp.locator('#settingsSearch')
  await search.fill('节气')
  await sp.locator('#settingsSearchResults .spSearchItem').first().waitFor()
  await search.press('Enter')
  assert.equal(await sp.locator('#settingsTab-appearance').getAttribute('aria-selected'),'true')
  await sp.locator('[data-setting-id="show-landscape"]').waitFor()
  await shot(page,'settings-appearance-light')

  // Toggle theme to system & dark, toggle solar landscape off/on, toggle chat width to wide.
  await page.emulateMedia({colorScheme:'dark'})
  await sp.locator('#themeSystem').click()
  await page.waitForFunction(()=>document.getElementById('layout').classList.contains('dark'))
  await shot(page,'settings-appearance-dark')
  await page.emulateMedia({colorScheme:'light'})
  await page.waitForFunction(()=>!document.getElementById('layout').classList.contains('dark'))
  await sp.locator('#themeLight').click()

  await sp.locator('#showLandscape').uncheck()
  await page.waitForFunction(()=>document.getElementById('layout').classList.contains('noLandscape'))
  await sp.locator('#showLandscape').check()
  await page.waitForFunction(()=>!document.getElementById('layout').classList.contains('noLandscape'))

  // Toggle the 24 solar term name off: hides #termTop and disables solar dial entry while keeping landscape visible.
  assert.equal(await sp.locator('#showSolarTermName').isChecked(),true)
  assert.equal(await sp.locator('#openSolarDialBtn').isDisabled(),false)
  await sp.locator('#showSolarTermName').uncheck()
  await page.waitForFunction(()=>document.getElementById('termTop').hidden===true)
  assert.equal(await sp.locator('#openSolarDialBtn').isDisabled(),true)
  assert.equal(await page.evaluate(()=>document.getElementById('layout').classList.contains('noLandscape')),false)
  await sp.locator('#showSolarTermName').check()
  await page.waitForFunction(()=>document.getElementById('termTop').hidden===false)
  assert.equal(await sp.locator('#openSolarDialBtn').isDisabled(),false)
  await sp.locator('#showSolarTermName').uncheck()
  await page.waitForFunction(()=>document.getElementById('termTop').hidden===true)

  await sp.locator('#chatWidthControl').getByRole('button',{name:'宽屏'}).click()
  await desk.locator('html[data-chat-width=wide]').waitFor()

  // General tab: switch Send Shortcut to Mod+Enter, verify bare Enter inserts newline in workbench!
  await sp.locator('#settingsTab-general').click()
  await sp.locator('#sendShortcutControl button').nth(1).click()
  await sp.locator('#railGroupingControl').getByRole('button',{name:'单列表'}).click()

  // Shortcuts tab dynamically reflects Mod+Enter send shortcut.
  await sp.locator('#settingsTab-shortcuts').click()
  await sp.getByText('修改发送快捷键').waitFor()
  assert.match(await sp.locator('.spContent').innerText(),/(⌘|Ctrl)\s*Enter/)
  await shot(page,'settings-shortcuts')

  // Terminal tab: adjust font size and read detected shells.
  await sp.locator('#settingsTab-terminal').click()
  await sp.locator('#terminalFontSizeControl').getByRole('button',{name:'15'}).click()
  await sp.locator('.spTermSample').waitFor()
  await shot(page,'settings-terminal')

  // Apps management entry inside Settings lists installed Agent Workbench and opens detail modal cleanly above Settings.
  await sp.locator('#settingsTab-apps').click()
  await sp.locator('.spAppRow',{hasText:appName}).waitFor()
  await shot(page,'settings-apps')
  await sp.locator('.spAppRow',{hasText:appName}).getByRole('button',{name:'管理'+appName}).click()
  await page.locator('#modal[open]').waitFor()
  await page.keyboard.press('Escape')
  await page.locator('#modal').waitFor({state:'hidden'})

  // Embedded Help & Tutorial lives directly inside Settings (no secondary modal, all chapters visible).
  await sp.locator('#settingsTab-help').click()
  await sp.locator('#helpReader.embeddedHelp').waitFor()
  assert.equal(await sp.locator('#openHelp').count(),0)
  await shot(page,'settings-help-cover')
  await sp.locator('#coverDetails').click()
  await sp.locator('#helpChapters').getByRole('button',{name:'会议室练习'}).click()
  await sp.locator('#startWorkbenchPractice').waitFor()
  await shot(page,'settings-help-lesson')

  // About & Runtime tab shows live version and Host services (no separate main-page #health button).
  await sp.locator('#settingsTab-about').click()
  await sp.getByText('Longe Host').first().waitFor()
  await sp.getByRole('heading',{name:'宿主服务'}).waitFor()
  assert.equal(await sp.getByRole('button',{name:'在主界面查看'}).count(),0)
  await shot(page,'settings-about')

  // Narrow viewport collapses Settings sidebar cleanly.
  await checkGeometry(page,390,760,sp)
  assert.equal(await sp.locator('.spMobileNavBtn').isVisible(),true)
  await shot(page,'settings-mobile-390')
  await checkGeometry(page,1280,800)

  // Exit Settings via Esc -> workbench draft preserved, #termTop hidden (dial unreachable), and bare Enter inserts newline under mod-enter mode!
  await page.keyboard.press('Escape')
  await sp.waitFor({state:'hidden'})
  assert.equal(await page.locator('#termTop').isVisible(),false)
  assert.equal(await page.locator('#seasonDial').evaluate(d=>d.open),false)
  assert.equal(await input.inputValue(),'设置验证草稿')
  await input.focus()
  await page.keyboard.press('End')
  await page.keyboard.press('Enter')
  await page.keyboard.type('第二行')
  assert.equal(await input.inputValue(),'设置验证草稿\n第二行')

  // Restart Host and verify D-67 preferences survived across loopback port change!
  await page.close()
  down()
  const fresh=await launch()
  const nextDesk=await openApp(fresh)
  await nextDesk.locator('html[data-chat-width=wide]').waitFor()
  await fresh.waitForFunction(()=>document.getElementById('termTop').hidden===true)
  assert.equal(await fresh.locator('#termTop').isVisible(),false)
  await fresh.locator('#openSettings').click()
  await fresh.locator('#settingsPage').waitFor()
  assert.equal(await fresh.locator('#sendShortcutControl button').nth(1).getAttribute('aria-pressed'),'true')
  await fresh.locator('#settingsTab-appearance').click()
  assert.equal(await fresh.locator('#showSolarTermName').isChecked(),false)
  assert.equal(await fresh.locator('#openSolarDialBtn').isDisabled(),true)
  await fresh.locator('#settingsTab-terminal').click()
  assert.equal(await fresh.locator('#terminalFontSizeControl').getByRole('button',{name:'15'}).getAttribute('aria-pressed'),'true')
  await fresh.locator('#settingsTab-apps').click()
  await fresh.locator('#settingsOpenLibrary').click()
  await fresh.locator('#settingsPage').waitFor({state:'hidden'})
  await fresh.locator('#library').waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

// Host A-60, A-62, A-63. Severities come from a stand-in snapshot. The pause itself is real: the marker
// the Host leaves after a full disk. Nothing here fills a disk, and no model is reached.
test('S-26 S-27 / one storage state everywhere, a paused workbench keeps the draft and only a check by the user lifts it',
  {skip:!chrome,timeout:150000},async t=>{
  const {launch,down,errors,outside,temp,context}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const input=desk.locator('#input'),notice=desk.locator('#storageNotice'),sp=page.locator('#settingsPage')
  await input.fill('先存好的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await notice.isVisible(),false)

  // S-26. Each state has its own words. Only the notice level can be put away.
  let revision=1000
  const simulate=async(status,free)=>{
    await context.unroute('**/api/storage')
    await context.route('**/api/storage',async route=>{
      const response=await route.fetch(),now=await response.json()
      await route.fulfill({response,json:{...now,status,freeBytes:free,totalBytes:1e12,reason:free==null?'probeFailed':'threshold',
        admissionPaused:false,automaticPaused:status==='severe',snapshotRevision:++revision}})
    })
    await page.evaluate(()=>window.dispatchEvent(new Event('focus')))
  }
  await simulate('notice',9e9)
  await notice.filter({hasText:'可用空间偏少，剩余 9 GB'}).waitFor()
  await button(notice,'关闭存储提醒').click()
  await notice.waitFor({state:'hidden'})
  await simulate('severe',1.5e9)
  await notice.filter({hasText:'仍可发送，自动重试已停'}).waitFor()
  assert.equal(await desk.locator('#storageHide').isVisible(),false)
  assert.equal(await desk.locator('#send').isEnabled(),true)
  await shot(page,'storage-severe')
  await simulate('unknown',null)
  await notice.waitFor({state:'hidden'})
  await page.locator('#openSettings').click()
  await sp.locator('#settingsTab-about').click()
  const section=sp.locator('[data-setting-id="storage"]')
  await section.locator('.spStorageState').filter({hasText:'未确认'}).waitFor()
  assert.doesNotMatch(await section.innerText(),/正常|0 (字节|B|MB|GB)/)
  await page.keyboard.press('Escape')
  await context.unroute('**/api/storage')

  // S-27, S07. A restart after a full disk stays paused. History, the draft and export stay available.
  await page.close()
  down()
  const mark=join(temp,'home/storage-paused-v1')
  writeFileSync(mark,'')
  const held=await launch(),heldDesk=await openApp(held)
  const heldInput=heldDesk.locator('#input'),heldNotice=heldDesk.locator('#storageNotice')
  await heldNotice.filter({hasText:'已暂停新的写入和请求'}).waitFor()
  assert.equal(await heldInput.inputValue(),'先存好的草稿')
  assert.equal(await heldDesk.locator('#send').isDisabled(),true)
  await heldInput.fill('暂停后改的草稿')
  await heldInput.press('Enter')
  assert.equal(await heldDesk.locator('#record [data-kind=accepted]').count(),0)
  await shot(held,'storage-paused-light')
  await checkGeometry(held,390,760)
  await shot(held,'storage-paused-390')
  await checkGeometry(held,1280,800)

  // The second window and application management show the same state.
  const peer=await launch('应用管理')
  await peer.locator('#storageNotice').filter({hasText:'已暂停新的写入和请求'}).waitFor()
  assert.equal(await peer.locator('#add').isDisabled(),true)
  await shot(peer,'storage-library-paused')
  await peer.setViewportSize({width:390,height:760})
  assert.ok(await peer.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1))
  await shot(peer,'storage-library-390')
  await peer.setViewportSize({width:1024,height:768})

  // Details open the one section in Settings, in dark and at phone width too.
  await held.bringToFront()
  // Opening the second page shrank the browser window they share. A click outside it never reaches the frame.
  await checkGeometry(held,1280,800)
  await setTheme(held,true)
  // A zero-length press races Chrome's own frame focus, which a hand never does.
  await button(heldNotice,'查看详情').click({delay:80})
  const heldSettings=held.locator('#settingsPage')
  const details=heldSettings.locator('[data-setting-id="storage"]')
  await details.locator('.spStorageState').filter({hasText:'已暂停保护'}).waitFor()
  assert.doesNotMatch(await details.innerText(),new RegExp(temp.split('/').at(-1)))
  await shot(held,'storage-settings-dark')
  await checkGeometry(held,390,760,heldSettings)
  await details.scrollIntoViewIfNeeded()
  await shot(held,'storage-settings-390')
  await checkGeometry(held,1280,800)

  // S-27. Waiting lifts nothing. The check is reachable by keyboard, and its result is announced.
  await held.waitForTimeout(500)
  assert.ok(existsSync(mark))
  const check=details.locator('#settingsStorageCheck')
  await check.focus()
  await held.keyboard.press('Enter')
  await details.getByRole('status').filter({hasText:/已恢复|检查完成/}).waitFor()
  // The section repaints once more when the check ends. Ask the page, not a button that was just replaced.
  await held.waitForFunction(()=>document.activeElement?.id==='settingsStorageCheck'&&document.activeElement.ariaDisabled==null)
  assert.equal(existsSync(mark),false)
  await held.keyboard.press('Escape')
  await heldNotice.filter({hasText:'已暂停新的写入和请求'}).waitFor({state:'hidden'})
  await peer.locator('#storageNotice').filter({hasText:'已暂停新的写入和请求'}).waitFor({state:'hidden'})

  // The draft is still here and was not sent for the user.
  assert.equal(await heldInput.inputValue(),'暂停后改的草稿')
  await heldDesk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await heldDesk.locator('#record [data-kind=accepted]').count(),0)
  assert.equal(await heldDesk.locator('#send').isEnabled(),true)

  // S07. Paused again. The workbench's own button does the same and gives the focus back to the draft.
  await held.close();await peer.close()
  down()
  writeFileSync(mark,'')
  const last=await launch(),lastDesk=await openApp(last),lastNotice=lastDesk.locator('#storageNotice')
  // R-28. The page alone cannot lift the pause. Activation from the setup expires before it asks.
  await lastDesk.locator('body').evaluate(()=>{setTimeout(()=>Longe.storage('recheck').then(()=>{window.alone='allowed'},e=>{window.alone=e.message}),7000)})
  await last.waitForTimeout(8000)
  assert.equal(await lastDesk.locator('body').evaluate(()=>window.alone),'DENIED')
  assert.ok(existsSync(mark))
  await button(lastNotice,'重新检查').focus()
  await last.keyboard.press('Enter')
  await lastDesk.locator('#toast').filter({hasText:'存储已恢复，可以继续新工作'}).waitFor()
  assert.equal(existsSync(mark),false)
  assert.equal(await lastDesk.locator('#input').inputValue(),'暂停后改的草稿')
  // The machine that runs this may itself be short of space. Then the notice stays and keeps the focus.
  if(!await lastNotice.isVisible())assert.equal(await lastDesk.locator('#input').evaluate(b=>b===document.activeElement),true)
  assert.equal(await lastDesk.locator('#record [data-kind=accepted]').count(),0)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-86, Host R-27/R-28 (#160). Storage cleanup & audit UI:
// - STORAGE_PAUSED escape button opens Settings -> storage-cleanup, scans & cleans Layer 1/2 residuals
//   without auto-resuming pause, then "重新检查" resumes cleanly
// - Auto-cleanup default OFF with mandatory preview before enabling
// - Read-only storage audit, compact 702x587 + dark theme, and untrusted page refusal
test('#160 storage cleanup UI, paused escape hatch, auto-cleanup preview and audit',
  {timeout:120000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t)
  const page0=await launch()
  await openApp(page0)
  await page0.close()
  down()

  // Seed an old crash temp file (>24h) and an idle practice folder inside owner-only workbench-sessions-v1, plus STORAGE_PAUSED mark.
  const {utimesSync,chmodSync}=await import('node:fs')
  const store=join(temp,'home/workbench-sessions-v1')
  mkdirSync(store,{recursive:true,mode:0o700})
  chmodSync(store,0o700)
  const tmpFile=join(store,'.longe-crash-test.tmp')
  writeFileSync(tmpFile,'X'.repeat(65536),{mode:0o600})
  const oldTime=new Date(Date.now()-48*3600*1000)
  utimesSync(tmpFile,oldTime,oldTime)
  const pracRoot=join(store,'practice')
  mkdirSync(pracRoot,{recursive:true,mode:0o700})
  chmodSync(pracRoot,0o700)
  const pracDir=join(pracRoot,'11111111111111111111111111111111')
  mkdirSync(pracDir,{recursive:true,mode:0o700})
  chmodSync(pracDir,0o700)
  writeFileSync(join(pracDir,'sample.md'),'Y'.repeat(32768),{mode:0o600})

  const mark=join(temp,'home/storage-paused-v1')
  writeFileSync(mark,'')

  const page=await launch(),desk=await openApp(page)
  const notice=desk.locator('#storageNotice')
  await notice.filter({hasText:'已暂停新的写入和请求'}).waitFor()

  // Signed page CANNOT call Host cleanup directly via service channel.
  const denied=await desk.locator('body').evaluate(async()=>{
    try{await Longe.service('clean',{});return 'ALLOWED'}
    catch(e){return e?.message||'DENIED'}
  })
  assert.equal(denied,'DENIED')

  // Click "清理 Longe 空间…" inside paused workbench banner -> opens Host trusted Settings & auto-scans!
  await checkGeometry(page,1280,800)
  await button(notice,'清理 Longe 空间…').click({delay:80})
  const sp=page.locator('#settingsPage')
  const cleanupSec=sp.locator('[data-setting-id="storage-cleanup"]')
  await cleanupSec.locator('#settingsStorageClean:enabled').waitFor()
  assert.match(await cleanupSec.innerText(),/安全残留与孤儿文件/)
  assert.match(await cleanupSec.innerText(),/已删除会话遗留的离线练习副本/)
  // Layer 3 archived attachments disabled during STORAGE_PAUSED.
  await cleanupSec.locator('.spCleanupArchived summary').click()
  assert.match(await cleanupSec.innerText(),/暂停保护期间请先清理上方产物与残留并点击「重新检查」/)

  // Clean Layer 1 + Layer 2 while STORAGE_PAUSED!
  await cleanupSec.locator('#settingsStorageClean').click()
  await cleanupSec.locator('.spCleanupStatus').filter({hasText:/清理完成，已释放/}).waitFor()
  assert.equal(existsSync(tmpFile),false)
  assert.equal(existsSync(pracDir),false)
  // Pause latch MUST remain active until user clicks 重新检查!
  assert.equal(existsSync(mark),true)
  assert.match(await sp.locator('[data-setting-id="storage"] .spStorageState').innerText(),/已暂停保护/)

  // Click "立即重新检查" -> lifts pause cleanly per R-28!
  await button(cleanupSec,'立即重新检查').click()
  await sp.locator('[data-setting-id="storage"]').getByRole('status').filter({hasText:/已恢复|检查完成/}).waitFor()
  assert.equal(existsSync(mark),false)

  // Auto-cleanup toggle is default OFF; toggling ON shows preview and requires confirmation.
  const autoToggle=cleanupSec.locator('#settingsAutoCleanToggle')
  assert.equal(await autoToggle.getAttribute('aria-checked'),'false')
  await autoToggle.click()
  await cleanupSec.locator('#settingsAutoCleanConfirm').waitFor()
  assert.match(await cleanupSec.locator('.spAutoPreviewBox').innerText(),/预览结果/)
  await cleanupSec.locator('#settingsAutoCleanConfirm').click()
  await page.waitForFunction(()=>document.querySelector('#settingsAutoCleanToggle')?.getAttribute('aria-checked')==='true')

  // R-55 (#230): Managed worktree auto-cleanup toggle defaults to OFF.
  const wtAutoToggle=cleanupSec.locator('#settingsAutoCleanWorktreesToggle')
  assert.equal(await wtAutoToggle.getAttribute('aria-checked'),'false')

  // Read-only storage audit runs cleanly.
  await cleanupSec.locator('#settingsStorageAudit').click()
  await cleanupSec.getByText(/账实一致/).waitFor()

  // Compact 702x587 & dark theme geometry without horizontal overflow or path leaks.
  await sp.locator('#settingsTab-appearance').click()
  await sp.locator('#themeDark').click()
  await sp.locator('#settingsTab-about').click()
  await checkGeometry(page,702,587,sp)
  assert.doesNotMatch(await cleanupSec.innerText(),new RegExp(temp.split('/').at(-1)))
  assert.deepEqual([errors,outside],[[],[]])
})

// D-83, #155. Instruction health in #contextPanel and right sidebar Session Details:
// coexisting AGENTS.md + CLAUDE.md without false conflict banner, symlink skip,
// disk-changed indicator, 702x587 & 1024x768 day/night + zero overflow.
test('S-43 / #155 context panel and right sidebar display instruction health and disk changes',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'指令体检项目'),outsideFile=join(temp,'外链.md')
  mkdirSync(folder)
  writeFileSync(outsideFile,'OUTSIDE_SECRET\n')
  writeFileSync(join(folder,'AGENTS.md'),'# 项目规范\n遵守模块边界。\n')
  writeFileSync(join(folder,'CLAUDE.md'),'# 补充说明\n见 AGENTS.md。\n')
  symlinkSync(outsideFile,join(folder,'AGENTS.local.md'))

  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  await addFolder(page,folder)
  await say(page,'第一轮载入指令')

  // Open #contextPanel and inspect instruction health section.
  await desk.locator('#contextRing').click()
  const panel=desk.locator('#contextPanel')
  await panel.waitFor()
  const instr=panel.locator('.ctxInstr')
  await instr.waitFor()
  assert.match(await instr.innerText(),/指令与规范/)
  assert.match(await instr.innerText(),/已载入 2 份/)
  assert.match(await instr.innerText(),/跳过链接 1/)
  // No false conflict banner for coexisting AGENTS.md + CLAUDE.md.
  assert.doesNotMatch(await instr.innerText(),/冲突/)
  await instr.locator('.ctxInstrHead').click()
  await instr.locator('.ctxInstrList').waitFor()
  assert.match(await instr.locator('.ctxInstrList').innerText(),/AGENTS\.md/)
  assert.match(await instr.locator('.ctxInstrList').innerText(),/CLAUDE\.md/)
  assert.match(await instr.locator('.ctxInstrList').innerText(),/跳过·链接/)

  // Compact 702x587 & Desktop 1024x768, light & dark themes, no overflow.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    for(const [w,h] of [[702,587],[1024,768]]){
      await checkGeometry(page,w,h)
      const ov=await panel.evaluate(el=>el.scrollWidth-el.clientWidth)
      assert.ok(ov<=2,`contextPanel overflow ${ov}px at ${w}x${h} dark=${dark}`)
    }
  }
  await setTheme(page,false)
  await page.keyboard.press('Escape')

  // Mutate AGENTS.md on disk -> Session Details shows "磁盘已更新（下一轮生效）" and no raw sha256.
  writeFileSync(join(folder,'AGENTS.md'),'# 项目规范\n已更新版本。\n')
  await desk.locator('#add').click()
  await desk.locator('#menu button').filter({hasText:'会话详情'}).click()
  const info=page.locator('#infoPane')
  await info.locator('.rpInstrFold').waitFor()
  // Trigger a fresh snapshot poll by clicking refresh/waiting briefly or opening context ring.
  await desk.locator('#contextRing').click()
  await page.waitForTimeout(300)
  await info.getByText(/指令与规范/).waitFor()
  assert.match(await info.innerText(),/AGENTS\.md/)
  assert.match(await info.innerText(),/CLAUDE\.md/)
  assert.match(await info.innerText(),/在设置中配置用户级指令目录/)
  assert.doesNotMatch(await info.innerText(),/sha256=/)
  assert.deepEqual([errors,outside],[[],[]])
})

// R-27, D-87. The interview sheet: keys, steps, the recommended defaults and the receipt.
test('S-38 / D-87 interview keeps given answers when the rest follow the recommendation, and leaves an exact receipt',
  {timeout:150000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  const lead='我看过现有规则，还有两处要你定。'
  model.tools.steps=[['ask_user',{questions:[
    {question:'提醒发到哪里？\n只算正式成员。',shortLabel:'发送位置',options:[
      {label:'群公告',detail:'所有人都能看到',counterexample:'没看群的人会漏掉',recommended:true,recommendReason:'最省事'},
      {label:'逐个私信',detail:'每人单独收到',tradeOff:'人多时发得慢',scopeHint:'全体正式成员'}]},
    {question:'提前多久提醒？',shortLabel:'提前量',options:[
      {label:'一小时',counterexample:'路远的人来不及',recommended:true},{label:'一天',counterexample:'隔天容易忘'}]}]},lead]]
  await say(page,'动手安排提醒',false)
  const ask=desk.locator('#ask'),rows=ask.locator('.askRow:visible')
  await ask.getByText(lead).waitFor()
  // Each remark keeps its own name: a cost is never shown as a counterexample.
  assert.deepEqual(await rows.nth(1).locator('.askCounterTag').allInnerTexts(),['代价','范围'])
  // Nothing sticks out of the sheet and no step label is squeezed against its neighbour.
  for(const dark of [false,true])for(const [width,height] of [[1024,768],[702,587],[390,844]]){
    await setTheme(page,dark)
    await checkGeometry(page,width,height)
    const loose=await ask.evaluate(el=>{
      const edge=el.getBoundingClientRect(),bad=[]
      for(const x of el.querySelectorAll('button,p,.askRowMain,.askKey')){
        const r=x.getBoundingClientRect()
        if(r.width&&(r.left<edge.left-1||r.right>edge.right+1))bad.push(x.className)
      }
      const [first,second]=[...el.querySelectorAll('.askStep')].map(x=>x.getBoundingClientRect())
      if(second.left<first.right)bad.push('steps overlap')
      if(parseFloat(getComputedStyle(el.querySelector('.askStep')).paddingLeft)<8)bad.push('step padding')
      const send=[...el.querySelectorAll('.askActions button')].at(-1).getBoundingClientRect()
      if(send.bottom>innerHeight)bad.push('actions below the window')
      // The first option can be read whole without scrolling.
      const body=el.querySelector('.askBody').getBoundingClientRect(),option=el.querySelector('.askRow').getBoundingClientRect()
      if(option.bottom>body.bottom+1)bad.push(`first option cut off by ${Math.round(option.bottom-body.bottom)}px`)
      return bad
    })
    assert.deepEqual(loose,[],`${width}x${height} dark=${dark}`)
    await shot(page,`interview-${width}${dark?'-dark':''}`)
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)
  // The second option by its key, then the page moves to the next question by itself.
  await rows.first().focus()
  await page.keyboard.press('2')
  await ask.getByText('提前多久提醒？').waitFor()
  await button(ask,'按推荐默认继续').click()
  await ask.waitFor({state:'hidden'})
  const receipt=desk.locator('#record .interviewReceipt')
  await receipt.waitFor()
  assert.equal(await receipt.locator('.receiptLead').innerText(),lead)
  assert.deepEqual(await receipt.locator('dt').allInnerTexts(),['提醒发到哪里？\n只算正式成员。','提前多久提醒？'])
  assert.deepEqual(await receipt.locator('dd').allInnerTexts(),['逐个私信','一小时'])
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  await shot(page,'interview-receipt')
  assert.deepEqual([errors,outside],[[],[]])
})

// R-27, #158. Structured 2-3 option comparison inside #ask:
// 702x587 segmented single-column with ArrowLeft/ArrowRight, 1024x768 side-by-side columns,
// rejectAll disabled until reason entered, day/night themes, zero horizontal overflow.
test('S-38 / #158 ask_user layout=compare supports compact tabs, desktop columns, and reject-all reason',
  {timeout:150000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)

  const compareCall=['ask_user',{questions:[{
    question:'选择哪种同步架构？',
    layout:'compare',
    options:[
      {label:'方案 A：本地日志',detail:'按顺序追加事件日志并重放投影。',counterexample:'日志体积持续增长，长期运行需额外做快照归档。',tradeOff:'查询前需要构建索引。',rejectWhen:'需要跨设备实时并发写时别选。',scopeHint:'2 个模块',recommended:true,recommendReason:'离线可靠且最容易验对'},
      {label:'方案 B：远程直连',detail:'每次读写直接请求云端数据库。',counterexample:'高铁或弱网下整个工作台完全卡死，无法回看历史。',tradeOff:'断网即不可用，延迟高。',rejectWhen:'要求离线可用时别选。',scopeHint:'需新增后端'},
      {label:'方案 C：双写合并',detail:'本地写完异步推送并按字段合并。',counterexample:'同字段并发改动容易静默覆盖，排障成本远高于收益。',tradeOff:'冲突解决规则复杂。',rejectWhen:'团队无专人维护同步引擎时别选。',scopeHint:'全链路改动'}
    ]
  }]}]

  // Turn 1: test compact 702x587 segmented single column + ArrowRight + rejectAll with reason.
  model.tools.steps=[compareCall]
  await say(page,'动手对比三套同步架构',false)
  const ask=desk.locator('#ask.compareAsk')
  await ask.waitFor()
  const rejectBtn=button(ask,'都不选，重出'),sendBtn=button(ask,'选定并继续')
  assert.equal(await rejectBtn.isDisabled(),true)
  assert.equal(await sendBtn.isDisabled(),true)
  assert.match(await ask.innerText(),/选择方案只用于确定方向，不会批准写入文件/)

  // Desktop 1024x768 (light & dark): 3 columns visible side-by-side, tabs hidden, zero overflow.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    await checkGeometry(page,1024,768)
    assert.equal(await ask.locator('.compareTabs').isVisible(),false)
    assert.equal(await ask.locator('.compareCol:visible').count(),3)
    const overflow=await ask.evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(overflow<=2,`compareAsk desktop overflow ${overflow}px dark=${dark}`)
  }

  // Compact 702x587 (light & dark): segmented tabs visible, single column active, ArrowRight switches tab.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    await checkGeometry(page,702,587)
    assert.equal(await ask.locator('.compareTabs').isVisible(),true)
    assert.equal(await ask.locator('.compareCol:visible').count(),1)
    assert.equal(await ask.locator('.compareCol:visible .compareTitle').innerText(),'方案 A：本地日志')
    const firstTab=ask.locator('.compareTab').first()
    await firstTab.focus()
    await page.keyboard.press('ArrowRight')
    assert.equal(await ask.locator('.compareCol:visible .compareTitle').innerText(),'方案 B：远程直连')
    await page.keyboard.press('ArrowLeft')
    assert.equal(await ask.locator('.compareCol:visible .compareTitle').innerText(),'方案 A：本地日志')
    const overflow=await ask.evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(overflow<=2,`compareAsk compact overflow ${overflow}px dark=${dark}`)
    const tabOverflow=await ask.locator('.compareTabs').evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(tabOverflow<=1,`compare tabs overflow ${tabOverflow}px dark=${dark}`)
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)

  // Typing rejection reason enables 都不选，重出 and submits cleanly without granting write.
  await ask.locator('textarea').fill('三套方案都没有说明备份导出策略，请重出')
  assert.equal(await rejectBtn.isDisabled(),false)
  await rejectBtn.click()
  await ask.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answered]').filter({hasText:'都不选，要求重出：三套方案都没有说明备份导出策略，请重出'}).waitFor()
  await desk.locator('#record [data-kind=answer]').first().waitFor()

  // Turn 2: select option B and submit via 选定并继续.
  model.tools.steps=[compareCall]
  await say(page,'动手再比一次',false)
  await ask.waitFor()
  await ask.locator('.compareCol').nth(1).click()
  assert.equal(await ask.locator('.compareCol').nth(1).getAttribute('data-selected'),'true')
  assert.equal(await ask.locator('.compareTab').nth(1).getAttribute('data-picked'),'true')
  assert.equal(await sendBtn.isDisabled(),false)
  assert.equal(await rejectBtn.isDisabled(),true)
  await sendBtn.click()
  await ask.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answered]').nth(1).filter({hasText:'方案 B：远程直连'}).waitFor()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

// T-94..T-97, #151. Deterministic Turn Check Card below answer, 6-priority command check,
// neutral exit-0 styling, day/night + 1024x768 & 702x587 + keyboard + right panel sync.
test('T-94..T-97 / #151 turn check card summarizes edits, post-write commands, and syncs right panel',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'核对项目'),file=join(folder,'notice.md')
  mkdirSync(folder)
  writeFileSync(file,'上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  await addFolder(page,folder)

  // Switch to full access so project tools execute cleanly in sequence.
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'完全访问'}).waitFor()

  // Turn 1: pure text turn -> no Turn Check Card.
  await say(page,'普通聊天不调用工具')
  assert.equal(await desk.locator('#record .turnCheck').count(),0)

  // Turn 2: fail command -> read -> edit -> exit 0 command.
  // Should show neutral "改后运行过 1 条命令，均退出 0" and keep historical failure in anomalies.
  model.tools.steps=[
    ['run_command',{command:'exit 1'}],
    ['read_file',{path:'notice.md'}],
    ['edit_file',{path:'notice.md',old:'九点',new:'十点'}],
    ['run_command',{command:'grep -c 十点 notice.md'}]
  ]
  await say(page,'动手先红后修再跑零')
  const firstCard=desk.locator('#record .turnCheck').first()
  await firstCard.waitFor()
  const firstSummary=firstCard.locator('.turnCheckBar')
  assert.match(await firstSummary.innerText(),/改 1 文件 \+1 −1/)
  assert.match(await firstSummary.innerText(),/改后运行过 1 条命令，均退出 0/)
  assert.doesNotMatch(await firstSummary.innerText(),/通过/)
  assert.match(await firstSummary.innerText(),/失败 1/)
  assert.equal(await firstCard.locator('.tcPill.tcNeutral').filter({hasText:'改后运行过 1 条命令，均退出 0'}).count(),1)

  // Keyboard toggle expands card and reveals all 3 sections + inline diff.
  await firstSummary.focus()
  await page.keyboard.press('Enter')
  await firstCard.locator('.turnCheckFold[open]').waitFor()
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/改动文件/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/notice\.md/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/含命令执行，工作区其余变动以实际为准/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/异常与未完记录/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/exit 1/)
  await firstCard.locator('.tcRowHead').first().click()
  await firstCard.locator('.tcDetail .added').waitFor()

  // Turn 3: command exit 0 -> edit without post-write command -> warning pill + step hint.
  model.tools.steps=[
    ['run_command',{command:'true'}],
    ['read_file',{path:'notice.md'}],
    ['edit_file',{path:'notice.md',old:'十点',new:'十一点'}]
  ]
  await say(page,'动手先跑命令再改文件')
  const secondCard=desk.locator('#record .turnCheck').nth(1)
  await secondCard.waitFor()
  assert.match(await secondCard.locator('.turnCheckBar').innerText(),/改后未运行命令/)
  assert.equal(await secondCard.locator('.tcPill.tcWarning').count(),1)
  await secondCard.locator('.turnCheckBar').click()
  await secondCard.locator('.tcAlert').filter({hasText:/修改 notice\.md 后未再运行命令/}).waitFor()

  // Day/night themes + 1024x768 & 702x587 compact viewport without horizontal overflow.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    for(const [w,h] of [[1024,768],[702,587]]){
      await checkGeometry(page,w,h)
      const overflow=await desk.locator('#reading').evaluate(el=>el.scrollWidth-el.clientWidth)
      assert.ok(overflow<=2,`turnCheck overflow ${overflow}px at ${w}x${h} dark=${dark}`)
    }
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)

  // Right sidebar Info & Deliverables consume the same runtime turnChecks snapshot.
  await desk.locator('#add').click()
  await desk.locator('#menu button').filter({hasText:'会话详情'}).click()
  await page.locator('#infoPane').getByRole('heading',{name:'回合核对',exact:true}).waitFor()
  assert.match(await page.locator('#infoPane').innerText(),/改后未运行命令/)
  await desk.locator('#add').click()
  await desk.locator('#menu button').filter({hasText:'查看交付物'}).click()
  await page.locator('#resultsPane').getByRole('heading',{name:'项目文件改动',exact:true}).waitFor()
  assert.match(await page.locator('#resultsPane').innerText(),/notice\.md/)
  assert.deepEqual([errors,outside],[[],[]])
})

// T-98, R-2, R-22, R-27 (#156). Plan mode propose_plan -> read-only preview -> Host trusted confirmation ->
// atomic mode switch & idempotent execution -> todos criteria ref -> Turn Check Card out-of-plan & unrun commands.
test('#156 plan execution contract host confirmation, todos ref and turn check linkage',
  {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'计划契约项目')
  mkdirSync(folder)
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  writeFileSync(join(folder,'extra.md'),'保留内容\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})

  // Switch to Plan mode.
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="plan"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'计划模式'}).waitFor()

  model.tools.steps=[[
    'propose_plan',
    {
      goal:'动手更新 notice.md 时间',
      criteria:['notice.md 中九点改为十点','反例：标题保持不变'],
      outOfScope:['不改动 extra.md'],
      plannedFiles:['notice.md'],
      verifyCommands:['grep -c 十点 notice.md','echo UNRUN_CHECK']
    }
  ]]
  await say(page,'动手规划一下怎么改通知',false)

  // Signed page shows read-only preview and waiting prompt, never directly confirming.
  await desk.locator('.projectPlanPreview').waitFor()
  assert.match(await desk.locator('.projectPlanPreview').innerText(),/只读预览/)
  await desk.locator('#wait #confirm').filter({hasText:'打开受信确认…'}).click()

  // Host trusted confirmation sheet shows all 5 fields and honesty notice.
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  const sheetText=await owner.innerText()
  assert.match(sheetText,/动手更新 notice\.md 时间/)
  assert.match(sheetText,/notice\.md 中九点改为十点/)
  assert.match(sheetText,/不改动 extra\.md/)
  assert.match(sheetText,/接受计划只确定目标与范围，后续写文件或运行命令仍按所选访问模式处理/)

  // Closing the sheet leaves the plan pending and mode unchanged.
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'计划模式'}).waitFor()
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),1)

  // Prepare execution turn steps (including an out-of-plan file edit that MUST NOT be blocked).
  model.tools.steps=[
    ['read_file',{path:'notice.md'}],
    ['read_file',{path:'extra.md'}],
    ['edit_file',{path:'notice.md',old:'九点',new:'十点'}],
    ['edit_file',{path:'extra.md',old:'保留内容',new:'已改计划外'}]
  ]
  await desk.locator('#wait #confirm').click()
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  await button(owner,'接受计划并执行（允许编辑）').click()
  await owner.waitFor({state:'hidden'})

  // Mode switched atomically to acceptEdits and execution turn ran automatically.
  await desk.locator('#mode').filter({hasText:'允许编辑'}).waitFor()
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  const barText=await card.locator('.turnCheckBar').innerText()
  assert.match(barText,/计划外 1/)
  assert.match(barText,/计划验证未完成 2/)

  await card.locator('.turnCheckBar').click()
  await card.locator('.tcTag.tcOutOfPlan').filter({hasText:'计划外'}).waitFor()
  assert.match(await card.locator('.tcMissingPlan').innerText(),/计划内尚未成功运行/)
  assert.match(await card.locator('.tcMissingPlan').innerText(),/echo UNRUN_CHECK/)

  // #todos bar allows inspecting frozen criteria and outOfScope.
  await desk.locator('#todos summary').click()
  assert.match(await desk.locator('#todoItems').innerText(),/验收判据/)
  assert.match(await desk.locator('#todoItems').innerText(),/不改动 extra\.md/)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),2)
  assert.deepEqual([errors,outside],[[],[]])
})

// R-13, D-49 (#157). Built-in skills runtime linkage:
// - 定需求 2-col "怎么算做对" table -> "带入验收清单" button (+ "尚有待你决定的项"), draft only, never auto-submits
// - 做验收 0-command project turn -> neutral factual note inside #151 Turn Check Card (no 2nd bar)
test('#157 skills runtime linkage criteria button and verify-result factual note',
  {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'技能联动项目')
  mkdirSync(folder)
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})

  // 1. Ordinary turn (no skill) with a 2-col table -> MUST NOT show "带入验收清单".
  model.tools.steps=[]
  model.tools.reply='**怎么算做对**\n\n| 情形 | 预期结果 |\n| --- | --- |\n| A | B |\n'
  await say(page,'普通消息')
  // The answer and the criteria come in the same snapshot: once the answer is drawn the button would be too.
  await desk.locator('#record [data-kind=answer]').last().waitFor()
  assert.equal(await desk.locator('.criteriaBtn:visible').count(),0)

  // 2. 定需求 turn with compliant 2-col table + **要你定** -> shows button & open-questions hint; click fills draft only.
  model.tools.reply='**怎么算做对**\n\n| 情形 | 预期结果 |\n| --- | --- |\n| 点关闭 | 零副作用 |\n| 双击确认 | 只启动一次 |\n\n**要你定**\n1. 默认保留几天？\n'
  await desk.locator('#input').fill('/定需求')
  await desk.locator('#suggestions [role=option]').filter({hasText:'定需求'}).click()
  await desk.locator('#skillChip').filter({hasText:'定需求'}).waitFor()
  await say(page,'帮我定这个功能需求')
  const btn=desk.locator('.criteriaBtn:visible').last()
  await btn.waitFor()
  await desk.locator('.criteriaHint:visible').filter({hasText:'尚有待你决定的项'}).waitFor()

  const beforeSend=await desk.locator('#record [data-kind=accepted]').count()
  await btn.click()
  const draft=await desk.locator('#input').inputValue()
  assert.match(draft,/点关闭 → 零副作用/)
  assert.match(draft,/双击确认 → 只启动一次/)
  await page.waitForTimeout(300)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),beforeSend)

  // 3. 做验收 turn with 1 read_file tool and 0 commands -> pure factual note inside #151 Turn Check Card.
  model.tools.steps=[['read_file',{path:'notice.md'}]]
  model.tools.reply='已核对文档内容。'
  await desk.locator('#input').fill('/做验收')
  await desk.locator('#suggestions [role=option]').filter({hasText:'做验收'}).click()
  await desk.locator('#skillChip').filter({hasText:'做验收'}).waitFor()
  await say(page,'动手验收通知文件')
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  // One fact, said once: the bar keeps 只读 1 次, the expanded card says no command ran.
  assert.match(await card.locator('.turnCheckBar').innerText(),/只读 1 次/)
  assert.doesNotMatch(await card.locator('.turnCheckBar').innerText(),/本轮没有运行命令/)
  await card.locator('.turnCheckBar').click()
  await card.locator('.tcNote').filter({hasText:'本轮没有运行命令（仅执行了只读查找/阅读 1 次）'}).waitFor()
  assert.equal(await card.getByText('本轮没有运行命令',{exact:false}).count(),1)
  assert.doesNotMatch(await card.innerText(),/不算通过/)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-85, R-22 (#159). Independent cold review runs from Host trusted confirmation sheet,
// sends zero-history read-only package, renders collapsible card, and "带回主会话修复" fills draft only.
test('#159 independent cold review host sheet, card and bring-back-to-draft',
  {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'冷复核项目')
  mkdirSync(folder)
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})

  await say(page,'历史机密消息_NO_LEAK',false)
  await say(page,'动手改通知',false)
  const coldBtn=desk.locator('.coldReviewBtn').last()
  await coldBtn.waitFor({state:'visible'})
  await coldBtn.click()

  await owner.getByRole('heading',{name:'发起独立冷复核'}).waitFor()
  assert.match(await owner.innerText(),/notice\.md/)
  assert.match(await owner.innerText(),/挑漏洞/)
  assert.match(await owner.innerText(),/做验收/)
  // D-89 (#176): single configured model is same-origin -> requires explicit same-origin confirmation.
  await button(owner,'发起独立冷复核').click()
  await owner.locator('.ownerProblem').filter({hasText:/同源/}).waitFor()
  await owner.getByRole('checkbox',{name:/与作者同源/}).check()
  await button(owner,'发起独立冷复核').click()
  await owner.waitFor({state:'hidden'})

  const card=desk.locator('.coldReviewCard').last()
  await card.locator('.coldReviewState').filter({hasText:'已完成'}).waitFor()
  assert.match(await card.locator('.coldReviewTitle').innerText(),/独立冷复核 · 零历史/)
  // Verify the cold-review request sent to the model carried zero prior chat history and only read-only tools.
  const reviewReq=model.bodies.at(-1)
  const reviewPayload=JSON.stringify(reviewReq.messages)
  assert.match(reviewPayload,/动手改通知/)
  assert.doesNotMatch(reviewPayload,/历史机密消息_NO_LEAK/)
  assert.deepEqual((reviewReq.tools||[]).map(x=>x.function?.name).sort(),['find_files','read_file','search_text'])

  // Clicking "带回主会话修复" fills the draft only and never auto-submits.
  const beforeCount=await desk.locator('#record [data-kind=accepted]').count()
  await button(card,'带回主会话修复').click()
  const draft=await desk.locator('#input').inputValue()
  assert.match(draft,/根据独立冷复核/)
  assert.match(draft,/已记下/)
  await page.waitForTimeout(300)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),beforeCount)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-89 (#175-#179). End-to-end UI check for 3-tier criteria, pre-approval cold review,
// in-flight amend_plan (zero permission widening), Host independent verify, manual triage & norms checkup.
test('#175-#179 requisite variety: 3-tier plan, pre-approval cold review, amend_plan, host verify, triage & norms',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'必要多样性项目')
  mkdirSync(folder)
  mkdirSync(join(folder,'secrets'))
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  writeFileSync(join(folder,'extra.md'),'保留内容\n')
  writeFileSync(join(folder,'secrets','prod.env'),'TOKEN=secret\n')
  writeFileSync(join(folder,'AGENTS.md'),'# 项目规范\n\n参阅 `docs/missing-guide.md` 与 `notice.md`。\n')

  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})

  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="plan"]').click()
  await access(page).waitFor({state:'hidden'})

  model.tools.steps=[[
    'propose_plan',
    {
      goal:'动手更新 notice.md 时间并严禁触碰 secrets/',
      criteria:[
        {text:'notice.md 包含十点',mode:'command',verifyCommand:'grep -q 十点 notice.md'},
        {text:'人工核对标题不变',mode:'manual'}
      ],
      outOfScope:['不触碰 secrets 目录'],
      outOfScopePaths:['secrets/'],
      plannedFiles:['notice.md'],
      verifyCommands:['grep -q 十点 notice.md']
    }
  ]]
  await say(page,'动手制定三档判据计划',false)

  // 1. Open Host confirmation sheet -> shows 3-tier ratio summary + outOfScopePaths -> launch pre-approval cold review!
  await desk.locator('#wait #confirm').filter({hasText:'打开受信确认…'}).click()
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  const planSheetText=await owner.innerText()
  assert.match(planSheetText,/共 2 条：1 条机器实测 · 0 条独立冷复核 · 1 条人工核对/)
  assert.match(planSheetText,/secrets\//)
  await button(owner,'批准前冷复核草案').click()

  await owner.getByRole('heading',{name:'批准前冷复核计划草案'}).waitFor()
  await owner.getByRole('checkbox',{name:/与作者同源/}).check()
  await button(owner,'发起独立冷复核').click()
  await owner.waitFor({state:'hidden'})

  const preCard=desk.locator('.coldReviewCard').last()
  await preCard.locator('.coldReviewState').filter({hasText:'已完成'}).waitFor()
  assert.match(await preCard.locator('.coldReviewHead').innerText(),/同源/)

  // 2. Manual triage: dismiss pre-approval review with explicit reason.
  await button(preCard,'人工驳回').click()
  await preCard.locator('.crDismissBox input').fill('草案已补充反例')
  await button(preCard,'确认驳回').click()
  await preCard.locator('.coldReviewTag').filter({hasText:'已人工驳回'}).waitFor()

  // 3. Approve plan into acceptEdits; execution turn calls amend_plan, then edits notice.md WITHOUT running verifyCommand.
  model.tools.steps=[
    ['amend_plan',{
      reason:'需同步更新 extra.md 备注',
      goal:'动手更新 notice.md 时间并同步 extra.md',
      criteria:[
        {text:'notice.md 包含十点',mode:'command',verifyCommand:'grep -q 十点 notice.md'},
        {text:'人工核对标题不变',mode:'manual'}
      ],
      outOfScope:['不触碰 secrets 目录'],
      outOfScopePaths:['secrets/'],
      plannedFiles:['notice.md','extra.md'],
      verifyCommands:['grep -q 十点 notice.md']
    }],
    ['read_file',{path:'notice.md'}],
    ['edit_file',{path:'notice.md',old:'九点',new:'十点'}]
  ]
  await desk.locator('#wait #confirm').filter({hasText:'打开受信确认…'}).click()
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  await button(owner,'接受计划并执行（允许编辑）').click()
  await owner.waitFor({state:'hidden'})

  // 4. Approve in-flight amend_plan (zero permission widening: stays acceptEdits!).
  await desk.locator('#wait #confirm').filter({hasText:'核对契约修订…'}).waitFor()
  await desk.locator('#wait #confirm').click()
  await owner.getByRole('heading',{name:'核对计划契约修订'}).waitFor()
  assert.match(await owner.innerText(),/需同步更新 extra\.md 备注/)
  assert.match(await owner.innerText(),/绝不扩大当前访问权限/)
  await button(owner,'批准修订（保持当前权限）').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'允许编辑'}).waitFor()

  // 5. Execution turn completes with unrun verifyCommand -> Host one-click independent verify!
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  assert.match(await card.locator('.turnCheckBar').innerText(),/计划验证未完成 1/)
  await card.locator('.tcVerifyBtn').click()
  await owner.getByRole('heading',{name:'宿主一键独立复验'}).waitFor()
  assert.match(await owner.innerText(),/grep -q 十点 notice\.md/)
  await button(owner,'运行宿主独立复验').click()
  await owner.waitFor({state:'hidden'})

  // TurnCheck updates with host-verified exit 0 evidence!
  await card.locator('.turnCheckBar').click()
  await card.locator('.tcTag').filter({hasText:'宿主复验'}).waitFor()
  assert.match(await card.locator('.turnCheckBody').innerText(),/宿主独立复验退出 0/)

  // 6. Right sidebar Info pane shows DeliveryMetrics & Norms Cold Checkup trigger.
  await button(page.locator('#projectPanelTriggers'),'会话详情').click().catch(async()=>{
    await page.locator('#openProjectPanel').click()
    await page.locator('#addPanelTab').click()
    await page.locator('.rpMenuItem[data-add-kind="info"]').click()
  })
  const info=page.locator('#infoPane')
  await info.locator('.rpInstrFold').waitFor()
  assert.match(await info.innerText(),/计划与交付事实/)
  assert.match(await info.innerText(),/docs\/missing-guide\.md/)
  await button(info,'按需规范冷体检…').click()
  await owner.getByRole('heading',{name:'按需规范冷体检'}).waitFor()
  await button(owner,'发起规范冷体检').click()
  await owner.waitFor({state:'hidden'})
  await info.getByText('最近规范冷体检',{exact:false}).waitFor()

  // Check zero horizontal overflow on cards.
  const overflow=await desk.locator('#record').evaluate(el=>el.scrollWidth-el.clientWidth)
  assert.ok(overflow<=2,`unexpected horizontal overflow: ${overflow}px`)
  assert.deepEqual([errors,outside],[[],[]])
})

test('#226 / ThreadStateLedger dual-window concurrent streaming, reconnect, SendKey DOM reuse & STORAGE_PAUSED fallback',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const model=await loopbackModel(t)
  model.tools.reply='双窗流式回复完整内容'

  const w1=await launch()
  const desk1=await openApp(w1)
  await model.connect(w1)
  await desk1.locator('#model').click()
  await choose(w1,'回环模型')
  await models(w1).waitFor({state:'hidden'})
  await desk1.locator('#label').filter({hasText:'回环模型'}).waitFor()

  // Verify no BroadcastChannel is callable/used from the opaque null-origin srcdoc workbench.
  assert.equal(await desk1.locator('body').evaluate(()=>document.defaultView.origin),'null')

  // Hold submit briefly so we can verify honest R-5 pending state + exact same DOM node reuse on accepted.
  const submitSeen=Promise.withResolvers(),submitGate=Promise.withResolvers()
  await w1.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(body?.operation==='submit'&&String(body.input?.text||'').includes('慢首轮')){
      submitSeen.resolve(body.input.request)
      await submitGate.promise
    }
    await route.fallback()
  })

  await desk1.locator('#input').fill('慢首轮消息')
  await desk1.locator('#send:enabled').click()
  const sendKey=await submitSeen.promise
  assert.match(sendKey,/^[a-f0-9]{32}$/)

  const pendingRow=desk1.locator(`#record > article[data-send-key="${sendKey}"]`)
  await pendingRow.waitFor()
  assert.equal(await pendingRow.getAttribute('data-delivery-state'),'pending')
  assert.match(await pendingRow.innerText(),/待确认发送/)
  // Tag the exact DOM element before server acceptance to prove zero destroy/recreate.
  await pendingRow.evaluate(el=>{el.dataset.testIdentity='kept'})

  submitGate.resolve()
  await desk1.locator('#phase').filter({hasText:'运行中'}).waitFor()
  const acceptedRow=desk1.locator(`#record > article[data-send-key="${sendKey}"]`)
  assert.equal(await acceptedRow.getAttribute('data-delivery-state'),null)
  assert.equal(await acceptedRow.getAttribute('data-test-identity'),'kept')
  assert.equal(await desk1.locator('[data-kind=accepted]').count(),1)

  // Open a second window on the exact same session while Window 1 is streaming!
  const sessionId=await desk1.locator('body').evaluate(()=>session)
  const w2=await launch('应用管理')
  const desk2=await openApp(w2)
  await desk2.locator('body').evaluate((_,sid)=>{void window.choose(sid)},sessionId)
  await desk2.locator('#record > article[data-kind=accepted]').waitFor({timeout:15000})
  await desk2.locator('#phase').filter({hasText:'运行中'}).waitFor({timeout:15000})

  // Reopen the same conversation while one of its own polls is still unanswered. The late answer belongs to the
  // view that was cleared, so it must not move the cursor of the new one past the history it has yet to draw.
  await desk2.locator('body').evaluate(async()=>{while(opening)await new Promise(r=>setTimeout(r,20))})
  const previewSeen=Promise.withResolvers(),previewGate=Promise.withResolvers()
  const pollSeen=Promise.withResolvers(),pollGate=Promise.withResolvers()
  let previewing=false
  await w2.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(body?.operation==='snapshot'&&body.input?.session===sessionId){
      if(body.input.after===0){previewing=true;previewSeen.resolve();await previewGate.promise}
      else if(previewing){pollSeen.resolve();await pollGate.promise}
    }
    await route.fallback()
  })
  await desk2.locator('body').evaluate((_,sid)=>{window.reopened=window.choose(sid)},sessionId)
  await previewSeen.promise
  await pollSeen.promise
  const previewAnswered=w2.waitForResponse(r=>r.url().endsWith('/api/service')&&
    r.request().postDataJSON()?.operation==='snapshot'&&r.request().postDataJSON().input.after===0)
  previewGate.resolve()
  await (await previewAnswered).finished()
  await w2.waitForTimeout(200)
  pollGate.resolve()
  await desk2.locator('body').evaluate(()=>window.reopened)
  assert.equal(await desk2.locator('[data-kind=accepted]').getAttribute('data-send-key'),sendKey)
  assert.equal(await desk2.locator('[data-kind=accepted]').count(),1)
  await w2.unroute('**/api/service')

  // Simulate one dropped snapshot (disconnect) on Window 1 while streaming, then recover.
  await w1.unroute('**/api/service')
  let droppedOnce=false
  await w1.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(!droppedOnce&&body?.operation==='snapshot'){
      droppedOnce=true
      await route.abort('failed')
      return
    }
    await route.fallback()
  })

  model.release()
  await desk1.locator('#phase').filter({hasText:'已完成'}).waitFor()
  await desk2.locator('#phase').filter({hasText:'已完成'}).waitFor()
  assert.equal(await desk1.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk1.locator('[data-kind=answer]').count(),1)
  assert.equal(await desk1.locator('[data-kind=answer]').innerText(),'双窗流式回复完整内容')
  assert.equal(await desk2.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk2.locator('[data-kind=answer]').count(),1)
  assert.equal(await desk2.locator('[data-kind=answer]').innerText(),'双窗流式回复完整内容')

  // Simulate STORAGE_PAUSED refusal on submit: pending row removed and draft preserved losslessly.
  await w1.unroute('**/api/service')
  let pausedSubmitSeen=false
  await w1.route('**/api/storage',async route=>{
    const response=await route.fetch(),now=await response.json()
    if(!pausedSubmitSeen)return route.fulfill({response,json:now})
    await route.fulfill({response,json:{...now,status:'paused',admissionPaused:true,automaticPaused:true,
      snapshotRevision:(now.snapshotRevision||1)+100}})
  })
  await w1.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(body?.operation==='submit'&&String(body.input?.text||'').includes('暂停测试')){
      pausedSubmitSeen=true
      await route.fulfill({status:409,contentType:'application/json',body:JSON.stringify({code:'STORAGE_PAUSED'})})
      return
    }
    await route.fallback()
  })
  await desk1.locator('#input').fill('暂停测试草稿')
  await desk1.locator('#send:enabled').click()
  await desk1.locator('#storageNotice[data-status="paused"]').waitFor()
  assert.equal(await desk1.locator('[data-delivery-state]').count(),0)
  assert.equal(await desk1.locator('#input').inputValue(),'暂停测试草稿')
  assert.equal(await desk1.locator('[data-kind=accepted]').count(),1)
  assert.deepEqual([errors,outside],[[],[]])
})

// Host R-51..R-55, T-61..T-65 (#225). D-67 Settings "运行状态与关于" Rearview 4-column freeze preview & download
// share exact bytes with zero local correlation IDs, bounded cap in #160 overview, light & dark themes.
test('S-26 / #225 settings about page previews and exports 4-column rearview freeze snapshot',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  await checkGeometry(page,1280,800)
  await page.locator('#openSettings').click()
  const sp=page.locator('#settingsPage')
  await sp.locator('#settingsTab-about').click()
  const rv=sp.locator('[data-setting-id="rearview"]')
  await rv.waitFor()
  await sp.locator('[data-setting-id="storage-cleanup"]').getByText('倒后镜足迹',{exact:false}).waitFor()
  assert.match(await rv.innerText(),/不会自动上传/)
  assert.match(await rv.innerText(),/4\.2 MB|4 MB/)

  const save=rv.locator('#settingsRearviewExport')
  assert.equal(await save.isDisabled(),true)
  const requests=[]
  page.on('request',r=>{ if(new URL(r.url()).pathname==='/api/rearview/freeze')requests.push(r) })
  await rv.locator('#settingsRearviewPreview').press('Enter')
  const pre=rv.locator('#settingsRearviewText')
  await pre.waitFor()
  assert.equal(await page.evaluate(()=>document.activeElement.id),'settingsRearviewPreview')
  const previewText=await pre.textContent()
  await pre.focus()
  const originalPre=await pre.elementHandle()
  // A full runtime read while selecting the frozen text used to detach it.
  await pre.evaluate(el=>{
    const selection=window.getSelection()
    const range=document.createRange()
    range.selectNodeContents(el)
    selection.removeAllRanges()
    selection.addRange(range)
  })
  const liveRead=page.waitForResponse(r=>new URL(r.url()).pathname==='/health/ready')
  await sp.locator('#settingsReloadRuntime').evaluate(button=>button.click())
  assert.equal((await liveRead).status(),200)
  await sp.locator('#settingsReloadRuntime:enabled').waitFor()
  assert.equal(await originalPre.evaluate(el=>el.isConnected && el===document.activeElement),true)
  assert.equal(await page.evaluate(()=>window.getSelection().rangeCount ? window.getSelection().getRangeAt(0).toString() : null),previewText)
  await rv.locator('#settingsRearviewRefresh').click()
  await rv.locator('#settingsRearviewRefresh[aria-busy="false"]').waitFor()
  assert.equal(await originalPre.evaluate(el=>el.isConnected),true)
  assert.equal(await pre.textContent(),previewText)
  assert.match(previewText,/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}Z\t[a-f0-9]{12,32}\t[a-z_]+(->[a-z_]+)*\t[✓?!]$/m)
  assert.doesNotMatch(previewText,/sessionId|operationId/)

  const dlPromise=page.waitForEvent('download')
  await rv.locator('#settingsRearviewExport').click()
  const dl=await dlPromise
  assert.equal(dl.suggestedFilename(),'longe-rearview-freeze.txt')
  const downloaded=readFileSync(await dl.path(),'utf8')
  const finalPreview=await pre.textContent()
  assert.equal(downloaded,previewText)
  assert.equal(downloaded,finalPreview)
  assert.equal(requests.length,1,'export must use reviewed bytes, never request a later snapshot')
  assert.equal(await originalPre.evaluate(el=>el.isConnected),true)
  await rv.locator('#settingsRearviewPreview').scrollIntoViewIfNeeded()
  await shot(page,'rearview-about-light')

  // Dark theme & compact viewport check (no horizontal overflow).
  await sp.locator('#settingsTab-appearance').click()
  await sp.locator('#themeDark').click()
  await page.waitForFunction(()=>document.getElementById('layout').classList.contains('dark'))
  await sp.locator('#settingsTab-about').click()
  await rv.locator('#settingsRearviewText').waitFor()
  await checkGeometry(page,702,587,sp)
  await rv.locator('#settingsRearviewText').scrollIntoViewIfNeeded()
  await shot(page,'rearview-about-dark')
  await page.route('**/api/rearview/freeze',route=>route.fulfill({json:{text:'',lines:0,bytes:0}}))
  await rv.locator('#settingsRearviewPreview').click()
  await pre.filter({hasText:'当前还没有可导出的系统足迹'}).waitFor()
  assert.equal(await save.isDisabled(),true)
  await page.unroute('**/api/rearview/freeze')
  await page.route('**/api/rearview/freeze',route=>route.fulfill({status:503,json:{code:'UNAVAILABLE'}}))
  await rv.locator('#settingsRearviewPreview').click()
  await rv.getByRole('status').filter({hasText:'请重新预览'}).waitFor()
  assert.equal(await save.isDisabled(),true)
  await page.unroute('**/api/rearview/freeze')
  await rv.locator('#settingsRearviewPreview').click()
  await pre.waitFor()
  assert.equal(await save.isEnabled(),true)
  await page.keyboard.press('Escape')
  await sp.waitFor({state:'hidden'})
  assert.equal(await pre.count(),0)

  assert.deepEqual([errors,outside],[[],[]])
})

test('S-56 / explicit public trail pointer uses the active signed workbench and leaves the draft intact',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  await practice(desk,false,true)
  const draft=desk.locator('#input'), original='保留这句未发送的草稿'
  await draft.fill(original)
  await page.locator('#openSettings').click()
  const sp=page.locator('#settingsPage')
  await sp.locator('#settingsTab-about').click()
  const section=sp.locator('[data-setting-id="rearview"]')
  const field=section.getByLabel('要引用的足迹编号')
  const token=section.getByLabel('可复制的足迹引用')
  const responses=[]
  page.on('response',r=>{ if(new URL(r.url()).pathname==='/api/references/resolve')responses.push(r) })
  await section.locator('#settingsRearviewPreview').press('Enter')
  await field.waitFor()
  const id=await field.inputValue()
  assert.match(id,/^[0-9a-f]{12,32}$/)
  assert.equal(responses.length,0)
  await field.fill('编号无效')
  await field.press('Enter')
  await section.getByText('请填写这份快照中的足迹编号。').waitFor()
  assert.equal(responses.length,0)
  await field.fill(id)
  const received=page.waitForResponse(r=>new URL(r.url()).pathname==='/api/references/resolve')
  await field.press('Enter')
  const result=await (await received).json()
  assert.equal(result.status,'card')
  assert.equal(result.publicOnly,true)
  assert.deepEqual(Object.keys(result.publicFields).sort(),['chain','id','mark','minute'])
  assert.equal(result.publicFields.id,id)
  assert.equal(result.content,undefined)
  await token.waitFor()
  const pointer='@[足迹](longe://rearview/'+id+')'
  assert.equal(await token.inputValue(),pointer)
  assert.equal(await token.evaluate(e=>e===document.activeElement && e.selectionEnd-e.selectionStart===e.value.length),true)
  await token.scrollIntoViewIfNeeded()
  await shot(page,'reference-trail-light')
  await checkGeometry(page,704,611,sp)
  await page.route('**/api/references/resolve',r=>r.fulfill({json:{status:'missing',code:'(MISSING)'}}))
  await field.press('Enter')
  await section.getByText('无法生成引用。',{exact:false}).waitFor()
  assert.equal(await token.isVisible(),false)
  assert.equal(await token.inputValue(),'')
  await page.unroute('**/api/references/resolve')
  await page.keyboard.press('Escape')
  await sp.waitFor({state:'hidden'})
  assert.equal(await token.count(),0)
  assert.equal(await draft.inputValue(),original)
  assert.deepEqual([errors,outside],[[],[]])
})

// S-90. The only fixture is a temporary managed-tree registry and fresh local Git roots.
// The project picker, signed workbench, trusted owner controls and disk operations are real.
test('S-90 / retained branch, ignored files and per-session recovery after paused cleanup',
  {timeout:120000},async t=>{
  if(process.platform==='win32')return t.skip('POSIX identity fixture')
  const {launch,down,errors,outside,temp,run}=await entry(t)
  const {realpathSync}=await import('node:fs')
  const base=realpathSync(temp),parent=join(base,'project')
  const repo=(...args)=>{
    const p=spawnSync('git',['-c','core.hooksPath=/dev/null','-c','core.fsmonitor=false','-C',parent,...args],
      {env:{PATH:process.env.PATH,HOME:base,GIT_CONFIG_NOSYSTEM:'1'},timeout:10000,encoding:'utf8'})
    assert.equal(p.status,0,p.stderr)
  }
  const scope=root=>{
    const {dev,ino}=statSync(root,{bigint:true})
    const identity=[dev,ino].map(n=>n.toString(16).padStart(16,'0')).join(':')
    return hash(JSON.stringify({root,identity}))
  }
  mkdirSync(parent)
  repo('init','-q','-b','main')
  writeFileSync(join(parent,'.gitignore'),'*.private\n')
  repo('add','.gitignore')
  repo('-c','user.name=Fixture','-c','user.email=fixture@example.invalid','commit','-qm','fixture')
  const trees=['recover','clean','protect'].map(name=>{
    const worktreePath=join(base,name)
    repo('worktree','add','-q','-b',name,worktreePath)
    return {worktreePath,workspaceId:scope(worktreePath),branchName:name,parentRootPath:parent,
      parentWorkspaceId:scope(parent),createdAt:new Date(Date.now()-7200000).toISOString(),isManagedByLonge:true}
  })
  const local=join(base,'protect','draft.private')
  writeFileSync(local,'local fixture')
  const first=await launch()
  await checkGeometry(first,1360,820)
  await openApp(first)
  const model=await loopbackModel(t)
  await model.connect(first)
  await addFolder(first,trees[0].worktreePath)
  await say(first,'独立工作树测试')
  await first.close()
  down()
  const registry=join(base,'home','workbench-sessions-v1','connection','managed-worktrees-v1.json')
  writeFileSync(registry,JSON.stringify(trees),{mode:0o600,flag:'wx'})
  repo('worktree','remove','--',trees[0].worktreePath)
  const page=await launch(),desk=await openApp(page)
  await checkGeometry(page,1360,820)
  await page.emulateMedia({colorScheme:'dark',reducedMotion:'reduce'})
  const preview=run('./lg','worktree','preview')
  assert.equal(preview.dryRun,true)
  assert.deepEqual(preview.worktrees.filter(w=>w.eligible).map(w=>w.branchName),['clean'])
  await page.locator('#openSettings').click()
  const sp=page.locator('#settingsPage')
  await sp.locator('#settingsTab-about').click()
  const sec=sp.locator('[data-setting-id="storage-cleanup"]')
  await sec.locator('#settingsStorageScan:enabled').click()
  const check=sec.locator('label.spCleanupItem').filter({hasText:'分支 clean'}).locator('input')
  await check.waitFor()
  assert.equal(await check.isChecked(),false)
  await check.press('Space')
  await sec.locator('#settingsStorageClean:enabled').waitFor()
  await shot(page,'managed-tree-scan')
  await sec.locator('#settingsStorageClean').press('Enter')
  await expectSoon(()=>!existsSync(trees[1].worktreePath))
  assert.equal(readFileSync(local,'utf8'),'local fixture')
  repo('show-ref','--verify','--quiet','refs/heads/clean')
  await page.locator('#settingsBack').click()
  await page.locator('#projects .session').filter({hasText:'独立工作树测试'}).first().click()
  const next='继续前需要我确认'
  await desk.locator('#input').fill(next)
  await desk.locator('#send:enabled').click()
  const retry=button(desk,'选择继续方式')
  await retry.waitFor()
  assert.equal(await models(page).isVisible(),false)
  await retry.press('Enter')
  const prompt=page.getByRole('dialog',{name:'原隔离工作树已清理'})
  const rebuild=button(prompt,'从保留分支重建隔离工作树')
  await rebuild.waitFor()
  assert.equal(await rebuild.evaluate(b=>b===document.activeElement),true)
  assert.ok((await prompt.innerText()).includes(parent))
  await shot(page,'managed-tree-recovery')
  await page.keyboard.press('Escape')
  await prompt.waitFor({state:'hidden'})
  assert.equal(await desk.locator('#input').inputValue(),next)
  assert.equal(existsSync(trees[0].worktreePath),false)
  await desk.locator('#send:enabled').click()
  await retry.press('Enter')
  await rebuild.press('Enter')
  await prompt.waitFor({state:'hidden'})
  assert.equal(existsSync(trees[0].worktreePath),true)
  assert.equal(await desk.locator('#input').inputValue(),next)
  // Restoring the directory does not implicitly renew a model's consent after restart.
  await desk.locator('#send:enabled').click()
  await choose(page,'回环模型')
  await models(page).waitFor({state:'hidden'})
  assert.equal(await desk.locator('#input').inputValue(),next)
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=accepted]').filter({hasText:next}).waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

// D-78, skills S-2. A real signed worker and owner surfaces. Only the model is a loopback fixture.
test('S-2 / A-5 A-6 A-7 A-9 A-10 A-20 / library skills cross a live wiring without bringing permission',
  {timeout:180000},async t=>{
  const home=mkdtempSync(join(tmpdir(),'longe-library-user-'))
  t.after(()=>rmSync(home,{recursive:true,force:true}))
  const source=join(home,'.claude/skills/weekly')
  mkdirSync(join(source,'scripts'),{recursive:true})
  const document=join(source,'SKILL.md')
  writeFileSync(document,weekly('1.0'))
  writeFileSync(join(source,'scripts/collect.sh'),'NEVER_SEND_SCRIPT_22181')
  writeFileSync(join(source,'scripts/format.py'),'NEVER_SEND_SCRIPT_22332')
  const {launch,temp,errors,outside,down}=await entry(t,{HOME:home})
  const folder=join(temp,'通知项目')
  mkdirSync(join(folder,'.agents/skills/deploy'),{recursive:true})
  writeFileSync(join(folder,'.agents/skills/deploy/SKILL.md'),'---\nname: deploy\ndescription: 只在项目\n---\nPROJECT_ONLY_413')
  const file=join(folder,'notice.md')
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  const model=await loopbackModel(t)
  model.tools.steps[2]=['run_command',{command:'echo SHOULD_NOT_RUN > denied.txt'}]
  const page=await launch()
  const desk=await openApp(page),owner=dialog(page),input=desk.locator('#input')
  const controls=await launch('应用管理')
  const openLibrary=async()=>{
    await button(row(controls,'技能库'),'打开').click({timeout:30000})
    const lib=app(controls)
    await lib.locator('#rows .pick b').filter({hasText:'写周报'}).first().click()
    await lib.locator('#sheet h2').filter({hasText:'写周报'}).waitFor()
    return lib
  }
  const lib=await openLibrary()
  await button(lib.locator('#bar'),'导入').click()
  await lib.locator('#note').filter({hasText:'已收进技能库'}).waitFor()
  await controls.close()
  await model.connect(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'默认权限'}).waitFor()
  const chip=desk.locator('#skillChip')
  const select=async version=>{
    await input.fill('/写周报')
    const option=desk.locator('#suggestions .fromLibrary').filter({hasText:'写周报'})
    await option.waitFor({timeout:25000})
    assert.match(await option.getAttribute('title'),new RegExp('技能库 · '+version))
    assert.equal(await desk.locator('#suggestions [role=option]').count(),1)
    if(version==='1.0')await shot(page,'library-choice')
    await input.press('Enter')
    await chip.filter({hasText:'写周报'}).waitFor()
  }
  await select('1.0')
  await say(page,'动手把集合通知写进周报',false)
  const accepted=desk.locator('#record [data-kind=accepted]')
  await desk.locator('#confirm').filter({hasText:'核对操作'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/九点/)
  await desk.locator('#confirm').click()
  await button(owner,'批准写入').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#reason').filter({hasText:'denied.txt'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/十点/)
  await desk.locator('#confirm').click()
  await button(owner,'拒绝').click()
  await owner.waitFor({state:'hidden'})
  const answers=desk.locator('#record [data-kind=answer]')
  await answers.first().waitFor()
  assert.equal(existsSync(join(folder,'denied.txt')),false)
  await chip.waitFor({state:'hidden'})
  await desk.locator('#record .skillNote').filter({hasText:'技能库 · 写周报 1.0'}).waitFor()
  // R-9. A transport can encode the same instruction as cacheable text blocks.
  const messageText=m=>Array.isArray(m?.content)
    ?m.content.filter(p=>p.type==='text').map(p=>p.text).join(''):m?.content
  const instructions=b=>b.messages.filter(m=>m.role==='system'||m.role==='developer').map(messageText).join('\n')
  const selected=model.bodies.find(b=>instructions(b).includes('按项目分节'))
  assert.ok(selected)
  assert.doesNotMatch(JSON.stringify(model.bodies),/NEVER_SEND_SCRIPT|PROJECT_ONLY_413|load_skill/)
  const beforeOrdinary=model.bodies.length
  await say(page,'再核对一遍当前通知',false)
  await answers.nth(1).waitFor()
  // M11 tags genuine typed entries with the durable accepted sequence when memory tools are on.
  const ordinary=model.bodies.slice(beforeOrdinary).find(b=>b.messages?.at(-1)?.role==='user' &&
    /^(?:\[sourceSeq=[1-9]\d*\]\n)?再核对一遍当前通知$/.test(messageText(b.messages.at(-1))))
  assert.ok(ordinary)
  assert.deepEqual(selected.tools,ordinary.tools)
  assert.doesNotMatch(instructions(ordinary),/按项目分节/)
  // The owner updates from a separate window. A fresh slash command must see the new revision.
  const management=await launch('应用管理')
  await button(row(management,'技能库'),'打开').click()
  const updated=app(management)
  await updated.locator('#rows .pick b').filter({hasText:'写周报'}).first().click()
  writeFileSync(document,weekly('1.1').replace('每节只写三句','每节只写四句'))
  await button(updated.locator('#bar'),'检查更新').click()
  await button(updated.locator('#bar'),'更新').click()
  await updated.locator('#note').filter({hasText:'更新'}).waitFor()
  await select('1.1')
  await say(page,'再写一份周报',false)
  await answers.nth(2).waitFor()
  assert.ok(model.bodies.some(b=>instructions(b).includes('每节只写四句')))
  await desk.locator('#record .skillNote').filter({hasText:'技能库 · 写周报 1.1'}).waitFor()
  await management.locator('#openApps').click()
  const manageLibrary=row(management,'技能库')
  const modal=management.locator('#modal')
  const draft='草稿不丢 📝  本周继续'
  const stale=async()=>{
    await input.fill(draft)
    await desk.locator('#send:enabled').click()
    await desk.locator('#banner').filter({hasText:'请重新选择技能'}).waitFor()
    assert.equal(await input.inputValue(),draft)
    assert.equal(await accepted.count(),3)
    await chip.waitFor({state:'hidden'})
  }
  await select('1.1')
  for(const action of ['停用','启用']){
    if(action==='停用')await button(manageLibrary,'管理技能库').click()
    await button(action==='停用'?modal:manageLibrary,action).click()
    await modal.locator('#actions .primary').click()
    await modal.waitFor({state:'hidden'})
  }
  await stale()
  await select('1.1')
  await management.getByRole('button',{name:/^撤回，Agent 工作台用技能库/}).click()
  await management.locator('#note').filter({hasText:'已撤回'}).waitFor()
  await stale()
  await input.fill('/')
  await desk.locator('#suggestions [role=option]').first().waitFor()
  await desk.getByText('正在读取技能库…').waitFor({state:'hidden'})
  assert.equal(await desk.locator('#suggestions .fromLibrary').count(),0)
  assert.equal(await desk.locator('#suggestions').getByText('/定需求',{exact:true}).count(),1)
  await input.press('Escape')
  await say(page,'接线断开后继续普通对话',false)
  await answers.nth(3).waitFor()
  await management.close()
  await page.close()
  down()
  const reopen=await launch()
  const restored=await openApp(reopen)
  await reopen.locator('#projects .sessionRow').filter({hasText:'动手把集合通知'}).locator('button').first().click()
  await restored.locator('#record .skillNote').filter({hasText:'写周报 1.0'}).waitFor()
  assert.equal(await restored.locator('#record .skillNote').count(),2)
  assert.equal(await restored.getByRole('button',{name:'重做'}).count(),0)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})
