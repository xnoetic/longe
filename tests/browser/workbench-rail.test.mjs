// Seasons, keyboard rail focus (R-23/D-96), classic rail (D-28) & quota (D-33) (split from workbench.test.mjs for #146).
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { root } from '../../tools/lg/client.mjs'
import { meetingSeed } from '../../tools/lg/meeting.mjs'
import { liupeiAgentSeed, liupeiSeed } from '../../tools/lg/liupei.mjs'
import {
  output, appName, chrome, app, row, dialog, models, access, centre, sheet,
  clickBackdrop, openHostView, pick, choose, button, fullTexts, shot, hash,
  managed, reinstall, openEmbeddedLesson, startPracticeFromSettings, setTheme,
  openRightTab, openApp, practice, loopbackModel, hold, expectSoon, drafted, say,
  management, checkGeometry, select, propose, entry, addFolder
} from './workbench-harness.mjs'
import { solarTerm } from '../../web/season.js'

// D-29, D-146 / S-1. The calendar uses local dates. No network or system clock edits.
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
  // D-146. Between-terms progress, day counts, next term and 72-pentad metadata.
  const startDay=solarTerm(new Date(2026,11,22))
  assert.equal(startDay.offset,0)
  assert.equal(startDay.dayOfTerm,1)
  assert.equal(startDay.daysLeft,14)
  assert.equal(startDay.progress,0)
  assert.equal(startDay.nextName,'小寒')
  assert.equal(startDay.pentadLabel,'初候')
  assert.equal(startDay.pentadName,'蚯蚓结')
  const midTerm=solarTerm(new Date(2027,0,2))
  assert.equal(midTerm.name,'冬至')
  assert.equal(midTerm.nextName,'小寒')
  assert.equal(midTerm.startShort,'12.22')
  assert.equal(midTerm.nextShort,'01.05')
  assert.equal(midTerm.totalDays,14)
  assert.equal(midTerm.offset,11)
  assert.equal(midTerm.dayOfTerm,12)
  assert.equal(midTerm.daysLeft,3)
  assert.ok(Math.abs(midTerm.progress-11/14)<1e-9)
  assert.equal(midTerm.pentadLabel,'三候')
  assert.equal(midTerm.pentadName,'水泉动')
  assert.equal(midTerm.dateShort,'01.02')
  const lastDay=solarTerm(new Date(2027,0,4))
  assert.equal(lastDay.dayOfTerm,14)
  assert.equal(lastDay.daysLeft,1)
  const nextStart=solarTerm(new Date(2027,0,5))
  assert.equal(nextStart.name,'小寒')
  assert.equal(nextStart.offset,0)
  assert.equal(nextStart.progress,0)
  // Invariant across an entire calendar year: valid offsets, complementary counts, bounded progress.
  for (let d=0;d<365;d++) {
    const t=solarTerm(new Date(2027,0,1+d))
    assert.ok(t.totalDays>=14 && t.totalDays<=16)
    assert.ok(t.offset>=0 && t.offset<t.totalDays)
    assert.equal(t.dayOfTerm+t.daysLeft,t.totalDays+1)
    assert.ok(t.progress>=0 && t.progress<1)
  }
})

