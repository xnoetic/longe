// D-140, R-111, S-117, S-118, A-204..A-206. Real Host, real Chromium, real trial & install.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { app, entry, openApp, loopbackModel, say, shot, setTheme, checkGeometry } from './workbench-harness.mjs'

const catalogId='https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json'
const surface=(surfaceId,dataModel,components)=>({version:'1.0',createSurface:{surfaceId,catalogId,dataModel,components}})

const readOnlySpend=surface('spend-readonly',{total:4280,rows:[{cat:'餐饮',cost:1800},{cat:'交通',cost:680},{cat:'居家',cost:1800}]},[
  {id:'root',component:'Column',children:['sum','bars','ask']},
  {id:'sum',component:'Stat',label:'上月花销',value:{'@path':'/total'},unit:'元'},
  {id:'bars',component:'BarChart',rows:{'@path':'/rows'},labelField:'cat',valueField:'cost'},
  {id:'ask',component:'Button',label:'继续分析',action:{event:{name:'ask',userMessage:'分析一下上月花销'}}}
])

const loanTool=surface('loan-app',{w:80,rate:3.4,years:30},[
  {id:'root',component:'Column',children:['hero','amount']},
  {id:'hero',component:'Stat',main:true,label:'每月月供',unit:'元',
    value:{'@call':'calc',args:{expr:'fix((w*10000*(rate/1200)*(1+rate/1200)^(years*12))/((1+rate/1200)^(years*12)-1),2)'}}},
  {id:'amount',component:'Slider',label:'贷款金额',unit:'万元',min:20,max:200,step:5,value:{'@path':'/w'}}
])

const planTool=surface('plan-app',{pick:'A',tasks:[{name:'准备材料',done:false},{name:'预约办理',done:false}]},[
  {id:'root',component:'Column',children:['choice','todo','footer']},
  {id:'choice',component:'Choice',label:'选择方案',value:{'@path':'/pick'},
    options:[{label:'基础方案',value:'A'},{label:'进阶方案',value:'B'}]},
  {id:'todo',component:'Checklist',items:{'@path':'/tasks'},textField:'name',doneField:'done'},
  {id:'footer',component:'Row',children:['send']},
  {id:'send',component:'Button',label:'确认选这个套餐',action:{event:{name:'pick',userMessage:'我选这个方案'}}}
])

const draw=(text,ui)=>['draw_ui',{text,ui}]
const answer=(desk,text)=>desk.locator('#record [data-kind=answer]').filter({hasText:text})
const generated=(desk,text)=>answer(desk,text).locator('section.generatedUi')
const hostModal=page=>page.locator('#modal[open]')
const control=(scope,name)=>scope.getByRole('button',{name,exact:true})
const copyButton=(section,name)=>control(section.locator('.generatedUiActions'),name)
const waitText=(locator,text)=>locator.filter({hasText:text}).waitFor({state:'attached'})

async function expandDesk(page){
  const band=page.locator('#deskband[data-open]')
  await band.waitFor()
  if(await band.getAttribute('data-open')==='false')await page.locator('#deskToggle').press('Enter')
  await page.locator('#deskband[data-open=true]').waitFor()
}

// A page slides in for a moment after it opens. A press during that slide can miss its control.
async function settled(page){
  const pane=page.locator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
  let last='',same=0
  for(let i=0;i<60&&same<4;i++){
    const box=JSON.stringify(await pane.boundingBox())
    same=box===last?same+1:0;last=box
    await page.waitForTimeout(50)
  }
  assert.ok(same>=4,'the opened page must come to rest')
}

async function keepSurface(page,section,title){
  await copyButton(section,'留着').click()
  const modal=hostModal(page)
  await modal.locator('#surfaceTitle').fill(title)
  await control(modal,'留着').click()
  await waitText(section.locator('.generatedUiStatus'),'已留在案头')
}

async function openKeptItem(page,title){
  await expandDesk(page)
  await page.locator('#keptSurfaces').click()
  const modal=hostModal(page)
  const item=modal.locator('.keptOpen').filter({hasText:title})
  await item.waitFor()
  await item.click()
  const frame=modal.frameLocator('iframe#keptFrame')
  await frame.locator('.slab').waitFor()
  return {modal,frame}
}

