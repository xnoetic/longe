// S-1 and S-2. The management branch never asks for a workbench frame or runs app code.
const el = id => document.getElementById(id)
const management = location.pathname === '/apps'
const credential = 'longe:session'
const originalRequest = 'longe:pending'
const actions = {
  bootstrap:'首次安装', upgrade:'升级', disable:'停用', enable:'启用', uninstall:'卸载',
  reinstall:'重新安装', restore:'恢复', damage:'损坏检查',
}
const labels = { active:'已启用', disabled:'已停用', removed:'已卸载', repair:'需修复',
  fresh:'首次安装', diagnostics:'只读' }
const phases = { checking:'正在检查', probing:'正在试启动', draining:'正在停用旧实例',
  reconciling:'待核对', applied:'已生效', failed:'未生效' }
let token, errors = {}, snapshot, busy = false, dirty = false, port, frameGeneration
let queued = null, stateSequence = 0, revoked = false

function message(code) { return errors[code] || '暂时无法确认结果，请检查本机实例。' }
function failure(code) { return Object.assign(new Error(message(code)), { code }) }
function update(node, value) { el(node).textContent = value ?? '—' }
function alertUser(text, warn = true) {
  update('feedback', text)
  el('feedback').hidden = !text
  el('feedback').classList.toggle('warn', warn)
}
function exportText(text) {
  const a = document.createElement('a')
  const uri = URL.createObjectURL(new Blob([text], { type:'text/plain;charset=utf-8' }))
  a.download = 'Longe-草稿.txt'
  a.href = uri
  a.click()
  setTimeout(() => URL.revokeObjectURL(uri), 2000)
}
function stopScreen(error) {
  el('connecting').hidden = false
  el('management').hidden = el('workbench').hidden = true
  const auth = error.code === 'UNAUTHORIZED'
  update('opening', auth ? '请从这台设备重新打开' : '暂时无法打开' + (management ? '应用管理' : '工作台'))
  update('hint', auth ? '在 Longe 目录执行下面的命令，使用一次性链接进入。' : message(error.code))
  update('command', auth ? './lg login --open --write' + (management ? ' --apps' : '') : './lg status')
  el('command').hidden = false
  el('fallback').hidden = auth || management
}

async function api(path, body) {
  const headers = { 'X-Longe-Client':'ui' }
  if (token) headers.Authorization = 'Bearer ' + token
  const opts = { method:body === undefined ? 'GET' : 'POST', credentials:'omit',
    redirect:'error', headers, cache:'no-store', signal:AbortSignal.timeout(15000) }
  if (body !== undefined) {
    headers['Content-Type'] = 'application/json'
    opts.body = JSON.stringify(body)
  }
  let response, value
  try {
    response = await fetch('/api/' + path, opts)
    value = await response.json()
  } catch { throw failure('OFFLINE') }
  if (!response.ok) throw failure(value.code || 'UNAVAILABLE')
  return value
}

function table(id, pairs) {
  const list = document.createDocumentFragment()
  for (const [name,value,mono] of pairs) {
    const key = document.createElement('dt')
    key.textContent = name
    const v = document.createElement('dd')
    v.textContent = value ?? '—'
    if (mono) v.classList.add('mono')
    list.append(key,v)
  }
  el(id).replaceChildren(list)
}
function button(text, cls, click) {
  const b = document.createElement('button')
  b.textContent = text
  b.className = cls
  b.onclick = click
  return b
}
function actionText(a) {
  if (a.action === 'upgrade') return '升级到 ' + a.targetVersion
  if (a.action === 'restore') return '恢复到 ' + a.targetVersion
  if (a.action === 'reinstall') return '重新安装 ' + a.targetVersion
  return actions[a.action]
}