test('D-29 / the seasons yield to work and navigation keeps the same signed document',
  {timeout:150000},async t=>{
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
  // D-146. The disc glides in from the corner. Its rim is not at its resting place in the first frames.
  await wheel.evaluate(el=>Promise.allSettled(el.getAnimations().map(a=>a.finished)))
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
  // D-146. Mid-term date shows between-terms micro progress on #termTop and curved sundial timeline on the dial.
  assert.equal(await date(2027,1,2),'冬至')
  assert.equal(await trigger.evaluate(el=>el.style.getPropertyValue('--term-progress')),'78.6%')
  assert.match(await trigger.getAttribute('title'),/距小寒 3 天/)
  await trigger.click()
  await page.locator('#layout[data-term="冬至"]').waitFor()
  const midRingAngle=await page.locator('#termRing').evaluate(el=>el.style.transform)
  const angleMatch=/rotate\((-?\d+(?:\.\d+)?)deg\)/.exec(midRingAngle)
  assert.ok(angleMatch && Math.abs(Number(angleMatch[1])-(-(23+11/14)*15))<0.1,midRingAngle)
  assert.equal(await page.locator('#dialArc .arcFill').count(),1)
  assert.equal(await page.locator('#dialArc .arcGnomon').count(),1)
  assert.equal(await page.locator('#dialArc .arcTodayLabel').textContent(),'今 01.02')
  assert.equal(await page.locator('#dialProgress').textContent(),'第 12/14 天 · 距小寒 3 天')
  assert.equal(await page.locator('#dialBackToday').isVisible(),false)
  await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations===1).map(a=>a.finished)))
  await shot(page,'season-today-timeline')
  // The lettering keeps its size while the disc shrinks with the window. No line may cross the arc,
  // on today, while pointing at the day with the longest pentad, or on a preview.
  const crossings=()=>page.evaluate(()=>{
    const dots=[...document.querySelectorAll('#dialArc .arcHit')].map(el=>el.getBoundingClientRect())
      .map(b=>[b.x+b.width/2,b.y+b.height/2])
    return ['#dialDates','#dialProgress','#dialBackToday'].filter(id=>{
      const range=document.createRange()
      range.selectNodeContents(document.querySelector(id))
      const box=range.getBoundingClientRect()
      return box.width && dots.some(([x,y])=>x>box.left-1 && x<box.right+1 && y>box.top && y<box.bottom)
    })
  })
  await page.keyboard.press('Escape')
  await date(2026,11,29)
  for (const [width,height] of [[1536,960],[1536,560],[1536,420],[1536,360]]) {
    await page.setViewportSize({width,height})
    await trigger.click()
    assert.deepEqual(await crossings(),[],'today '+height)
    await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations===1).map(a=>a.finished)))
    await page.locator('#dialArc .arcHit').nth(8).hover()
    assert.equal(await page.locator('#dialDates').textContent(),'11.30 · 二候 天气上升地气下降')
    assert.equal(await page.locator('#dialProgress').textContent(),'第 9/15 天')
    assert.deepEqual(await crossings(),[],'pointing '+height)
    await page.mouse.move(5,height-5)
    assert.equal(await page.locator('#dialDates').textContent(),'2026.11.22 – 12.06')
    await page.keyboard.press('ArrowRight')
    assert.deepEqual(await crossings(),[],'preview '+height)
    await page.keyboard.press('Escape')
    await dial.waitFor({state:'hidden'})
  }
  await page.setViewportSize({width:1536,height:960})
  // Following the system is the one way the theme can change under an open dial.
  await page.locator('#arrange').click()
  await page.locator('#themeSystem').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await date(2027,1,2)
  await trigger.click()
  await page.locator('#layout[data-term="冬至"]').waitFor()
  // Clicking the next-term label on the curved arc advances to 小寒 and reveals the return-to-today chip.
  await page.locator('#dialArc .arcEndLabel.arcInteractive').click()
  await page.locator('#layout[data-term="小寒"]').waitFor()
  assert.equal(await page.locator('#dialName').textContent(),'小寒')
  assert.equal(await page.locator('#dialArc .arcFill').count(),0)
  assert.equal(await page.locator('#dialBackToday').isVisible(),true)
  assert.equal(await page.locator('#dialBackToday').textContent(),'回今日 · 冬至')
  // A previewed term is shown from its first day, so its first pentad carries the first rank.
  assert.equal(await page.locator('#dialPentad').textContent(),'初候雁北乡')
  await page.locator('#dialBackToday').click()
  await page.locator('#layout[data-term="冬至"]').waitFor()
  assert.equal(await page.locator('#dialArc .arcFill').count(),1)
  assert.equal(await page.locator('#dialBackToday').isVisible(),false)
  // The button hides under the focus it held. The dial keeps the keys.
  assert.equal(await wheel.evaluate(el=>el===document.activeElement),true)
  await page.keyboard.press('ArrowRight')
  await page.locator('#layout[data-term="小寒"]').waitFor()
  // A new day or a new theme inside the same term leaves the dial open on the previewed term.
  const view=await picture(horizon)
  assert.equal(await date(2027,1,3),'冬至')
  assert.equal(await dial.evaluate(el=>el.open),true)
  assert.equal(await page.locator('#dialName').textContent(),'小寒')
  await page.emulateMedia({colorScheme:'dark'})
  await page.locator('#layout.dark').waitFor()
  assert.equal(await page.locator('#layout').getAttribute('data-term'),'小寒')
  assert.equal(await page.locator('#dialName').textContent(),'小寒')
  assert.notEqual(await picture(horizon),view)
  await page.emulateMedia({colorScheme:'light'})
  await page.locator('#layout:not(.dark)').waitFor()
  await page.keyboard.press('ArrowLeft')
  await page.locator('#layout[data-term="冬至"]').waitFor()
  assert.equal(await page.locator('#dialProgress').textContent(),'第 13/14 天 · 距小寒 2 天')
  // Resting on today, the needle, the cursor and the spoken value follow midnight.
  const angle=()=>page.locator('#termRing').evaluate(el=>Number(/rotate\((-?[\d.]+)deg\)/.exec(el.style.transform)[1]))
  assert.equal(await date(2027,1,4),'冬至')
  assert.ok(Math.abs(await angle()+(23+13/14)*15)<.1)
  assert.equal(await page.locator('#dialArc .arcTodayLabel').textContent(),'今 01.04')
  assert.match(await wheel.getAttribute('aria-valuetext'),/第 14\/14 天/)
  // Letting go of a drag lands on the term shown during the drag, on both sides of today.
  await date(2027,1,2)
  await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations===1).map(a=>a.finished)))
  for (const [turned,name] of [[1,'冬至'],[4,'小寒'],[-10,'冬至'],[-15,'大雪']]) {
    await page.mouse.move(...spot(90))
    await page.mouse.down()
    await page.mouse.move(...spot(90-turned),{steps:4})
    assert.equal(await page.locator('#dialName').textContent(),name,'during '+turned)
    await page.mouse.up()
    assert.equal(await page.locator('#dialName').textContent(),name,'after '+turned)
    const rest={大雪:22,冬至:23+11/14,小寒:24}[name]
    assert.ok(Math.abs(await angle()+rest*15)<.1,name)
    if (name!=='冬至') await page.locator('#dialBackToday').click()
    await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations===1).map(a=>a.finished)))
  }
  await page.keyboard.press('Escape')
  await dial.waitFor({state:'hidden'})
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
    ...['rail','workbar','barBrand','arrange'].map(id=>document.getElementById(id)),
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
  // D-124. Opening side-by-side from management opens the available app directly (or via menu if >1).
  await page.locator('#toggleSide').click()
  if (await page.locator('.uiMenu:popover-open').isVisible().catch(()=>false)) {
    await page.locator('.uiMenu:popover-open').getByRole('menuitem',{name:'Agent 工作台',exact:true}).click()
  }
  await page.locator('#sideHead').waitFor()
  const sideEdges=async()=>{
    await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect?.getTiming?.().iterations===1).map(a=>a.finished)))
    return page.evaluate(()=>{
      const rect=id=>document.getElementById(id).getBoundingClientRect()
      const pane=document.querySelector('.appPane[data-slot="side"]:not([hidden])').getBoundingClientRect()
      const bar=rect('workbar'),head=rect('sideHead')
      const rail=rect('rail'),grip=rect('navGrip')
      return {aligned:head.left===pane.left && head.width===pane.width,
        right:bar.right-head.right,gap:head.left-rail.right,grip:grip.x+grip.width/2-rail.right}
    })
  }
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
  // D-124. Narrow bar keeps top-left #barBrand reachable with no duplicate #openApps.
  assert.equal(await page.locator('#openApps').count(),0)
  assert.equal(await page.locator('#barBrand').isVisible(),true)
  assert.deepEqual([errors,outside],[[],[]])
})

