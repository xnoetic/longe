// D-135, R-68. Use the installed workbench and its real tool loop. Only the provider is scripted.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { app, entry, openApp, loopbackModel, say, shot, setTheme, checkGeometry, dialog } from './workbench-harness.mjs'

const catalogId='https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json'
const surface=(surfaceId,dataModel,components)=>({version:'1.0',createSurface:{surfaceId,catalogId,dataModel,components}})
const loan=surface('loan-private-fixture',{ui:{w:80,r:3.4,y:30}},[
  {id:'root',component:'Column',children:['payment','amount','rate','years']},
  {id:'payment',component:'Stat',main:true,label:'每月还款',unit:'元',value:{'@call':'calc',args:{
    expr:'fix(ui.w*10000*ui.r/1200*(1+ui.r/1200)^(12*ui.y)/((1+ui.r/1200)^(12*ui.y)-1),2)'}}},
  {id:'amount',component:'Slider',label:'贷款金额',unit:'万元',value:{'@path':'/ui/w'},min:20,max:300,step:5},
  {id:'rate',component:'Slider',label:'年利率',unit:'%',value:{'@path':'/ui/r'},min:2,max:6,step:0.05},
  {id:'years',component:'Slider',label:'还款年限',unit:'年',value:{'@path':'/ui/y'},min:5,max:30,step:1}
])
const plans=surface('choice-private-fixture',{reply:'我选套餐 A'},[
  {id:'root',component:'Column',children:['plan','confirm']},
  {id:'plan',component:'Choice',label:'请选择套餐',value:{'@path':'/reply'},
    options:['A','B','C'].map(name=>({label:'套餐 '+name,value:'我选套餐 '+name}))},
  {id:'confirm',component:'Button',variant:'primary',label:'填到输入框',
    action:{event:{name:'choose',userMessage:{'@path':'/reply'}}}}
])
const unknown=surface('unknown-private-fixture',{},[{id:'root',component:'UnknownWidget'}])
const cycle=surface('cycle-private-fixture',{},[{id:'root',component:'Column',children:['root']}])
const draw=(text,ui)=>['draw_ui',{text,ui}]
const loanText='按年利率 3.4%、30 年等额本息计算，贷款 80 万元，每月还款约 3,547.85 元。'
const rejectedText='周一上午还有两个名额。'
const choiceText='有三个套餐可选，选好后可以修改草稿。'
const answer=(desk,text)=>desk.locator('#record article[data-kind=answer]').filter({hasText:text})
const generated=(desk,text)=>answer(desk,text).locator('section.generatedUi')
const payment=section=>section.locator('[data-part="Stat"] .vh')
const amount=section=>section.locator('[data-part="Slider"] input[type=range]').first()
const waitText=(locator,text)=>locator.filter({hasText:text}).waitFor({state:'attached'})