function confirmAction(a, seen) {
  if (busy || queued || seen.pending || !a.allowed) return
  const impact = {
    upgrade:'在草稿副本上试启动。新版本未就绪时保留原版。请先保存其他窗口的修改。',
    restore:'使用已核验的本机副本重新启动。保留已保存的草稿，原有授权不会恢复。',
    disable:'工作台入口会关闭，当前窗口的权限失效。安装包和已保存的草稿会留在本机。',
    enable:'检查这份安装包后重新打开工作台。不会恢复此前的授权。',
    reinstall:'安装同一发布者的工作台。已保存的草稿仍在，之前的授权不会恢复。',
    uninstall:'移除当前应用包和入口，旧窗口及授权失效。已保存的草稿仍可导出，重启不会自动装回。请先保存其他窗口的修改。',
  }
  const dlg = el('confirmation')
  const destructive = a.action === 'uninstall'
  update('question', actions[a.action] + '工作台？')
  update('impact', impact[a.action])
  table('target', [['发布者', seen.publisher], ['版本', a.targetVersion ?? seen.version ?? '尚未安装'],
    ...a.digest ? [['制品摘要', a.digest, true]] : [], ['草稿', '保留在本机']])
  update('confirm', '确认' + actions[a.action])
  el('confirm').classList.toggle('danger',destructive)
  dlg.returnValue = 'cancel'
  dlg.onclose = () => {
    if (dlg.returnValue === 'confirm') submitAction(a, seen)
  }
  dlg.showModal()
}
function showReceipt(r) {
  if (!r) {
    table('receipt', [['回执','尚无操作记录']])
    return
  }
  table('receipt', [['操作',actions[r.action]], ['进度',phases[r.phase]],
    ['请求号',r.requestId,true], ['结果', message(r.code)], ['目标版本',r.targetVersion],
    ['制品摘要',r.digest,true], ['操作后代次',r.generation]])
}
function diagnosis(s) {
  table('facts', [['状态',labels[s.state]], ['工作台版本',s.version], ['安装代次',s.generation],
    ['记录修订',s.revision], ['发布者指纹',s.fingerprint,true], ['在用摘要',s.digest,true],
    ['回执数',s.receiptCount], ['诊断',s.diagnostic ? message(s.diagnostic) : '未发现安装异常']])
  showReceipt(s.pending || s.latest)
  el('queries').replaceChildren()
  const req = queued || s.pending?.requestId || s.latest?.requestId
  if (req) el('queries').append(button('查询原请求','secondary', () => query(req)))
}

