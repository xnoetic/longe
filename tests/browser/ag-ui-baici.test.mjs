// M17 #405 / Worker R-18. Use the shipped renderer, browser binding and the real SDK's
// outgoing request body. The only scripted service is the model, using MIT-licensed samples
// from https://github.com/xnoetic/longe-ui/tree/992aaaf6b4542a2bcf3d6b24891e268548a151b3/examples .
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { once } from 'node:events'
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import test from 'node:test'
import { HttpAgent } from '@ag-ui/client'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import {
  chrome, ensureWorkerDll, getFreePort, issueAdminJwt, issueDataJwt, listenHttp, readJsonBody,
  waitForHealthz, withoutSourceSeq
} from './worker-embed-harness.mjs'

const catalogCommit = '992aaaf6b4542a2bcf3d6b24891e268548a151b3'
const clientCapabilities = { baici: catalogCommit }
const example = name => JSON.parse(readFileSync(new URL('./fixtures/baici/' + name + '.json', import.meta.url)))
const loan = example('loan')
const compare = example('compare')
const signup = example('signup')
const answers = new Map([
  ['算月供', { text: '按等额本息试算，未计手续费。', baici: loan }],
  ['对比套餐', { text: '三个套餐每月分别为 59、89 和 129 元。', baici: compare }],
  ['未完成的卡片', { text: '保留说明。' }],
  ['团建报名', { text: '请先核对报名人数。', baici: signup }]
])

// An independent annuity oracle: compute the present value of one yuan paid every month.
function monthlyPayment({ w, r, y }) {
  let presentValue = 0
  for (let month = 1; month <= 12 * y; month++) presentValue += (1 + r / 1200) ** -month
  return (w * 10000 / presentValue).toFixed(2)
}

