import { closeSync, constants, existsSync, lstatSync, openSync, readSync } from 'node:fs'
import { join } from 'node:path'
import { connect, Failure, home } from './client.mjs'

export const DEFAULT_LIFECYCLE_LIMIT = 20
export const MAX_LIFECYCLE_LIMIT = 1000
const MAX_READ_BYTES = 2 * 1024 * 1024
const EVENTS = new Set(['launch', 'quit-requested', 'exit', 'previous-exit-missing'])
const VERSION_RE = /^[A-Za-z0-9._+-]{1,32}$/
const quitReasons = ['menu', 'last-window-closed', 'update', 'signal:TERM', 'signal:INT', 'os-shutdown', 'api', 'unknown']
const reasons = {
  launch: new Set(['user-open', 'update-restart', 'crash-restart', 'local-debug', 'unknown']),
  'quit-requested': new Set(quitReasons),
  exit: new Set([...quitReasons, 'normal', 'startup-failed', 'error']),
  'previous-exit-missing': new Set(['missing-exit', 'unknown']),
}
const TASK_ID_RE = /^[A-Za-z0-9:._-]{1,64}$/
const POSITIVE_INT_RE = /^[1-9][0-9]{0,9}$/
const NON_NEG_INT_RE = /^(0|[1-9][0-9]{0,9})$/
const SIGNED_INT_RE = /^-?(0|[1-9][0-9]{0,9})$/

function parseLimitValue(raw) {
  if (typeof raw !== 'string' || !/^[1-9][0-9]{0,3}$/.test(raw)) throw new Failure('USAGE', 2)
  const n = Number(raw)
  if (!Number.isInteger(n) || n < 1 || n > MAX_LIFECYCLE_LIMIT) throw new Failure('USAGE', 2)
  return n
}

export function parseLifecycleArgs(args) {
  let limit = null
  let json = false
  for (let i = 0; i < args.length; i++) {
    const arg = args[i]
    if (arg === '--json') {
      json = true
      continue
    }
    if (arg === '--tail' || arg === '--limit') {
      if (limit !== null || i + 1 >= args.length) throw new Failure('USAGE', 2)
      limit = parseLimitValue(args[++i])
      continue
    }
    if (arg.startsWith('--tail=')) {
      if (limit !== null) throw new Failure('USAGE', 2)
      limit = parseLimitValue(arg.slice('--tail='.length))
      continue
    }
    if (arg.startsWith('--limit=')) {
      if (limit !== null) throw new Failure('USAGE', 2)
      limit = parseLimitValue(arg.slice('--limit='.length))
      continue
    }
    throw new Failure('USAGE', 2)
  }
  return { limit: limit ?? DEFAULT_LIFECYCLE_LIMIT, json }
}

export function parseLifecycleLine(rawLine) {
  if (typeof rawLine !== 'string') return null
  const line = rawLine.endsWith('\r') ? rawLine.slice(0, -1) : rawLine
  if (!line.trim()) return null

  const seen = new Set()
  let timestamp = null
  let pid = null
  let version = null
  let event = null
  let reason = null
  let exitCode = null
  let inFlightCount = null
  let inFlightTasks = null
  let previousPid = null

  for (const token of line.split(' ').filter(Boolean)) {
    const eq = token.indexOf('=')
    if (eq <= 0 || eq === token.length - 1) return null
    const key = token.slice(0, eq)
    const value = token.slice(eq + 1)
    if (seen.has(key)) return null
    seen.add(key)
    switch (key) {
      case 'timestamp':
        if (Number.isNaN(Date.parse(value)) || !value.endsWith('Z')) return null
        timestamp = value
        break
      case 'pid':
        if (!POSITIVE_INT_RE.test(value)) return null
        pid = Number(value)
        break
      case 'version':
        if (!VERSION_RE.test(value)) return null
        version = value
        break
      case 'event':
        if (!EVENTS.has(value)) return null
        event = value
        break
      case 'reason':
        reason = value
        break
      case 'exit_code':
        if (!SIGNED_INT_RE.test(value)) return null
        exitCode = Number(value)
        break
      case 'in_flight_count':
        if (!NON_NEG_INT_RE.test(value)) return null
        inFlightCount = Number(value)
        break
      case 'in_flight_tasks': {
        const parts = value.split(',').filter(Boolean)
        if (!parts.length || parts.some(id => !TASK_ID_RE.test(id))) return null
        inFlightTasks = parts
        break
      }
      case 'previous_pid':
        if (!POSITIVE_INT_RE.test(value)) return null
        previousPid = Number(value)
        break
      default:
        return null
    }
  }

  if (!timestamp || pid === null || !version || !event || !reasons[event].has(reason)) return null
  if (event === 'exit' && (exitCode === null || inFlightCount === null)) return null
  const entry = { timestamp, pid, version, event, reason }
  if (exitCode !== null) entry.exitCode = exitCode
  if (inFlightCount !== null) entry.inFlightCount = inFlightCount
  if (inFlightTasks !== null) entry.inFlightTasks = inFlightTasks
  if (previousPid !== null) entry.previousPid = previousPid
  entry.raw = line
  return entry
}

function readTailUtf8(filePath, size) {
  const toRead = Math.min(size, MAX_READ_BYTES)
  if (toRead <= 0) return ''
  const offset = Math.max(0, size - toRead)
  const openFlags = constants.O_RDONLY | (constants.O_NOFOLLOW || 0)
  const fd = openSync(filePath, openFlags)
  try {
    const buf = Buffer.allocUnsafe(toRead)
    let total = 0
    while (total < toRead) {
      const n = readSync(fd, buf, total, toRead - total, offset + total)
      if (n <= 0) break
      total += n
    }
    return buf.subarray(0, total).toString('utf8')
  } finally {
    closeSync(fd)
  }
}

export function readLifecycleFile(profileHome = home, limit = DEFAULT_LIFECYCLE_LIMIT) {
  const filePath = join(profileHome, 'host.lifecycle')
  if (!existsSync(profileHome) || !existsSync(filePath))
    return { source: 'file', exists: false, limit, total: 0, entries: [] }
  let stat
  try {
    stat = lstatSync(filePath)
  } catch {
    throw new Failure('READ_ONLY')
  }
  if (!stat.isFile() || stat.isSymbolicLink() ||
      (process.getuid && (stat.uid !== process.getuid() || (stat.mode & 0o077) !== 0)))
    throw new Failure('READ_ONLY')
  let text
  try {
    text = readTailUtf8(filePath, stat.size)
  } catch {
    throw new Failure('READ_ONLY')
  }
  const parsed = []
  for (const raw of text.split('\n').slice(0, -1)) {
    const entry = parseLifecycleLine(raw)
    if (entry) parsed.push(entry)
  }
  const entries = parsed.slice(Math.max(0, parsed.length - limit))
  return { source: 'file', exists: true, limit, total: parsed.length, entries }
}

export async function readLifecycle({ limit = DEFAULT_LIFECYCLE_LIMIT, profileHome = home, connectHost = connect } = {}) {
  try {
    const session = await connectHost()
    const payload = await session.api('/api/lifecycle?limit=' + limit)
    return {
      source: 'api',
      exists: Boolean(payload?.exists),
      limit: Number.isInteger(payload?.limit) ? payload.limit : limit,
      total: Number.isInteger(payload?.total) ? payload.total : 0,
      entries: Array.isArray(payload?.entries) ? payload.entries : [],
    }
  } catch (e) {
    if (e instanceof Failure && e.code === 'OFFLINE')
      return readLifecycleFile(profileHome, limit)
    throw e
  }
}
