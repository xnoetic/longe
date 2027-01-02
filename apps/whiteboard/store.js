// 思维白板 · 和后台程序打交道：分段收发、自动保存、换白板

// 一次请求连同中文最多 64 KiB，45,000 字节写成 Base64 是 60,000 个字符。
const PART = 45000
const encoder = new TextEncoder(), decoder = new TextDecoder()

const app = {
  boards: [], deleted: [], prefs: {},
  id: '', name: '', revision: 0, sensitivity: 'public', board: emptyBoard(),
  // 文件里有几项认不出，没有画出来。
  dropped: 0,
  // 读不出来、版本太新或还没打开时是一句话，这时什么也不能改。
  closed: '正在打开…'
}

const REASONS = {
  missing: '这块白板已经不在了。', conflict: '这块白板在别处改过。', unreadable: '这块白板的文件读不出来，可能已经损坏。',
  newer: '这些白板是更新的 Longe 存的。升级 Longe 以后再打开，内容都在。', too_large: '这块白板超过 8 MB 了。把一部分内容挪到另一块白板。',
  too_many: '一块白板最多两千项。把一部分内容挪到另一块白板。', bad_board: '这块白板里有认不出的内容。', bad_name: '名字要有一到六十个字，不能有看不见的字符。',
  full: '已经有一百块白板了。先删掉几块不用的。', bad_asset: '这份文件的类型收不了。', storage: '磁盘上写不进去，可能是空间满了或没有权限。', bad_prefs: '设置没存上。', bad_sensitivity: '仅本机状态没改上。'
}

class Refusal extends Error {
  constructor(code) { super(REASONS[code] || '思维白板的后台程序没有回应。'); this.code = code }
}

// 自己写的报错都是中文；浏览器抛出来的英文不给人看。
const inWords = error => /[\u4e00-\u9fff]/.test(error?.message) ? error.message : '没有做成，再试一次。'

async function ask(operation, input = {}) {
  let answer
  try { answer = await Longe.worker(operation, input) }
  catch { throw new Refusal('silent') }
  if (answer?.refused) throw new Refusal(answer.refused)
  return answer
}

function toBase64(bytes) {
  let text = ''
  for (let at = 0; at < bytes.length; at += 0x8000) text += String.fromCharCode(...bytes.subarray(at, at + 0x8000))
  return btoa(text)
}
const fromBase64 = text => Uint8Array.from(atob(text), letter => letter.charCodeAt(0))

async function send(operation, input, bytes, onProgress) {
  for (let tries = 0; ; tries++) {
    try {
      let upload
      for (let offset = 0; ;) {
        const part = bytes.subarray(offset, offset + PART)
        const answer = await ask(operation, { ...input, ...upload && { upload }, offset, total: bytes.length, chunk: toBase64(part) })
        if (answer.next == null) return answer
        upload = answer.upload
        offset = answer.next
        onProgress?.(offset / bytes.length)
      }
    } catch (error) {
      // 后台程序中途重新启动过，前面几段已经没了，从头再发一次。
      if (error.code !== 'restart' || tries > 1) throw error
    }
  }
}

async function receive(operation, input, follow = () => ({})) {
  for (let tries = 0; ; tries++) {
    try {
      const parts = []
      let answer = await ask(operation, input)
      const first = answer
      parts.push(fromBase64(answer.chunk))
      while (answer.next != null) {
        answer = await ask(operation, { ...input, ...follow(first), offset: answer.next })
        parts.push(fromBase64(answer.chunk))
      }
      const bytes = new Uint8Array(first.total)
      parts.reduce((at, part) => { bytes.set(part, at); return at + part.length }, 0)
      return { first, bytes }
    } catch (error) {
      if (error.code !== 'restart' || tries > 2) throw error
    }
  }
}

async function readBoard(id) {
  const { first, bytes } = await receive('readBoard', { boardId: id }, answer => ({ revision: answer.board.revision }))
  let raw
  try { raw = JSON.parse(decoder.decode(bytes)) } catch { throw new Refusal('unreadable') }
  return { row: first.board, ...cleanBoard(raw) }
}

function takeState(state) {
  app.boards = state.boards
  app.deleted = state.deleted
  if (state.prefs) app.prefs = state.prefs
}
const putRow = row => { app.boards = app.boards.some(one => one.id === row.id) ? app.boards.map(one => one.id === row.id ? row : one) : [...app.boards, row] }

// R-10. Copying the current board or saving a conflicting draft as a new board keeps its lock.
const copySource = () => ({ sourceBoardId: app.id, localOnly: app.sensitivity === 'secret' })
async function createBoard(name, board, source = {}) {
  // R-8. Imported cards can share IDs with the open board but not its measured heights.
  const answer = await send('createBoard', { name, ...source }, encoder.encode(JSON.stringify(board === app.board ? withHeights(board) : board)))
  putRow(answer.board)
  return answer.board
}
// 高度跟着存下来，后台程序才知道一项内容的中心落在哪个分区。
const withHeights = board => ({ ...board, cards: board.cards.map(card => ({ ...card, h: card.kind === 'surface' ? card.h : Math.round(heights.get(card.id) || card.h || 0) })) })