function display(s) {
  el('connecting').hidden = el('workbench').hidden = true
  el('management').hidden = false
  const active = s.state === 'active'
  const readOnly = s.state === 'diagnostics'
  const repair = s.state === 'repair'
  const resume = s.actions.find(x => x.action === 'restore' && x.allowed)
  update('eyebrow', readOnly ? '只读诊断' : '本机应用')
  update('heading', ({
    active:'工作台', disabled:'工作台已停用', removed:'工作台已卸载', repair:'工作台无法启动',
    fresh:'正在准备工作台', diagnostics:s.data.readable ? '安装记录暂时无法读取' : '本地草稿暂时无法读取',
  })[s.state])
  const lead = {
    active:'在这里更新或停用工作台。应用管理可在工作台关闭时独立打开。',
    disabled:'安装包还在这台设备上。需要继续时，可以重新启用。',
    removed:'重启不会自动安装。需要时，使用随附的签名包重新安装。',
    repair:resume ? '可以从本机恢复工作台 ' + resume.targetVersion + '。恢复时保留已保存的草稿。'
      : '暂时没有可用的兼容副本。请核对诊断，保留原件。',
    fresh:'首次安装只检查本机随附的签名包。',
    diagnostics:'已停止自动安装和修复。请保留原文件，检查本机存储后重新读取。',
  }
  update('lead', lead[s.state])
  el('scenery').hidden = !repair
  el('back').hidden = !active
  update('appName', '工作台' + (s.version ? ' ' + s.version : ''))
  update('publisher', s.publisher)
  update('status', labels[s.state])
  el('status').className = 'state ' + (active ? '' : repair || readOnly ? 'warn' : 'muted')
  const candidate = s.actions.find(x => x.targetVersion && x.allowed && x.action !== 'enable')
  const rows = [['安装来源','本机随附的开发包']]
  if (readOnly) rows.splice(0,1,['可用操作',s.data.readable ? '查看诊断，导出已保存的草稿' : '查看诊断，检查草稿文件和应用身份'])
  if (candidate) rows.push(['可用版本', candidate.targetVersion + ' · 已核验签名与摘要'])
  if (s.version && s.digest && !repair) rows.push(['当前版本',s.version + ' · 第 ' + s.generation + ' 代'])
  rows.push(['数据影响',readOnly ? '已暂停所有更改，原文件保持不变' : '停用、卸载和恢复都会保留已保存的草稿'])
  table('overview', rows)
  const area = el('actions')
  area.replaceChildren()
  if (s.pending || queued) {
    const id = queued || s.pending.requestId
    area.append(button('查询原请求', 'primary', () => query(id)))
    alertUser('操作结果待核对。请查询原请求，暂时不能发起其他操作。')
  } else {
    if (active) {
      const a = document.createElement('a')
      a.href = '/'
      a.textContent = '打开工作台'
      a.className = 'primary'
      area.append(a)
    }
    for (const item of s.actions.filter(x => x.allowed)) {
      const cls = item.action === 'uninstall' ? 'danger' : area.childElementCount ? 'secondary' : 'primary'
      area.append(button(actionText(item), cls, () => confirmAction(item,s)))
    }
    if (readOnly || (repair && !resume)) area.prepend(button('重新检查','primary', () => refresh(true)))
    if (readOnly) alertUser('')
    else if (repair && s.latest?.action === 'damage') alertUser('原工作台副本未通过启动检查，已停止加载。')
    else if (s.diagnostic) alertUser(message(s.diagnostic))
    else if (s.latest?.phase === 'failed') alertUser(actions[s.latest.action] + '未生效。' + message(s.latest.code))
  }
  const blocked = s.actions.find(x => x.code === 'BAD_PACKAGE')
  el('restricted').hidden = !blocked
  if (blocked) update('restricted', actions[blocked.action] + '不可用。' + message(blocked.code))
  el('export').disabled = !s.data.readable || !s.data.saved
  update('retention', !s.data.readable ? '暂时无法读取，原文件未改动。' :
    s.data.saved ? '已保留一份草稿。可随时将它导出为文本。' : '尚未保存草稿。')
  diagnosis(s)
  route()
}
function route() {
  const diag = location.hash === '#diagnostics'
  for (const [id,on] of [['details',!diag],['diagnostics',diag]]) {
    el(id).hidden = !on
    if (on) el(id + 'Tab').setAttribute('aria-current','page')
    else el(id + 'Tab').removeAttribute('aria-current')
  }
  update('crumb', diag ? '诊断与回执' : '应用管理')
}
async function refresh(clear = false) {
  const seq = ++stateSequence
  if (clear) {
    alertUser('')
    update('queryResult','')
  }
  try {
    const s = await api('state')
    if (seq !== stateSequence) return
    snapshot = s
    display(s)
  } catch (e) {
    if (!snapshot || e.code === 'UNAUTHORIZED') stopScreen(e)
    else {
      alertUser(message(e.code))
      update('queryResult',message(e.code))
      el('actions').replaceChildren(button('重新检查','secondary',() => refresh(true)))
    }
  }
}
function remember(id) {
  queued = id
  if (id) sessionStorage.setItem(originalRequest,id)
  else sessionStorage.removeItem(originalRequest)
}
async function query(id) {
  if (busy) return
  busy = true
  el('queryResult').textContent = '正在查询…'
  try {
    const receipt = await api('receipt/' + id)
    if (receipt.requestId !== id) throw failure('PENDING')
    const final = receipt.phase === 'failed' || receipt.phase === 'applied'
    if (final && queued === id) remember(null)
    await refresh(true)
    showReceipt(receipt)
    const result = actions[receipt.action] + ' · ' + phases[receipt.phase] + '。' + message(receipt.code)
    update('queryResult',result)
    alertUser(result,receipt.phase !== 'applied')
  } catch (e) {
    const msg = message(e.code)
    update('queryResult',msg)
    alertUser(msg)
  } finally { busy = false }
}
async function submitAction(a, s) {
  if (busy || queued) return
  busy = true
  const id = crypto.randomUUID().replaceAll('-','')
  remember(id)
  ++stateSequence
  el('actions').replaceChildren()
  alertUser('正在' + actions[a.action] + '，请稍候…',false)
  let note, warn
  try {
    const r = await api('actions', { requestId:id, action:a.action, revision:s.revision,
      generation:s.generation, digest:a.digest })
    if (r.requestId !== id || !['applied','failed'].includes(r.phase)) throw failure('PENDING')
    remember(null)
    warn = r.phase === 'failed'
    note = actions[a.action] + ' · ' + phases[r.phase] + '。' + (warn ? message(r.code) : '')
  } catch (e) {
    if (!['OFFLINE','PENDING','UNAVAILABLE'].includes(e.code)) remember(null)
    note = message(queued ? 'PENDING' : e.code)
    warn = true
  } finally {
    busy = false
    await refresh(true)
    alertUser(note,warn)
  }
}
el('export').onclick = async () => {
  try { exportText((await api('export')).text) }
  catch (e) { alertUser(message(e.code)) }
}
el('refresh').onclick = el('check').onclick = () => { if (!busy) refresh(true) }
window.addEventListener('hashchange', () => { if (management) route() })

