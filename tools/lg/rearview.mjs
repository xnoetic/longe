import { closeSync, constants, existsSync, fstatSync, lstatSync, mkdirSync, openSync, readFileSync, writeFileSync } from 'node:fs'
import { checkHome } from './local.mjs'
import { dirname, join, resolve } from 'node:path'
import { Failure, home } from './client.mjs'

// T-63, R-51 (#225). Closed vocabulary of Rearview waypoints (must match Formal.Rearview & Rearview.cs).
export const WAYPOINTS = new Set([
  'host_boot',
  'app_wire',
  'turn',
  'reference',
  'tool_read',
  'tool_write',
  'provider',
  'local_agent',
  'app',
  'mcp',
  'skill',
  'agent',
])

const MARKS = new Set(['?', '✓', '!'])
const MINUTE_RE = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?Z$/
const TRAIL_ID_RE = /^[a-f0-9]{12,32}$/
const CORR_ID_RE = /^[A-Za-z0-9._:-]{1,64}$/
const FILE_A = 'rearview-a.jsonl'
const FILE_B = 'rearview-b.jsonl'

export function normalizeMinute(raw) {
  if (typeof raw !== 'string' || !MINUTE_RE.test(raw) || raw.startsWith('0000-')) return null
  const ms = Date.parse(raw)
  if (!Number.isFinite(ms)) return null
  const canonical = new Date(ms).toISOString()
  // Date.parse otherwise silently rolls an impossible date into the next month.
  return canonical.slice(0, 16) === raw.slice(0, 16) ? canonical.slice(0, 16) + 'Z' : null
}

function sanitizeCorrelation(raw) {
  return typeof raw === 'string' && CORR_ID_RE.test(raw) ? raw : undefined
}

// R-51, R-52. Strictly fail-closed JSONL line parser: drops invalid waypoints and malformed rows.
export function parseLine(line) {
  if (typeof line !== 'string' || !line.trim() || line.length > 4096) return null
  let obj
  try { obj = JSON.parse(line) } catch { return null }
  if (!obj || typeof obj !== 'object' || Array.isArray(obj)) return null
  const t = normalizeMinute(obj.t)
  const id = typeof obj.id === 'string' && TRAIL_ID_RE.test(obj.id) ? obj.id : null
  const mark = typeof obj.mark === 'string' && MARKS.has(obj.mark) ? obj.mark : null
  if (!t || !id || !mark || !Array.isArray(obj.chain)) return null
  const chain = obj.chain.filter(w => typeof w === 'string' && WAYPOINTS.has(w))
  if (!chain.length) return null
  const row = { t, id, chain, mark }
  const sid = sanitizeCorrelation(obj.sessionId)
  const oid = sanitizeCorrelation(obj.operationId)
  if (sid) row.sessionId = sid
  if (oid) row.operationId = oid
  return row
}

export function readJsonlFiles(paths) {
  const entries = []
  let totalBytes = 0
  for (const p of paths) {
    const original = lstatSync(p)
    if (!original.isFile() || original.isSymbolicLink()) throw new Failure('INVALID_TARGET')
    const fd = openSync(p, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK)
    let content
    try {
      const st = fstatSync(fd)
      if (!st.isFile() || st.dev !== original.dev || st.ino !== original.ino ||
          st.size > 4 * 1024 * 1024) throw new Failure('INVALID_TARGET')
      totalBytes += st.size
      content = readFileSync(fd, 'utf8')
    } finally { closeSync(fd) }
    for (const line of content.split(/\r?\n/)) {
      const entry = parseLine(line)
      if (entry) entries.push(entry)
    }
  }
  return { entries, totalBytes }
}

// R-54. Only development profiles (marker `.longe-dev-v1`) may be read by `./lg rearview` without `--file`.
// Production profiles and Host HTTP endpoints are never touched.
export function resolveSourceFiles(explicitFile) {
  if (explicitFile) {
    const target = resolve(explicitFile)
    if (!existsSync(target)) throw new Failure('UNAVAILABLE', 3, { file: target })
    return [target]
  }
  const marker = join(home, '.longe-dev-v1')
  if (!existsSync(marker)) throw new Failure('NOT_DEVELOPMENT', 1, { reason: 'missing_dev_marker' })
  checkHome()
  const dir = join(home, 'rearview')
  if (!existsSync(dir)) return []
  const folder = lstatSync(dir)
  if (!folder.isDirectory() || folder.isSymbolicLink() ||
      (process.getuid && (folder.uid !== process.getuid() || (folder.mode & 0o077)))) throw new Failure('READ_ONLY')
  const a = join(dir, FILE_A)
  const b = join(dir, FILE_B)
  const existing = [a, b].filter(p => existsSync(p)).map(p => {
    const f = lstatSync(p)
    if (!f.isFile() || f.nlink !== 1 || (process.getuid && (f.uid !== process.getuid() || (f.mode & 0o077)))) {
      throw new Failure('READ_ONLY')
    }
    return { path: p, mtime: f.mtimeMs }
  })
  existing.sort((x, y) => x.mtime - y.mtime)
  return existing.map(x => x.path)
}