// ---- 自动保存，R-1、R-3 ----

const saver = { dirty: false, running: null, timer: 0, since: 0, retry: 0, problem: null }
// 有几项认不出、已经把原样另留过的：哪一块、哪一版。
const kept = new Set()

function touched() {
  if (app.closed) return
  saver.dirty = true
  saver.since ||= Date.now()
  if (['conflict', 'missing'].includes(saver.problem?.code)) return showSaved()
  clearTimeout(saver.timer)
  saver.timer = setTimeout(save, Math.max(0, Math.min(450, saver.since + 2000 - Date.now())))
  showSaved()
}

// 返回 true 表示屏幕上的都存好了。
function save() {
  clearTimeout(saver.timer)
  if (saver.problem?.code === 'conflict' || (replacing && saver.problem?.code === 'missing')) return Promise.resolve(false)
  // 先记下正在存，再动手：saveAll 一开头就要看它，晚一拍就会在路上写成「已保存」。
  return saver.running ||= Promise.resolve().then(saveAll).finally(() => { saver.running = null; showSaved() })
}

// 屏幕上的都存好了才算数，正在路上的那一次也要等它回来。
async function settled() {
  while (saver.dirty || saver.running) if (app.closed || !await save()) return false
  return true
}

async function saveAll() {
  while (saver.dirty && !app.closed) {
    await surfacesChecked()
    if (!saver.dirty || app.closed) break
    const { id, revision } = app
    saver.dirty = false
    saver.since = 0
    showSaved()
    try {
      // 认不出的不在屏幕上，一存就没有了，所以头一次存之前先把原样另留一份。留不成就不存。
      if (app.dropped && !kept.has(`${id} ${revision}`)) await keepAsItWas()
      const { board } = await send('saveBoard', { boardId: id, base: revision }, encoder.encode(JSON.stringify(withHeights(app.board))))
      putRow(board)
      if (app.id === id) Object.assign(app, { revision: board.revision, dropped: 0 })
      // R-3。另一窗口把白板放回来后，重试成功就不再提供放弃原稿的操作。
      byId('notice').hidden = true
      saver.problem = null
      saver.retry = 0
      if (!saver.dirty) retireDecisions(id)
    } catch (error) {
      saver.dirty = true
      saver.problem = error
      if (error.code === 'conflict' || error.code === 'missing') showConflict(error.code)
      else if (!['too_large', 'too_many', 'bad_board', 'unreadable', 'newer'].includes(error.code)) {
        saver.timer = setTimeout(save, [4, 10, 30][Math.min(saver.retry++, 2)] * 1000)
      }
      return false
    }
  }
  return true
}

let savedTimer = 0
function showSaved() {
  // D-127 / A-190. A pending write can outlast the Host's close timeout.
  Longe.draft?.setDirty?.(!!(saver.dirty || saver.running || (draftEpoch !== savedEpoch && drafts.size)))
  const box = document.getElementById('saved'), { problem } = saver, waiting = !app.closed && !problem && (saver.dirty || saver.running)
  const set = (state, text) => {
    box.dataset.state = state
    if (box.dataset.text === text) return
    box.dataset.text = text
    letGo(box)
    fillWith(box, h('span', null, text), state === 'failed' && problem.code !== 'conflict' && h('button', { type: 'button', class: 'quiet', on: { click: save } }, '再试一次'))
  }
  if (!waiting) savedTimer = clearTimeout(savedTimer)
  if (app.closed) set('none', '')
  else if (problem) set('failed', `没存上：${inWords(problem)}`)
  else if (!waiting) set('saved', '已保存')
  else {
    // 存得很快，慢了才换字，免得闪来闪去。从第一处没存的改动算起，一直打字也不往后推。
    box.dataset.state = 'saving'
    savedTimer ||= setTimeout(() => set('saving', '正在保存…'), 1000)
  }
}

// ---- 打开和切换，R-2 ----

let opening = 0, replacing = ''

// R-1、R-3、R-5。普通切换允许继续写旧板。只有删除和处理冲突会放弃旧稿，
// 从取稿到打开新板独占这一步，失败则原稿解锁，仍由用户决定下一步。
async function replaceCurrent(action, run) {
  if (replacing) return
  ++opening
  cancelOp()
  finishEditing()
  closePop(false)
  replacing = action
  const shell = document.querySelector('.app')
  shell.inert = true
  byId('say').inert = true
  try { await run() } finally {
    replacing = ''
    shell.inert = false
    byId('say').inert = false
    backToStage()
  }
}

