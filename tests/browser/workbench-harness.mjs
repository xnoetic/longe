// W05/W11. Both launchers use an isolated home. Only the OS browser opener is replaced.
// Exercise the real signed archive, parent decision surfaces, lifecycle and on-disk output.
import assert from 'node:assert/strict'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { createHash } from 'node:crypto'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { press, until } from './apps-harness.mjs'
import { root } from '../../tools/lg/client.mjs'
import { meetingSeed } from '../../tools/lg/meeting.mjs'
import { liupeiAgentSeed, liupeiSeed } from '../../tools/lg/liupei.mjs'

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
  await page.locator('#modal[open] .bundledList, #modal[open] #actions .primary').first().waitFor()
  if (await modal.locator('.bundledList').isVisible()) {
    await modal.getByRole('button',{name:'重新安装'+appName,exact:true}).click()
  }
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
      if(tools.refuseUsage && bodies.at(-1).stream_options){
        res.writeHead(400,{'content-type':'application/json'})
        return res.end(JSON.stringify({error:{message:"Unsupported parameter: 'stream_options'"}}))
      }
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
      // R-68. A correction can add its own reminder. Script that test by request rather than
      // assuming the provider sees exactly two new messages after every tool result.
      const work=tools.nextStep ? tools.nextStep(messages,offered) :
        (tools.skillReview||String(messages[asked]?.content).includes('动手')) && tools.steps[(messages.length-asked-1)/2]
      if(work&&offered.has(work[0])){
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
    // #147: wait for pointer routing back into the frame after the project sheet closes.
    await press(page,desk.locator('#model'))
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
// The Host marks a conversation in the rail as soon as it has been read. Its draft is in the field a moment later.
const drafted=(input,text)=>until(async()=>await input.inputValue()===text,'the draft「'+text+'」')
async function expectSoon(check){
  for(let i=0;i<50&&!check();i++)await new Promise(r=>setTimeout(r,100))
  assert.ok(check())
}
async function say(page,text,wait=true){
  const desk=app(page)
  // R-13. The last answer can be on screen before its turn has ended. What is sent until then joins that turn.
  await desk.locator('#stop').waitFor({state:'hidden'})
  await desk.locator('#input').fill(text)
  if((await desk.locator('#label').innerText()).trim()!=='回环模型'||
    (await desk.locator('#effort').innerText()).includes('待确认')){
    await press(page,desk.locator('#model'))
    await choose(page,'回环模型')
    await models(page).waitFor({state:'hidden'})
    await desk.locator('#label').filter({hasText:'回环模型'}).waitFor()
  }
  await press(page,desk.locator('#send:enabled'))
  await desk.locator('#record [data-kind=accepted]').filter({hasText:text}).waitFor()
  if(wait)await desk.locator('#record [data-kind=answer]').last().waitFor()
}
async function management(page){
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
}
async function checkGeometry(page,width,height,owner=false){
  await page.setViewportSize({width,height})
  // Pages share one outer headless window, and CDP sizes it to the last emulated viewport. A click past
  // its edge never reaches the iframe, on macOS and Linux alike. Leave room for the title bar too.
  const session=await page.context().newCDPSession(page)
  try{
    const {windowId}=await session.send('Browser.getWindowForTarget')
    await session.send('Browser.setWindowBounds',{windowId,bounds:{width,height:height+140}})
  }finally{await session.detach()}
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
  // A Host sheet may only just have closed. A click can land before the frame takes the pointer back.
  await press(page,desk.locator('#send:enabled'))
  await button(desk,'查看计划').click()
  await button(owner,'接受计划').click()
  await press(page,button(desk,'审阅文档'))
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
  // This only catches a hang. One answer can take four tool calls, and a busy computer needs its time for each.
  context.setDefaultTimeout(30000)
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
        await shot(p,'failure-'+process.pid+'-'+context.pages().indexOf(p)).catch(()=>{})
        const notice=await p.locator('#modal[open],.ownerProblem:not([hidden]),#note,#warning').allInnerTexts().catch(()=>[])
        console.error('UI diagnostic',notice.join(' ').slice(0,240).replace(/[a-f0-9]{32,}/g,'…'),errors)
      }
      await browser.close()
    }finally{down();rmSync(temp,{recursive:true,force:true})}
  })
  return {launch,run,down,errors,outside,temp,context}
}



async function addFolder(page,folder){
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
}

export {
  output, appName, chrome, app, row, dialog, models, access, centre, sheet,
  clickBackdrop, openHostView, pick, choose, button, fullTexts, shot, hash,
  managed, reinstall, openEmbeddedLesson, startPracticeFromSettings, setTheme,
  openRightTab, openApp, practice, loopbackModel, hold, expectSoon, drafted, say,
  management, checkGeometry, select, propose, entry, addFolder
}