// R-54, R-55. Byte-for-byte identical 4-column plain-text freeze format as Longe.Core.RearviewExporter.Freeze.
export function formatFreeze(entries) {
  const lines = []
  for (const e of entries) {
    const t = normalizeMinute(e?.t)
    const id = typeof e?.id === 'string' && TRAIL_ID_RE.test(e.id) ? e.id : null
    const mark = typeof e?.mark === 'string' && MARKS.has(e.mark) ? e.mark : null
    const chain = Array.isArray(e?.chain) ? e.chain.filter(w => typeof w === 'string' && WAYPOINTS.has(w)) : []
    if (!t || !id || !mark || !chain.length) continue
    lines.push(`${t}\t${id}\t${chain.join('->')}\t${mark}`)
  }
  return lines.length ? lines.join('\n') + '\n' : ''
}

export function summarize(entries, totalBytes = 0) {
  const marks = { '✓': 0, '?': 0, '!': 0 }
  const waypoints = {}
  for (const e of entries) {
    marks[e.mark] = (marks[e.mark] || 0) + 1
    for (const w of e.chain) waypoints[w] = (waypoints[w] || 0) + 1
  }
  return { count: entries.length, totalBytes, marks, waypoints }
}

export function diffEntries(left, right) {
  const ls = summarize(left)
  const rs = summarize(right)
  const allWaypoints = [...new Set([...Object.keys(ls.waypoints), ...Object.keys(rs.waypoints)])].sort()
  const waypointDelta = {}
  for (const w of allWaypoints) {
    const delta = (rs.waypoints[w] || 0) - (ls.waypoints[w] || 0)
    if (delta !== 0) waypointDelta[w] = delta
  }
  const markDelta = {}
  for (const m of ['✓', '?', '!']) {
    const delta = (rs.marks[m] || 0) - (ls.marks[m] || 0)
    if (delta !== 0) markDelta[m] = delta
  }
  return {
    leftCount: ls.count,
    rightCount: rs.count,
    countDelta: rs.count - ls.count,
    markDelta,
    waypointDelta,
  }
}

export function filterEntries(entries, { waypoint, mark, since } = {}) {
  if (waypoint !== undefined && !WAYPOINTS.has(waypoint)) throw new Failure('USAGE', 2, { waypoint })
  if (mark !== undefined && !MARKS.has(mark)) throw new Failure('USAGE', 2, { mark })
  let sinceNorm
  if (since !== undefined) {
    sinceNorm = normalizeMinute(since)
    if (!sinceNorm) throw new Failure('USAGE', 2, { since })
  }
  return entries.filter(e =>
    (!waypoint || e.chain.includes(waypoint)) &&
    (!mark || e.mark === mark) &&
    (!sinceNorm || e.t >= sinceNorm))
}

export function runRearview(subcmd, opts, positional, writeFlag) {
  const usage = () => { throw new Failure('USAGE', 2) }
  if (!['show', 'last', 'stats', 'filter', 'diff', 'freeze'].includes(subcmd)) usage()
  const options = { show: ['limit'], last: [], stats: [], filter: ['waypoint', 'mark', 'since'], diff: [], freeze: ['out'] }
  if (Object.keys(opts).some(key => key !== 'file' && !options[subcmd].includes(key))) usage()
  if (writeFlag && (subcmd !== 'freeze' || !opts.out)) usage()
  if (subcmd === 'diff') {
    if (positional.length !== 2 || opts.out || opts.file) usage()
    const left = readJsonlFiles(resolveSourceFiles(positional[0])).entries
    const right = readJsonlFiles(resolveSourceFiles(positional[1])).entries
    return { code: 'OK', result: diffEntries(left, right) }
  }
  if (positional.length !== 0) usage()
  const files = resolveSourceFiles(opts.file)
  const { entries, totalBytes } = readJsonlFiles(files)
  if (subcmd === 'show') {
    let limit = 50
    if (opts.limit !== undefined) {
      if (!/^[1-9]\d{0,3}$/.test(opts.limit)) usage()
      limit = Math.min(500, Number(opts.limit))
    }
    const slice = entries.slice(-limit)
    return { code: 'OK', result: { count: slice.length, total: entries.length, entries: slice } }
  }
  if (subcmd === 'last') {
    return { code: 'OK', result: { entry: entries.at(-1) || null } }
  }
  if (subcmd === 'stats') {
    return { code: 'OK', result: summarize(entries, totalBytes) }
  }
  if (subcmd === 'filter') {
    const matched = filterEntries(entries, { waypoint: opts.waypoint, mark: opts.mark, since: opts.since })
    return { code: 'OK', result: { count: matched.length, entries: matched } }
  }
  // subcmd === 'freeze'
  const text = formatFreeze(entries)
  const lines = text ? text.split('\n').length - 1 : 0
  const bytes = Buffer.byteLength(text, 'utf8')
  if (opts.out) {
    if (!writeFlag) return { code: 'PREVIEW', result: { action: 'rearview freeze', changed: false, lines, bytes } }
    const outPath = resolve(opts.out)
    mkdirSync(dirname(outPath), { recursive: true, mode: 0o700 })
    if (!lstatSync(dirname(outPath)).isDirectory()) throw new Failure('INVALID_TARGET')
    try {
      writeFileSync(outPath, text, { encoding: 'utf8', mode: 0o600, flag: 'wx' })
    } catch (e) {
      if (e.code === 'EEXIST' || e.code === 'ELOOP') throw new Failure('INVALID_TARGET')
      throw e
    }
    return { code: 'OK', result: { written: outPath, lines, bytes, text } }
  }
  return { code: 'OK', result: { text, lines, bytes } }
}