test('D-140 / S-117 S-118: 3-open prompt, read-only exclusion, mechanical pack, strip buttons, install and persist across restart',async t=>{
  const {launch,down,outside,errors}=await entry(t)
  const page=await launch(),desk=await openApp(page),model=await loopbackModel(t)
  await desk.locator('#model[aria-label^="选择模型"]:enabled').waitFor()
  await model.connect(page)
  let script=[]
  model.tools.nextStep=(_,offered)=>offered.has('draw_ui')?script.shift():null
  model.tools.reply='完成。'
  const ask=async(prompt,ui,text)=>{
    script=[draw(text,ui)]
    await say(page,prompt,false)
    await answer(desk,text).waitFor({timeout:30000})
    const sec=generated(desk,text)
    await sec.getByText('Agent 画的',{exact:true}).waitFor()
    return sec
  }

  // Keep three surfaces on the desk: one read-only chart and two interactive tools.
  const spendSec=await ask('看看上个月的花销。',readOnlySpend,'这是上月花销统计。')
  await keepSurface(page,spendSec,'上月花销图')

  const loanSec=await ask('试算月供。',loanTool,'可以拖动贷款金额试算月供。')
  await keepSurface(page,loanSec,'月供小工具')

  const planSec=await ask('帮我比对方案并列待办。',planTool,'勾选待办并选择方案。')
  await keepSurface(page,planSec,'方案与待办')

  // S-118 / A-206: read-only chart opened 3 times NEVER prompts and offers no packaging action.
  for(let i=1;i<=3;i++){
    const {modal}=await openKeptItem(page,'上月花销图')
    assert.equal(await modal.locator('.surfacePrompt').count(),0,'read-only chart must never prompt on open '+i)
    assert.equal(await control(modal,'做成应用').count(),0,'read-only chart must not show pack button')
    await control(modal,'关闭').click()
    await modal.waitFor({state:'detached'})
  }

  // S-117 / A-204: interactive loan surface opens 1 & 2 -> no prompt; open 3 -> prompt -> click 不用 -> open 4 -> no prompt.
  for(let i=1;i<=2;i++){
    const {modal}=await openKeptItem(page,'月供小工具')
    assert.equal(await modal.locator('.surfacePrompt').count(),0,'must not prompt before 3rd open')
    await control(modal,'关闭').click()
    await modal.waitFor({state:'detached'})
  }
  {
    const {modal}=await openKeptItem(page,'月供小工具')
    const prompt=modal.locator('.surfacePrompt')
    await prompt.waitFor()
    assert.ok((await prompt.innerText()).includes('3 次'))
    await shot(page,'surface-app-prompt')
    await control(prompt,'不用').click()
    await prompt.waitFor({state:'detached'})
    await control(modal,'关闭').click()
    await modal.waitFor({state:'detached'})
  }
  {
    const {modal}=await openKeptItem(page,'月供小工具')
    assert.equal(await modal.locator('.surfacePrompt').count(),0,'dismissed surface must not prompt again')
    await control(modal,'关闭').click()
    await modal.waitFor({state:'detached'})
  }

  // S-117 / A-205: plan tool opens 3 times -> prompt -> 做成应用 -> confirm lists stripped button -> cancel installs nothing -> confirm installs -> edit & survive restart.
  for(let i=1;i<=2;i++){
    const {modal}=await openKeptItem(page,'方案与待办')
    assert.equal(await modal.locator('.surfacePrompt').count(),0)
    await control(modal,'关闭').click()
    await modal.waitFor({state:'detached'})
  }
  {
    const {modal}=await openKeptItem(page,'方案与待办')
    const prompt=modal.locator('.surfacePrompt')
    await prompt.waitFor()
    await control(prompt,'做成应用').click()
    // Standard install confirmation modal appears with removed-button disclosure and minimal capabilities.
    await control(modal,'确认安装').waitFor()
    const confirmText=await modal.innerText()
    assert.ok(confirmText.includes('确认选这个套餐'),'install confirmation must disclose removed conversation button: '+confirmText)
    assert.ok(confirmText.includes('读取自己的数据')&&confirmText.includes('保存自己的数据'),'must show data.read and data.write capabilities: '+confirmText)
    await shot(page,'surface-app-confirm')
    // Cancelling installs nothing.
    await control(modal,'取消').click()
    await modal.waitFor({state:'detached'})
  }

  // Unsaved edits go into the package, and cancelling the review leaves them on the desk copy.
  {
    const {modal,frame}=await openKeptItem(page,'方案与待办')
    await frame.locator('label').filter({hasText:'进阶方案'}).locator('input').press('Space')
    await waitText(modal.locator('.surfaceNote'),'有改动尚未保存')
    await control(modal.locator('.surfacePrompt'),'做成应用').click()
    await control(modal,'确认安装').waitFor()
    await control(modal,'取消').click()
    await modal.waitFor({state:'detached'})
    const again=await openKeptItem(page,'方案与待办')
    await waitText(again.modal.locator('.surfaceNote'),'有改动尚未保存')
    assert.equal(await again.frame.locator('label').filter({hasText:'进阶方案'}).locator('input').isChecked(),true)
    await control(again.modal,'关闭').click()
    await again.modal.waitFor({state:'detached'})
  }

  // Verify nothing was installed after cancel, then return to workbench and confirm installation.
  await page.locator('#barBrand').click()
  await page.locator('#list').waitFor()
  assert.equal(await page.locator('#list .row',{hasText:'方案与待办'}).count(),0,'cancel must not install')
  await page.locator('#opened button',{hasText:'Agent 工作台'}).click()

  {
    const {modal}=await openKeptItem(page,'方案与待办')
    const prompt=modal.locator('.surfacePrompt')
    await prompt.waitFor()
    await control(prompt,'做成应用').click()
    await control(modal,'确认安装').waitFor()
    await control(modal,'确认安装').click()
    await modal.waitFor({state:'detached',timeout:30000})
  }

  // Verify the newly installed app appears in 应用管理, then open it from 案头.
  await page.locator('#barBrand').click()
  await page.locator('#list .row',{hasText:'方案与待办'}).waitFor({timeout:20000})
  await page.locator('#opened button',{hasText:'Agent 工作台'}).click()
  await expandDesk(page)
  await page.locator('#deskband .deskTiles .deskOpen').filter({hasText:'方案与待办'}).click()
  const installedFrame=app(page)
  await installedFrame.locator('main#v .slab').waitFor({timeout:20000})
  await settled(page)
  assert.equal(await installedFrame.locator('html').getAttribute('data-style'),'qingliu','packed surface app must default to Qingliu')
  assert.equal(await installedFrame.locator('#uiStyleSwitch [data-ui-style="qingliu"]').getAttribute('aria-checked'),'true')
  assert.equal(await installedFrame.locator('button.btn').count(),0,'stripped conversation button must not exist in installed app')
  await installedFrame.locator('label').filter({hasText:'进阶方案'}).click()
  await installedFrame.locator('.chk label').filter({hasText:'准备材料'}).click()
  await waitText(installedFrame.locator('#s'),'已保存')
  await checkGeometry(page,1024,768)
  await shot(page,'surface-app-running-light')
  await setTheme(page,true)
  await shot(page,'surface-app-running-dark')
  await setTheme(page,false)
  // D-151: a save that fails puts the saved style back and says so.
  const refuseStyle=route=>route.request().method()==='POST'?route.fulfill({status:503,json:{code:'UNAVAILABLE'}}):route.fallback()
  await page.route('**/api/preferences/ui-styles',refuseStyle)
  await installedFrame.locator('#uiStyleSwitch [data-ui-style="baici"]').click()
  await waitText(installedFrame.locator('#s'),'界面风格没有存上，已换回原来的风格。')
  await installedFrame.locator('main#v .slab:not([data-style])').waitFor()
  await page.unroute('**/api/preferences/ui-styles',refuseStyle)
  await installedFrame.locator('#uiStyleSwitch [data-ui-style="baici"]').click()
  await installedFrame.locator('html[data-style="baici"]').waitFor()
  await installedFrame.locator('main#v .slab[data-style="baici"]').waitFor()
  await shot(page,'surface-app-running-baici')

  // Original kept desk surface remains intact, shows 已做成独立应用, and no longer prompts.
  {
    const {modal}=await openKeptItem(page,'方案与待办')
    assert.equal(await modal.locator('.surfacePrompt').count(),0,'installed surface must not prompt again')
    await modal.locator('.surfaceInstalled').waitFor()
    await control(modal,'关闭').click()
    await modal.waitFor({state:'detached'})
  }

  // A-207: the last edit is not lost when the whole window goes away right after it.
  await page.locator('#deskband .deskTiles .deskOpen').filter({hasText:'方案与待办'}).click()
  await installedFrame.locator('main#v .slab').waitFor()
  await settled(page)
  await installedFrame.locator('.chk label').filter({hasText:'预约办理'}).click()
  // Cold restart Host and reopen installed app to verify persisted state.
  await page.close()
  down()
  const reopened=await launch()
  await expandDesk(reopened)
  await reopened.locator('#deskband .deskTiles .deskOpen').filter({hasText:'方案与待办'}).click()
  const againFrame=app(reopened)
  await againFrame.locator('main#v .slab').waitFor({timeout:20000})
  assert.equal(await againFrame.locator('html').getAttribute('data-style'),'baici','packed surface app Baici style must persist across cold restart')
  assert.equal(await againFrame.locator('#uiStyleSwitch [data-ui-style="baici"]').getAttribute('aria-checked'),'true')
  assert.equal(await againFrame.locator('main#v .slab').getAttribute('data-style'),'baici')
  assert.equal(await againFrame.locator('.chk input').first().isChecked(),true,'checklist edit must persist across cold restart')
  assert.equal(await againFrame.locator('.chk input').nth(1).isChecked(),true,'the edit made just before closing must persist')
  assert.equal(await againFrame.locator('label').filter({hasText:'进阶方案'}).locator('input').isChecked(),true,'choice edit must persist across cold restart')
  assert.equal(await againFrame.locator('button.btn').count(),0)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})