test('D-124 / resize and switch split panes without covering the composer or losing a page',async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  await page.setViewportSize({width:1440,height:900})
  await desk.locator('#input').fill('保留这一段')
  const split=page.locator('#toggleSide[aria-haspopup=menu]')
  const openSide=async()=>{
    await split.click()
    await page.getByRole('menuitem',{name:'技能',exact:true}).click()
    await page.locator('#sideHead').waitFor()
  }
  // D-124. Let a later choice win even while a document is still opening in the Host.
  const opening = new URL('/api/open/*',page.url()).href
  async function delayOpen(start,chooseInstead) {
    const pending = Promise.withResolvers()
    await page.route(opening,async route=>{
      await pending.promise
      await route.continue()
    },{times:1})
    const requested = page.waitForRequest(opening)
    try {
      await start()
      await requested
      await chooseInstead()
    } finally { pending.resolve() }
    const response = await (await requested).response()
    assert.equal(response.status(),200)
    await response.finished()
    await page.evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r))))
  }
  await delayOpen(async()=>{
    await split.click()
    await page.getByRole('menuitem',{name:'技能',exact:true}).click()
  },()=>page.locator('#openProjectPanel').click())
  assert.ok(await page.locator('#projectPanel').isVisible(),'opening a document late displaced the project panel')
  assert.equal(await page.locator('#sideHead').isVisible(),false)
  await openSide()
  // At 1440px (280 nav + 560 side -> 600 main < 640, preserving D-37 landscape >= 600px), opening side auto-collapses project panel.
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  assert.equal(Number(await page.locator('#sideGrip').getAttribute('aria-valuenow')),560)
  // Re-opening project panel at 1440px auto-exits side-by-side while keeping the side app tab mounted.
  await page.locator('#openProjectPanel').click()
  await page.locator('#projectPanel').waitFor()
  assert.equal(await page.locator('#sideHead').isVisible(),false)
  assert.ok(await page.locator('#opened .place').count()>=2)
  // At 1920px (280 nav + 820 side -> 820 main >= 640), both coexist cleanly with zero overlap.
  await page.setViewportSize({width:1920,height:900})
  await openSide()
  assert.equal(await page.locator('#projectPanel').isVisible(),true)
  assert.equal(await page.locator('#sideHead').isVisible(),true)
  const boxes=await page.evaluate(()=>{
    const r=el=>el.getBoundingClientRect()
    return {
      main:r(document.querySelector('.appPane[data-slot="main"]:not([hidden])')),
      panel:r(document.getElementById('projectPanel')),
      side:r(document.querySelector('.appPane[data-slot="side"]:not([hidden])'))
    }
  })
  assert.ok(boxes.main.width>=320 && boxes.panel.width>=296,JSON.stringify(boxes))
  assert.ok(boxes.main.right<=boxes.panel.left+1 && boxes.panel.right<=boxes.side.left+1,JSON.stringify(boxes))
  // A-35 / D-124. The last pixel that fits keeps both panes. Shrinking must not cover the composer.
  const resize = async width => {
    await page.setViewportSize({width,height:900})
    await page.evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r))))
  }
  const sideWidth = () => page.locator('#sideHead').evaluate(el=>el.offsetWidth)
  const sideFrame = await page.locator('.appPane[data-slot=side] iframe').elementHandle()
  // A late response from 更换 must yield to the user's subsequent tab selection.
  await delayOpen(async()=>{
    await page.locator('#pickSide').click()
    await page.getByRole('menuitem',{name:'笔记',exact:true}).click()
  },()=>page.locator('#opened .inSide .placeName').click())
  await resize(1560)
  assert.ok(await page.locator('#projectPanel').isVisible())
  await resize(1559)
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  assert.ok(await sideFrame.isVisible())
  // A project panel hidden behind management must not reappear over the split on return.
  await page.locator('#openProjectPanel').click()
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
  await openSide()
  await page.locator('#opened .placeName').filter({hasText:appName}).click()
  assert.equal(await desk.locator('#input').inputValue(),'保留这一段')
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  assert.ok(await sideFrame.isVisible())
  await resize(1183)
  const beforeResize = await sideWidth()
  assert.ok(await page.locator('#sideTitle .truncate').evaluate(el=>el.scrollWidth<=el.clientWidth),'short side title clipped')
  await resize(1184)
  assert.ok(Math.abs(await sideWidth()-beforeResize)<=1,'one pixel must not move a whole pane')
  await resize(3840)
  const grip = page.locator('#sideGrip')
  const saveWidth = async (match,act) => {
    const [response] = await Promise.all([
      page.waitForResponse(r=>r.url().endsWith('/api/preferences') && r.request().method()==='POST' && match(r.request().postDataJSON())),
      act()
    ])
    assert.equal(response.status(),200)
  }
  await saveWidth(p=>p.layoutSideWidth!=null,()=>grip.press('End'))
  assert.equal(await sideWidth(),2400)
  await saveWidth(p=>p.clearLayoutSideWidth,()=>grip.dblclick())
  assert.equal(await sideWidth(),1780)
  await resize(390)
  await page.locator('#openProjectPanel').click()
  await page.locator('#projectPanel').waitFor()
  assert.equal(await page.locator('#sideHead').isVisible(),false)
  assert.ok(await sideFrame.evaluate(f=>f.isConnected))
  await page.locator('#collapseProjectPanel').click()
  // An empty notification area must not intercept the Longe button on a narrow bar.
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
  // Layout stress only. Populate the two notices without enabling remote access or adding a reminder.
  for (const width of [320,390,760]) {
    await resize(width)
    const clipped = await page.evaluate(()=>{
      const id = key=>document.getElementById(key)
      id('calendarAlertText').textContent='今日提醒 99 · 待收 99'
      id('calendarAlert').hidden=id('remoteBadge').hidden=false
      return ['barBrand','toggleSide','arrange','calendarAlert','remoteBadge'].filter(key=>{
        const el=id(key),r=el.getBoundingClientRect()
        return r.left<0 || r.right>innerWidth || !el.contains(document.elementFromPoint(r.x+r.width/2,r.y+r.height/2))
      })
    })
    assert.deepEqual(clipped,[],width+'px toolbar')
  }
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
      // Only a stop for a walk that never arrives. The way through 应用管理 grows with every application that comes with Longe.
      for(let i=0;i<100;i++){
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
  await page.locator('#barBrand').click()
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
  await page.locator('#barBrand').click()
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

// D-27, D-33. The rail belongs to the Host and stays clickable while the page is still busy with the last request.
test('D-33 / the rail keeps to the conversation being opened, and a click right after an archive is not lost',
  {timeout:180000},async t=>{
  const {page,desk,rail,target,menu,settled,errors,outside}=await twoConversations(t,'乙要慢慢整理')
  const id=name=>target(name).locator('.session').getAttribute('data-session')
  const [from,to]=[await id('乙要慢慢整理'),await id('甲的交接安排')]
  // 乙 is running, so the page asks for its progress all the time. An answer about 乙 that comes in after 甲 has been
  // read would move the mark back to 乙.
  let asked=false,slow=false,written=false,ask,show,late,again,early,free
  const asking=new Promise(resolve=>{ask=resolve}),reading=new Promise(resolve=>{show=resolve})
  const progress=new Promise(resolve=>{late=resolve}),outdated=new Promise(resolve=>{free=resolve})
  await page.route(url=>url.pathname==='/api/service',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='snapshot'&&input.session===to&&!asked){asked=true;ask();await reading}
    else if(operation==='snapshot'&&input.session===from&&asked)await progress
    if(operation==='list'&&early){
      const read=early
      early=null
      const response=await route.fetch()
      read()
      await outdated
      return route.fulfill({response})
    }
    if(operation==='organize')written=true
    else if(operation==='list'&&written){written=false;again()}
    if(slow&&['list','snapshot'].includes(operation))await new Promise(resolve=>setTimeout(resolve,700))
    await route.fallback()
  })
  await target('甲的交接安排').locator('.session').click()
  await asking
  await page.waitForTimeout(700)
  show()
  const mark=rail.locator('[aria-current=page]')
  await mark.filter({hasText:'甲的交接安排'}).waitFor()
  late()
  await desk.locator('#title').filter({hasText:'甲的交接安排'}).waitFor({state:'attached'})
  assert.match(await mark.innerText(),/甲的交接安排/)
  // Archiving the open conversation moves on to another one. What is clicked meanwhile comes first: after the row has
  // gone, while the page is on its way, and before that, while the list is still being read again.
  const startAnew=async(name,gone)=>{
    slow=true
    const reread=new Promise(resolve=>{again=resolve})
    await target(name).locator('.rowMenu').press('Enter')
    await menu.getByRole('menuitem',{name:'归档',exact:true}).click()
    await reread
    if(gone)await target(name).waitFor({state:'hidden'})
    await page.locator('#newSession').click()
    await rail.locator('.blankSession[aria-current=page]').waitFor()
    await desk.locator('#title').filter({hasText:'新会话'}).waitFor({state:'attached'})
    slow=false
  }
  // The list is read again and again while 乙 runs. One that was read before the archive and comes in after it must not
  // bring 甲 back.
  await new Promise(resolve=>{early=resolve})
  await startAnew('甲的交接安排',true)
  free()
  await page.waitForTimeout(500)
  assert.equal(await target('甲的交接安排').count(),0)
  await say(page,'丙的核对清单')
  // Wait for the turn's boundary to reach the rail before opening the row menu, or the late list update closes it.
  await desk.locator('#stop').waitFor({state:'hidden'})
  await settled()
  await target('丙的核对清单').waitFor()
  await startAnew('丙的核对清单',false)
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
  // The rail is first to know. Until the workbench has turned to the next conversation, the archived one still counts
  // as open there, and a click on it does nothing.
  await desk.locator('#title').filter({hasText:'第二个会话'}).waitFor({state:'attached'})
  await setting('仅显示已归档')
  await target('核对清单').locator('.session').click()
  await desk.locator('#project').filter({hasText:'已归档'}).waitFor({state:'attached'})
  await desk.locator('#input[readonly]').waitFor()
  await manage('核对清单','恢复会话')
  await desk.locator('#input:not([readonly])').waitFor()
  // D-28 / #147: deliver a delayed focus request after the rail regained the keyboard.
  await page.locator('#newSession').focus()
  await input.evaluate(()=>window.dispatchEvent(new CustomEvent('longe:workspace',{
    detail:{selection:{action:'focus'}}
  })))
  assert.equal(await page.evaluate(()=>document.activeElement.id),'newSession')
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
  await drafted(input,'先放在这里的草稿')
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
  await drafted(input,'')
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
