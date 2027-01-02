// 05-ui, R-1, R-3 (semantics/skills). The library's own page. It keeps nothing: everything here comes from the worker of
// this application (host R-39), and the worker answers in codes. The words are on this side.
const $ = id => document.getElementById(id)
const wide = matchMedia('(min-width:760px)')
const tools = { Universal:'通用目录',Claude:'Claude Code',Codex:'Codex',OpenCode:'OpenCode',Longe:'旧版 Longe',Cindy:'Cindy',CindyGlobal:'Cindy Global',Gemini:'Gemini CLI',Cursor:'Cursor',Copilot:'GitHub Copilot' }

let total = null, pendingSelection = null, readMode = 'formatted'
let library = null          // { revision, skills } as last read, or null when that failed
let found = null            // { skills, issues } as last scanned
let failed = null           // why there is nothing to show
let scanFailed = null
let tab = 'library'
let view = null             // the right side: { kind:'kept', id } or { kind:'found', path }, plus what was read for it
let enabling = true         // 导入后启用
let unfolded = { away:false,missed:false }
let changing = false, navigation = 0
const chosen = { library:null,discover:null }

// ---- Asking the worker ----

async function ask(operation,input = {}) {
  const answer = await Longe.worker(operation,input)
  if (answer.refused) throw Object.assign(new Error(answer.refused),{ refused:true,detail:answer.detail })
  return answer
}

async function readLibrary() {
  // A-18, R-3. Publish only after the last page of one revision.
  for (let round = 0; round < 5; round++) {
    let answer = await ask('state',{ from:0 })
    const { revision } = answer, skills = [...answer.skills], bundled = [...(answer.bundled ?? [])]
    while (answer.next != null && (answer = await ask('state',{ from:answer.next })).revision === revision) skills.push(...answer.skills)
    // Changed between two parts of the answer. Read it again from the start.
    if (answer.revision !== revision) continue
    skills.sort((a,b) => order.compare(a.name,b.name) || order.compare(a.place,b.place))
    bundled.sort((a,b) => order.compare(a.name,b.name))
    return { revision,skills,bundled }
  }
  throw new Error('LIBRARY_CHANGING')
}

function acceptLibrary(next) {
  library = next
  setCount(next.skills.filter(s => !s.removed).length)
}

async function scan() {
  let answer = await ask('scan',{ from:0 })
  const { inventory } = answer
  const skills = [], issues = answer.issues ?? []
  // R-9. One source with many installation paths may span several worker replies.
  for (;;) {
    for (const row of answer.skills) {
      const last = skills.at(-1)
      if (row.id && last?.id === row.id && last.documentDigest === row.documentDigest) {
        last.installations.push(...row.installations)
        last.places.push(...row.places)
      } else skills.push(row)
    }
    if (answer.next == null) break
    answer = await ask('scan',{ from:answer.next })
    if (answer.inventory !== inventory) throw new Error('LIBRARY_CHANGING')
  }
  skills.sort((a,b) => order.compare(a.name,b.name) || order.compare(a.source,b.source))
  return { skills,issues }
}

async function readText(digest) {
  let text = '', from = 0
  while (from != null) {
    const part = await ask('text',{ digest,from })
    text += part.text
    from = part.next
  }
  return text
}

// ---- Words ----

const order = new Intl.Collator('zh-Hans-CN',{ numeric:true })
const thisYear = new Intl.DateTimeFormat('zh-CN',{ month:'long',day:'numeric' })
const anyYear = new Intl.DateTimeFormat('zh-CN',{ year:'numeric',month:'long',day:'numeric' })
const day = at => (new Date(at).getFullYear() === new Date().getFullYear() ? thisYear : anyYear).format(at)
const quoted = name => '「' + name + '」'
const bytes = size => size < 1024 ? size + ' 字节' : size < 1024 * 1024 ? Math.round(size / 1024) + ' KB' : (size / 1024 / 1024).toFixed(1) + ' MB'