test('A-207: saved content that cannot be drawn opens with the packed values and is never overwritten',async t=>{
  const {launch}=await entry(t)
  const page=await launch(),desk=await openApp(page),model=await loopbackModel(t)
  await desk.locator('#model[aria-label^="选择模型"]:enabled').waitFor()
  await model.connect(page)
  let script=[draw('可以试算。',loanTool)]
  model.tools.nextStep=(_,offered)=>offered.has('draw_ui')?script.shift():null
  model.tools.reply='完成。'
  await say(page,'试算。',false)
  await answer(desk,'可以试算。').waitFor({timeout:30000})
  await keepSurface(page,generated(desk,'可以试算。'),'月供')
  const {modal}=await openKeptItem(page,'月供')
  await control(modal,'做成应用').click()
  await control(modal,'确认安装').click()
  await modal.waitFor({state:'detached',timeout:30000})
  await page.locator('#barBrand').click()
  await page.locator('#list .row',{hasText:'月供'}).waitFor({timeout:20000})
  // Serve the page content the Host would after another writer stored a different shape.
  const writes=[]
  await page.route('**/api/call',async route=>{
    const body=route.request().postDataJSON()
    if(body.operation==='data.write'){writes.push(body);return route.continue()}
    const reply=await route.fetch(),value=await reply.json()
    await route.fulfill({response:reply,json:{...value,text:'{"other":1}',revision:1}})
  })
  await page.locator('#opened button',{hasText:'Agent 工作台'}).click()
  await expandDesk(page)
  await page.locator('#deskband .deskTiles .deskOpen').filter({hasText:'月供'}).click()
  const frame=app(page)
  await frame.locator('main#v .slab input[type=range]').waitFor()
  await waitText(frame.locator('#s'),'改动不会保存')
  await frame.locator('input[type=range]').press('ArrowRight')
  await frame.locator('input[type=range]').blur()
  await page.waitForTimeout(600)
  assert.deepEqual(writes,[])
})
