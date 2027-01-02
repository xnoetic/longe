// Token usage, full-screen settings, storage pause/cleanup, rearview, public trail & worktree recovery (split from workbench.test.mjs for #146).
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
  openRightTab, openApp, practice, loopbackModel, hold, expectSoon, say,
  management, checkGeometry, select, propose, entry, addFolder
} from './workbench-harness.mjs'
import { until } from './apps-harness.mjs'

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
    let tipInfo
    // Laid out anew after the resize, the workbench's frame reports its last pointer once more. When that arrives late
    // it puts the tooltip away, and a pointer that rests does not bring it back. So leave and come again.
    for(let tries=0;!tipInfo?.shown;tries++){
      assert.ok(tries<5,`No tooltip for ${id}`)
      await page.mouse.move(0,0)
      await btn.hover()
      await railTip.waitFor({state:'visible',timeout:2000}).catch(()=>{})
      tipInfo=await page.evaluate(btnId=>{
        const tip=document.getElementById('railTooltip'),b=document.getElementById(btnId)
        const r=tip.getBoundingClientRect()
        return {
          shown:!tip.hidden,
          text:tip.textContent,
          described:b.getAttribute('aria-describedby'),
          inViewport:r.left>=4&&r.right<=window.innerWidth-4&&r.top>=4&&r.bottom<=window.innerHeight-4
        }
      },id)
    }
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

  // D-67, M15 #331, #310, D-130. Check the complete navigation, including Agent access, trusted accounts and web access.
  assert.deepEqual(await sp.locator('.spNavItem[role=tab]').evaluateAll(items => items.map(item => item.dataset.tab)),[
    'general','appearance','providers','web','usage','terminal','shortcuts','agent-access','apps','accounts','help','about'
  ])
  assert.equal(await sp.locator('#settingsTab-agent-access').isVisible(),true)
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
  const workbenchRow = sp.locator('.spAppRow',{hasText:appName})
  await workbenchRow.waitFor()
  assert.equal(await workbenchRow.locator('.glyph.ofApp svg.appMark[data-app="workbench"]').count(),1)
  await shot(page,'settings-apps')
  await workbenchRow.getByRole('button',{name:'管理'+appName}).click()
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
  // Settings draws its parts again when something behind it changes. A trial click scrolls there without pressing, and starts
  // over on the new part; a plain scroll stays tied to the one it found.
  await details.click({trial:true})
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
  // The figures arrive in a request of their own; until then the card says 正在读取….
  await rv.getByText(/4\.2 MB|4 MB/).waitFor()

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
    // The Host reads statx on Linux, which reports major and minor apart. st_dev packs them together.
    const device=process.platform==='linux'
      ?((dev>>8n&0xfffn|dev>>32n&~0xfffn)<<32n)|(dev&0xffn|dev>>12n&0xffffff00n):dev
    const identity=[device,ino].map(n=>n.toString(16).padStart(16,'0')).join(':')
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
  // D-136, S-12. The project still needed recovery. The unchanged model did not.
  assert.equal(await desk.locator('#label').innerText(),'回环模型')
  assert.equal(await desk.locator('#model.again').count(),0)
  assert.equal(model.bodies.length,1)
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=accepted]').filter({hasText:next}).waitFor()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(model.bodies.length,2)
  assert.ok(model.bodies[1].messages.some(m=>m.role==='user' && JSON.stringify(m.content).includes('独立工作树测试')))
  assert.equal(await models(page).isVisible(),false)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-136 / S-12. Do not use say() for the follow-up. It selects a model on behalf of the user.
test('S-12 / restart keeps the same chat model, effort and prior conversation without a second send',
  {timeout:120000},async t=>{
  const {launch,down,errors,outside}=await entry(t)
  const model=await loopbackModel(t)
  const first=await launch(),before=await openApp(first)
  await model.connect(first,[{id:'daily',name:'日常模型',reasoningEfforts:['low','high'],defaultReasoningEffort:'high'}])
  await before.locator('#model:enabled').click()
  await choose(first,'日常模型')
  await models(first).waitFor({state:'hidden'})
  const prompt='记下本周交付日是周三'
  await before.locator('#input').fill(prompt)
  await before.locator('#send:enabled').click()
  await before.locator('#record [data-kind=answer]').waitFor()
  await before.locator('#model:enabled').waitFor()
  const draft='交付日是哪一天？'
  await before.locator('#input').fill(draft)
  await before.getByText('草稿已保存',{exact:true}).waitFor()
  await first.close()
  down()
  const page=await launch(),desk=await openApp(page)
  await page.locator('#projects .session').filter({hasText:prompt}).first().click()
  await desk.locator('#record [data-kind=answer]').waitFor()
  await desk.locator('#model:enabled').waitFor()
  assert.equal(await desk.locator('#label').innerText(),'日常模型')
  assert.equal(await desk.locator('#effort').innerText(),'高')
  assert.equal(await desk.locator('#input').inputValue(),draft)
  assert.equal(model.bodies.length,1)
  await shot(page,'model-resumed')
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(await models(page).isVisible(),false)
  assert.equal(model.bodies.length,2)
  const body=model.bodies[1]
  assert.equal(body.model,'daily')
  assert.equal(body.reasoning_effort,'high')
  // R-9: local time context can precede each real user message in its own user row.
  const conversation=body.messages.filter(m=>m.role!=='system')
  const prior=conversation.findIndex(m=>m.role==='user' && JSON.stringify(m.content).includes(prompt))
  const reply=conversation.findIndex(m=>m.role==='assistant' && JSON.stringify(m.content).includes('已记下。'))
  assert.ok(prior>=0 && reply>prior && reply<conversation.length-1)
  assert.equal(conversation.at(-1).role,'user')
  assert.ok(JSON.stringify(conversation.at(-1).content).includes(draft))
  assert.deepEqual([errors,outside],[[],[]])
})

