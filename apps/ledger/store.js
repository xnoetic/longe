// D-143 / Ledger R-2..R-5 · 账本后台程序通信、分段读写、自动保存与多窗冲突保护
const PART = 45000
const encoder = new TextEncoder()
const decoder = new TextDecoder()

const REASONS = {
  conflict: '账本在另一个窗口被改动过。',
  unreadable: '账本文件读不出来，可能已经损坏。',
  newer: '这份账本由更新版本的 Longe 保存，请升级 Longe 后再打开，原数据完好。',
  too_large: '账本数据超过 8 MiB 上限。',
  too_many: '账户或记账条目数量已达上限。',
  bad_ledger: '账本数据格式不符合要求，未写入磁盘。',
  bad_name: '名称需为 1 至 60 字且不能包含控制字符。',
  missing: '找不到对应的每日副本。',
  storage: '磁盘写入失败，可能是空间已满或权限不足。',
  silent: '账本的后台程序暂时没有回应。',
}

class LedgerRefusal extends Error {
  constructor(code, copies = []) {
    super(REASONS[code] || REASONS.silent)
    this.code = code
    this.copies = Array.isArray(copies) ? copies : []
  }
}

const reasonText = err => /[\u4e00-\u9fff]/.test(err?.message || '') ? err.message : '操作未完成，请稍后重试。'

function toBase64(bytes) {
  let out = ''
  for (let at = 0; at < bytes.length; at += 0x8000) out += String.fromCharCode(...bytes.subarray(at, at + 0x8000))
  return btoa(out)
}
const fromBase64 = text => text ? Uint8Array.from(atob(text), ch => ch.charCodeAt(0)) : new Uint8Array(0)

async function askWorker(operation, input = {}) {
  if (typeof Longe === 'undefined' || typeof Longe.worker !== 'function') throw new LedgerRefusal('silent')
  let answer
  try { answer = await Longe.worker(operation, input) }
  catch { throw new LedgerRefusal('silent') }
  if (answer?.refused) throw new LedgerRefusal(answer.refused, answer.copies)
  return answer
}

async function sendChunked(operation, baseInput, bytes) {
  for (let tries = 0; ; tries++) {
    try {
      let upload
      for (let offset = 0; ;) {
        const slice = bytes.subarray(offset, offset + PART)
        const payload = { ...baseInput, offset, total: bytes.length, chunk: toBase64(slice) }
        if (upload) payload.upload = upload
        const ans = await askWorker(operation, payload)
        if (ans.next == null) return ans
        upload = ans.upload
        offset = ans.next
      }
    } catch (err) {
      if (err.code !== 'restart' || tries > 1) throw err
    }
  }
}

async function readLedgerRemote() {
  for (let tries = 0; ; tries++) {
    try {
      const first = await askWorker('readLedger', { offset: 0 })
      if (!first.hasData) return { revision: 0, updatedAt: '', hasData: false, ledger: LedgerModel.emptyLedger() }
      const parts = [fromBase64(first.chunk)]
      let cur = first
      while (cur.next != null) {
        cur = await askWorker('readLedger', { revision: first.revision, offset: cur.next })
        parts.push(fromBase64(cur.chunk))
      }
      const all = new Uint8Array(first.total)
      parts.reduce((pos, p) => { all.set(p, pos); return pos + p.length }, 0)
      let parsed
      try { parsed = JSON.parse(decoder.decode(all)) }
      catch { throw new LedgerRefusal('unreadable') }
      return { revision: first.revision, updatedAt: first.updatedAt || '', hasData: true, ledger: LedgerModel.normalizeLedger(parsed) }
    } catch (err) {
      if (err.code !== 'restart' || tries > 2) throw err
    }
  }
}

const storeState = {
  revision: 0,
  updatedAt: '',
  hasData: false,
  copies: [],
  closed: null, // null | { code, message }
  dirty: false,
  running: null,
  timer: 0,
  since: 0,
  retry: 0,
  problem: null,
}

function serializeForDisk(ledger) {
  return encoder.encode(JSON.stringify({
    accounts: ledger.accounts.map(a => ({
      id: a.id, glaze: a.glaze, name: a.name, type: a.type,
      balance: a.balance, alertFloor: a.alertFloor,
      inNet: a.inNet, inBudget: a.inBudget, lastReconciled: a.lastReconciled,
    })),
    entries: ledger.entries.map(e => {
      const row = { id: e.id, name: e.name, cat: e.cat, kind: e.kind, amount: e.amount, date: e.date, acct: e.acct }
      if (e.peerAcct) row.peerAcct = e.peerAcct
      if (e.note) row.note = e.note
      return row
    }),
    budgetCap: ledger.budgetCap,
    catBudgets: ledger.catBudgets,
    goal: ledger.goal,
    ...(Array.isArray(ledger.subscriptions) && ledger.subscriptions.length ? {
      subscriptions: ledger.subscriptions.map(s => {
        const row = {
          id: s.id, name: s.name, plan: s.plan || '', currency: s.currency,
          priceCents: s.priceCents, rateBp: s.rateBp || 72500,
          cycle: s.cycle, anchorDate: s.anchorDate, accountId: s.accountId,
          isTrial: !!s.isTrial, syncToCalendar: s.syncToCalendar !== false,
          remindOffsets: Array.isArray(s.remindOffsets) ? s.remindOffsets : [3, 0],
          remindTime: s.remindTime || '09:30', status: s.status || 'active',
        }
        if (s.cancelledAt) row.cancelledAt = s.cancelledAt
        if (s.serviceEndMemo) row.serviceEndMemo = s.serviceEndMemo
        if (s.lastBookedCycle) row.lastBookedCycle = s.lastBookedCycle
        return row
      }),
    } : {}),
  }))
}