// D-137, R-72, host R-104, whiteboard R-14. Separate windows keep the original answer
// mounted while the real signed whiteboard loads, saves and opens the destination board.
async function expandDesk(page){
  const band=page.locator('#deskband[data-open]')
  await band.waitFor()
  if(await band.getAttribute('data-open')==='false')await page.locator('#deskToggle').press('Enter')
  await page.locator('#deskband[data-open=true]').waitFor()
}
const hostModal=page=>page.locator('#modal[open]')
const control=(scope,name)=>scope.getByRole('button',{name,exact:true})
const copyButton=(section,name)=>control(section.locator('.generatedUiActions'),name)
async function openWhiteboard(page){
  await expandDesk(page)
  await page.locator('#deskband .deskTiles .deskOpen').filter({hasText:'白板'}).click()
  const board=app(page)
  await board.locator('#saved[data-state=saved]').waitFor()
  return board
}
async function selectBoard(board,name){
  const current=board.locator('#boardName b')
  await current.waitFor()
  if((await current.innerText()).trim()!==name){
    await board.locator('#boardName').click()
    await board.locator('.boards .boardList button.line').filter({hasText:name}).click()
    await waitText(current,name)
    await board.locator('#saved[data-state=saved]').waitFor()
  }
}
async function pickBoardOption(page,modal,label){
  const trigger=modal.locator('#surfaceBoard')
  await trigger.click()
  const option=modal.locator('.uiPopup .uiOption').filter({hasText:label}).first()
  await option.waitFor()
  await option.click()
}
async function checkCopies(page,desk,section,launch){
  const modal=hostModal(page),keep=copyButton(section,'留着'),send=copyButton(section,'送到白板')
  const status=section.locator('.generatedUiStatus'),draft=desk.locator('#input')
  await draft.fill('草稿与两份副本互不影响')
  await keep.click()
  await modal.locator('#surfaceTitle').fill('取消的副本')
  assert.equal(await send.isDisabled(),true,'both actions lock while awaiting the owner')
  await control(modal,'取消').click()
  await waitText(status,'已取消')
  await keep.click()
  await modal.locator('#surfaceTitle').fill('月供试算')
  await shot(page,'surface-keep')
  await control(modal,'留着').click()
  await waitText(status,'已留在案头')
  assert.equal(await draft.inputValue(),'草稿与两份副本互不影响')

  // D-150. Kept card appears directly on the desk (no #keptSurfaces modal list button).
  assert.equal(await page.locator('#keptSurfaces').count(),0,'#keptSurfaces modal list button must be removed')
  await page.locator('#deskLine .deskSurfaceChip').filter({hasText:'月供试算'}).waitFor()

  // D-150. Before opening Whiteboard at all (0 boards), "送到白板" uses custom picker defaulted to "新建白板".
  assert.equal(await amount(section).inputValue(),'85')
  await amount(section).press('ArrowRight')
  assert.equal(await amount(section).inputValue(),'90')
  for(const cancel of [true,false]){
    await send.click()
    const pickerBtn=modal.locator('#surfaceBoard')
    await pickerBtn.waitFor()
    assert.equal(await modal.locator('select').count(),0,'must never expose native <select>')
    assert.equal(await pickerBtn.getAttribute('data-value'),'__new__','zero boards defaults straight to creating a board')
    const newName=modal.locator('#surfaceNewBoardName')
    await newName.waitFor()
    assert.equal(await newName.inputValue(),'白板 1')
    await newName.fill('直建白板')
    await modal.locator('#surfaceTitle').fill('直建白板月供')
    if(!cancel)await shot(page,'surface-create-board')
    await control(modal,cancel?'取消':'新建并送到白板').click()
    await waitText(status,cancel?'已取消':'已送到白板')
  }
  assert.equal(await draft.inputValue(),'草稿与两份副本互不影响')

  // Open Whiteboard in a second window: it opens directly onto the newly created board with the card centered.
  const boardPage=await launch()
  const board=await openWhiteboard(boardPage)
  await waitText(board.locator('#boardName b'),'直建白板')
  const cards=board.locator('article.item.surface')
  await cards.locator('.boardSurface[data-ui]').first().waitFor()
  assert.equal(await cards.count(),1,'cancel did not create a second board or card')
  assert.equal(await amount(cards).inputValue(),'90')
  const contained=await cards.evaluate(el=>{
    const card=el.getBoundingClientRect(),stage=document.getElementById('stage').getBoundingClientRect()
    return card.x>=stage.x-1 && card.y>=stage.y-1 && card.right<=stage.right+1 && card.bottom<=stage.bottom+1
  })
  assert.ok(contained,'delivered card must be visible on the newly created board')
  assert.equal(await cards.locator('.surfaceTitle').innerText(),'直建白板月供')
  await shot(boardPage,'surface-board')

  // Create a second board in Whiteboard so we test both existing-board selection and creating another board.
  await board.locator('#boardName').click()
  await board.locator('.boards button.line').filter({hasText:'新建空白白板'}).click()
  await waitText(board.locator('#boardName b'),'白板 1')
  await board.locator('#saved[data-state=saved]').waitFor()
  await page.bringToFront()

  // With existing boards, custom picker starts unselected (R-104) and supports both picking an existing board and creating another.
  for(const cancel of [true,false]){
    await send.click()
    const pickerBtn=modal.locator('#surfaceBoard')
    await pickerBtn.waitFor()
    assert.equal(await modal.locator('select').count(),0,'must never expose native <select>')
    assert.equal(await pickerBtn.getAttribute('data-value'),'','existing boards are never pre-selected')
    await pickBoardOption(page,modal,'直建白板')
    await modal.locator('#surfaceTitle').fill('追加到直建白板')
    if(!cancel)await shot(page,'surface-target')
    await control(modal,cancel?'取消':'送到白板').click()
    await waitText(status,cancel?'已取消':'已送到白板')
  }

  // Create one more board while Whiteboard is open on 白板 1: active board stays untouched and new board appears in picker.
  await send.click()
  await modal.locator('#surfaceBoard').waitFor()
  await pickBoardOption(page,modal,'新建白板')
  const secondNewName=modal.locator('#surfaceNewBoardName')
  await secondNewName.waitFor()
  await secondNewName.fill('家装预算')
  await modal.locator('#surfaceTitle').fill('家装月供')
  await control(modal,'新建并送到白板').click()
  await waitText(status,'已送到白板')

  assert.equal(await draft.inputValue(),'草稿与两份副本互不影响')
  await draft.fill('')
  await boardPage.bringToFront()
  assert.equal(await board.locator('#boardName b').innerText(),'白板 1','creating another board must not switch the active board')
  assert.equal(await cards.count(),0,'the active board 白板 1 did not receive the copy')
  await selectBoard(board,'家装预算')
  await cards.locator('.boardSurface[data-ui]').first().waitFor()
  assert.equal(await cards.count(),1)
  assert.equal(await cards.locator('.surfaceTitle').innerText(),'家装月供')
  assert.equal(await amount(cards).inputValue(),'90')
  await amount(cards).press('ArrowRight')
  assert.equal(await amount(cards).inputValue(),'95')
  await board.locator('#saved[data-state=saved]').waitFor()
  await selectBoard(board,'直建白板')
  await cards.locator('.boardSurface[data-ui]').first().waitFor()
  assert.equal(await cards.count(),2,'existing board received the second card without duplicating cancelled attempt')
  await selectBoard(board,'家装预算')
  await amount(cards).waitFor()
  assert.equal(await amount(cards).inputValue(),'95','the board kept its own change')
  await boardPage.close()
  await page.bringToFront()
  assert.equal(await amount(section).inputValue(),'90','editing the card did not modify the conversation')
}
async function checkKept(page){
  await expandDesk(page)
  assert.equal(await page.locator('#keptSurfaces').count(),0,'no hidden #keptSurfaces button on desk')
  const card=page.locator('#deskband .deskTiles .deskSurfaceTile').filter({hasText:'月供试算'})
  await card.waitFor()
  assert.equal(await page.locator('#deskband .deskTiles .deskSurfaceTile').count(),1,'one confirmed copy and one cancellation')
  assert.ok((await card.locator('.deskPeek').innerText()).includes('85'),'desk card must show live preview of kept value 85')
  const deskSettled=async()=>{
    await page.waitForFunction(()=>!document.getElementById('deskband')?.getAnimations({subtree:true}).some(a=>a.playState==='running'))
    await page.waitForTimeout(80)
  }
  await deskSettled()
  await shot(page,'surface-desk-shore-light')
  await setTheme(page,true)
  await deskSettled()
  await shot(page,'surface-desk-shore-dark')
  await page.locator('#deskPlace').click()
  await page.locator('#deskStyles [data-desk-style=glaze]').click()
  await page.locator('#deskband[data-style=glaze]').waitFor()
  await page.keyboard.press('Escape')
  await deskSettled()
  await shot(page,'surface-desk-glaze-dark')
  await setTheme(page,false)
  await deskSettled()
  await shot(page,'surface-desk-glaze-light')
  await page.locator('#deskPlace').click()
  await page.locator('#deskStyles [data-desk-style=shore]').click()
  await page.locator('#deskband[data-style=shore]').waitFor()
  await page.keyboard.press('Escape')
  await deskSettled()

  const modal=hostModal(page)
  await card.locator('.deskOpen').click()
  const frame=modal.frameLocator('iframe#keptFrame')
  await amount(frame).waitFor()
  assert.equal(await amount(frame).inputValue(),'85','cold restart preserves the value at the time of keeping')
  await waitText(payment(frame),'3,769.59')
  await shot(page,'surface-kept')
  await amount(frame).press('ArrowRight')
  await modal.getByText('有改动尚未保存。',{exact:true}).waitFor()
  // #421 / D-150. Backing out of removal and closing the modal must keep the unsaved edit and reflect it on the desk card.
  const stillUnsaved=async how=>{
    await amount(frame).waitFor()
    await modal.getByText('有改动尚未保存。',{exact:true}).waitFor()
    assert.equal(await amount(frame).inputValue(),'90',how)
    await waitText(payment(frame),'3,991.33')
  }
  await control(modal,'移除').click()
  await control(modal,'取消').click()
  await stillUnsaved('cancelling removal keeps the unsaved edit')
  await control(modal,'关闭').click()
  await modal.waitFor({state:'hidden'})
  await card.locator('.deskSurfaceTag.draft').waitFor()
  await card.locator('.deskOpen').click()
  await stillUnsaved('closing keeps the unsaved edit')
  await control(modal,'保存').click()
  await modal.getByText('已保存。',{exact:true}).waitFor()
  await control(modal,'关闭').click()
  await modal.waitFor({state:'hidden'})
  await waitText(card.locator('.deskPeek'),'90')
  await card.locator('.deskOpen').click()
  await amount(frame).waitFor()
  assert.equal(await amount(frame).inputValue(),'90','explicit save changes only the desk copy')
  await control(modal,'移除').click()
  await control(modal,'确认移除').click()
  await modal.waitFor({state:'hidden'})
  await card.waitFor({state:'detached'})
  assert.equal(await page.locator('#deskband .deskTiles .deskSurfaceTile').count(),0)
}