async function startWorker(t) {
  const workerDll = ensureWorkerDll()
  const modelInputs = []
  const model = await listenHttp(async (request, response) => {
    const body = await readJsonBody(request)
    modelInputs.push(body)
    const user = body.messages.findLast(m => m.role === 'user')
    const prompt = withoutSourceSeq(user?.content || '')
    const reply = answers.get(prompt) ?? { text: '收到。' }
    if (prompt === '算月供' || prompt === '未完成的卡片') {
      // An early activity must never win. Only the final frame can supply a card.
      response.writeHead(200, { 'Content-Type': 'application/x-ndjson' })
      response.write(JSON.stringify({ delta: reply.text.slice(0, 2), baici: compare }) + '\n')
      response.end(JSON.stringify({ delta: reply.text.slice(2), baici: reply.baici }) + '\n')
    } else {
      response.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify(reply))
    }
  })
  const origin = 'http://127.0.0.1:' + await getFreePort()
  const key = randomBytes(32)
  const dir = mkdtempSync(join(tmpdir(), 'longe-baici-'))
  const kek = join(dir, 'worker.kek')
  writeFileSync(kek, randomBytes(32), { mode: 0o600 })
  const worker = spawn('dotnet', [workerDll], {
    cwd: root,
    env: {
      ...process.env,
      ASPNETCORE_URLS: origin,
      LongeWorker__SqliteDbPath: join(dir, 'worker.db'),
      LongeWorker__MountedKeyFilePath: kek,
      LongeWorker__SigningKeyBase64: key.toString('base64'),
      LongeWorker__PublicOrigin: origin,
      LongeWorker__ModelEndpointUrl: 'http://127.0.0.1:' + model.port + '/complete',
      LongeWorker__ModelEndpointTrustLevel: 'internalOnly',
      LongeWorker__AgUi__Enabled: 'true',
      LongeWorker__AgUi__AllowBaiciActivity: 'true'
    }, stdio: 'ignore'
  })
  t.after(async () => {
    if (worker.exitCode === null && worker.signalCode === null) {
      const stopped = once(worker, 'exit')
      worker.kill('SIGTERM')
      await stopped
    }
    model.server.close()
    rmSync(dir, { recursive: true, force: true })
  })
  await waitForHealthz(origin)
  const tenantId = 'tenant-baici'
  const token = issueDataJwt(key, tenantId, 'client-baici', 'emp-1', 1, 900)
  const api = async (method, route, body, auth = token) => {
    const response = await fetch(origin + route, {
      method, headers: { Authorization: 'Bearer ' + auth, 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    })
    assert.ok(response.ok, method + ' ' + route + ' ' + response.status)
    return response.json()
  }
  await api('PUT', '/admin/v1/tenants/' + tenantId + '/accounts/emp-1', { autoSaveMemory: false }, issueAdminJwt(key, tenantId))
  const { sessionId } = await api('POST', '/v1/sessions', { title: '白瓷验收', agUiReadOnly: true })
  const requests = []
  const agent = new HttpAgent({
    url: origin + '/v1/ag-ui', threadId: sessionId,
    headers: { Authorization: 'Bearer ' + token },
    fetch: async (url, init) => {
      const body = JSON.parse(init.body)
      const response = await fetch(url, init)
      requests.push({ body, status: response.status })
      return response
    }
  })
  const ask = async (runId, prompt, capabilities = clientCapabilities) => {
    agent.addMessage({ id: 'u-' + runId, role: 'user', content: prompt })
    const events = []
    await agent.runAgent({ runId, forwardedProps: { longe: { clientCapabilities: capabilities } } }, {
      onEvent: ({ event }) => { events.push(event) }
    })
    assert.equal(events[0].type, 'RUN_STARTED')
    assert.equal(events.at(-1).type, 'RUN_FINISHED')
    assert.equal(events.at(-1).outcome?.type, 'success')
    assert.equal(requests.at(-1).body.protocolVersion, '1.0')
    const cards = events.filter(e => e.type === 'ACTIVITY_SNAPSHOT' && e.activityType === 'longe.baici.v1')
    const text = events.filter(e => e.type === 'TEXT_MESSAGE_CONTENT').map(e => e.delta).join('')
    assert.equal(text, answers.get(prompt)?.text ?? '收到。')
    const expected = answers.get(prompt)?.baici
    if (expected && capabilities.baici === catalogCommit) {
      assert.equal(cards.length, 1)
      assert.equal(cards[0].content.catalogId, expected.createSurface.catalogId)
      assert.equal(cards[0].content.catalogCommit, catalogCommit)
      assert.equal(cards[0].content.fallbackText, text)
      assert.deepEqual(cards[0].content.surface, expected)
    } else {
      assert.equal(cards.length, 0)
    }
    return { text, content: cards[0]?.content }
  }
  return { api, sessionId, modelInputs, requests, agent, ask }
}

// A host supplies only the empty mount point, current session and draft. The product is
// responsible for accepting the surface, drawing every control and guarding each draft edit.
async function makePage(t, sessionId) {
  assert.ok(chrome, 'System Chrome/Chromium required')
  const browser = await chromium.launch({ executablePath: chrome, headless: true })
  t.after(() => browser.close())
  const page = await browser.newPage({ locale: 'zh-CN', reducedMotion: 'reduce' })
  page.setDefaultTimeout(8000)
  const errors = []
  page.on('pageerror', e => errors.push(e.message))
  page.on('request', request => errors.push('unexpected card request: ' + request.method()))
  await page.context().setOffline(true)
  await page.setContent('<main><p id="plain"></p><div id="card"></div><textarea></textarea><button id="send">发送</button></main>')
  for (const name of ['baici.generated.js', 'ag-ui-baici.js']) {
    await page.addScriptTag({ path: join(root, 'runtime/worker/Longe.Worker/wwwroot', name) })
  }
  await page.evaluate(sessionId => {
    const composer = document.querySelector('textarea')
    window.host = { sessionId, current: sessionId, attachments: [], live: true, writes: [] }
    document.querySelector('#send').onclick = () => {
      window.sending = window.sendDraft(composer.value)
    }
  }, sessionId)
  const render = (reply, { trusted = true, completed = true } = {}) => page.evaluate(({ reply, trusted, completed }) => {
    window.handle?.destroy()
    const root = document.createElement('div')
    root.id = 'card'
    document.querySelector('#card').replaceWith(root)
    document.querySelector('#plain').textContent = reply.text
    const composer = document.querySelector('textarea')
    window.handle = window.LongeAgUiBaici.mount(root, reply.content, {
      trusted, completed, sessionId: host.sessionId,
      currentSession: () => host.current,
      getDraft: () => ({ text: composer.value, attachments: host.attachments }),
      setDraft: text => { host.writes.push(text); composer.value = text },
      isLive: () => host.live
    })
    return Boolean(window.handle)
  }, { reply, trusted, completed })
  return { page, render, errors }
}

