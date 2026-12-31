// S-28 to S-38, R-29 to R-36. The owner's side of wiring: who uses whose interface, why it does not work now,
// and the decisions only this trusted page can take. Every state and reason is the Host's; nothing is decided here.
const gone = '，原来的同意已经作废。'
const reasons = {
  uninstalled:n => n + '卸载过' + gone,
  undeclared:n => n + '的清单里有一版没写要用它' + gone,
  narrowed:n => n + '改成了只接一个提供方' + gone,
  withdrawn:n => n + '撤掉过这个接口' + gone,
  changed:n => n + '改了接口的结构' + gone,
  key:n => n + '换了签名密钥。',
  capabilities:(n,items,name) => n + '多了能力：' + name(items) + '。',
  scope:(n,items) => n + '多要了操作：' + items.join('、') + '。',
  network:(n,items) => n + '扩大了联网范围：' + items.join('、') + '。',
  accounts:(n,items) => n + '扩大了远端账户槽位：' + items.join('、') + '。',
  disabled:n => n + '已停用。',
  repair:n => n + '需修复。',
  pending:n => n + '有结果待核对的操作。',
  closed:n => n + '的页面没有打开。',
  held:n => n + '的后台程序起不来。'
}
// R-36. Why the last accepted call was dropped, in this run of the Host.
const drops = {
  revoked:'接线被撤回了', reconfirmed:'接线重新确认过', replaced:'换了提供方',
  generation:'有一边停用、升级或重新启用过', closed:'有一边的页面关闭了',
  disabled:'有一边停用了', repair:'有一边需修复', uninstalled:'有一边卸载了',
  scope:'有一边多要了操作', capabilities:'有一边多了能力', network:'有一边扩大了联网范围', accounts:'有一边扩大了远端账户槽位', key:'有一边换了签名密钥',
  pending:'有一边有结果待核对的操作', withdrawn:'提供方撤掉了接口',
  changed:'接口的结构改了', undeclared:'使用方清单不再声明这个接口',
  narrowed:'使用方改成了只接一个提供方'
}

const TERMINAL_IFACE = 'longe.workbench.terminal@1'
const WORKBENCH_MODULES = {
  'longe.workbench.models@1': '模型配置',
  'longe.workbench.usage@1': '用量与额度',
  'longe.workbench.terminal@1': '终端'
}
const quoted = party => '「' + party.name + '」'
// The provider that was agreed to. While an application uses its own part, that is the one that is out (R-34).
const agreed = row => row.idle ?? (row.own ? null : row.provider)
const sameParty = (a,b) => !!a && !!b && a.packageId === b.packageId && a.publisher === b.publisher

function standing(row) {
  if (row.own) return [ '用自己带着的',row.idle ? 'warn' : '' ]
  if (row.code === 'OK') return [ '能用','ok' ]
  if (row.code === 'WIRING_RECONFIRM') return [ '等重新确认','warn' ]
  // R-39, R-40. Nothing the owner opens would help: the way on is in that application's detail.
  if (row.code === 'PROVIDER_STOPPED' && row.reasons.some(r => r.reason === 'held')) return [ '起不来','bad' ]
  if (row.code === 'PROVIDER_STOPPED') return [ '对方没在运行','' ]
  if (row.code === 'NO_APP') return [ row.reasons.some(r => r.reason === 'closed') ? '没有打开' : '没在运行','' ]
  return row.provider ? [ '已断开','bad' ] : [ '还没有接线','' ]
}

