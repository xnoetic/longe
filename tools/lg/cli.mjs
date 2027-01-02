import { spawnSync } from 'node:child_process'
import { meetingSeed } from './meeting.mjs'
import { m3Ids, m3Seed } from './m3.mjs'
import { liupeiAgentSeed, liupeiSeed } from './liupei.mjs'
import { m4Seed } from './m4.mjs'
import { skillsSeed } from './skills.mjs'
import { whiteboardSeed } from './whiteboard.mjs'
import { m5Seed } from './m5.mjs'

import { deskSeed } from './desk.mjs'
import { uiSeed } from './ui.mjs'
import { shiyeSeed } from './shiye.mjs'
import { explainRequests, networkSeed } from './network.mjs'
import { accountsSeed } from './accounts.mjs'
import { dengxiaSeed, unifiedSeed } from './dengxia.mjs'
import { aguiSeed, explainAgUi } from './agui.mjs'
import { explainRemoteDaemon, inspectRemoteDaemonDoctor, remoteDaemonSeed } from './remote-daemon.mjs'
import { githubSeed } from './github.mjs'
import { explainCalls, explainWorkers } from './wiring.mjs'
import { parseLifecycleArgs, readLifecycle } from './lifecycle.mjs'
import { connect, errors, Failure, root, status } from './client.mjs'
import { checkHome, openApp, pack, reset, revision, seed, start, stop } from './local.mjs'
import { runRearview } from './rearview.mjs'

const [cmd = 'help', ...args] = process.argv.slice(2)
const rawFlags = args.filter(x => x.startsWith('--'))
const flags = new Set(rawFlags)
const values = args.filter(x => !x.startsWith('--'))
const write = flags.has('--write')
const next = { OFFLINE: './lg doctor', INVALID_TARGET: './lg doctor', UNAVAILABLE: './lg doctor',
  UNAUTHORIZED: './lg login --open --write', PENDING: './lg status', STALE: './lg api state' }
const usage = () => { throw new Failure('USAGE', 2) }
const allowed = new Set(['doctor','status','login','whoami','api','lifecycle','code','why','up','down','reset','help','verify','data','pack','worktree','rearview'])

function parseRearviewArgs(raw) {
  const opts = {}
  const positional = []
  let writeFlag = false
  const valueFlags = new Set(['file','limit','waypoint','mark','since','out'])
  for (let i = 0; i < raw.length; i++) {
    const token = raw[i]
    if (token === '--write') { writeFlag = true; continue }
    if (token.startsWith('--')) {
      const eq = token.indexOf('=')
      const key = eq === -1 ? token.slice(2) : token.slice(2, eq)
      if (!valueFlags.has(key) || Object.hasOwn(opts, key)) usage()
      const val = eq === -1 ? raw[++i] : token.slice(eq + 1)
      if (val === undefined || val === '' || (eq === -1 && val.startsWith('--'))) usage()
      opts[key] = val
    } else {
      positional.push(token)
    }
  }
  return { subcmd: positional[0], opts, positional: positional.slice(1), writeFlag }
}