// S-104: the browser never auto-submits an action. Only a separate click reaches the SDK.
test('M17 #405 real white porcelain cards: local recompute, draft ownership and all six signup fields', async t => {
  const { api, sessionId, modelInputs, requests, agent, ask } = await startWorker(t)
  const { page, render, errors } = await makePage(t, sessionId)
  const draft = page.locator('textarea')
  const part = name => page.locator('#card [data-part="' + name + '"]')
  const submit = part('Button').locator('button')
  const submitted = []
  await page.exposeFunction('sendDraft', async (...args) => {
    submitted.push(args)
    return ask('explicit-send', args[0])
  })
  const controls = page.locator('#card button, #card input')
  const view = await ask('loan', '算月供')
  assert.equal(await render(view), true)
  const start = loan.createSurface.dataModel.ui
  const payment = async () => (await part('Stat').first().locator('.vh').textContent()).replaceAll(',', '').trim()
  assert.equal(await payment(), monthlyPayment(start) + '元')
  const slider = part('Slider').first().locator('input[type=range]')
  const step = loan.createSurface.components.find(c => c.id === 's1').step
  await slider.press('ArrowRight')
  assert.equal(await slider.inputValue(), String(start.w + step))
  assert.equal(await payment(), monthlyPayment({ ...start, w: start.w + step }) + '元')
  assert.equal(requests.length, 1)
  assert.equal(modelInputs.length, 1)

  // A client with no pinned catalogue, or with a different one, receives only readable text.
  await ask('plain', '对比套餐', {})
  await ask('different-catalog', '对比套餐', { baici: 'unregistered' })
  await ask('partial-card', '未完成的卡片')
  const card = await ask('compare', '对比套餐')
  for (const [why, flags, change] of [
    ['untrusted', { trusted: false }],
    ['unfinished', { completed: false }],
    ['wrong pin', {}, content => { content.catalogCommit = 'other' }],
    ['wrong catalog', {}, content => { content.surface.createSurface.catalogId = 'unknown' }],
    ['unknown component', {}, content => { content.surface.createSurface.components[0].component = 'Unknown' }],
    ['missing component', {}, content => { content.surface.createSurface.components.pop() }]
  ]) {
    const copy = structuredClone(card)
    change?.(copy.content)
    assert.equal(await render(copy, flags), false, why)
    assert.equal(await controls.count(), 0, why)
    assert.equal(await page.locator('#plain').textContent(), card.text, why)
  }
  assert.equal(await render(card), true)
  const choose = async plan => {
    await part('Choice').locator('label').filter({ hasText: plan + ' 每月' }).click()
    assert.equal(await part('Button').locator('small').textContent(), '我选套餐 ' + plan)
    await submit.click()
  }
  await choose('A')
  assert.equal(await draft.inputValue(), '我选套餐 A')
  await choose('B')
  assert.equal(await draft.inputValue(), '我选套餐 B')
  await draft.fill('我想再比较一下')
  await choose('C')
  assert.equal(await draft.inputValue(), '我想再比较一下')
  await draft.fill('')
  await page.evaluate(() => { host.attachments = ['attachment'] })
  await choose('A')
  await page.evaluate(() => { host.attachments = []; host.current = 'other-session' })
  await choose('B')
  await page.evaluate(() => { host.current = host.sessionId; host.live = false })
  await choose('C')
  assert.deepEqual(await page.evaluate(() => host.writes), ['我选套餐 A', '我选套餐 B'])
  assert.equal(await draft.inputValue(), '')
  assert.equal(await render(card), false, 'replayed source cannot submit')
  await page.evaluate(() => { host.live = true })
  assert.equal(submitted.length, 0)
  assert.equal(requests.length, 5)

  const registration = await ask('signup', '团建报名')
  assert.equal(await render(registration), true)
  const name = part('TextField').locator('input')
  await name.fill('')
  assert.ok(await submit.isDisabled())
  const typed = { name: '合成样例-' + randomBytes(8).toString('hex'), n: 5, day: '2027-01-16', from: '火车站', eat: ['海鲜过敏'], car: false }
  await name.fill(typed.name)
  await part('NumberField').locator('input').fill(String(typed.n))
  await part('DateField').locator('button.pull').click()
  await part('DateField').locator('button.pull[aria-expanded="true"]').waitFor()
  await part('DateField').locator('button[aria-label="1 月 16 日"]').click()
  // DateField closes and returns focus to its pull button after a 180ms timer; wait for it to
  // settle so its focus change does not collapse the Select drawer opened next.
  await part('DateField').locator('button.pull[aria-expanded="false"]').waitFor()
  await part('Select').locator('button.pull').click()
  await part('Select').locator('button.pull[aria-expanded="true"]').waitFor()
  await part('Select').getByText(typed.from, { exact: true }).click()
  await part('Select').locator('button.pull[aria-expanded="false"]').waitFor()
  for (const label of ['不吃辣', '海鲜过敏']) await part('Choice').locator('label').filter({ hasText: label }).click()
  await part('Switch').locator('input').click()
  const actual = await page.evaluate(() => handle.state.ui)
  assert.deepEqual(actual, typed)
  for (const key of Object.keys(actual)) assert.notDeepEqual(actual[key], signup.createSurface.dataModel.ui[key], key)
  const preview = '我想报名，参加人数为 5 人。'
  assert.equal(await part('Button').locator('small').textContent(), preview)
  await submit.click()
  assert.equal(await draft.inputValue(), preview)
  assert.equal(submitted.length, 0)
  assert.equal(requests.length, 6)
  assert.equal(modelInputs.length, 6)
  const visibleMessages = structuredClone(agent.messages.filter(m => m.role !== 'activity'))
  await page.locator('#send').click()
  await page.evaluate(() => window.sending)
  assert.deepEqual(submitted, [[preview]])
  assert.equal(requests.length, 7)
  assert.equal(modelInputs.length, 7)
  const sent = requests.at(-1).body
  assert.deepEqual(sent.messages.slice(0, -1), visibleMessages)
  assert.deepEqual(sent.messages.at(-1), { role: 'user', id: 'u-explicit-send', content: preview })
  assert.equal(sent.messages.some(message => message.role === 'activity'), false)
  assert.deepEqual(sent.state ?? {}, {})
  assert.deepEqual(sent.tools ?? [], [])
  assert.deepEqual(sent.context ?? [], [])
  assert.deepEqual(sent.resume ?? [], [])
  assert.deepEqual(sent.forwardedProps, { longe: { clientCapabilities } })
  assert.equal(withoutSourceSeq(modelInputs.at(-1).messages.findLast(m => m.role === 'user').content), preview)
  const snapshot = await api('GET', '/v1/sessions/' + sessionId)
  assert.equal(snapshot.entries.filter(e => e.role === 'user').at(-1).content, preview)
  for (const record of [sent, modelInputs.at(-1), snapshot]) {
    assert.ok(!JSON.stringify(record).includes(typed.name))
    assert.ok(!JSON.stringify(record).includes(typed.day))
  }

  // Negative control: deliberately put the *actual edited* state into this local SDK instance.
  // Verify the complete outgoing request the SDK produced, and rejection before the model or ledger.
  agent.setState({ form: actual })
  agent.addMessage({ id: 'control-user', role: 'user', content: preview })
  await assert.rejects(agent.runAgent({ runId: 'state-control' }), e =>
    e.status === 400 && e.payload?.errorCode === 'AGUI_UNTRUSTED_STATE_FORBIDDEN')
  assert.deepEqual(requests.at(-1).body.state.form, typed)
  assert.equal(requests.at(-1).status, 400)
  assert.equal(modelInputs.length, 7)
  assert.deepEqual((await api('GET', '/v1/sessions/' + sessionId)).entries, snapshot.entries)
  assert.deepEqual(errors, [])
})
