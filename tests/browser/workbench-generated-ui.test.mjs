// D-135, R-68. Use the installed workbench and its real tool loop. Only the provider is scripted.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { entry, openApp, loopbackModel, say, shot, setTheme, checkGeometry, dialog } from './workbench-harness.mjs'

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

// One profile lets us verify that only the standalone explanation enters the next model turn.
test('S-100 S-101 S-102 / generated answers, one correction, draft-only buttons and cold replay',
  {timeout:300000},async t=>{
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
    await shot(page,'generated-loan-'+width)
  }
  await checkGeometry(page,1024,768)
  await setTheme(page,false)
  assert.equal(model.bodies.length,beforeEdit,'changing a slider or resizing must not call the model')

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
  await page.locator('#newSession').click()
  await picker.waitFor({state:'detached'})
  await desk.locator('#add:enabled').waitFor()
  await prior.evaluate(el=>el.click())
  await prior.dispose()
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
  await generated(again,choiceText).waitFor()
  assert.equal(await again.locator('#record section.generatedUi').count(),2)
  assert.equal(model.bodies.length,calls)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})