// R-1. Why a folder does not come in, and what would help.
const refusals = {
  alias:() => '文件夹名称请用字母、汉字或数字开头，可含短横线、下划线，最多 64 个字。',
  occupied:() => '这个位置已被占用，没有覆盖原文件。',
  location:() => '安装位置已改变或只读。请重新扫描。',
  archive:() => '删除后的文件已改变，无法恢复。',
  draft:() => '工作台创建的技能没有外部来源。',
  draftBody:() => '技能正文是空的。请回工作台补充。',
  draftSize:() => '技能草稿超过 12 KiB。请回工作台精简内容。',
  gone:() => '找不到这个文件夹。核对一下路径。',
  absent:() => '这个文件夹里没有 SKILL.md。要选到放着 SKILL.md 的那一层。',
  undeclared:() => 'SKILL.md 的开头没有写名称或说明。补上 name 和 description 再来。',
  malformed:() => 'SKILL.md 读不懂。它要是 UTF-8 文字，开头两行 --- 之间的声明要写对。',
  long:() => 'SKILL.md 超过 128 KiB。选用时全文都会交给模型，先拆短再来。',
  name:() => '名称超过 64 个字，或里面有看不见的字符。改好 SKILL.md 里的 name 再来。',
  link:() => '文件夹里有链接或特殊文件，整份都不收。换成普通文件再来。',
  size:() => '文件太大或太多。单个最多 8 MiB，合计最多 64 MiB，最多 1024 个。',
  filename:() => '有的文件名带特殊字符，存不了。改个名字再来。',
  unreadable:() => '读不了这个文件夹。可能没有权限，也可能正有别的程序在改它。',
  bundled:() => '名称和 Longe 自带的技能一样。改一改 SKILL.md 里的 name 再来。',
  taken:place => '库里已经有一份同名的，来自 ' + place + '。先移出那一份，或者改一改这份 SKILL.md 里的 name。',
  changed:() => '看过以后又变了，这一次没有做。',
  known:() => '已经在技能库里了。',
  removed:() => '以前收进来过，现在在「已移出」里。',
  broken:() => '存着的内容坏了，用不了。检查更新可以从原来的文件夹重新取一份。',
  registry:() => '技能库的登记读不了。收进来的技能都没有动过，先到应用管理里导出数据留一份。'
}
const host = {
  LIBRARY_CHANGING:'技能库一直在别处改动，列表没读完。请稍后再试。',
  PROVIDER_STOPPED:'技能库的后台程序起不来。再试一次；还是不行，到应用管理里看原因。',
  STORAGE_PAUSED:'本机空间不足，Longe 暂停了新的写入，这一次没有做。',
  OFFLINE:'和 Longe 的连接断了。连上以后再试一次。'
}
const why = error => error.refused ? refusals[error.message]?.(error.detail) ?? '这一次没有做。' : host[error.message] ?? '后台程序没有答复。再试一次。'
const missed = { unreadable:'打不开，可能没有权限。',malformed:'里面的 SKILL.md 读不懂。',deep:'文件夹太深，没有往下找。把它的路径粘贴在上面就能看。',limit:'要看的文件夹太多，后面的没有找。' }

// ---- Building blocks ----

function el(tag,props,...children) {
  const item = document.createElement(tag)
  for (const [name,value] of Object.entries(props ?? {})) {
    if (value == null || value === false) continue
    if (name === 'onclick') item.onclick = value
    else item.setAttribute(name,value === true ? '' : value)
  }
  item.append(...children.filter(child => child != null && child !== false))
  return item
}
const shapes = {
  search:'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14ZM20 20l-4-4',refresh:'M20 11a8 8 0 1 0-2.3 6.3M20 5v6h-6',back:'m15 6-6 6 6 6',right:'m9 6 6 6-6 6',
  check:'m5 12.5 4.5 4.5L19 7.5',close:'M6 6l12 12M18 6 6 18',alert:'M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0ZM12 9v4M12 17h.01'
}
function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg','svg'), path = document.createElementNS('http://www.w3.org/2000/svg','path')
  svg.setAttribute('viewBox','0 0 24 24')
  svg.setAttribute('aria-hidden','true')
  path.setAttribute('d',shapes[name])
  svg.append(path)
  return svg
}
// What a button did may put another one in its place. The second half of a double click is not meant for that one.
const button = (words,act,look,key = words) => el('button',{ type:'button',class:look,onclick:event => { if (event.detail < 2) act() },'data-key':key },words)
function toggle(role,look,label,on,onclick,key) {
  const item = el('button',{ type:'button',role,class:look,'aria-checked':String(on),'data-key':key,onclick },el('i'))
  if (role === 'switch') item.setAttribute('aria-label',label)
  else {
    item.firstChild.append(icon('check'))
    item.append(label)
  }
  return item
}
/** Replaces what is in a box. Whoever was on one of its controls stays there, or on the first one if it is gone. */
function fill(box,...children) {
  const held = box.contains(document.activeElement) ? document.activeElement.dataset.key : undefined, at = box.scrollTop
  box.replaceChildren(...children.flat().filter(Boolean))
  box.scrollTop = at
  if (held !== undefined) ([...box.querySelectorAll('[data-key]')].find(item => item.dataset.key === held) ?? box.querySelector('button:not(:disabled)'))?.focus({ preventScroll:true })
}
const waiting = widths => el('div',{ class:'wait','aria-hidden':'true' },...widths.map(width => el('i',{ style:'width:' + width + '%' })))

let hush = 0
function quiet() {
  clearTimeout(hush)
  $('note').replaceChildren()
}
/** What came of it. Something that did not work stays until it is closed or something else is said. */
function say(words,{ act,stay } = {}) {
  quiet()
  $('note').append(el('div',null,el('span',null,words),act,closing()))
  const later = () => { hush = setTimeout(() => $('note').matches(':hover,:focus-within') ? later() : quiet(),8000) }
  if (!stay) later()
}
function closing() {
  const item = button('',quiet,'icon','close')
  item.setAttribute('aria-label','关掉这句')
  item.append(icon('close'))
  return item
}

// ---- The left side ----