function reply(code, result, exit = 0, suggestion = null) {
  const output = { version: 1, command: allowed.has(cmd) ? cmd : 'unknown', environment: 'local',
    status: exit ? 'error' : code === 'PREVIEW' ? 'preview' : 'ok', code, message: errors[code],
    result, next: suggestion || next[code] || null }
  process.stdout.write(JSON.stringify(output) + '\n')
  process.exitCode = exit
}
function tool(name, args) {
  const p = spawnSync(name, args, { cwd: root, encoding: 'utf8', timeout: 4000 })
  return p.status === 0 ? p.stdout.trim().split('\n').at(-1) : null
}
async function run() {
  if (!allowed.has(cmd)) usage()
  if (cmd === 'lifecycle') {
    const opts = parseLifecycleArgs(args)
    checkHome()
    return reply('OK', await readLifecycle({ limit: opts.limit }))
  }
  if (cmd === 'rearview') {
    const parsed = parseRearviewArgs(args)
    const out = runRearview(parsed.subcmd, parsed.opts, parsed.positional, parsed.writeFlag)
    return reply(out.code, out.result, 0)
  }
  if ([...flags].some(x => !['--write','--open','--apps'].includes(x))) usage()
  if ((flags.has('--open') || flags.has('--apps')) && !['up','login'].includes(cmd)) usage()
  const meeting = cmd === 'data' && values[0] === 'seed' && values[1] === 'meeting'
  if (meeting && (values.length !== 3 || !/^(0|[1-9][0-9]{0,9})$/.test(values[2]) ||
      Number(values[2]) > 0xffffffff)) usage()
  const m3 = cmd === 'data' && values[0] === 'seed' && values[1] === 'm3'
  if (m3 && (values.length !== 3 || !m3Ids().includes(values[2]))) usage()
  const liupei = cmd === 'data' && values[0] === 'seed' && values[1] === 'liupei'
  if (liupei && values.length !== 2) usage()
  const liupeiAgent = cmd === 'data' && values[0] === 'seed' && values[1] === 'liupei-agent'
  if (liupeiAgent && values.length !== 2) usage()
  const m4 = cmd === 'data' && values[0] === 'seed' && values[1] === 'm4'
  if (m4 && values.length !== 2) usage()
  const skills = cmd === 'data' && values[0] === 'seed' && values[1] === 'skills'
  if (skills && values.length !== 2) usage()
  const whiteboard = cmd === 'data' && values[0] === 'seed' && values[1] === 'whiteboard'
  const m5 = cmd === 'data' && values[0] === 'seed' && values[1] === 'm5'
  if (m5 && values.length !== 2) usage()

  const ui = cmd === 'data' && values[0] === 'seed' && values[1] === 'ui'
  const desk = cmd === 'data' && values[0] === 'seed' && values[1] === 'desk'
  const shiye = cmd === 'data' && values[0] === 'seed' && values[1] === 'shiye'
  if (shiye && values.length !== 2) usage()
  const network = cmd === 'data' && values[0] === 'seed' && values[1] === 'network'
  if (network && values.length !== 2) usage()
  const accounts = cmd === 'data' && values[0] === 'seed' && values[1] === 'accounts'
  if (accounts && values.length !== 2) usage()
  const dengxia = cmd === 'data' && values[0] === 'seed' && values[1] === 'dengxia'
  if (dengxia && values.length !== 2) usage()
  const agui = cmd === 'data' && values[0] === 'seed' && values[1] === 'agui'
  if (agui && values.length !== 2) usage()
  const remoteDaemon = cmd === 'data' && values[0] === 'seed' && values[1] === 'remote-daemon'
  if (remoteDaemon && values.length !== 2) usage()
  const github = cmd === 'data' && values[0] === 'seed' && values[1] === 'github'
  if (github && values.length !== 2) usage()
  const worktreePreview = cmd === 'worktree' && values[0] === 'preview'
  if (cmd === 'worktree' && (!worktreePreview || values.length !== 1)) usage()
  const needsArg = ['api','code','why','data'].includes(cmd)
  if (cmd === 'pack' ? values.length !== 2 : cmd === 'why' ? (values[0] === 'request' ? ![1,2,3].includes(values.length) : ![1,2].includes(values.length)) : cmd === 'worktree' ? false : values.length !== (meeting || m3 ? 3 : liupei || liupeiAgent || m4 || m5 || skills || whiteboard || desk || ui || shiye || network || accounts || dengxia || agui || remoteDaemon || github ? 2 : Number(needsArg))) usage()
  const [arg] = values
  if (cmd === 'help') return reply('OK', { read: ['doctor','status','whoami','api state','api views','lifecycle [--tail N|--limit N] [--json]','code NAME','why ACTION','why call','why worker','why request','why agui','why remote-daemon','worktree preview','login','rearview show|last|stats|filter|diff|freeze'],
    change: ['up','login --open [--apps]','down','reset','data seed','data seed meeting SEED','data seed m3 SAMPLE','data seed liupei','data seed liupei-agent','data seed m4','data seed m5','data seed skills','data seed whiteboard','data seed desk','data seed ui','data seed shiye','data seed network','data seed accounts','data seed dengxia','data seed agui','data seed remote-daemon','data seed github','pack DIRECTORY FILE','rearview freeze --out FILE','verify'], flag: '--write' })
  if (cmd === 'code') {
    if (!Object.hasOwn(errors, arg)) usage()
    return reply('OK', { code: arg, description: errors[arg] })
  }
  if (cmd === 'why' && arg === 'agui') return reply('OK', explainAgUi(values[1]))
  if (cmd === 'api' && !['state','views','whoami'].includes(arg)) usage()
  if (cmd === 'data' && arg !== 'seed') usage()
  const mutating = ['up','down','reset','data','pack','verify'].includes(cmd) || flags.has('--open')
  if (mutating && !write) return reply('PREVIEW', { action: cmd, changed: false })
  if (meeting) return reply('OK',meetingSeed(Number(values[2])))
  if (m3) return reply('OK',m3Seed(values[2]))
  if (liupei) return reply('OK',liupeiSeed())
  if (liupeiAgent) return reply('OK',liupeiAgentSeed())
  if (m4) return reply('OK',m4Seed())
  if (skills) return reply('OK',skillsSeed())
  if (whiteboard) return reply('OK',whiteboardSeed())
  if (m5) return reply('OK',m5Seed())

  if (desk) return reply('OK',deskSeed())
  if (ui) return reply('OK',uiSeed())
  if (shiye) return reply('OK',shiyeSeed())
  if (network) return reply('OK',networkSeed())
  if (accounts) return reply('OK',accountsSeed())
  if (dengxia) return reply('OK',dengxiaSeed())
  if (agui) return reply('OK',aguiSeed())
  if (remoteDaemon) return reply('OK',remoteDaemonSeed())
  if (github) return reply('OK',githubSeed())
  if (cmd === 'verify') {
    if (!['linux','darwin'].includes(process.platform)) throw new Failure('UNAVAILABLE', 3, { step: 'platform' })
    const run = spawnSync('bash',['build/verify.sh'],{ cwd: root, stdio: ['ignore', 2, 2] })
    if (run.status !== 0) throw new Failure('UNAVAILABLE', 1, { exit: run.status })
    return reply('OK', { gate: 'verified' })
  }
  checkHome()
  if (cmd === 'doctor') {
    const tools = { node: process.versions.node, dotnet: tool('dotnet',['--version']),
      python: tool('python3',['--version']) }
    let service
    try { service = await status() } catch (e) { service = { code: e.code || 'OFFLINE' } }
    const remoteDaemonDiag = inspectRemoteDaemonDoctor()
    const ready = /^10\./.test(tools.dotnet || '') && Number(tools.node.split('.')[0]) >= 24 &&
      /Python 3\.(1[1-9]|[2-9][0-9])\./.test(tools.python || '')
    return reply(ready ? 'OK' : 'UNAVAILABLE', { tools, ready, service, remoteDaemon: remoteDaemonDiag }, ready ? 0 : 3,
      ready && service.code === 'OFFLINE' ? 'bash build/local.sh up' : null)
  }
  if (cmd === 'status') {
    const service = await status()
    const local = revision()
    return reply('OK', { ...service, local, sameRevision: !local.includes('dirty') &&
      local !== 'unversioned' && service.revision === local })
  }
  if (cmd === 'pack') return reply('OK',pack(...values))
  if (cmd === 'data') return reply('OK',unifiedSeed())
  if (cmd === 'down') return reply('OK', await stop())
  if (cmd === 'reset') return reply('OK', await reset())
  const entry = flags.has('--apps') ? '/apps' : '/apps?home'
  if (cmd === 'up') {
    const result = await start()
    if (flags.has('--open')) await openApp(entry, await connect())
    return reply('OK', result, 0, './lg login --open --write')
  }
  if (cmd === 'why' && arg === 'remote-daemon') {
    let liveStatus = null
    try {
      const liveSession = await connect()
      liveStatus = await liveSession.api('/api/daemon')
    } catch { /* Offline or lg denied on daemon admin: fall back to read-only profile inspection */ }
    const explained = explainRemoteDaemon(liveStatus)
    return reply('OK', explained, 0, explained.next)
  }
  const session = await connect()
  if (cmd === 'login' && flags.has('--open'))
    return reply('OK', await openApp(entry, session))
  // R-6, R-31. The answer a call would get now, read from the same decision.
  if (cmd === 'why' && arg === 'call') return reply('OK',explainCalls(await session.api('/api/wiring'),values[1]))
  // R-55 (#230). Read-only dry-run preview of Longe-managed worktrees and their 5-gate eligibility.
  if (worktreePreview) return reply('OK', await session.api('/api/storage/worktrees/preview'))
  if (cmd === 'why' && arg === 'worker') return reply('OK',explainWorkers(await session.api('/api/state'),values[1]))
  if (cmd === 'why' && arg === 'request') {
    const [diag, state] = await Promise.all([session.api('/api/network/diagnostics'), session.api('/api/state')])
    return reply('OK', explainRequests(diag, state, values[1], values[2]))
  }
  if (cmd === 'why') {
    const state = await session.api('/api/state')
    if (!['install','upgrade','replace','disable','enable','restore','reinstall','uninstall'].includes(arg))
      throw new Failure('INVALID_COMMAND')
    const items = state.applications.filter(app => !values[1] || app.id === values[1])
    if (!items.length) return reply('OK',{ action:arg,allowed:false,
      reason:state.diagnostic ? errors[state.diagnostic] : '尚未找到应用。请先在应用管理选择本机签名包。',
      code:state.diagnostic || 'NO_APP' })
    const choices = items.map(app => {
      const offer = app.installation.actions.find(e => e.action === arg)
      if (!offer || !Object.hasOwn(errors,offer.code)) throw new Failure('INVALID_COMMAND')
      const code = state.view === 'diagnostics' ? 'READ_ONLY' : offer.code
      const reason = code === 'OK' ? '当前允许此操作，仍需在应用管理中确认。' :
        code === 'BAD_PACKAGE' ? '请先选择签名包并核对身份、版本和权限。' : errors[code]
      // R-6, R-18. The same itemized reason as the management page.
      return { app:app.id,action:arg,allowed:code === 'OK',reason,code,...(offer.detail ? { detail:offer.detail } : {}) }
    })
    return reply('OK',choices.length === 1 ? choices[0] : { applications:choices })
  }
  const endpoint = cmd === 'api'
    ? (arg === 'state' ? '/api/state' : arg === 'views' ? '/api/views' : '/api/whoami')
    : '/api/whoami'
  return reply('OK', await session.api(endpoint))
}

try { await run() } catch (e) {
  if (e instanceof Failure) reply(e.code, e.details, e.exit)
  else reply('UNAVAILABLE', { type: e?.name || 'error' }, 3)
}
