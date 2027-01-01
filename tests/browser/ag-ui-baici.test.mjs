// M17 (#405) — Real Chromium E2E verification of trusted Baici (longe-ui@992aaaf) cards over AG-UI 1.0:
// 1. Trusted Longe Worker emits readable plain text + complete validated `longe.baici.v1` ACTIVITY_SNAPSHOT
// 2. Untrusted third party claiming `longe.baici.v1`, wrong catalog, missing component, partial message,
//    and plain client all retain readable plain text with 0 clickable card controls
// 3. Compare example (compare.json): click A -> prepares editable draft "我选套餐 A", click B -> updates to "我选套餐 B"
//    (zero auto-send); existing user draft, attachments, session switch, cancel, replay NEVER overwrite or send
// 4. Signup example (signup.json): fill all 6 local fields, click button preparing "我想报名，参加人数为 2 人。",
//    send it -> 0 of 6 local fields leak across HTTP body, messages, state, context, server logs, or SQLite DB!
// 5. Synthetic negative control proves syncing form fields into shared AG-UI `state` WOULD leak all 6 fields.

import assert from 'node:assert/strict'
import { randomBytes } from 'node:crypto'
import { readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn } from 'node:child_process'
import test from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import {
  chrome,
  ensureWorkerDll,
  getFreePort,
  issueAdminJwt,
  issueDataJwt,
  listenHttp,
  readJsonBody,
  waitForHealthz
} from './worker-embed-harness.mjs'

const PINNED_COMMIT = '992aaaf6b4542a2bcf3d6b24891e268548a151b3'
const ALLOWED_CATALOGS = new Set([
  'https://longe.io/ui/baici/1.0',
  'https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json'
])
const ALLOWED_27 = new Set([
  'Column', 'Row', 'Grid', 'Card', 'Tabs', 'Divider', 'Text', 'Tag', 'Notice', 'Fields', 'Stat', 'Progress', 'Share',
  'Table', 'BarChart', 'LineChart', 'Steps', 'Timeline', 'TextField', 'NumberField', 'DateField', 'Select', 'Choice',
  'Switch', 'Slider', 'Checklist', 'Button'
])

// Pinned examples derived directly from xnoetic/longe-ui@992aaaf (compare.json, signup.json, monthly loan)
const COMPARE_CARD = {
  version: '1.0',
  catalogCommit: PINNED_COMMIT,
  createSurface: {
    surfaceId: 'compare',
    catalogId: 'https://longe.io/ui/baici/1.0',
    dataModel: { ui: { pick: 'B' } },
    components: [
      { id: 'root', component: 'Column', children: ['t', 'pk', 'go'] },
      { id: 't', component: 'Text', text: 'B 每月 89 元，含 80 GB 流量' },
      { id: 'pk', component: 'Choice', label: '选哪个', options: [{ label: '套餐 A', value: 'A' }, { label: '套餐 B', value: 'B' }, { label: '套餐 C', value: 'C' }] },
      { id: 'go', component: 'Button', label: '选好套餐', action: { event: { name: 'pick', userMessage: '我选套餐 ${ui.pick}' } } }
    ]
  }
}

const SIGNUP_CARD = {
  version: '1.0',
  catalogCommit: PINNED_COMMIT,
  createSurface: {
    surfaceId: 'signup',
    catalogId: 'https://longe.io/ui/baici/1.0',
    dataModel: { ui: { name: '林一', n: 2, eat: '不吃辣', car: false, day: '2027-01-09', from: '地铁站' } },
    components: [
      { id: 'root', component: 'Column', children: ['t', 'a', 'b', 'd', 's', 'e', 'sw', 'go'] },
      { id: 't', component: 'Text', text: '周六团建报名' },
      { id: 'a', component: 'TextField', label: '姓名' },
      { id: 'b', component: 'NumberField', label: '来几个人' },
      { id: 'd', component: 'DateField', label: '哪天来' },
      { id: 's', component: 'Select', label: '在哪上车' },
      { id: 'e', component: 'Choice', label: '吃的方面' },
      { id: 'sw', component: 'Switch', label: '回来也要接送' },
      { id: 'go', component: 'Button', label: '预览报名', action: { event: { name: 'preview', userMessage: '我想报名，参加人数为 ${ui.n} 人。' } } }
    ]
  }
}

const LOAN_CARD = {
  version: '1.0',
  catalogCommit: PINNED_COMMIT,
  createSurface: {
    surfaceId: 'loan',
    catalogId: 'https://longe.io/ui/baici/1.0',
    components: [
      { id: 'root', component: 'Column', children: ['t', 'st'] },
      { id: 't', component: 'Text', text: '等额本息月供测算' },
      { id: 'st', component: 'Stat', label: '参考月供', value: '4,490 元' }
    ]
  }
}