test('S-37 #282 / save a learned streaming fallback from provider settings',async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page),view=centre(page)
  const model=await loopbackModel(t)
  model.tools.refuseUsage=true
  await model.connect(page)
  await say(page,'记录用量')
  assert.ok(model.bodies[0].stream_options)
  assert.equal(model.bodies[1].stream_options,undefined)
  await desk.locator('#model').click()
  await button(models(page),'管理模型提供方').click()
  const notice=view.locator('.mcFallbackItem')
  assert.match(await notice.innerText(),/stream_options/)
  assert.match(await notice.innerText(),/该来源不提供用量/)
  assert.equal(await notice.locator('.mcFallbackJson').textContent(),
    '{"modelCompat":{"echo":{"supportsUsageInStreaming":false}}}')
  await shot(page,'fallback')
  await page.setViewportSize({width:390,height:844})
  assert.ok(await notice.evaluate(el=>el.scrollWidth<=el.clientWidth))
  await shot(page,'fallback-390')
  await button(notice,'写入 compat 配置').click()
  await notice.waitFor({state:'detached'})
  await button(view,'编辑连接').click()
  await button(sheet(page),'高级设置（JSON）').click()
  const saved=JSON.parse(await sheet(page).getByLabel('高级设置').inputValue())
  assert.equal(saved.modelCompat.echo.supportsUsageInStreaming,false)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('D-108 / Advanced settings guard bounds, keyboard adjustment and reset',
  {skip:!chrome,timeout:60000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  await openApp(page)
  await checkGeometry(page,1280,800)
  await page.locator('#openSettings').click()
  const sp=page.locator('#settingsPage')
  // D-108 (#273, #274). Verify the lower bound, keyboard adjustment and reset
  // through the trusted settings page, including the host-confirmed rerenders.
  await sp.locator('#advancedSettingsFold summary').click()
  const repeated=sp.locator('#guardRepeatedCallInput')
  await repeated.fill('19')
  await repeated.press('Enter')
  await sp.locator('#advancedSettingsNotice[role=alert]').waitFor()
  assert.equal(await repeated.inputValue(),'20')
  const idle=sp.locator('#streamIdleTimeoutInput')
  await idle.press('ArrowUp')
  await idle.press('Enter')
  await sp.locator('#resetAdvancedGuards:enabled').waitFor()
  assert.equal(await idle.inputValue(),'65')
  await sp.locator('#resetAdvancedGuards').click()
  await sp.locator('#resetAdvancedGuards:disabled').waitFor()
  assert.equal(await idle.inputValue(),'60')
  await sp.getByText('已恢复高级设置的默认阈值。').waitFor()
  // D-108. Saving the first number must not commit, reject or reset a half-typed second number.
  let land
  const landed=new Promise(done=>{land=done})
  await page.route('**/api/preferences**',async route=>{await landed;await route.continue()})
  await repeated.fill('25')
  await repeated.press('Tab')
  assert.ok(await sp.locator('#guardReasoningSpanInput').evaluate(el=>el===document.activeElement))
  await idle.fill('3')
  land()
  await sp.getByText('已保存同调用同结果阈值。').waitFor()
  assert.equal(await idle.inputValue(),'3')
  assert.ok(await idle.evaluate(el=>el===document.activeElement))
  assert.equal(await sp.locator('#advancedSettingsNotice[role=alert]').isVisible(),false)
  await idle.press('Enter')
  await sp.locator('#advancedSettingsNotice[role=alert]').filter({hasText:'基础分片静默阈值'}).waitFor()
  await page.unroute('**/api/preferences**')
  assert.equal(await repeated.inputValue(),'25')
  assert.deepEqual(errors,[])
  await shot(page,'settings-advanced-light')
  await page.setViewportSize({width:390,height:844})
  await idle.click({trial:true})
  await shot(page,'settings-advanced-mobile')
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// A running task reports something all the time. That is no reason to draw the tab anew under the owner's hands.
test('D-106 / what is being typed in Settings stays there while a task goes on',{timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  await openApp(page)
  const model=await loopbackModel(t)
  await model.connect(page)
  await say(page,'慢慢整理',false)
  const running=page.locator('#rail').getByText('执行中').first()
  await running.waitFor()
  await page.locator('#openSettings').click()
  const name=page.locator('#newSessionTagInput'),tag=page.locator('.spTagRow').filter({hasText:'实现'})
  await name.fill('实现')
  await until(()=>model.waiting(),'the answer in progress')
  model.release()
  await running.waitFor({state:'detached'})
  assert.equal(await name.inputValue(),'实现')
  await name.press('Enter')
  await tag.waitFor()
  // The card itself still follows what changes the tags.
  assert.match(await tag.innerText(),/尚未贴在会话上/)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})