async function openBoard(id, { quiet = false } = {}) {
  const turn = ++opening
  let read = null, problem = null
  if (!quiet) { cancelOp(); finishEditing() }
  // 读的这一会儿里又改了，就先存好再读一遍。
  do {
    if (!await settled()) {
      if (!quiet) say('这块白板还没存上，先不换。')
      return false
    }
    try { [read, problem] = [await readBoard(id), null] } catch (error) { problem = error }
    if (turn !== opening) return false
    // 拖动和编辑结束时持有旧板的快照，不能等到换板以后再结束。
    cancelOp()
    finishEditing()
  } while (saver.dirty || saver.running)
  keepView()
  const row = problem ? app.boards.find(one => one.id === id) : read.row
  Object.assign(app, { id, name: row?.name || '', revision: problem ? 0 : row.revision, sensitivity: row?.sensitivity === 'secret' ? 'secret' : 'public', board: problem ? emptyBoard() : read.board, dropped: problem ? 0 : read.dropped, closed: problem ? inWords(problem) : '' })
  Object.assign(saver, { dirty: false, problem: null, retry: 0, since: 0 })
  if (problem) {
    showBoard({})
    showClosed(problem)
    return false
  }
  putRow(row)
  showBoard({ quiet })
  if (read.dropped) say(`有 ${read.dropped} 项认不出，没有显示。接着改的话，会先把原样另留一份。`)
  ask('setActive', { boardId: id }).catch(() => { /* 只影响下次先打开哪一块 */ })
  return true
}

async function keepAsItWas() {
  const { board } = await ask('copyBoard', { boardId: app.id, name: freeName(app.name, '（原样）') })
  putRow(board)
  kept.add(`${app.id} ${app.revision}`)
  say(`原来的样子留在「${board.name}」里。`)
}

async function start() {
  app.closed = '正在打开…'
  showClosed()
  try {
    const state = await ask('state')
    takeState(state)
    let id = state.active
    if (!id) {
      const { board } = await ask('createBoard', { name: '白板 1', onlyIfNone: true })
      putRow(board)
      id = board.id
    }
    await openBoard(id)
    if (state.repaired) say('白板目录坏了，已经按现有的白板重建。删掉过的可能又出现在列表里。')
  } catch (error) {
    app.closed = inWords(error)
    showBoard({})
    showClosed(error)
  }
}

// R-10. 切回窗口、从设置改锁时，哪怕画布有草稿也要刷新锁。未保存的内容保持原样。
let refreshSeq = 0
async function refresh({ locksOnly = false } = {}) {
  if (!app.id || replacing || showing) return
  const turn = opening
  const seq = ++refreshSeq
  let state
  try { state = await ask('state') } catch { return }
  if (seq !== refreshSeq || turn !== opening || replacing || showing) return
  takeState(state)
  const row = app.boards.find(one => one.id === app.id)
  if (row && row.sensitivity !== app.sensitivity) {
    app.sensitivity = row.sensitivity === 'secret' ? 'secret' : 'public'
    showName()
  }
  if (locksOnly || op || saver.dirty || saver.running || editing) return
  if (!row) {
    say(`「${app.name}」在别处删掉了，可以从「最近删除」里放回来。`)
    app.boards.length ? await openBoard(app.boards[0].id) : await start()
  } else if (row.revision !== app.revision || app.closed) await openBoard(app.id, { quiet: true })
  else if (row.name !== app.name) { app.name = row.name; showName() }
}

// ---- 图片和文件 ----

const assetUrls = new Map()
const MIME = { png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', gif: 'image/gif', webp: 'image/webp', avif: 'image/avif', bmp: 'image/bmp', svg: 'image/svg+xml' }
const extensionOf = name => /\.([a-z0-9]{1,8})$/i.exec(name)?.[1].toLowerCase() || ''

// 只留最近用到的，加起来不超过这么多字，免得图片越看越占内存。
const MAX_KEPT = 1.5e8

function assetUrl(asset) {
  const kept = assetUrls.get(asset) || { size: 0, loading: receive('readAsset', { asset }).then(({ bytes }) => {
    const url = `data:${MIME[extensionOf(asset)] || 'application/octet-stream'};base64,${toBase64(bytes)}`
    kept.size = url.length
    let sum = 0
    for (const [key, one] of [...assetUrls].reverse()) if ((sum += one.size) > MAX_KEPT && one !== kept) assetUrls.delete(key)
    return url
  }) }
  if (!assetUrls.has(asset)) kept.loading.catch(() => assetUrls.delete(asset))
  // 重新放一次，就排到最近用到的那头。
  assetUrls.delete(asset)
  assetUrls.set(asset, kept)
  return kept.loading
}
