import { errors } from './client.mjs'

// R-6, R-31 to R-36. Why a call between two applications is refused, in the order the Host decides it.
// Read from /api/wiring, which answers with the same decision a call gets.
const sides = { user:'使用方',provider:'提供方' }
const reasons = {
  unconfirmed:() => '用户还没有确认',
  uninstalled:side => side + '卸载过，原来的同意已经作废',
  undeclared:side => side + '的清单里不再写要用它',
  narrowed:side => side + '改成了只接一个提供方',
  withdrawn:side => side + '撤掉过这个接口',
  changed:side => side + '改了接口的结构',
  key:side => side + '换了公钥',
  capabilities:(side,items) => side + '多了能力：' + items.join('、'),
  scope:(side,items) => side + '多用了操作：' + items.join('、'),
  network:(side,items) => side + '扩大了联网范围：' + items.join('、'),
  accounts:(side,items) => side + '扩大了远端账户槽位：' + items.join('、'),
  disabled:side => side + '已停用',
  repair:side => side + '需修复',
  pending:side => side + '有结果待核对的操作',
  closed:side => side + '的页面没有打开',
  held:side => side + '的后台程序起不来',
  generation:side => side + '换了一代',
  revoked:() => '用户撤回了接线',
  reconfirmed:() => '用户重新确认过',
  replaced:() => '换了提供方',
  terminal_locked:() => '终端暂不开放接替（须先修订工作台 R-23，见待裁定 31）'
}

function explain({ side,reason,items }) {
  const label = Object.hasOwn(sides,side) ? sides[side] : side
  const text = Object.hasOwn(reasons,reason) ? reasons[reason](label,items ?? []) : null
  return { side,reason,...(items?.length ? { items } : {}),...(text ? { text } : {}) }
}
const party = p => p && { app:p.packageId,name:p.name,publisher:p.publisher }

export function explainCalls(view, app) {
  if (!view.readable)
    return { action:'call',allowed:false,code:'READ_ONLY',reason:'接线的同意读不出来，现在都不能用。原文件没有改动。' }
  const rows = view.rows.filter(row => !app || row.user.packageId === app)
  if (!rows.length) return { action:'call',allowed:false,code:'INTERFACE_NOT_DECLARED',reason:errors.INTERFACE_NOT_DECLARED }
  const calls = rows.map(row => ({
    action:'call',app:row.user.packageId,interface:row.interface,scope:row.scope,
    provider:party(row.provider),...(row.own ? { own:true } : {}),...(row.default ? { default:true } : {}),
    allowed:row.code === 'OK',code:row.code,
    ...(row.idle ? { idle:party(row.idle) } : {}),
    reason:row.idle ? '接替它的应用停用了或需修复，现在用自己带着的那一块。' :
      row.code === 'OK' ? (row.own ? '用的是自己开放的接口，不用接线。' : '当前可以调用。') :
      row.code === 'NO_APP' ? (row.reasons.some(r => r.side === 'user' && r.reason === 'closed') ? '使用方的页面没有打开。' : errors.NO_APP) : errors[row.code],
    ...(row.reasons.length ? { detail:row.reasons.map(explain) } : {}),
    ...(row.code === 'WIRING_MISSING' && row.candidates.length ? { candidates:row.candidates.map(party) } : {}),
    // The last call that was accepted and then dropped, in this run of the Host.
    ...(row.ended ? { ended:{ code:'WIRING_ENDED',reason:errors.WIRING_ENDED,detail:explain(row.ended) } } : {})
  }))
  return calls.length === 1 ? calls[0] : { calls }
}

// R-6, R-38 to R-40. How an application's background program stands, from the state the management page reads.
// Looking never starts it.
const stands = { idle:'没在运行，用到时自动启动。',running:'正在运行。' }
const problems = {
  exited:'启动后就退出了',
  late:'10 秒内没有准备好',
  program:'程序文件和签名对不上',
  runtime:'没有找到 Longe 的运行时',
  files:'没能准备好它要用的文件'
}
export function explainWorkers(state, app) {
  const found = state.applications.filter(item => item.worker && (!app || item.id === app))
  if (!found.length) return { action:'worker',allowed:false,code:'NO_APP',
    reason:app ? '这款应用没有带后台程序，没有启用，或没有安装。' : '启用中的应用都没有带后台程序。' }
  const workers = found.map(({ id,worker:{ state,problem } }) => ({ action:'worker',app:id,state,
    allowed:state !== 'held',code:state === 'held' ? 'PROVIDER_STOPPED' : 'OK',
    reason:stands[state] ?? '起不来：' + problems[problem] + '。连续三次都这样，Longe 不再自动试。在应用管理里点「重试」。',
    ...(problem ? { problem } : {}) }))
  return workers.length === 1 ? workers[0] : { workers }
}