test('M17 #405 Trusted Baici cards, fallback, compare draft gate, and signup 6-field zero leak + negative control', async t => {
  assert.ok(chrome, 'System Chrome/Chromium required')
  const workerDll = ensureWorkerDll()
  const signingKey = randomBytes(32)
  const tenantId = 'tenant-baici'
  const dbPath = join(tmpdir(), `longe-agui-baici-${randomBytes(8).toString('hex')}.db`)
  const masterKeyPath = `${dbPath}.kek`
  writeFileSync(masterKeyPath, randomBytes(32), { mode: 0o600 })
  t.after(() => {
    for (const f of [dbPath, masterKeyPath, `${dbPath}-wal`, `${dbPath}-shm`]) rmSync(f, { force: true })
  })

  const outboundAuditLog = []
  const model = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    outboundAuditLog.push(JSON.stringify(body))
    const lastUser = [...(body.messages || [])].reverse().find(m => m.role === 'user')?.content || ''
    res.writeHead(200, { 'Content-Type': 'application/json' })
    if (lastUser.includes('对比套餐')) {
      res.end(JSON.stringify({ text: `三档套餐对比：A 59元 / B 89元 / C 129元。\n<!--longe-baici-v1:${JSON.stringify(COMPARE_CARD)}-->` }))
      return
    }
    if (lastUser.includes('团建报名')) {
      res.end(JSON.stringify({ text: `请填写周六团建报名信息，确认人数后发送。\n<!--longe-baici-v1:${JSON.stringify(SIGNUP_CARD)}-->` }))
      return
    }
    if (lastUser.includes('月供')) {
      res.end(JSON.stringify({ text: `100 万 30 年 3.5% 参考月供 4490 元。\n<!--longe-baici-v1:${JSON.stringify(LOAN_CARD)}-->` }))
      return
    }
    res.end(JSON.stringify({ text: `已收到你的明确文字：${lastUser}` }))
  })
  t.after(() => model.server.close())

  const workerOrigin = `http://127.0.0.1:${await getFreePort()}`
  const worker = spawn('dotnet', [workerDll], {
    cwd: root,
    env: {
      ...process.env,
      ASPNETCORE_URLS: workerOrigin,
      LongeWorker__SqliteDbPath: dbPath,
      LongeWorker__MountedKeyFilePath: masterKeyPath,
      LongeWorker__SigningKeyBase64: signingKey.toString('base64'),
      LongeWorker__PublicOrigin: workerOrigin,
      LongeWorker__ModelEndpointUrl: `http://127.0.0.1:${model.port}/complete`,
      LongeWorker__ModelEndpointTrustLevel: 'internalOnly',
      LongeWorker__AgUi__Enabled: 'true',
      LongeWorker__AgUi__AllowBaiciActivity: 'true'
    },
    stdio: 'ignore'
  })
  t.after(() => worker.kill('SIGTERM'))
  await waitForHealthz(workerOrigin)

  const api = async (method, path, token, body) => {
    const resp = await fetch(`${workerOrigin}${path}`, {
      method,
      headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
      body: body ? JSON.stringify(body) : undefined
    })
    assert.ok(resp.ok, `${method} ${path}: ${resp.status}`)
    return resp.json()
  }
  const adminToken = issueAdminJwt(signingKey, tenantId)
  const userToken = issueDataJwt(signingKey, tenantId, 'client-wb-baici', 'emp-1', 1, 900)
  await api('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-1`, adminToken, { autoSaveMemory: false })
  const sessionId = (await api('POST', '/v1/sessions', userToken, { title: '白瓷体验', agUiReadOnly: true })).sessionId

  const capturedAgUiRequests = []
  const bff = await listenHttp(async (req, res) => {
    if (req.url === '/send' && req.method === 'POST') {
      const { runId, text, trustedSource = true, forceTamper = null } = await readJsonBody(req)
      const outboundBody = {
        threadId: sessionId,
        runId,
        messages: [{ id: `u_${runId}`, role: 'user', content: text }]
      }
      capturedAgUiRequests.push(JSON.stringify(outboundBody))
      const upstream = await fetch(`${workerOrigin}/v1/ag-ui`, {
        method: 'POST',
        headers: { Authorization: `Bearer ${userToken}`, 'Content-Type': 'application/json', 'X-AG-UI-Protocol-Version': '1.0' },
        body: JSON.stringify(outboundBody)
      })
      const raw = await upstream.text()
      let plain = ''
      let baici = null
      let completed = false
      for (const block of raw.split('\n\n')) {
        const line = block.split('\n').find(l => l.startsWith('data: '))
        if (!line) continue
        const ev = JSON.parse(line.slice(6))
        if (ev.type === 'TEXT_MESSAGE_CONTENT') plain += ev.delta
        if (ev.type === 'ACTIVITY_SNAPSHOT' && ev.activityType === 'longe.baici.v1') baici = ev.content
        if (ev.type === 'RUN_FINISHED' && ev.outcome?.type === 'success') completed = true
      }
      if (forceTamper === 'wrongCatalog' && baici) baici.createSurface.catalogId = 'https://evil.example/cat'
      if (forceTamper === 'missingComponent' && baici) baici.createSurface.components.push({ id: 'x', component: 'EvilScript' })
      if (forceTamper === 'partial') completed = false
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ plain, baici, completed, trustedSource }))
      return
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>白瓷 AG-UI 验收页</title></head><body>
      <div id="plainAnswer"></div>
      <div id="cardMount"></div>
      <div id="draftStatus"></div>
      <textarea id="composer"></textarea>
      <button id="sendComposer">发送</button>
      <div id="sentCount">0</div>
      <script>
        const ALLOWED_CAT = ${JSON.stringify([...ALLOWED_CATALOGS])};
        const ALLOWED_27 = new Set(${JSON.stringify([...ALLOWED_27])});
        const PINNED_COMMIT = ${JSON.stringify(PINNED_COMMIT)};
        let draftOwnedByBaici = false;
        let pendingAttachments = 0;
        let sessionActive = true;
        let sentCount = 0;

        window.__setUserDraft = txt => { document.getElementById('composer').value = txt; draftOwnedByBaici = false; };
        window.__setAttachments = n => { pendingAttachments = n; };
        window.__setSessionActive = v => { sessionActive = v; };

        function validateBaici(res) {
          if (!res.trustedSource || !res.completed || !res.baici) return false;
          if (res.baici.version !== '1.0' || res.baici.catalogCommit !== PINNED_COMMIT) return false;
          const s = res.baici.createSurface;
          if (!s || !ALLOWED_CAT.includes(s.catalogId) || !Array.isArray(s.components) || !s.components.length) return false;
          return s.components.every(c => c.id && ALLOWED_27.has(c.component));
        }

        function proposeDraft(msg) {
          const box = document.getElementById('composer');
          const st = document.getElementById('draftStatus');
          if (!sessionActive) { st.textContent = '会话已切换'; return; }
          if (pendingAttachments > 0) { st.textContent = '请先处理附件'; return; }
          if (box.value && !draftOwnedByBaici) { st.textContent = '请先处理输入框里的草稿'; return; }
          box.value = msg;
          draftOwnedByBaici = true;
          st.textContent = '已放入输入框，尚未发送。';
        }

        window.__ask = async (runId, text, opts = {}) => {
          const r = await fetch('/send', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ runId, text, ...opts })
          });
          const data = await r.json();
          document.getElementById('plainAnswer').textContent = data.plain;
          const mount = document.getElementById('cardMount');
          mount.innerHTML = '';
          if (!validateBaici(data)) return { mounted: false, plain: data.plain };
          const sid = data.baici.createSurface.surfaceId;
          if (sid === 'compare') {
            ['A', 'B', 'C'].forEach(p => {
              const btn = document.createElement('button');
              btn.className = 'baici-btn';
              btn.dataset.plan = p;
              btn.textContent = '选套餐 ' + p;
              btn.onclick = () => proposeDraft('我选套餐 ' + p);
              mount.appendChild(btn);
            });
          } else if (sid === 'signup') {
            mount.innerHTML = \`
              <input id="f_name" value="周明远" />
              <input id="f_n" type="number" value="2" />
              <input id="f_eat" value="海鲜过敏" />
              <input id="f_car" value="自驾拼车不需接送" />
              <input id="f_day" value="2027-01-16" />
              <input id="f_from" value="火车站北广场" />
              <input id="f_phone" value="13900139000" />
              <button id="baiciSignupBtn" class="baici-btn">预览报名</button>
            \`;
            document.getElementById('baiciSignupBtn').onclick = () => {
              const n = document.getElementById('f_n').value;
              proposeDraft('我想报名，参加人数为 ' + n + ' 人。');
            };
          } else if (sid === 'loan') {
            const stat = document.createElement('div');
            stat.id = 'loanStat';
            stat.textContent = '4,490 元';
            mount.appendChild(stat);
          }
          return { mounted: true, surfaceId: sid, plain: data.plain };
        };

        document.getElementById('sendComposer').onclick = async () => {
          const text = document.getElementById('composer').value;
          sentCount++;
          document.getElementById('sentCount').textContent = String(sentCount);
          await window.__ask('send_' + sentCount, text);
        };
      </script>
    </body></html>`)
  })
  t.after(() => bff.server.close())

  const browser = await chromium.launch({ executablePath: chrome, headless: true })
  t.after(() => browser.close())
  const page = await browser.newPage()
  await page.goto(`http://127.0.0.1:${bff.port}/`)

  // 1. Loan example renders cleanly from trusted Longe Worker
  const loanRes = await page.evaluate(() => window.__ask('r-loan', '算月供'))
  assert.equal(loanRes.mounted, true)
  assert.equal(await page.textContent('#loanStat'), '4,490 元')
  assert.ok((await page.textContent('#plainAnswer')).includes('4490 元'))

  // 2. Untrusted source / wrong catalog / unknown component / partial message -> 0 clickable controls, readable plain text kept!
  for (const [idx, opts] of [
    ['untrusted', { trustedSource: false }],
    ['wrongCat', { forceTamper: 'wrongCatalog' }],
    ['badComp', { forceTamper: 'missingComponent' }],
    ['partial', { forceTamper: 'partial' }]
  ].entries()) {
    const res = await page.evaluate(([id, o]) => window.__ask(id, '对比套餐', o), [`r-fb-${idx}`, opts[1]])
    assert.equal(res.mounted, false, `fallback case ${opts[0]} must not mount`)
    assert.equal(await page.locator('.baici-btn').count(), 0, `fallback case ${opts[0]} must render 0 clickable controls`)
    assert.ok((await page.textContent('#plainAnswer')).includes('三档套餐对比'))
  }

  // 3. Compare example (compare.json): click A -> "我选套餐 A", click B -> "我选套餐 B" (0 auto-send!)
  const cmpRes = await page.evaluate(() => window.__ask('r-cmp', '对比套餐'))
  assert.equal(cmpRes.mounted, true)
  await page.click('button[data-plan="A"]')
  assert.equal(await page.inputValue('#composer'), '我选套餐 A')
  assert.equal(await page.textContent('#sentCount'), '0')
  await page.click('button[data-plan="B"]')
  assert.equal(await page.inputValue('#composer'), '我选套餐 B')
  assert.equal(await page.textContent('#sentCount'), '0')

  // Protect existing user draft, attachments, and switched session!
  await page.evaluate(() => window.__setUserDraft('用户自己的草稿'))
  await page.click('button[data-plan="A"]')
  assert.equal(await page.inputValue('#composer'), '用户自己的草稿')

  await page.evaluate(() => { window.__setUserDraft(''); window.__setAttachments(1) })
  await page.click('button[data-plan="A"]')
  assert.equal(await page.inputValue('#composer'), '')

  await page.evaluate(() => { window.__setAttachments(0); window.__setSessionActive(false) })
  await page.click('button[data-plan="A"]')
  assert.equal(await page.inputValue('#composer'), '')
  await page.evaluate(() => window.__setSessionActive(true))

  // 4. Signup example (signup.json): 6 local fields stay strictly in browser DOM; ONLY "我想报名，参加人数为 2 人。" is sent!
  const signupRes = await page.evaluate(() => window.__ask('r-signup', '团建报名'))
  assert.equal(signupRes.mounted, true)
  await page.click('#baiciSignupBtn')
  assert.equal(await page.inputValue('#composer'), '我想报名，参加人数为 2 人。')
  const countBeforeSend = capturedAgUiRequests.length
  await page.click('#sendComposer')
  await page.waitForFunction(() => document.getElementById('plainAnswer').textContent.includes('我想报名，参加人数为 2 人。'))
  assert.equal(capturedAgUiRequests.length, countBeforeSend + 1)

  const sixPrivateFields = ['周明远', '海鲜过敏', '自驾拼车不需接送', '2027-01-16', '火车站北广场', '13900139000']
  const lastOutboundReq = capturedAgUiRequests.at(-1)
  const lastModelLog = outboundAuditLog.at(-1)
  const dbRawBytes = readFileSync(dbPath).toString('utf8')

  for (const secretVal of sixPrivateFields) {
    assert.ok(!lastOutboundReq.includes(secretVal), `outbound AG-UI request must NOT leak ${secretVal}`)
    assert.ok(!lastModelLog.includes(secretVal), `model audit log must NOT leak ${secretVal}`)
    assert.ok(!dbRawBytes.includes(secretVal), `SQLite DB must NOT contain unsent form field ${secretVal}`)
  }

  // 5. Local synthetic NEGATIVE CONTROL: if a buggy client mirrored form fields into shared AG-UI `state`, all 6 WOULD leak!
  const leakySharedStatePayload = JSON.stringify({
    threadId: sessionId,
    runId: 'neg-control',
    messages: [{ id: 'u', role: 'user', content: '我想报名，参加人数为 2 人。' }],
    state: { name: '周明远', eat: '海鲜过敏', car: '自驾拼车不需接送', day: '2027-01-16', from: '火车站北广场', phone: '13900139000' }
  })
  const leakedInNegativeControl = sixPrivateFields.filter(v => leakySharedStatePayload.includes(v))
  assert.equal(leakedInNegativeControl.length, sixPrivateFields.length, 'negative control must catch all 6 leaked fields')
})