// One profile lets us verify that only the standalone explanation enters the next model turn.
test('S-100 S-101 S-102 / generated answers, one correction, draft-only buttons and cold replay',
  {timeout:420000},async t=>{
  const {launch,down,errors,outside,temp,context}=await entry(t)
  // This case performs a cold launch twice. Wait for the bound model picker, not just the initial markup.
  context.setDefaultTimeout(30000)
  const page=await launch(),desk=await openApp(page),model=await loopbackModel(t)
  await desk.locator('#model[aria-label^="选择模型"]:enabled').waitFor()
  await model.connect(page)
  const turns=[]
  let script=[]
  model.tools.nextStep=(messages,offered)=>{
    if(!offered.has('draw_ui'))return null
    turns.push({messages,offered})
    return script.shift()
  }
  model.tools.reply='这里没有需要绘制的内容。'
  const ask=async(prompt,steps,text)=>{
    script=[...steps]
    const before=turns.length
    await say(page,prompt,false)
    await answer(desk,text).waitFor({timeout:30000})
    return turns.slice(before)
  }

  // S-100. The only source for these controls is a completed draw_ui call.
  const first='试算月供，贷款 80 万元，年利率 3.4%，30 年等额本息，能拖动金额。'
  const requests=await ask(first,[['ui_guide',{example:'loan'}],draw(loanText,loan)],loanText)
  assert.equal(requests.length,2)
  assert.ok(requests[0].offered.has('ui_guide'))
  assert.ok(requests[1].messages.some(m=>m.role==='tool' && JSON.stringify(m.content).includes('Slider')),
    'The provider must receive the bundled component guide')
  const section=generated(desk,loanText)
  await section.getByText('Agent 画的',{exact:true}).waitFor()
  assert.equal(await section.count(),1)
  assert.ok(await section.locator('div.generatedUiSurface').evaluate(el=>el.shadowRoot?.mode==='open'))
  await waitText(payment(section),'3,547.85')
  assert.equal(await amount(section).inputValue(),'80')
  const beforeEdit=model.bodies.length
  await page.emulateMedia({reducedMotion:'reduce'})
  await amount(section).press('ArrowRight')
  assert.equal(await amount(section).inputValue(),'85')
  await waitText(payment(section),'3,769.59')
  for(const [width,height,dark] of [[1024,768,false],[390,844,true]]){
    await setTheme(page,dark)
    await checkGeometry(page,width,height)
    await section.scrollIntoViewIfNeeded()
    const overflow=await section.evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(overflow<=2,'generated surface overflows by '+overflow+'px')
    for(const name of ['留着','送到白板']){
      const action=copyButton(section,name)
      assert.ok(await action.isVisible(),name+' must be visible at '+width)
      assert.ok(await action.evaluate(el=>el.scrollWidth<=el.clientWidth+1),name+' label is clipped')
    }
    await shot(page,'generated-loan-'+width)
  }
  await checkGeometry(page,1024,768)
  await setTheme(page,false)
  assert.equal(model.bodies.length,beforeEdit,'changing a slider or resizing must not call the model')
  await checkCopies(page,desk,section,launch)
  assert.equal(model.bodies.length,beforeEdit,'copying a surface must not call the model')

  // S-101. A bad first description gets one more try. No third request, even though it would work.
  const refused=await ask('查一查周一上午剩余的名额。',[
    draw(rejectedText,unknown),draw(rejectedText,cycle),draw(rejectedText,loan)
  ],rejectedText)
  assert.equal(refused.length,2)
  assert.deepEqual([...refused[1].offered],['draw_ui'],'repair cannot run another tool')
  const history=JSON.stringify(refused[0].messages)
  assert.ok(history.includes(loanText))
  assert.doesNotMatch(history,/loan-private-fixture|3,769\.59|ui\.w\*10000/)
  const fallback=answer(desk,rejectedText)
  assert.equal(await fallback.count(),1)
  assert.equal(await fallback.locator('section.generatedUi').count(),0)
  assert.doesNotMatch(await desk.locator('#record').innerText(),/UnknownWidget|unknown-private-fixture|cycle-private-fixture/)
  await shot(page,'generated-text-only')

  // S-101, S-102. A corrected call produces exactly one interactive surface.
  const repaired=await ask('帮我在三个套餐里选一个。',[draw(choiceText,unknown),draw(choiceText,plans)],choiceText)
  assert.equal(repaired.length,2)
  assert.deepEqual([...repaired[1].offered],['draw_ui'])
  const picker=generated(desk,choiceText)
  await picker.getByText('Agent 画的',{exact:true}).waitFor()
  assert.equal(await picker.count(),1)
  // Expanding the repaired turn's tool fold must report the rejected first draw_ui honestly, not as 已完成.
  const repairTools=desk.locator('#record details.turnActions').last()
  await repairTools.locator('summary').click()
  const repairText=await repairTools.innerText()
  assert.ok(repairText.includes('这次没有画成界面'), 'Expected failed draw_ui status in tool fold: '+repairText)
  assert.ok(repairText.includes('绘制界面完成'), 'Expected succeeded draw_ui status in tool fold: '+repairText)
  await repairTools.locator('summary').click()
  const choose=picker.locator('button.btn'),input=desk.locator('#input')
  const messages=desk.locator('#record [data-kind=accepted]')
  const beforeChoice=model.bodies.length,accepted=await messages.count()
  await picker.locator('label').filter({hasText:'套餐 B'}).click()
  await picker.getByText('我选套餐 B',{exact:true}).waitFor()
  assert.equal(await input.inputValue(),'')
  await input.fill('原来写了一半的内容')
  await choose.click()
  const warning=desk.getByText('请先处理输入框里的草稿',{exact:false})
  await warning.waitFor()
  assert.equal(await input.inputValue(),'原来写了一半的内容')
  // Clearing the text draft and clicking immediately (within the 280ms save debounce) must succeed.
  await input.fill('')
  await choose.click()
  assert.equal(await input.inputValue(),'我选套餐 B')
  assert.ok(await desk.locator('#send').isEnabled(),'#send should enable immediately after button fill')
  await input.fill('')
  if(await desk.locator('#hideError').isVisible())await desk.locator('#hideError').click()
  // A draft can also consist solely of an attachment (regression #294).
  const file=join(temp,'草稿样例.txt')
  writeFileSync(file,'保留这份尚未发送的附件。')
  const selecting=page.waitForEvent('filechooser')
  await desk.locator('#add').click()
  await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
  await (await selecting).setFiles(file)
  const attachment=desk.locator('#fileRail .fileRemove')
  await attachment.waitFor()
  await choose.click()
  await warning.waitFor()
  assert.equal(await input.inputValue(),'')
  assert.equal(await attachment.count(),1)
  if(await desk.locator('#hideError').isVisible())await desk.locator('#hideError').click()
  await attachment.click()
  await attachment.waitFor({state:'detached'})
  await choose.click()
  assert.equal(await input.inputValue(),'我选套餐 B')
  assert.ok(await input.isEditable())
  assert.equal(await messages.count(),accepted)
  assert.equal(await dialog(page).count(),0)
  assert.equal(model.bodies.length,beforeChoice,'selection and draft preparation must not submit a message')
  await shot(page,'generated-choice')

  // Only an explicit send goes to the provider, with the user's edits and no hidden payload.
  const edited='我选套餐 B，请暂时不要办理。'
  await input.fill(edited)
  model.tools.reply='已记下选择。'
  await desk.locator('#send:enabled').click()
  await answer(desk,model.tools.reply).waitFor()
  // Once sent, the stale "已放入输入框，尚未发送。" status must clear.
  await picker.locator('.generatedUiStatus').waitFor({state:'hidden'})
  assert.equal(await messages.count(),accepted+1)
  assert.equal(model.bodies.length,beforeChoice+1)
  const latest=JSON.stringify(model.bodies.at(-1).messages)
  assert.ok(latest.includes(edited))
  assert.doesNotMatch(latest,/choice-private-fixture|loan-private-fixture|UnknownWidget|3,769\.59/)

  // R-68. Ordinary Markdown and a user's JSON example do not opt in to rendering.
  const literal=JSON.stringify(plans),fence='```'
  model.tools.reply='仅作为示例。\n\n'+fence+'json\n'+literal+'\n'+fence
  await ask('请只展示这份内容。'+literal,[],'仅作为示例。')
  assert.equal(await answer(desk,'仅作为示例。').locator('section.generatedUi').count(),0)
  assert.equal(await desk.locator('#record section.generatedUi').count(),2)

  const calls=model.bodies.length
  // A click delivered late from the prior session must not populate the new empty composer.
  const prior=await choose.elementHandle()
  const oldKeep=await copyButton(section,'留着').elementHandle()
  await page.locator('#newSession').click()
  await picker.waitFor({state:'detached'})
  await desk.locator('#add:enabled').waitFor()
  await prior.evaluate(el=>el.click())
  await prior.dispose()
  await oldKeep.evaluate(el=>el.click())
  await oldKeep.dispose()
  assert.equal(await hostModal(page).count(),0)
  assert.equal(await input.inputValue(),'')
  assert.equal(await messages.count(),0)
  await page.close()
  down()
  // S-100. A fresh host reads the original description. No interaction state or provider round trip.
  const reopened=await launch()
  // Wait for the saved conversation in the project rail before looking for its composer.
  // The initially blank document may be hidden while the workbench is binding to the host.
  await reopened.locator('#projects .sessionRow').filter({hasText:'试算月供'}).locator('button').first().click({timeout:30000})
  const again=await openApp(reopened)
  const old=generated(again,loanText)
  await waitText(payment(old),'3,547.85')
  assert.equal(await amount(old).inputValue(),'80')
  await checkKept(reopened)
  assert.equal(await amount(old).inputValue(),'80','the saved value did not overwrite the original')
  await generated(again,choiceText).waitFor()
  assert.equal(await again.locator('#record section.generatedUi').count(),2)
  assert.equal(model.bodies.length,calls)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})