// The editor has a unique opaque origin. Its single message port cannot invoke install or grant APIs.
function invalidate(code = 'STALE') {
  if (revoked) return
  revoked = true
  el('expired').hidden = false
  port?.postMessage({ type:'error', message:message(code) })
}
async function handleEditor(data, payload) {
  if (!data || typeof data !== 'object') return
  if (data.type === 'ready') {
    port.postMessage({ type:'init', draft:payload.draft, version:payload.version })
    return
  }
  if (data.type === 'dirty') dirty = data.value === true
  if (data.type === 'escape') el('panel').close()
  if (data.type === 'export' && typeof data.text === 'string' && data.text.length <= 24000)
    exportText(data.text)
  if (data.type === 'reload') location.reload()
  if (data.type !== 'save' || revoked || !Number.isSafeInteger(data.revision) ||
      typeof data.text !== 'string' || data.text.length > 24000) return
  try {
    const result = await api('draft', { text:data.text, generation:frameGeneration, revision:data.revision })
    if (!revoked) port.postMessage({ type:'saved', seq:data.seq, revision:result.revision })
  } catch (e) {
    if (['NO_APP','STALE','UNAUTHORIZED'].includes(e.code)) invalidate(e.code)
    else port.postMessage({ type:'error', message:message(e.code) })
  }
}
async function startEditor() {
  const s = await api('state')
  if (s.view !== 'workbench') return location.replace('/apps')
  const payload = await api('workbench')
  const frame = el('app')
  frameGeneration = payload.generation
  snapshot = s
  let resolve, reject
  const started = new Promise((ok,no) => { resolve = ok; reject = no })
  const timer = setTimeout(() => reject(failure('NO_APP')),8000)
  const bind = ev => {
    if (port || ev.source !== frame.contentWindow || ev.origin !== 'null' ||
        ev.data?.type !== 'longe:workbench') return
    const channel = new MessageChannel()
    port = channel.port1
    port.onmessage = ({data}) => {
      if (data?.type === 'ready') resolve()
      handleEditor(data,payload)
    }
    frame.contentWindow.postMessage({ type:'bind' }, '*', [channel.port2])
  }
  window.addEventListener('message',bind)
  frame.srcdoc = payload.html
  try { await started }
  finally {
    clearTimeout(timer)
    window.removeEventListener('message',bind)
  }
  el('connecting').hidden = true
  el('workbench').hidden = false
  window.addEventListener('beforeunload',ev => {
    if (dirty) {
      ev.preventDefault()
      ev.returnValue = ''
    }
  })
  window.addEventListener('focus', () => checkFrame())
  window.addEventListener('pageshow', () => checkFrame())
  setInterval(() => {
    if (!document.hidden && !revoked) checkFrame()
  }, 4000)
}
async function checkFrame() {
  try {
    const s = await api('state')
    if (s.generation !== frameGeneration || s.state !== 'active') invalidate()
    const last = s.pending || s.latest
    update('panelState', labels[s.state] + (s.version ? ' · ' + s.version : ''))
    update('panelNotice', last ? actions[last.action] + ' · ' + phases[last.phase] +
      '。可在应用管理中查看回执。' : '可在应用管理中查看详情。')
  } catch (e) {
    update('panelState','暂时无法读取')
    update('panelNotice',message(e.code))
    if (e.code === 'UNAUTHORIZED') invalidate(e.code)
  }
}
el('openPanel').onclick = () => {
  el('panel').showModal()
  checkFrame()
}
el('closePanel').onclick = () => el('panel').close()
el('panel').onclose = () => el('openPanel').focus()
el('panel').onclick = ev => {
  const rect = el('panel').getBoundingClientRect()
  if (ev.target === el('panel') && (ev.clientX < rect.left || ev.clientX > rect.right ||
    ev.clientY < rect.top || ev.clientY > rect.bottom)) el('panel').close()
}
el('newWindow').addEventListener('click', () => el('panel').close())

async function start() {
  const ticket = new URLSearchParams(location.hash.slice(1)).get('ticket')
  if (ticket !== null) history.replaceState(null,'',location.pathname)
  document.title = (management ? '应用管理' : '工作台') + ' · Longe'
  if (management) update('opening','正在打开应用管理…')
  errors = await (await fetch('/errors.json', { cache:'no-store', credentials:'omit' })).json()
  if (ticket) {
    const session = await api('session',{ ticket })
    token = session.session
    sessionStorage.setItem(credential,token)
  } else token = sessionStorage.getItem(credential)
  if (!token) throw failure('UNAUTHORIZED')
  if (management) {
    queued = sessionStorage.getItem(originalRequest)
    window.addEventListener('focus', () => {
      if (!busy && !el('confirmation').open && snapshot) refresh(true)
    })
    await refresh()
    if (queued) await query(queued)
  } else await startEditor()
}
start().catch(stopScreen)
