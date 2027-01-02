// Project tools, live permissions, diff view, Otty terminal & grey suggestions (split from workbench.test.mjs for #146).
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

// D-115. Exercise the signed app, owner-only actions and the local command supervisor together.
test('S-9 / timed out command pauses, continues with consent and stops within the turn',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'命令项目'),child=join(folder,'中文 目录')
  mkdirSync(child,{recursive:true})
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await checkGeometry(page,1024,768)
  const model=await loopbackModel(t)
  model.tools.steps=[
    ['run_command',{command:'echo $$ > started; exec sleep 600',timeoutSeconds:1,workdir:'中文 目录'}],
    ['run_command',{command:'echo done'}]
  ]
  await model.connect(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await say(page,'动手检查工作目录',false)
  await desk.locator('#reason').filter({hasText:'started'}).waitFor()
  await desk.locator('#confirm').click()
  await owner.getByText('/bin/bash',{exact:true}).waitFor()
  await owner.getByText('仅项目和系统临时目录',{exact:true}).waitFor()
  assert.match(await owner.innerText(),/中文 目录/)
  assert.equal(existsSync(join(child,'started')),false)
  await shot(page,'command-scope')
  await button(owner,'批准运行').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#reason').filter({hasText:'前台已超时'}).waitFor()
  await desk.locator('#confirm').click()
  await button(owner,'结束命令').waitFor()
  assert.equal(await button(owner,'完全访问并批准').count(),0)
  await shot(page,'command-pause')
  await button(owner,'继续在后台跑').click()
  await desk.locator('#reason').filter({hasText:'echo done'}).waitFor()
  assert.match(readFileSync(join(child,'started'),'utf8'),/^\d+\s*$/)
  await desk.locator('#backgroundJobs').click()
  await button(owner,'停止命令').waitFor()
  assert.match(await owner.innerText(),/sleep 600/)
  await shot(page,'command-background')
  await button(owner,'停止命令').click()
  await button(owner,'停止命令').waitFor({state:'hidden'})
  await owner.getByText('已停止',{exact:true}).waitFor()
  await owner.locator('.ownerClose').click()
  await desk.locator('#confirm').click()
  await button(owner,'拒绝').click()
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  await desk.locator('#backgroundJobs').waitFor({state:'hidden'})
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-115, S-41. Verify the scope change against a real file outside both authorized roots.
// Only the test owns this directory. Never write a marker in an existing user folder.
test('S-41 / command environment and exactly one owner-approved exception', {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const project=join(temp,'命令审批')
  mkdirSync(project)
  const external=mkdtempSync(join(output,'scope-check-'))
  t.after(()=>rmSync(external,{recursive:true,force:true}))
  const marker=join(external,'receipt')
  const command="echo once >> '"+marker.replaceAll("'","'\\''")+"'"
  const escalationReason='向指定的测试目录写入一次回执'
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await checkGeometry(page,1024,768)
  const model=await loopbackModel(t)
  model.tools.steps=[['run_command',{command}],['run_command',{command,escalationReason}],['run_command',{command}]]
  await model.connect(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(project)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await say(page,'动手核对写入范围',false)
  const review=async label=>{
    await desk.locator('#confirm:enabled').click()
    await owner.getByRole('heading',{name:label,exact:true}).waitFor()
    await owner.getByText('/bin/bash',{exact:true}).waitFor()
    assert.equal(await owner.locator('.ownerCmd').innerText(),command)
  }
  await review('核对命令')
  await owner.getByText('仅项目和系统临时目录',{exact:true}).waitFor()
  await button(owner,'批准运行').click()
  await owner.waitFor({state:'hidden'})
  await review('申请放宽写入范围')
  assert.equal(existsSync(marker),false)
  await owner.getByText(escalationReason,{exact:true}).waitFor()
  assert.equal(await button(owner,'完全访问并批准').count(),0)
  await shot(page,'command-once')
  await button(owner,'仅这一次放宽并运行').click()
  await owner.waitFor({state:'hidden'})
  await review('核对命令')
  await owner.getByText('仅项目和系统临时目录',{exact:true}).waitFor()
  assert.equal(await desk.locator('#mode').innerText(),'默认权限')
  await button(owner,'批准运行').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  assert.equal(readFileSync(marker,'utf8'),'once\n')
  await page.locator('#openSettings').click()
  const settings=page.locator('#settingsPage')
  await settings.locator('#settingsTab-about').click()
  await settings.locator('[data-setting-id=command-shell]').getByText('/bin/bash',{exact:true}).waitFor()
  const paths=settings.locator('.spCommandPaths')
  assert.equal(await paths.count(),2)
  assert.equal(await paths.locator('code').filter({hasText:'/opt/homebrew/bin'}).count(),1)
  await paths.nth(1).locator('summary').click()
  await paths.nth(1).locator('summary').evaluate(el=>el.closest('section').scrollIntoView({block:'center'}))
  await paths.nth(1).locator('summary').focus()
  assert.equal(await paths.nth(1).evaluate(el=>el.open),true)
  assert.equal(await paths.evaluateAll(list=>list.every(el=>el.scrollWidth<=el.clientWidth+1)),true)
  await shot(page,'command-environment')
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
  await owner.getByText('仅项目和系统临时目录',{exact:true}).waitFor()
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
  await owner.getByText('仅项目和系统临时目录',{exact:true}).waitFor()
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
  await owner.getByText('仅项目和系统临时目录',{exact:true}).waitFor()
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

// D-33, S-45 to S-49. A real zsh on a real pseudo-terminal, with a configuration made for the test.
function shellHome(t){
  const zsh=['/bin/zsh','/usr/bin/zsh'].find(existsSync)
  assert.ok(zsh,'zsh is required for the terminal checks')
  const folder=mkdtempSync(join(tmpdir(),'longe-shell-'))
  t.after(()=>rmSync(folder,{recursive:true,force:true}))
  // S-45 uses Ctrl+U after Escape. An inherited vi editor would leave zsh in command mode.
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


test('D-124 / S-45 a terminal finishing startup stays parked behind a newer split',async t=>{
  const {launch,errors,outside}=await entry(t,shellHome(t))
  const page=await launch()
  await openApp(page)
  await page.setViewportSize({width:1440,height:900})
  const split=page.locator('#toggleSide[aria-haspopup=menu]')
  await split.waitFor()
  const gate=await hold(page,'terminal/open',()=>true)
  const ack=page.waitForResponse('**/api/terminal/open')
  try {
    await page.locator('#openProjectTerminal').click()
    await gate.held
    await split.click()
    await page.getByRole('menuitem',{name:'技能库',exact:true}).click()
    await page.locator('#sideHead').waitFor()
  } finally { gate.release() }
  assert.equal((await ack).status(),200)
  const tab=termTabs(page)
  await tab.waitFor({state:'attached'})
  const identity=await tab.getAttribute('data-tab-id')
  assert.ok(identity)
  assert.equal(await dock(page).isVisible(),false)
  assert.ok(await page.locator('#sideHead').isVisible())
  await page.locator('#openProjectPanel').click()
  await tab.waitFor()
  assert.equal(await tab.getAttribute('data-tab-id'),identity)
  await sees(page,/^>/)
  await command(page,'echo split-resumed')
  await sees(page,'split-resumed')
  assert.deepEqual([errors,outside],[[],[]])
})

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

// R-2, R-3, T-94 (#276 Step 1 & #277 Tier A).
// Verifies: (1) Chat Completions leaked DSML is never shown in UI and self-corrects via correction prompt;
// (2) normal announced-next-step turns render the Turn Check Card line + lightweight "继续" button above
// the composer, fire ZERO automatic requests, hide on session switch, and submit an ordinary R-2 request on click.
test('R-3 / T-94 / #276 & #277 leaked tool call self-corrects and announced next step offers one-click continue',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'输出守卫项目'),file=join(folder,'notice.md')
  mkdirSync(folder)
  writeFileSync(file,'上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  await addFolder(page,folder)

  // Switch to full access so project tools are offered in turn.Tools.
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'完全访问'}).waitFor()

  // Part 1 (#277 Tier A): Announced next step without tool call -> Turn Check Card + "继续" button, zero auto-continue.
  model.tools.steps=[]
  model.tools.reply=messages=>{
    const lastUser=String(messages.findLast(m=>m.role==='user')?.content||'')
    if(lastUser.includes('请用工具调用接口重发'))return '已改用正常通道完成回复。'
    if(lastUser.includes('测试泄漏'))return '<｜DSML｜ invoke name="read_file"><｜DSML｜ parameter name="path">notice.md</｜DSML｜ parameter></｜DSML｜ invoke>'
    if(lastUser.trimEnd().endsWith('继续'))return '已经核对完毕，没有发现异常。'
    return '好的，我来看一下 notice.md：'
  }
  await say(page,'排查一下 notice.md')
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  assert.match(await card.locator('.turnCheckBar').innerText(),/未调用工具/)
  assert.match(await card.locator('.turnCheckBar').innerText(),/宣告未动手/)
  const cardNotice=card.locator('.tcAnnouncedLine')
  await cardNotice.waitFor()
  assert.equal(await cardNotice.innerText(),'模型说接下来要做「看一下 notice.md」，但这一步没有动手。')

  const continueBar=desk.locator('#announcedContinue')
  await continueBar.waitFor()
  assert.equal(await desk.locator('#announcedContinueText').innerText(),'模型说接下来要做「看一下 notice.md」，但这一步没有动手。')
  const requestsBeforeClick=model.bodies.length
  await page.waitForTimeout(400)
  assert.equal(model.bodies.length,requestsBeforeClick,'#277 Tier A must never auto-continue without user click')

  // Day/night + 1024x768 & 702x587 overflow check for Turn Check Card & continue bar.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    for(const [w,h] of [[1024,768],[702,587]]){
      await checkGeometry(page,w,h)
      const overflow=await desk.locator('#reading').evaluate(el=>el.scrollWidth-el.clientWidth)
      await shot(page,`announced-${w}-${dark?'dark':'light'}`)
      assert.ok(overflow<=2,`#277 overflow ${overflow}px at ${w}x${h} dark=${dark}`)
    }
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)

  // Switching to a fresh session immediately hides the continue bar; switching back restores it.
  await page.locator('#newSession').click()
  await continueBar.waitFor({state:'hidden'})
  await page.locator('#projects .sessionRow').filter({hasText:'排查一下 notice.md'}).locator('button').first().click()
  await continueBar.waitFor()

  // A one-click follow-up must not silently send an attachment from an unfinished draft.
  const chooser=page.waitForEvent('filechooser')
  await desk.locator('#add').click()
  await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
  await (await chooser).setFiles(file)
  const attachment=desk.locator('#fileRail .fileRemove')
  await attachment.waitFor()
  await desk.locator('#continueBtn').click()
  await desk.locator('#message').filter({hasText:'输入框里已有草稿'}).waitFor()
  assert.equal(await desk.locator('#input').inputValue(),'')
  assert.equal(model.bodies.length,requestsBeforeClick)
  await desk.locator('#hideError').click()
  await attachment.click()
  await attachment.waitFor({state:'detached'})

  // Clicking "继续" submits an ordinary R-2 user request and hides the button.
  await desk.locator('#continueBtn').click()
  await continueBar.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=accepted]').filter({hasText:'继续'}).waitFor()
  await desk.locator('#record [data-kind=answer]').filter({hasText:'已经核对完毕，没有发现异常。'}).waitFor()
  assert.equal(model.bodies.length,requestsBeforeClick+1)
  assert.equal(await continueBar.isVisible(),false)

  // Part 2 (#276 Step 1): Leaked DSML in Chat Completions is never displayed in chat and self-corrects.
  const countBeforeLeak=model.bodies.length
  await say(page,'测试泄漏场景')
  await desk.locator('#record [data-kind=answer]').filter({hasText:'已改用正常通道完成回复。'}).waitFor()
  assert.equal(model.bodies.length,countBeforeLeak+2)
  const correctionTurn=model.bodies.at(-1)
  assert.equal(correctionTurn.messages.at(-1).content,'上一步的工具调用以正文形式输出，没有被执行，请用工具调用接口重发')
  const recordText=await desk.locator('#record').innerText()
  assert.doesNotMatch(recordText,/DSML/)
  assert.doesNotMatch(recordText,/invoke name=/)
  assert.deepEqual([errors,outside],[[],[]])
})
