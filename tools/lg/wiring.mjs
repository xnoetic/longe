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
  disabled:side => side + '已停用',
  repair:side => side + '需修复',
  pending:side => side + '有结果待核对的操作',
  closed:side => side + '的页面没有打开',
  generation:side => side + '换了一代',
  revoked:() => '用户撤回了接线',
  reconfirmed:() => '用户重新确认过',
  replaced:() => '换了提供方'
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