export function createWirings({ api,node,button,icon,rows,modal,close,notice,report,message,publisherOf,permissions,
  find,openApp,detail,exclusive,isBusy,isPaused,isUnavailable,isEnded,isFree,announce,onChange }) {
  let view = null, seen = '', reading = 0, timer = 0, stale = true

  // R-31. Read again whenever the state is. Only a different answer redraws, so a poll never takes the focus.
  function accept(next) {
    if (!next || !Array.isArray(next.rows)) return
    const text = JSON.stringify(next)
    if (text === seen) return
    view = next
    seen = text
    onChange()
  }
  // S-28 / A-64. A successful decision supersedes even polls started while the write was in flight.
  function acceptDecision(next) {
    reading++
    accept(next)
  }
  async function refresh() {
    const turn = ++reading
    stale = false
    try {
      const next = await api('wiring')
      if (turn === reading) accept(next)
    } catch (error) {
      if (error.code === 'UNAUTHORIZED') throw error
    }
    return view
  }
  // The Host's answer may differ now. It is read again by whichever list is on screen, or by the next one that
  // opens. Someone reading help or working in an application causes no request.
  const outdated = () => { stale = true }
  // A page here opened, left or began to answer. The Host hears it on another connection, a moment later.
  function soon() {
    clearTimeout(timer)
    timer = setTimeout(() => { timer = 0; if (isEnded?.()) return; outdated(); onChange() },200)
  }
  function dispose() {
    clearTimeout(timer)
    timer = 0
  }

  const words = (row,list = row.reasons) => list.map(({ side,reason,items }) => {
    if (!Object.hasOwn(reasons,reason)) return null
    const party = side === 'user' ? row.user : agreed(row) ?? row.provider
    return reasons[reason](party ? quoted(party) : '对方',items ?? [],permissions)
  }).filter(Boolean)
  const others = row => {
    const taken = row.many ? view.rows.filter(r => sameParty(r.user,row.user) && r.interface === row.interface).map(agreed) : [agreed(row)]
    return row.candidates.filter(c => !taken.some(t => sameParty(t,c)))
  }
  // D-92 sixth point. Each operation, and whether it only reads.
  function operations(row,provider) {
    const list = node('span',null,'wireOps')
    const { changes } = row.candidates.find(c => sameParty(c,provider)) ?? provider
    for (const name of row.scope) {
      const item = node('span',null,'wireOp')
      item.append(node('span',name,'mono'))
      if (changes) item.append(node('span',changes.includes(name) ? '会改动' : '只读','tag'))
      list.append(item)
    }
    return list
  }
  function named(party) {
    const box = node('span',null,'wireParty')
    const by = node('span',null,'hint')
    by.append('发布者 ',publisherOf(party.publisher))
    box.append(node('span',party.name),by)
    return box
  }
  const change = (row,provider) => ({ user:row.user.key,provider:provider.key,interface:row.interface,
    userRevision:row.user.revision,providerRevision:provider.revision })
  const current = row => view.rows.find(r => sameParty(r.user,row.user) && r.interface === row.interface &&
    (!row.many || sameParty(agreed(r),agreed(row)))) ?? view.rows.find(r => sameParty(r.user,row.user) && r.interface === row.interface)

  // R-30. What the owner agrees to, one wiring at a time. The Host refuses if either side moved on since.
  function ask(row,provider,note) {
    if (isBusy() || isPaused()) return
    const again = sameParty(agreed(row),provider) && row.code === 'WIRING_RECONFIRM'
    const from = !row.many && !again && row.code !== 'WIRING_MISSING' ? agreed(row) : null
    const content = []
    if (note) content.push(node('p',note,'note'))
    if (again) content.push(node('p',words(row).join('') + '确认之前这条接线不能用。'))
    const summaryRows = [['使用方',named(row.user)],['提供方',named(provider)],['接口',row.interface,true],['操作',operations(row,provider)]]
    // M15 #337 (R-20): always surface caller publisher fingerprint explicitly for longe.note.capture@1.
    if (row.interface === 'longe.note.capture@1')
      summaryRows.splice(1,0,['调用方发布者指纹',row.user.publisher,true])
    content.push(rows(summaryRows))
    if (!row.interface.startsWith(provider.packageId + '.'))
      content.push(node('p','这个接口的名字不是' + quoted(provider) + '起的，实际给出内容的是' + quoted(provider) + '。'))
    if (row.interface === 'longe.note.capture@1') {
      const autoCopy = row.user.packageId === 'ai.dengxia.reader'
        ? '灯下里新划的线和写的笔记会自动写进拾页，之后不再逐条确认，也不做每日提示。自动写入只到拾页为止，不会发给模型，也不会自动写入记忆；灯下读不到拾页里的任何内容。随时可以撤回接线。'
        : '确认后' + quoted(row.user) + '里新收进的笔记会自动写进' + quoted(provider) + '，之后不再逐条确认。自动写入只到' + quoted(provider) + '为止，不会发给模型，也不会自动写入记忆；' + quoted(row.user) + '读不到' + quoted(provider) + '里的任何内容。随时可以撤回接线。'
      content.push(node('p',autoCopy))
    } else if (row.own && row.idle && !sameParty(row.idle,provider))
      content.push(node('p','现在暂用' + quoted(row.user) + '自己带着的（接替它的' + quoted(row.idle) + '未运行），确认后换成' + quoted(provider) + '。' + quoted(row.idle) + '照常不变。'))
    else if (from && !sameParty(from,provider)) content.push(node('p','现在用的是' + quoted(from) + '，确认后换成' + quoted(provider) +
      '，正在办的调用作废。' + quoted(from) + '照常运行。'))
    else if (row.own) content.push(node('p','现在用的是' + quoted(row.user) + '自己带着的，确认后换成' + quoted(provider) + '。'))
    else if (!again) content.push(node('p','确认后' + quoted(row.user) + '可以调用上面的操作，读不到' + quoted(provider) + '的其他内容。随时可以撤回。'))
    const label = again ? '重新确认' : row.many || row.code === 'WIRING_MISSING' ? '确认接线' : '确认更换'
    modal(again ? '重新确认' + quoted(row.user) + '用' + quoted(provider) + '？' : '让' + quoted(row.user) + '用' + quoted(provider) + '？',content,
      [button('取消',close,'secondary'),button(label,() => confirm(row,[provider],() => '已接上：' + quoted(row.user) + '用' + quoted(provider) + '。'),'primary')])
  }
  async function confirm(row,providers,said,all = [row]) {
    if (isBusy() || isPaused()) return
    let stale = false, made = 0, failed = null
    await exclusive(async () => {
      try {
        for (const [i,target] of all.entries()) {
          acceptDecision(await api('wiring/confirm',change(target,providers[i])))
          made++
        }
      } catch (error) {
        if (error.code === 'STALE') stale = true
        else failed = error
      } finally { if (made) announce() }
      if (stale) await refresh()
    })
    if (isEnded?.()) return
    if (failed) {
      if (made) {
        close()
        return notice('已重新确认 ' + made + ' 条，其余未能完成：' + (message?.(failed.code) || failed.code),true)
      }
      return report(failed)
    }
    if (stale) {
      const next = current(row)
      const provider = next?.candidates.find(c => sameParty(c,providers[0]))
      if (all.length === 1 && provider) return ask(next,provider,'刚才有一边变了，还没有接上。请再看一次。')
      close()
      return notice(made ? '已重新确认 ' + made + ' 条。其余的刚才有一边变了，还没有接上，请再看一次。' :
        '刚才有一边变了，没有接上。请再看一次。',true)
    }
    close()
    notice(said())
  }
  // S-30, S-38, R-27. One click. Revoking stays available even while storage admission is paused.
  async function revoke(row,after) {
    if (isBusy()) return
    const provider = agreed(row)
    await exclusive(async () => {
      acceptDecision(await api('wiring/revoke',change(row,provider)))
      announce()
    })
    if (isEnded?.()) return
    const said = row.carries ? quoted(row.user) + '用回自己带着的了。' :
      '已撤回：' + quoted(row.user) + '不再用' + quoted(provider) + '。需要时可以重新接线。'
    notice(said)
    after?.(said)
  }
  // S-37. Back to the one before, or to any other installed one that opens the same interface.
  function pick(row) {
    if (isBusy() || isPaused()) return
    const list = node('ul',null,'relations')
    const line = (name,meta,fn) => {
      const item = node('li',null,'relation'), body = node('div',null,'relationBody'), head = node('div',null,'relationName')
      head.append(node('span',name))
      body.append(head,meta)
      const choose = button('选择',fn,'secondary')
      choose.setAttribute('aria-label','选择' + name)
      item.append(body,choose)
      list.append(item)
    }
    for (const provider of others(row)) {
      const meta = node('div',null,'relationMeta')
      meta.append('发布者 ',publisherOf(provider.publisher),' · 包 ID ',node('span',provider.packageId,'mono'))
      line(provider.name,meta,() => ask(row,provider))
    }
    if (row.carries && agreed(row)) line(row.user.name + '自己带着的',node('div','不用别的应用','relationMeta'),async () => { await revoke(row); close() })
    const now = row.code === 'WIRING_MISSING' ? null : (agreed(row) ?? (row.own ? row.provider : null))
    modal((row.many ? '再接一个给' : now ? '更换' : '选一个给') + quoted(row.user) + (now && !row.many ? '的提供方' : ''),
      [node('p',now && !row.many ? '现在用的是' + (row.own && !row.idle ? '自己带着的' : quoted(now)) + '。下列应用也开放这个接口：' : '下列应用开放这个接口：'),list],
      [button('取消',close,'secondary')])
  }

  function actions(row,{ leave,compact,after } = {}) {
    // M5 R-91, D-71 third point. Terminal replacement is closed until workbench R-23 is revised.
    if (row.interface === TERMINAL_IFACE) return []
    const out = []
    const add = (label,about,fn) => {
      const b = button(label,fn,'secondary')
      b.setAttribute('aria-label',label + '，' + about)
      b.dataset.wire = label
      out.push(b)
      return b
    }
    const provider = agreed(row), about = row.user.name + (provider ? '用' + provider.name : '想用的接口')
    const decide = (...args) => { const b = add(...args); b.disabled = isPaused() }
    const present = provider && row.candidates.find(c => sameParty(c,provider))
    if (row.code === 'WIRING_RECONFIRM' && present) decide('重新确认',about,() => ask(row,present))
    if (!compact) {
      // D-92 fourth point. Longe opens nothing by itself; the owner does, from here.
      const side = row.code === 'PROVIDER_STOPPED' ? 'provider' : row.code === 'NO_APP' ? 'user' : row.idle ? 'provider' : null
      const app = side && find((side === 'user' ? row.user : provider)?.key)
      const why = row.reasons.find(r => r.side === side)?.reason
      if (app && why === 'closed') add('打开',app.name,() => { leave?.(); return openApp(app) })
      else if (app) add('查看',app.name,() => detail(app))
      if (row.code === 'WIRING_MISSING') {
        if (present) decide('重新接线',about,() => ask(row,present))
        else if (row.candidates.length === 1) decide('接线',row.user.name + '用' + row.candidates[0].name,() => ask(row,row.candidates[0]))
        else if (row.candidates.length) decide('接线',about,() => pick(row))
      }
      const last = !row.many || view.rows.findLast(r => sameParty(r.user,row.user) && r.interface === row.interface) === row
      if (last && (row.code !== 'WIRING_MISSING' || present) && (provider || row.own) && (others(row).length || row.carries && provider && !row.idle))
        decide(row.many ? '再接一个' : '更换',about,() => pick(row))
    }
    if (provider && (!compact || row.code !== 'WIRING_MISSING')) add('撤回',about,() => revoke(row,after))
    return out
  }
  function item(row,options = {}) {
    const line = node('li',null,'relation wire'), body = node('div',null,'relationBody'), head = node('div',null,'relationName')
    line.dataset.row = [row.user.key,row.interface,row.many ? agreed(row)?.key : ''].join(' ')
    const provider = agreed(row), only = !provider && !row.own && row.candidates.length === 1 ? row.candidates[0] : null
    head.append(node('span',row.user.name),node('span',provider || row.own ? '用' : '想用','wireVerb'))
    if (row.own) head.append(node('span','自己带着的'))
    else if (provider ?? only) head.append(node('span',(provider ?? only).name))
    else head.append(node('span','一个接口'))
    if (row.default) head.append(node('span','默认','tag'))
    const meta = node('div',null,'relationMeta')
    if (!row.own && (provider ?? only)) meta.append('提供方的发布者 ',publisherOf((provider ?? only).publisher),' · ')
    meta.append('接口 ',node('span',row.interface,'mono'),' · 操作 ',node('span',row.scope.join('、'),'mono'))
    body.append(head,meta)
    const why = []
    if (row.interface === TERMINAL_IFACE) why.push('终端暂不开放接替。')
    else if (!options.compact && row.idle) why.push(words(row).join('') + '接替它的' + quoted(row.idle) + '停下时，' + quoted(row.user) + '先用自己带着的。')
    else if (!options.compact || !['OK','PROVIDER_STOPPED','NO_APP'].includes(row.code)) why.push(...words(row))
    if (!provider && !row.own && !only) why.push(row.candidates.length ? '可以接：' + row.candidates.map(c => c.name).join('、') + '。' :
      '还没有安装开放这个接口的应用。')
    if (!options.compact && row.ended) why.push('上一次调用没有交付：' + (Object.hasOwn(drops,row.ended.reason) ? drops[row.ended.reason] : '接线中途变了') + '。')
    if (why.length) body.append(node('p',why.join(''),'wireWhy'))
    line.append(body)
    if (!options.compact) {
      const [text,tone] = isUnavailable() ? ['待刷新',''] : standing(row)
      const state = node('span',null,'wireState ' + tone)
      if (tone === 'warn' || tone === 'bad') state.append(icon('alert'))
      state.append(node('span',text))
      line.append(state)
    }
    const controls = view.readable ? actions(row,options) : []
    if (controls.length) {
      const box = node('div',null,'wireActions')
      box.append(...controls)
      line.append(box)
    }
    return line
  }
  function list(items,options) {
    const out = node('ul',null,'relations wires')
    out.append(...items.map(row => item(row,options)))
    return out
  }
  // D-68 sixth point. Wirings that stopped because the same application changed its signing key, agreed to at once.
  function rekeyed() {
    const groups = new Map()
    for (const row of view.rows) {
      if (row.code !== 'WIRING_RECONFIRM') continue
      for (const { side,reason } of row.reasons) {
        const party = side === 'user' ? row.user : agreed(row)
        if (reason === 'key' && party && row.candidates.some(c => sameParty(c,agreed(row))))
          groups.set(party.key,{ party,rows:[...(groups.get(party.key)?.rows ?? []),row] })
      }
    }
    return [...groups.values()].filter(g => g.rows.length > 1)
  }
  function askAll({ party,rows:waiting }) {
    if (isBusy() || isPaused()) return
    const providers = waiting.map(row => row.candidates.find(c => sameParty(c,agreed(row))))
    const lines = node('ul',null,'relations')
    waiting.forEach((row,i) => {
      const line = node('li',null,'relation'), body = node('div',null,'relationBody'), head = node('div',null,'relationName')
      const provider = providers[i]
      head.append(node('span',row.user.name),node('span','用','wireVerb'),node('span',provider.name))
      const meta = node('div',null,'relationMeta')
      const other = sameParty(row.user,party) ? provider : row.user
      meta.append((sameParty(row.user,party) ? '提供方的发布者 ' : '使用方的发布者 '),publisherOf(other.publisher),' · 接口 ',node('span',row.interface,'mono'))
      const more = words(row,row.reasons.filter(r => r.reason !== 'key'))
      if (!row.interface.startsWith(provider.packageId + '.'))
        more.push('这个接口的名字不是' + quoted(provider) + '起的，实际给出内容的是' + quoted(provider) + '。')
      body.append(head,meta,operations(row,provider))
      if (more.length) body.append(node('p',more.join(''),'wireWhy'))
      line.append(body)
      lines.append(line)
    })
    const publisher = node('p','现在的发布者 ')
    publisher.append(publisherOf(party.publisher))
    modal('一次重新确认 ' + waiting.length + ' 条接线？',[node('p',quoted(party) + '换了签名密钥，下列接线停了下来。确认后都恢复。'),publisher,lines],
      [button('取消',close,'secondary'),button('全部重新确认',() =>
        confirm(waiting[0],providers,() => '已重新确认 ' + waiting.length + ' 条接线。',waiting),'primary')])
  }

  return {
    outdated,soon,dispose,
    // S-97. Use the normal trusted dialog with both publishers and the complete operation scope.
    promptConnection(row,provider) {
      if (!isFree() || isPaused()) return false
      ask(row,provider,'问 Agent 需要这条接线。确认后继续交材料，发送仍由你决定。')
      return true
    },
    // The same content in the main 应用管理 and in Settings. Only called for a list that is on screen.
    content(options) {
      if (stale) refresh().catch(report)
      if (!view || (view.readable && !view.rows.length)) return []
      const out = []
      if (!view.readable) out.push(node('p','接线的同意读不出来，现在都不能用。原文件没有改动，应用照常运行。','warning'))
      else for (const group of rekeyed()) {
        const strip = node('div',null,'flagNote'), copy = node('div'), links = node('div',null,'links')
        copy.append(node('strong',quoted(group.party) + '换了签名密钥'),node('p',group.rows.length + ' 条接线等重新确认，可以一次确认完。'))
        const all = button('一次确认完',() => askAll(group),'secondary')
        all.disabled = isPaused()
        links.append(all)
        copy.append(links)
        strip.append(icon('alert'),copy)
        out.push(strip)
      }
      if (view.rows.length) out.push(list(view.rows,options))
      return out
    },
    // S-35, R-34. The install's own line for each application it takes over.
    takeover(review) {
      if (!review.takeover?.length) return []
      const out = node('ul',null,'relations')
      for (const line of review.takeover) {
        const row = node('li',null,'relation'), body = node('div',null,'relationBody'), head = node('div',null,'relationName')
        head.append(node('span',line.by.name),node('span','从','wireVerb'),node('span',line.own ? '自己带着的' : line.from.name),
          node('span','换成','wireVerb'),node('span',review.application.name))
        const meta = node('div',null,'relationMeta')
        if (Object.hasOwn(WORKBENCH_MODULES,line.interface))
          meta.append('接替工作台的「' + WORKBENCH_MODULES[line.interface] + '」 · ')
        if (!line.own) meta.append('现在的发布者 ',publisherOf(line.from.publisher),' · ')
        meta.append('接口 ',node('span',line.interface,'mono'))
        body.append(head,meta)
        row.append(body)
        out.append(row)
      }
      return [node('h3','接替'),node('p','装好后，' + quoted(review.application) + '会成为下列应用这个接口的提供方，不另外再问。被接替的应用照常运行，以后可以在应用管理里换回来。'),out]
    },
    // S-32, R-33. Said before the version is installed. It does not stop the upgrade.
    losing(review) {
      if (!review.losing?.length) return []
      const out = node('ul',null,'relations')
      for (const line of review.losing) {
        const row = node('li',null,'relation'), body = node('div',null,'relationBody'), head = node('div',null,'relationName')
        head.append(node('span',line.user.name))
        const meta = node('div',null,'relationMeta')
        meta.append('接口 ',node('span',line.interface,'mono'))
        body.append(head,meta)
        row.append(body,node('span',line.reasons.some(r => r.reason === 'changed') ? '接口的结构改了' : '接口撤掉了','relationState bad'))
        out.append(row)
      }
      return [node('h3','会断开的接线'),node('p','下列应用用不了这个接口了，其他功能照常。以后放回来，也要重新接线。'),out]
    },
    // S-30, S-31, R-32. What an upgrade left of the wirings it touches. Nothing to show when there is none.
    async upgraded(key,name) {
      const revoked = []
      const mine = () => view.rows.filter(row => agreed(row) && (row.user.key === key || agreed(row).key === key))
      await refresh()
      if (!isFree() || !view?.readable || !mine().length) return
      const draw = () => {
        const content = [], left = mine()
        const part = (title,text,items) => { if (items.length) content.push(node('h3',title),node('p',text),list(items,{ compact:true,after:again })) }
        part('继续沿用','没有多要什么，不用再确认。不想让它继续用，可以在这里撤回。',left.filter(r => !r.code.startsWith('WIRING_')))
        part('等重新确认','多要了下面这些，确认之前不能用。',left.filter(r => r.code === 'WIRING_RECONFIRM'))
        part('已断开','要用时在应用管理里重新接线。',left.filter(r => r.code === 'WIRING_MISSING'))
        for (const text of revoked) content.push(node('p',text))
        modal('已升级「' + name + '」',content,[button('知道了',close,'primary')])
      }
      function again(said) { revoked.push(said); draw() }
      draw()
    }
  }
}
