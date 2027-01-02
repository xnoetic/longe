// R-69 / S-103. Only the external peer is synthetic. The signed workbench, trusted Host
// dialog, authority channel and SSE reader are the same ones used by the desktop app.
import assert from 'node:assert/strict'
import test from 'node:test'
import { entry, openApp, dialog, button, shot } from './workbench-harness.mjs'
import { listenHttp, readJsonBody } from './worker-embed-harness.mjs'

test('M17 #404 工作台逐次交接选中文字，拒绝零外发，断流不误报，慢流可停止', async t => {
  const requests=[]
  const slow=Promise.withResolvers()
  const {server,port}=await listenHttp(async (req,res)=>{
    const body=await readJsonBody(req)
    requests.push(body)
    const {threadId,runId}=body
    res.writeHead(200,{'Content-Type':'text/event-stream'})
    const event=data=>res.write('data: '+JSON.stringify(data)+'\n\n')
    event({type:'RUN_STARTED',threadId,runId})
    if(body.messages[0].content==='等候中的问题'){slow.resolve();return}
    event({type:'STATE_SNAPSHOT',snapshot:{grant:true}})
    event({type:'TOOL_CALL_START',toolCallId:'ignored',toolCallName:'write_file'})
    event({type:'ACTIVITY_SNAPSHOT',messageId:'fake',activityType:'longe.baici.v1',content:{untrusted:true}})
    event({type:'TEXT_MESSAGE_START',messageId:'reply',role:'assistant'})
    event({type:'TEXT_MESSAGE_CONTENT',messageId:'reply',delta:'第二期验收延后十五天。'})
    event({type:'TEXT_MESSAGE_END',messageId:'reply'})
    if(body.messages[0].content!=='中途断流')event({type:'RUN_FINISHED',threadId,runId,outcome:{type:'success'}})
    res.end()
  })
  t.after(()=>{server.closeAllConnections();server.close()})
  const {launch,outside,errors}=await entry(t)
  const page=await launch(), desk=await openApp(page), owner=dialog(page)
  const open=async()=>{
    await desk.locator('#add:enabled').click()
    await desk.getByText('交给外部 Agent…',{exact:true}).click()
    await owner.waitFor()
  }
  const service='本机合同复核'
  const url='http://127.0.0.1:'+port+'/ag-ui'
  const draft='不要交出的本地草稿'
  const selected='仅核对第二期验收。'
  await desk.locator('#input').fill(draft)
  await open()
  await owner.getByLabel('服务名称',{exact:true}).fill(service)
  await owner.getByLabel('服务地址',{exact:true}).fill(url)
  await button(owner,'登记服务').click()
  const review=async text=>{
    await owner.getByLabel('本次交出的文字',{exact:true}).fill(text)
    await button(owner,service).click()
    await owner.getByText(url,{exact:true}).waitFor()
    assert.equal(await owner.locator('pre').textContent(),text)
  }
  await review(selected)
  await shot(page,'external-ag-ui-confirm')
  await button(owner,'返回修改').click()
  await button(owner,'取消').click()
  await owner.waitFor({state:'hidden'})
  assert.equal(requests.length,0)
  await open()
  await review(selected)
  await button(owner,'确认发送').click()
  await owner.getByText('回答已完成',{exact:true}).waitFor()
  await owner.getByText('第二期验收延后十五天。',{exact:true}).waitFor()
  assert.equal(requests.length,1)
  assert.equal(requests[0].protocolVersion,'1.0')
  assert.deepEqual(requests[0].messages.map(({role,content})=>({role,content})),[{role:'user',content:selected}])
  assert.equal(JSON.stringify(requests).includes(draft),false)
  assert.equal(await desk.locator('#input').inputValue(),draft)
  assert.equal(await owner.locator('button[data-confirm]').count(),0)
  await shot(page,'external-ag-ui-result')
  await button(owner,'再问一次').click()
  await review('中途断流')
  await button(owner,'确认发送').click()
  await owner.getByText('未能核实完成结果',{exact:true}).waitFor()
  await button(owner,'再问一次').click()
  await review('等候中的问题')
  await button(owner,'确认发送').click()
  await Promise.race([slow.promise,page.waitForTimeout(5000)])
  assert.equal(requests.length,3)
  await button(owner,'停止接收').click()
  await owner.getByText(/已停止本机接收/).waitFor({timeout:5000})
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await open()
  await button(owner,'撤回登记').click()
  await owner.getByLabel('服务名称',{exact:true}).waitFor()
  assert.equal(requests.length,3)
  assert.equal(await desk.locator('#input').inputValue(),draft)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})