const typed = () => $('filter').value.trim()
const isPath = text => /^["']?(~?\/|file:)/i.test(text)
function matching(skills) {
  const words = typed().toLocaleLowerCase()
  return words ? skills.filter(s => (s.name + '\n' + s.description).toLocaleLowerCase().includes(words)) : skills
}
const nothing = (title,words,act) => el('div',{ class:'hint' },el('h3',null,title),words && el('p',null,words),act)

// R-12. Use an authoritative total, never the length of a partial or filtered page.
function setCount(value) {
  if (!Number.isSafeInteger(value) || value < 0) return
  total = value
  $('count').textContent = String(value)
}
// R-12 / A-28. Retire a background read as soon as another refresh or any write starts.
let summaryRequest = 0
async function refreshLibrary() {
  if (!library || changing || failed || Longe.signal.aborted || document.hidden) return
  const current = library, request = ++summaryRequest
  const live = () => !changing && !Longe.signal.aborted && current === library && request === summaryRequest
  try {
    const result = await ask('summary')
    if (!live() || result.revision < current.revision) return
    setCount(result.count)
    if (result.revision === current.revision) return
    const next = await readLibrary()
    if (!live() || next.revision < result.revision) return
    const previous = skillOf()
    acceptLibrary(next)
    drawRows()
    refreshDetail(previous)
  } catch {
    if (live()) say('没有读到最新的技能列表。',{ act:button('再试一次',refreshLibrary,'link'),stay:true })
  }
}
function drawTop() {
  for (const [id,name] of [['tabLibrary','library'],['tabDiscover','discover']]) {
    $(id).setAttribute('aria-selected',String(tab === name))
    $(id).tabIndex = tab === name ? 0 : -1
  }
  $('side').setAttribute('aria-labelledby',tab === 'library' ? 'tabLibrary' : 'tabDiscover')
  $('count').textContent = failed ? '' : total == null ? '' : String(total)
  $('rescan').hidden = tab !== 'discover' || !library
  const label = tab === 'library' ? '筛选技能' : '筛选，或粘贴文件夹的路径'
  $('filter').placeholder = label
  $('filter').setAttribute('aria-label',label)
}

function drawRows() {
  const rows = $('rows')
  if (failed) return fill(rows,nothing('现在看不了技能库',failed,button('再试一次',start,'side')))
  if (library && tab === 'discover' && scanFailed) return fill(rows,nothing('现在看不了发现结果',scanFailed,button('再试一次',rescan,'side')))
  if (!library || tab === 'discover' && !found) return fill(rows,waiting([46,88,64,52,80,70]))
  fill(rows,tab === 'library' ? libraryRows() : discoverRows())
}

function row(key,name,about,facts,current,end,open) {
  return el('li',{ class:'row' + (current ? ' current' : '') },
    el('button',{ type:'button',class:'pick','data-key':'pick:' + key,'aria-current':current && 'true',onclick:open },el('b',null,name),about && el('span',null,about),...facts),end)
}

function libraryRows() {
  const line = skill => {
    const facts = [el('small',null,skill.version ? '版本 ' + skill.version : day(skill.acquired) + '收进来')]
    if (skill.broken) facts.push(el('small',{ class:'bad' },'内容坏了，现在用不了'))
    const item = row(skill.id,skill.name,skill.description,facts,view?.id === skill.id,!skill.removed && enableSwitch(skill),() => openKept(skill.id,true))
    if (!skill.enabled && !skill.removed) item.classList.add('off')
    return item
  }
  const here = library.skills.filter(s => !s.removed), away = matching(library.skills.filter(s => s.removed)), shown = matching(here)
  const bundledShown = matching(library.bundled ?? [])
  const out = []
  if (shown.length) out.push(el('ul',null,...shown.map(line)))
  else if (typed() && !away.length && !bundledShown.length) out.push(noMatch())
  else if (!here.length && !bundledShown.length) out.push(nothing('库里还没有技能','从这台电脑上挑一份收进来，工作台里输入 / 就能选。',button('去「发现」里挑',() => turnTo('discover'),'side')))
  if (bundledShown.length) {
    out.push(el('ul',{ 'aria-label':'随附技能' },...bundledShown.map(b => {
      const item = row(b.id,b.name,b.description,[el('small',null,'随附 · 版本 ' + b.version)],view?.kind === 'bundled' && view?.id === b.id,enableSwitch(b),() => openBundled(b.id,true))
      if (!b.enabled) item.classList.add('off')
      return item
    })))
  }
  if (away.length) {
    const open = unfolded.away || !!typed()
    out.push(fold('away','已移出 ' + away.length,open))
    if (open) out.push(el('ul',null,...away.map(line)))
  }
  return out
}

const noMatch = () => nothing('没有找到','没有哪一份的名称或说明里带' + quoted(typed()) + '。',button('清空筛选',() => { $('filter').value = ''; markFilterScratch(); drawRows(); $('filter').focus() },'side'))
function fold(which,words,open) {
  const item = button(words,() => { unfolded[which] = !open; drawRows() },'fold','fold:' + which)
  item.setAttribute('aria-expanded',String(open))
  item.prepend(icon('right'))
  return item
}

// The library may have changed since the last scan. What it holds is known here.
function standing(skill) {
  const own = library.skills.find(s => s.source === skill.source)
  if (own) return own.removed ? '已移出' : '已在库里'
  if (skill.taken === 'bundled') return '和自带的重名'
  return library.skills.some(s => !s.removed && !s.broken && s.name.toLowerCase() === skill.name.toLowerCase()) ? '库里有同名的' : null
}

function discoverRows() {
  if (isPath(typed())) return [el('ul',null,row('typed','看看这个文件夹',null,[el('code',null,typed())],false,null,openTyped))]
  const shown = matching(found.skills), out = []
  if (shown.length) out.push(el('ul',null,...shown.map(skill => {
    const mark = standing(skill)
    return row(skill.source,skill.name,skill.description,[el('small',null,skill.tools.map(t => tools[t] ?? t).join('、'))],view?.path === skill.source,
      mark && el('span',{ class:'mark' },mark),() => openFound(skill.source,skill,true))
  })))
  else if (typed()) out.push(noMatch())
  else out.push(nothing('这台电脑上没有找到技能','技能是一个带 SKILL.md 的文件夹。Claude Code 放在 ~/.claude/skills，Codex 放在 ~/.codex/skills。放在别处的，把文件夹的路径粘贴在上面。'))
  if (found.issues.length && !typed()) {
    out.push(fold('missed',found.issues.length + ' 个文件夹没有列出来',unfolded.missed))
    if (unfolded.missed) out.push(el('ul',null,...found.issues.map(issue => el('li',{ class:'missed' },el('code',null,issue.place),el('span',null,missed[issue.kind] ?? missed.unreadable)))))
  }
  return [...out,...deletedRows()]
}

const enableSwitch = skill => {
  const item = toggle('switch','switch','启用' + quoted(skill.name),skill.enabled,() => change(skill.enabled ? 'disable' : 'enable',{ id:skill.id },
    skill.enabled ? quoted(skill.name) + '已停用，工作台里选不到了。' : quoted(skill.name) + '已启用，在工作台输入 / 就能选。'),'switch:' + skill.id)
  item.disabled = skill.broken && !skill.enabled
  return item
}

// ---- The right side ----

const skillOf = () => view?.kind === 'kept' ? library?.skills.find(s => s.id === view.id) : null
const bundledOf = () => view?.kind === 'bundled' ? (library?.bundled ?? []).find(s => s.id === view.id) : null
const fact = (name,...value) => value.some(Boolean) ? [el('dt',null,name),el('dd',null,...value)] : []
const short = digest => el('code',{ title:digest },digest.slice(0,12))
// R-2. Only the document goes to the Agent for now.
const others = (count,size) => (count ? '另有 ' + count + ' 个文件，' : '只有 SKILL.md') + (size == null ? '' : (count ? '整份 ' : '，') + bytes(size) + (count ? '，' : '')) +
  (count ? '一起存着。Agent 暂时读不到它们，也不会运行。' : '。')

function drawDetail() {
  const skill = skillOf(), bundled = bundledOf()
  if (!library || !view || view.kind === 'kept' && !skill || view.kind === 'bundled' && !bundled) {
    view = null
    document.body.classList.remove('reading')
    fill($('bar'))
    return fill($('sheet'),failed || !library ? [] : el('div',{ class:'hint' },el('p',null,tab === 'library' ? '选一份技能，在这里看全文、版本和来源。' : '选一份技能，先在这里看全文再导入。导入只是复制一份，原来的文件夹不会变。')))
  }
  fill($('sheet'),view.kind === 'draft' ? draftSheet() : skill ? keptSheet(skill) : bundled ? bundledSheet(bundled) : foundSheet())
  fill($('bar'),view.kind === 'draft' ? draftBar() : skill ? keptBar(skill) : bundled ? [el('p',null,'随附技能可随时启用或停用。'),installButton(bundled)] : foundBar())
}

function bundledSheet(skill) {
  return [
    heading(skill.name,skill.description,el('label',null,'启用',enableSwitch(skill))),
    el('dl',null,
      ...fact('来源',el('code',null,'Longe 随附技能')),
      ...fact('当前版','版本 ' + skill.version + ' · ',short(skill.digest)),
      ...fact('文件',others(0))),
    ...contents()
  ]
}

function heading(name,about,end) {
  const back = button('返回',() => { document.body.classList.remove('reading'); focusRow() },'quiet','back')
  back.id = 'back'
  back.prepend(icon('back'))
  return el('header',null,back,el('div',{ class:'title' },el('h2',{ tabindex:'-1' },name),end),about && el('p',null,about))
}
function written(text) {
  const lines = linesOf(text), kinds = kindsOf(lines)
  return el('div',{ class:'text' },...lines.map((line,i) => el('div',{ class:kinds[i] || null },...marked(line))))
}
const marked = line => pieces(line).map(piece => typeof piece === 'string' ? piece : el('span',{ class:'unseen',title:piece.codes },piece.note))
/** The text, once it is here, and a word about what nobody would see in it. */
function contents() {
  if (view.trouble) return [el('div',{ class:'text' },el('p',null,view.trouble))]
  if (view.text == null) return [el('div',{ class:'text' },waiting([38,72,90,84,60,88]))]
  const raw = readMode === 'raw'
  const mode = (label,value) => {
    const item = button(label,() => { readMode = value; drawDetail() },'mode')
    item.setAttribute('aria-pressed',String(readMode === value))
    return item
  }
  const controls = el('div',{ class:'readingMode',role:'group','aria-label':'阅读方式' },
    el('span',null,'SKILL.md'),mode('排版','formatted'),mode('原始 Markdown','raw'))
  const document = raw ? (view.written ??= written(view.text)) : (view.typeset ??= typeset(view.text))
  const hidden = document.querySelectorAll('.unseen').length
  return [controls,hidden > 0 && el('div',{ class:'say' },icon('alert'),el('p',null,'里面有 ' + hidden + ' 处看不见的字符，下面都标出来了。模型会照样读到它们，弄清用途再用。')),document]
}

function keptSheet(skill) {
  if (view.compare) return comparison(skill,view.compare)
  const version = (v,at) => v && [v.version,day(at) + '收进来'].filter(Boolean).join(' · ') + ' · '
  return [
    heading(skill.name,skill.description,!skill.removed && el('label',null,'启用',enableSwitch(skill))),
    skill.broken && el('div',{ class:'say' },icon('alert'),el('p',null,'存着的内容和收进来时对不上，工作台已经不用它了。检查更新可以从原来的文件夹重新取一份。')),
    el('dl',null,
      ...fact('来源',el('code',null,skill.place)),
      ...fact('当前版',version(skill,skill.acquired),short(skill.digest)),
      ...fact('上一版',skill.previous && version(skill.previous,skill.previous.acquired),skill.previous && short(skill.previous.digest),skill.previous?.broken && ' · 内容坏了'),
      ...fact('文件',!skill.broken && others(skill.others))),
    ...contents()
  ]
}

const installButton = skill => button('添加到 Agent',() => installAt(skill),'side','install')
function keptBar(skill) {
  if (view.compare) return [
    el('span',{ class:'space' }),
    button('先不更新',() => { view.compare = null; drawDetail() },'side','later'),
    button(skill.broken ? '重新取一份' : '更新',() => update(skill),'main','update')
  ]
  if (skill.removed) return [el('p',null,'已移出。两版内容和启用与否都留着。'),button('恢复',() => restore(skill),'main','restore')]
  const check = button('检查更新',() => compare(skill),skill.broken ? 'main' : 'side','check')
  check.disabled = view.checking
  return [
    !skill.broken && installButton(skill),
    !skill.draft && check,
    skill.previous && !skill.previous.broken && button('退回上一版',() => change('rollback',{ id:skill.id },quoted(skill.name) + '已退回上一版。'),'side','rollback'),
    el('span',{ class:'space' }),
    button('移出',() => remove(skill),'quiet','remove')
  ]
}

function foundSheet() {
  const { seen,hint } = view
  if (!seen && view.trouble) return [heading(hint?.name ?? '这个文件夹收不了',null),el('dl',null,...fact('文件夹',el('code',null,hint?.place ?? view.path))),el('div',{ class:'text' },el('p',null,view.trouble))]
  if (!seen) return [heading(hint?.name ?? '正在读这个文件夹…',hint?.description),el('dl',null,...fact('文件夹',el('code',null,hint?.place ?? view.path))),...contents()]
  return [
    heading(seen.name,seen.description),
    el('dl',null,
      ...fact('文件夹',el('code',null,seen.place)),
      ...fact('出现在',hint?.tools?.map(t => tools[t] ?? t).join('、')),
      ...fact('版本',seen.version),
      ...fact('摘要',short(seen.digest)),
      ...fact('文件',others(seen.others,seen.size))),
    installedAt(hint,seen),
    ...contents()
  ]
}

function foundBar() {
  const { seen } = view
  if (view.stale) return [el('p',null,'报告中的版本已失效，没有改动文件。')]
  if (view.trouble) return [el('span',{ class:'space' }),button('重新读一遍',() => openFound(view.path,view.hint,false,view.expectedDigest),'side','again')]
  if (!seen) return [el('p')]
  const own = library.skills.find(s => s.source === seen.source)
  if (own?.removed) return [el('p',null,refusals.removed()),button('恢复',() => restore(own),'main','restore')]
  if (own) return [el('p',null,refusals.known()),button('去技能库看',() => { turnTo('library',own.id) },'side','go')]
  if (seen.taken) {
    const other = library.skills.find(s => !s.removed && s.place === seen.detail)
    return [icon('alert'),el('p',null,refusals[seen.taken](seen.detail)),other && button('看那一份',() => turnTo('library',other.id),'side','other')]
  }
  const add = button('导入',() => take(seen),'main','import')
  add.disabled = view.text == null
  return [toggle('checkbox','check','导入后启用',enabling,() => { enabling = !enabling; drawDetail() },'enabling'),el('span',{ class:'space' }),add]
}

// R-3. Which lines and which files are different in the folder now.
function comparison(skill,{ now,rows,text }) {
  const sum = kind => rows.filter(r => r.kind === kind).length
  const files = [...now.added.map(p => ['came','加',p]),...now.removed.map(p => ['gone','删',p]),...now.changed.map(p => ['','改',p])]
  const changed = rows?.some(r => r.kind !== 'same')
  return [
    heading(skill.name,!rows ? '存着的内容坏了，比不出差别。下面是原文件夹里现在的全文。' : '原文件夹里有新内容。更新以后，现在这版留作上一版。'),
    el('dl',null,...fact('来源',el('code',null,skill.place)),...fact('SKILL.md',rows && (changed ? '加 ' + sum('came') + ' 行，删 ' + sum('gone') + ' 行' : '没有变'))),
    files.length > 0 && el('ul',{ class:'files','aria-label':'别的文件' },...files.map(([kind,word,path]) => el('li',null,el('b',{ class:kind || null },word),el('code',null,path))),
      now.more > 0 && el('li',null,'另外还有 ' + now.more + ' 个。')),
    !rows ? written(text) : changed && el('div',{ class:'lines' },...folded(rows).flatMap(difference))
  ]
}
function difference(row) {
  if (row.kind === 'fold') {
    const item = button('没有变的 ' + row.rows.length + ' 行',() => item.replaceWith(...row.rows.map(line => difference(line))),'same','fold:' + row.rows[0].line)
    return item
  }
  return el('div',{ class:'line ' + row.kind },el('small',null,String(row.line)),row.kind === 'same' ? el('b') : el('b',{ class:row.kind },row.kind === 'gone' ? '删' : '加'),el('span',null,...marked(row.text)))
}

// ---- Opening ----

function show(next,picked) {
  navigation++
  if (picked) quiet()
  view = next
  chosen[tab] = next.id ?? next.path
  document.body.classList.toggle('reading',picked || document.body.classList.contains('reading') && !wide.matches)
  $('sheet').scrollTop = 0
  drawRows()
  drawDetail()
  $('sheet').scrollTop = 0
  // On a narrow window the list is gone now.
  if (picked && !wide.matches) $('sheet').querySelector('h2')?.focus({ preventScroll:true })
}
/** Reads something for what is on the right, and forgets the answer when that is something else by then. */
async function forView(read) {
  const mine = view
  try {
    await read(mine)
  } catch (error) {
    if (view === mine) mine.trouble = why(error)
  }
  if (view === mine) drawDetail()
}
function openKept(id,picked) {
  show({ kind:'kept',id },picked)
  const skill = skillOf()
  if (skill?.broken) { view.trouble = '读不出来了。'; drawDetail() }
  else if (skill) forView(async mine => { mine.text = await readText(skill.digest) })
}
function openBundled(id,picked) {
  show({ kind:'bundled',id },picked)
  const skill = bundledOf()
  if (skill) forView(async mine => { mine.text = await readText(skill.digest) })
}
function openFound(path,hint,picked,expectedDigest) {
  show({ kind:'found',path,hint,expectedDigest },picked)
  forView(async mine => {
    const seen = await ask('look',{ path })
    if (view !== mine) return
    if (expectedDigest && (seen.documentDigest !== expectedDigest || path !== seen.source)) {
      mine.trouble = '这份技能在审查后已改变，请返回工作台重新审查。'
      mine.stale = true
      return
    }
    Object.assign(mine,{ seen,path:seen.source })
    chosen.discover = seen.source
    drawRows()
    drawDetail()
    mine.text = await readText(seen.digest)
  })
}
// R-3 / R-12. A different revision cannot keep the old text under a new version or confirm
// an old comparison. Recheck a proposal against the new list without changing the draft.
function refreshDetail(previous) {
  const skill = skillOf()
  if (skill && (skill.digest !== previous?.digest || skill.broken !== previous?.broken || view.compare || view.checking)) return openKept(view.id)
  if (library && view?.kind === 'draft') return previewDraft(view.text)
  if (library && view?.kind === 'found' && !view.stale) return openFound(view.path,view.hint,false,view.expectedDigest)
  drawDetail()
}
function openTyped() {
  openFound(typed(),null,true)
}
function turnTo(name,id) {
  navigation++
  if (tab !== name) refreshLibrary()
  tab = name
  $('filter').value = ''
  if (id) chosen[name] = id
  view = null
  document.body.classList.remove('reading')
  drawTop()
  drawRows()
  reopen(!!id)
  if (name === 'discover' && library && !found) rescan()
  markFilterScratch()
}
/** What was open on this side, or the first of the library where there is room for both. */
function reopen(picked) {
  const last = chosen[tab], first = tab === 'library' && (library?.skills.find(s => !s.removed)?.id ?? library?.bundled?.[0]?.id)
  const knownKept = tab === 'library' && library?.skills.some(s => s.id === last)
  const knownBundled = tab === 'library' && (library?.bundled ?? []).some(s => s.id === last)
  const known = library && (tab === 'library' ? (knownKept || knownBundled) : last)
  if (known && (picked || wide.matches)) tab === 'library' ? (knownBundled ? openBundled(last,picked) : openKept(last,picked)) : openFound(last,found?.skills.find(s => s.source === last),picked)
  else if (first && wide.matches) (library?.skills.some(s => s.id === first) ? openKept(first) : openBundled(first))
  else drawDetail()
}
const focusRow = () => ($('rows').querySelector('[aria-current]') ?? $('rows').querySelector('button'))?.focus()

// ---- Changing ----

/** One change, and then how things are. `done` is said when it worked. Returns the code of why it did not. */
async function change(operation,input,done,act) {
  if (changing || !library) return 'busy'
  summaryRequest++
  changing = true
  quiet()
  document.body.setAttribute('data-busy','')
  let refused = null, words = done
  try {
    const result = await ask(operation,{ ...input,revision:library.revision })
    setCount(result.count)
  } catch (error) {
    refused = error.message
    words = error.message === 'stale' ? '技能库刚在别处改过，这一次没有做。' :
      error.refused || host[error.message] ? why(error) : '后台程序中途停了，不知道做完没有。请核对列表。'
  }
  try { acceptLibrary(await readLibrary()) }
  catch (error) { failed = why(error); library = null }
  changing = false
  document.body.removeAttribute('data-busy')
  if (Longe.signal.aborted) return refused
  drawTop()
  drawRows()
  if (refused === 'stale') refreshDetail()
  else if (view?.kind === 'kept' && !refused && ['update','rollback'].includes(operation)) openKept(view.id)
  else drawDetail()
  if (pendingSelection && library) { receiveSelection(); return refused }
  if (library && refused === 'stale') words += '列表已经是现在的样子，再点一次。'
  say(words,{ act:library && !refused && act,stay:!!refused })
  return refused
}

async function take(seen) {
  const refused = await change('import',{ source:seen.source,digest:seen.digest,enable:enabling },
    quoted(seen.name) + (enabling ? '已收进技能库，在工作台输入 / 就能选。' : '已收进技能库，还没有启用。'))
  if (library && refused === 'changed' && view?.kind === 'found' && view.path === seen.source) {
    say(view.expectedDigest ? '报告中的文件夹已变化，没有导入。' : '这个文件夹刚刚又变了，没有导入。这里换成了现在的内容，再看一遍。',{ stay:true })
    openFound(seen.source,view.hint,false,view.expectedDigest)
  }
}
async function compare(skill) {
  const mine = view
  let words, stay = true
  quiet()
  mine.checking = true
  mine.compare = null
  drawDetail()
  try {
    const now = await ask('check',{ id:skill.id })
    if (now.digest === skill.digest && !skill.broken) [words,stay] = [quoted(skill.name) + '和原来的文件夹一样，没有变化。',false]
    else {
      const [before,text] = [skill.broken ? null : mine.text ?? await readText(skill.digest),await readText(now.digest)]
      mine.compare = { now,text,rows:before == null ? null : differences(before,text) }
    }
  } catch (error) {
    words = { gone:'原来的文件夹找不到了。库里的两版不变。',absent:'原来的文件夹里没有 SKILL.md 了。库里的两版不变。' }[error.message] ??
      (error.refused ? '原来文件夹里的新内容收不进来。' + why(error) + '库里的两版不变。' : why(error))
  }
  mine.checking = false
  if (view !== mine) return
  drawDetail()
  if (mine.compare) $('sheet').scrollTop = 0
  if (words) say(words,{ stay })
}
async function update(skill) {
  const { now } = view.compare
  const refused = await change('update',{ id:skill.id,digest:now.digest },skill.broken ? quoted(now.name) + '重新取好了，又能用了。' : quoted(now.name) + '已更新，原来那版留作上一版。')
  if (refused === 'changed' && view?.compare) {
    await compare(skillOf() ?? skill)
    if (view?.compare) say('原来的文件夹刚刚又变了，没有更新。这里是现在的差别，再看一遍。',{ stay:true })
  }
}
const remove = skill => change('remove',{ id:skill.id },quoted(skill.name) + '已移出，工作台里选不到了。',button('恢复',() => restore(skill),'link'))
const restore = skill => change('restore',{ id:skill.id },quoted(skill.name) + (skill.enabled ? '已恢复，在工作台输入 / 就能选。' : '已恢复，还没有启用。'))

// R-10. The workbench can propose a document. Only an explicit click in this page can keep it.
function receiveSelection() {
  if (!pendingSelection || !library || changing || Longe.signal.aborted || document.querySelector('dialog[open]')) return
  const selected = pendingSelection
  pendingSelection = null
  if (selected.action === 'locateSkill') return locateSkill(selected)
  $('filter').value = ''
  tab = 'library'
  enabling = true
  drawTop()
  previewDraft(selected.markdown,true)
}
function previewDraft(markdown,picked) {
  show({ kind:'draft',text:markdown },picked)
  forView(async mine => { mine.seen = await ask('previewDraft',{ markdown }) })
}
function draftSheet() {
  const { seen } = view
  return [heading(seen?.name ?? '工作台草稿',seen?.description),
    el('dl',null,...fact('来源','工作台创建'),...fact('摘要',seen && short(seen.digest))),...contents()]
}
function draftBar() {
  const { seen,text,trouble } = view
  const cancel = button('暂不导入',() => turnTo('library'),'quiet')
  const reason = trouble || (seen?.taken || seen?.known) && refusals[seen.taken ?? seen.known]?.(seen.detail)
  if (!seen || reason) return [el('p',null,reason || '正在检查草稿…'),cancel]
  const add = button('导入到工作台',async () => {
    const refused = await change('importDraft',{ markdown:text,digest:seen.digest,enable:true },quoted(seen.name) + '已导入，在工作台输入 / 就能选。')
    if (!refused && library && view?.text === text) {
      const saved = library.skills.find(s => s.draft && s.digest === seen.digest)
      if (saved) openKept(saved.id)
    }
  },'main','importDraft')
  return [el('p',null,'确认后加入技能库并启用。'),cancel,add]
}

// R-13. Resolve against a fresh scan, then check the exact document again at preview time.
async function locateSkill({ id,digest }) {
  tab = 'discover'
  $('filter').value = ''
  chosen.discover = view = null
  found = null
  drawTop()
  drawRows()
  drawDetail()
  const generation = ++navigation
  if (!await rescan(true) || generation !== navigation || tab !== 'discover' || view) return
  const item = found.skills.find(row => row.id === id && row.documentDigest === digest)
  if (!item) return say('报告中的技能已改变或找不到了，请返回工作台重新审查。',{ stay:true })
  openFound(item.source,item,true,digest)
  $('rows').querySelector('[aria-current]')?.scrollIntoView({ block:'nearest' })
}

// ---- Starting ----

let scanRequest = 0
async function rescan(force = false) {
  const box = $('rescan')
  if (force !== true && box.getAttribute('aria-busy') === 'true') return
  if (force === true) {
    found = scanFailed = null
    drawRows()
  }
  const request = ++scanRequest
  box.setAttribute('aria-busy','true')
  try {
    const [result] = await Promise.all([scan(),loadLocations()])
    if (request !== scanRequest || Longe.signal.aborted) return
    found = result
    scanFailed = null
    return true
  } catch (error) {
    if (request !== scanRequest || Longe.signal.aborted) return
    if (!found) scanFailed = why(error); else say(why(error),{ stay:true })
  } finally {
    if (request === scanRequest && !Longe.signal.aborted) {
      box.setAttribute('aria-busy','false')
      drawRows()
    }
  }
}
// D-127, R-103. Keep non-empty filter/path text in the Host scratchpad so closing never pops a modal.
let filterEpoch = 0, filterSavedEpoch = 0, filterTimer = 0, filterInFlight = null
function markFilterScratch() {
  if (Longe.checking || !Longe.draft) return
  filterEpoch++
  Longe.draft.setDirty?.(!!$('filter').value)
  clearTimeout(filterTimer)
  if (!Longe.signal.aborted) filterTimer = setTimeout(flushFilterScratch, 400)
}
function flushFilterScratch() {
  clearTimeout(filterTimer)
  return filterInFlight ||= persistFilterScratch().finally(() => { filterInFlight = null })
}
async function persistFilterScratch() {
  while (filterSavedEpoch !== filterEpoch) {
    const ep = filterEpoch, filter = $('filter').value
    try {
      if (Longe.signal.aborted) throw new Error('DENIED')
      if (filter) await Longe.draft.write({ kind: 'skills.v1', tab, filter })
      else await Longe.draft.clear()
      filterSavedEpoch = ep
    } catch (err) {
      if (ep === filterEpoch) return { saved: false, hasUnsaved: !!filter, reason: err?.message || 'UNAVAILABLE' }
    }
  }
  Longe.draft?.setDirty?.(false)
  return { saved: true, hasUnsaved: !!$('filter').value }
}

async function start() {
  const beforeLoad = filterEpoch
  quiet()
  failed = null
  drawTop()
  drawRows()
  try {
    const summary = await ask('summary')
    setCount(summary.count)
    if (!library && summary.count === 0) tab = 'discover'
    drawTop()
    acceptLibrary(await readLibrary())
  } catch (error) { failed = why(error); library = null; total = null }
  if (Longe.signal.aborted) return
  if (library && !library.skills.length) tab = 'discover'
  let restoredFilter = ''
  if (!Longe.checking && Longe.draft && beforeLoad === 0) {
    try {
      const saved = await Longe.draft.read()
      if (!Longe.signal.aborted && filterEpoch === beforeLoad && saved?.exists && typeof saved.payload === 'string') {
        const parsed = JSON.parse(saved.payload)
        if (parsed?.kind === 'skills.v1' && typeof parsed.filter === 'string' && parsed.filter) {
          if (parsed.tab === 'library' || parsed.tab === 'discover') tab = parsed.tab
          restoredFilter = parsed.filter
        }
      }
    } catch { /* ignore invalid scratchpad */ }
  }
  if (restoredFilter && !$('filter').value) {
    $('filter').value = restoredFilter
    filterSavedEpoch = filterEpoch
  }
  drawTop()
  drawRows()
  reopen()
  if (pendingSelection && library) return receiveSelection()
  if (tab === 'discover' && library) await rescan()
}

$('field').prepend(icon('search'))
$('rescan').append(icon('refresh'),el('span',null,'重新扫描'))
$('addSkill').onclick = () => {
  turnTo('discover')
  $('filter').focus()
  say('选择下方的技能，或粘贴带有 SKILL.md 的文件夹路径。')
}
$('createSkill').onclick = async () => {
  const item = $('createSkill')
  if (item.disabled || changing) return
  item.disabled = true
  try { await Longe.createSkill() }
  catch (error) { say(error.message === 'UNAVAILABLE' ? '工作台暂不可用。请先在应用管理中启用工作台。' : why(error),{ stay:true }) }
  finally { if (!Longe.signal.aborted) item.disabled = false }
}
$('rescan').onclick = () => rescan()
$('tabLibrary').onclick = () => turnTo('library')
$('tabDiscover').onclick = () => turnTo('discover')
document.querySelector('[role=tablist]').onkeydown = event => {
  if (!['ArrowLeft','ArrowRight'].includes(event.key)) return
  turnTo(tab === 'library' ? 'discover' : 'library')
  $(tab === 'library' ? 'tabLibrary' : 'tabDiscover').focus()
}
$('filter').oninput = () => { drawRows(); markFilterScratch() }
$('filter').onkeydown = event => {
  if (library && event.key === 'Enter' && !event.isComposing && tab === 'discover' && isPath(typed())) openTyped()
  if (event.key === 'ArrowDown') { event.preventDefault(); $('rows').querySelector('.pick')?.focus() }
}
$('rows').onkeydown = event => {
  const step = { ArrowDown:1,ArrowUp:-1 }[event.key], picks = [...$('rows').querySelectorAll('.pick')], at = picks.indexOf(document.activeElement)
  if (!step || at < 0) return
  event.preventDefault()
  ;(picks[at + step] ?? (step < 0 ? $('filter') : picks[at])).focus()
}
$('sheet').onkeydown = event => { if (event.key === 'Escape' && !wide.matches && view) $('back').click() }

document.addEventListener('visibilitychange',refreshLibrary)
window.addEventListener('focus',refreshLibrary)
window.addEventListener('longe:workspace',({ detail }) => {
  const selection = detail.selection
  if (selection?.action === 'previewSkill' && typeof selection.markdown === 'string' ||
      selection?.action === 'locateSkill' && /^[a-f0-9]{64}$/.test(selection.id) && /^[a-f0-9]{64}$/.test(selection.digest)) {
    pendingSelection = selection
    receiveSelection()
  }
  if (detail.active === true) refreshLibrary()
  if (detail.preferences?.theme) document.documentElement.dataset.theme = detail.preferences.theme
})
// This window of it is over. What is written here can still be copied.
Longe.signal.addEventListener('abort',() => { for (const item of document.querySelectorAll('button,input')) item.disabled = true })
Longe.draft?.onFlush(flushFilterScratch)
Longe.ready()
// A copy on trial has no worker to ask (host R-38).
if (!Longe.checking) start()
