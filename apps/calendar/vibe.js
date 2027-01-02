// D-138, Calendar R-8, S-10, A-12.
// Vibe Coding 痕迹前端模块：按自然日读取本机 gh CLI 汇总多账号 GitHub 产出流水账，
// 支持多账号统一命名人物（如 yiqi -> [EanCuznaivy, Yiqi]）、多维即时筛选、24 小时活跃分布与写入日志草稿。
const LongeCalendarVibe = (() => {
  const Almanac = globalThis.LongeAlmanac
  const Controls = globalThis.LongeCalendarControls
  const $ = id => document.getElementById(id)
  const el = (tag, cls, text) => {
    const n = document.createElement(tag)
    if (cls) n.className = cls
    if (text != null) n.textContent = text
    return n
  }

  const LOGIN_RE = /^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,38})$/
  const ALL_SCOPE = '__all__'
  // Host limit for a single query (Calendar R-8). Larger scopes are split by person.
  const MAX_LOGINS_PER_QUERY = 20

  const VIS_OPTIONS = [
    ['all', '全部仓库', '全部仓'],
    ['public', '公开仓库', '公开仓'],
    ['private', '私有仓库', '私有仓']
  ]

  let ctx = null
  let initialized = false
  let active = false
  let opened = false
  let vibeDate = Almanac.todayStr()

  // Host gh CLI probe status
  let ghStatus = null
  // Saved worker config (`vibe-config.json`)
  let configLoaded = false
  let config = { defaultPersonId: null, hideMerges: false, people: [] }
  // Effective selection & filters
  let selectedPersonId = '' // '' = resolve default; ALL_SCOPE = all people; or person.id
  let filterKind = 'all' // all | commit | pr | issue
  let filterLogin = ''
  let filterRepo = ''
  let filterVisibility = 'all'
  let filterHideMerges = false
  let filterQuery = ''

  // Latest raw query response from Host for `(vibeDate, scopeKey)`
  let lastQueryKey = ''
  let lastResult = null
  let lastError = ''
  let loading = false
  let querySeq = 0
  let saveQueue = Promise.resolve()

  // Person editor state
  let editingId = null // null = create new, string = edit existing id
  let editorLogins = []

  // Control setters
  let setVibeDateControl = null
  let setVisControl = null
  let setAccountControl = null
  let placeKinds = null

  function effectivePeople() {
    if (config.people.length > 0) return config.people
    if (ghStatus?.authenticated && ghStatus.activeLogin) {
      return [{ id: 'self', name: ghStatus.activeLogin, isSelf: true, logins: [ghStatus.activeLogin], implicit: true }]
    }
    return []
  }

  function resolveSelection() {
    const list = effectivePeople()
    if (list.length === 0) { selectedPersonId = ''; return }
    if (selectedPersonId === ALL_SCOPE && list.length >= 2) return
    if (selectedPersonId && list.some(p => p.id === selectedPersonId)) return
    if (config.defaultPersonId && list.some(p => p.id === config.defaultPersonId)) {
      selectedPersonId = config.defaultPersonId
      return
    }
    const self = list.find(p => p.isSelf)
    selectedPersonId = (self || list[0]).id
  }

  function scopePeople() {
    const list = effectivePeople()
    if (!list.length) return []
    if (selectedPersonId === ALL_SCOPE) return list
    const found = list.find(p => p.id === selectedPersonId)
    return found ? [found] : [list[0]]
  }

  function currentScopeKey(people) {
    return vibeDate + '|' + people.map(p => `${p.id}:${p.name}:${p.logins.join(',')}`).join(';')
  }

  // The offset in force on the day being read, which differs from today's across a DST change.
  function tzOffsetFor(dateStr) {
    const p = Almanac.parseDateStr(dateStr)
    return -new Date(p.year, p.month - 1, p.day, 12).getTimezoneOffset()
  }

  function batchPeople(people) {
    const batches = []
    let count = Infinity
    for (const p of people) {
      if (count + p.logins.length > MAX_LOGINS_PER_QUERY) { batches.push([]); count = 0 }
      batches[batches.length - 1].push(p)
      count += p.logins.length
    }
    return batches
  }

  function mergeResults(parts) {
    if (parts.length === 1) return parts[0]
    const repos = new Map()
    for (const r of parts.flatMap(p => p.summary?.byRepo || [])) {
      const key = r.repo.toLowerCase()
      const seen = repos.get(key)
      repos.set(key, seen
        ? { ...seen, isPrivate: seen.isPrivate || r.isPrivate, totalItems: seen.totalItems + r.totalItems }
        : { ...r })
    }
    return {
      fetchedAt: parts.map(p => p.fetchedAt || '').sort().at(-1),
      fromCache: parts.every(p => p.fromCache),
      truncated: parts.some(p => p.truncated),
      warnings: [...new Set(parts.flatMap(p => p.warnings || []))],
      accountStatuses: parts.flatMap(p => p.accountStatuses || []),
      items: parts.flatMap(p => p.items || []).sort((a, b) => b.occurredAt.localeCompare(a.occurredAt) || a.id.localeCompare(b.id)),
      summary: {
        byPerson: parts.flatMap(p => p.summary?.byPerson || []),
        byRepo: [...repos.values()].sort((a, b) => b.totalItems - a.totalItems || a.repo.localeCompare(b.repo))
      }
    }
  }

  function shiftDate(dateStr, delta) {
    const p = Almanac.parseDateStr(dateStr)
    const dt = new Date(p.year, p.month - 1, p.day + delta)
    return Almanac.formatDate(dt.getFullYear(), dt.getMonth() + 1, dt.getDate())
  }

  function renderDateHeader() {
    if (setVibeDateControl) setVibeDateControl(vibeDate)
    const info = Almanac.dayInfo(vibeDate)
    $('vibeTodayBtn').hidden = vibeDate === Almanac.todayStr()
    $('vibeDateSub').textContent = info
      ? `${info.weekdayText} · ${info.lunar?.fullLabel || ''}${info.term?.isTermDay ? ' · ' + info.term.name : ''}`
      : vibeDate
  }

  // A probe that timed out or failed says nothing about whether gh is installed or signed in.
  function probeUnclear() {
    return !!ghStatus && !ghStatus.authenticated && (!!ghStatus.probeFailed || (ghStatus.detail || '').includes('超时'))
  }

  function renderGhLine() {
    const line = $('vibeGhLine')
    line.replaceChildren()
    const dot = el('span', 'vibeGhDot')
    let text = '正在检测本机 gh CLI…'
    if (ghStatus) {
      if (probeUnclear()) {
        dot.classList.add('warn')
        text = '未能确认 gh 状态'
      } else if (!ghStatus.installed) {
        dot.classList.add('bad')
        text = '未检测到本机 gh CLI'
      } else if (!ghStatus.authenticated) {
        dot.classList.add('warn')
        text = `gh ${ghStatus.version || ''} 未登录 github.com`
      } else {
        dot.classList.add('ok')
        const extra = (ghStatus.accounts?.length || 0) > 1 ? `（本机共 ${ghStatus.accounts.length} 个登录账号）` : ''
        text = `gh 当前账号：${ghStatus.activeLogin}${extra}`
      }
    }
    line.append(dot, el('span', '', text))
  }

  function personCountsFromLastResult() {
    const map = new Map()
    if (lastResult?.summary?.byPerson) {
      for (const bp of lastResult.summary.byPerson) map.set(bp.personId, bp.totalItems)
    }
    return map
  }

  function renderPeopleList() {
    resolveSelection()
    const list = effectivePeople()
    const box = $('vibePersonList')
    const counts = personCountsFromLastResult()
    const rows = []

    if (list.length >= 2) {
      const wrap = el('div', 'vibePersonRow')
      const btn = el('button', 'vibePersonBtn')
      btn.type = 'button'
      btn.setAttribute('aria-pressed', String(selectedPersonId === ALL_SCOPE))
      const name = el('span', 'vibePersonName')
      name.append(el('span', '', '全部人物'))
      const sub = el('span', 'vibePersonLogins', `共 ${list.length} 人 · 对比当日产出`)
      const total = selectedPersonId === ALL_SCOPE && lastResult ? String(lastResult.items?.length ?? 0) : ''
      const cnt = el('span', 'vibePersonCount', total)
      btn.append(name, sub, cnt)
      btn.onclick = () => selectPerson(ALL_SCOPE)
      wrap.append(btn)
      rows.push(wrap)
    }

    for (const p of list) {
      const wrap = el('div', 'vibePersonRow')
      const btn = el('button', 'vibePersonBtn')
      btn.type = 'button'
      btn.dataset.personId = p.id
      btn.setAttribute('aria-pressed', String(selectedPersonId === p.id))
      const name = el('span', 'vibePersonName')
      name.append(el('span', '', p.name))
      if (p.isSelf) name.append(el('i', 'vibeSelfMark', '我'))
      const sub = el('span', 'vibePersonLogins', p.logins.join(' · '))
      const cVal = counts.has(p.id) ? String(counts.get(p.id)) : ''
      const cnt = el('span', 'vibePersonCount', cVal)
      btn.append(name, sub, cnt)
      btn.onclick = () => selectPerson(p.id)
      wrap.append(btn)

      // Allow editing both persisted people and the implicit default self (saving promotes it into config).
      const acts = el('span', 'vibePersonActs')
      const editBtn = el('button', 'mini')
      editBtn.type = 'button'
      editBtn.setAttribute('aria-label', `编辑 ${p.name}`)
      editBtn.dataset.tip = p.implicit ? '自定义命名或绑定更多账号' : '编辑人物'
      editBtn.append(Controls.icon('edit'))
      editBtn.onclick = e => { e.stopPropagation(); openEditor(p) }
      acts.append(editBtn)
      wrap.append(acts)

      rows.push(wrap)
    }

    if (!rows.length) {
      rows.push(el('p', 'emptyHint', '登录后自动使用本机 gh 账号，也可先手动添加人物。'))
    }
    box.replaceChildren(...rows)
  }

  function rebuildAccountChooser() {
    const scope = scopePeople()
    const allLogins = []
    for (const p of scope) {
      for (const l of p.logins) {
        if (!allLogins.some(x => x.toLowerCase() === l.toLowerCase())) allLogins.push(l)
      }
    }
    const btn = $('vibeAccountFilter')
    if (Controls.isOpen(btn)) Controls.hidePop()
    if (allLogins.length <= 1) {
      filterLogin = ''
      btn.hidden = true
      return
    }
    if (filterLogin && !allLogins.some(x => x.toLowerCase() === filterLogin.toLowerCase())) filterLogin = ''
    btn.hidden = false
    const opts = [['', '全部账号', '全部账号'], ...allLogins.map(l => [l, l, l])]
    // Replace button node cleanly to rebind Controls.chooser with updated options.
    const fresh = btn.cloneNode(true)
    btn.replaceWith(fresh)
    setAccountControl = Controls.chooser(fresh, opts, {
      align: 'start',
      onPick: val => {
        filterLogin = val
        setAccountControl(val)
        renderContent()
      }
    })
    setAccountControl(filterLogin)
  }

  function applyLocalFilters(rawItems) {
    const q = filterQuery.trim().toLowerCase()
    return (rawItems || []).filter(item => {
      if (filterKind !== 'all' && item.kind !== filterKind) return false
      if (filterLogin && item.githubLogin.toLowerCase() !== filterLogin.toLowerCase()) return false
      if (filterRepo && item.repo.toLowerCase() !== filterRepo.toLowerCase()) return false
      if (filterVisibility === 'public' && item.isPrivate) return false
      if (filterVisibility === 'private' && !item.isPrivate) return false
      if (filterHideMerges && item.kind === 'commit' && item.isMergeCommit) return false
      if (q) {
        const hit = (item.title || '').toLowerCase().includes(q) ||
          (item.repo || '').toLowerCase().includes(q) ||
          (item.githubLogin || '').toLowerCase().includes(q) ||
          (item.personName || '').toLowerCase().includes(q) ||
          (item.shortSha || '').toLowerCase().includes(q) ||
          (item.sha || '').toLowerCase().includes(q) ||
          (item.number != null && `#${item.number}`.includes(q))
        if (!hit) return false
      }
      return true
    })
  }

  function computeLocalSummary(items, people) {
    const hourly = new Array(24).fill(0)
    const repos = new Set()
    const byPersonMap = new Map(people.map(p => [p.id, {
      personId: p.id, personName: p.name, total: 0, commits: 0, prs: 0, issues: 0
    }]))
    let commits = 0, prOpened = 0, prMerged = 0, issueOpened = 0, issueClosed = 0, additions = 0, deletions = 0
    for (const item of items) {
      repos.add(item.repo.toLowerCase())
      const hh = parseInt((item.time || '').slice(0, 2), 10)
      if (Number.isInteger(hh) && hh >= 0 && hh < 24) hourly[hh]++
      const actions = item.actions || [item.action]
      if (item.kind === 'commit') commits++
      else if (item.kind === 'pr') {
        if (actions.includes('opened')) prOpened++
        if (actions.includes('merged')) prMerged++
        additions += item.additions || 0
        deletions += item.deletions || 0
      } else if (item.kind === 'issue') {
        if (actions.includes('opened')) issueOpened++
        if (actions.includes('closed')) issueClosed++
      }
      const p = byPersonMap.get(item.personId)
      if (p) {
        p.total++
        if (item.kind === 'commit') p.commits++
        else if (item.kind === 'pr') p.prs++
        else if (item.kind === 'issue') p.issues++
      }
    }
    return {
      commits, prOpened, prMerged, issueOpened, issueClosed, additions, deletions,
      reposCount: repos.size,
      hourly,
      byPerson: [...byPersonMap.values()]
    }
  }

  function renderReposSidebar() {
    const sec = $('vibeReposSec')
    const list = $('vibeRepoList')
    const byRepo = lastResult?.summary?.byRepo || []
    if (!byRepo.length) {
      sec.hidden = true
      if (filterRepo) filterRepo = ''
      return
    }
    sec.hidden = false
    if (filterRepo && !byRepo.some(r => r.repo.toLowerCase() === filterRepo.toLowerCase())) filterRepo = ''
    $('vibeClearRepoBtn').hidden = !filterRepo
    const rows = byRepo.map(r => {
      const btn = el('button', 'vibeRepoBtn')
      btn.type = 'button'
      const on = filterRepo.toLowerCase() === r.repo.toLowerCase()
      btn.setAttribute('aria-pressed', String(on))
      const name = el('span', 'vibeRepoName')
      if (r.isPrivate) name.append(Controls.icon('lock'))
      name.append(el('span', '', r.repo))
      const cnt = el('span', 'vibeRepoCount', String(r.totalItems))
      btn.append(name, cnt)
      btn.onclick = () => {
        filterRepo = on ? '' : r.repo
        renderReposSidebar()
        renderContent()
      }
      return btn
    })
    list.replaceChildren(...rows)
  }

  function badgeInfo(item) {
    if (item.kind === 'commit') return { cls: 'commit', text: item.shortSha || 'commit' }
    const actions = item.actions || [item.action]
    if (item.kind === 'pr') {
      if (actions.includes('merged')) return { cls: 'pr-merged', text: `PR #${item.number}` }
      return { cls: 'pr-opened', text: `PR #${item.number}` }
    }
    if (actions.includes('closed')) return { cls: 'issue-closed', text: `#${item.number}` }
    return { cls: 'issue-opened', text: `#${item.number}` }
  }

  function actionLabel(item) {
    if (item.kind === 'commit') {
      const parts = []
      if (item.isMergeCommit) parts.push('合并提交')
      if (item.sourcePrNumber != null) parts.push(`来自 PR #${item.sourcePrNumber}`)
      return parts.join(' · ')
    }
    const actions = item.actions || [item.action]
    if (item.kind === 'pr') {
      const labels = []
      if (actions.includes('opened')) labels.push(item.isDraft ? '新建草稿' : '新建')
      if (actions.includes('merged')) labels.push('已合并')
      else if (actions.includes('closed')) labels.push('已关闭')
      return labels.join(' · ')
    }
    const labels = []
    if (actions.includes('opened')) labels.push('新建 Issue')
    if (actions.includes('closed')) labels.push('已关闭')
    return labels.join(' · ')
  }

  function renderContent() {
    const scope = scopePeople()
    const titleLabel = selectedPersonId === ALL_SCOPE
      ? '全部人物'
      : scope[0]?.name || 'Vibe Coding 痕迹'
    $('vibeHeading').textContent = `${titleLabel} · ${vibeDate}`

    const metaParts = []
    if (loading) metaParts.push('正在从本机 gh 拉取…')
    else if (lastResult) {
      const fetchedTime = (lastResult.fetchedAt || '').slice(11, 16)
      if (fetchedTime) metaParts.push(`${fetchedTime} 拉取`)
      if (lastResult.fromCache) metaParts.push('缓存')
      if (lastResult.truncated) metaParts.push('记录过多，可能未列全')
    }
    $('vibeMeta').textContent = metaParts.join(' · ')

    $('vibeRefreshBtn').classList.toggle('spinning', loading)
    $('vibeRefreshBtn').disabled = loading || !scope.length

    const hasResult = !!lastResult && !loading
    const rawItems = lastResult?.items || []
    const items = applyLocalFilters(rawItems)
    const multiScope = selectedPersonId === ALL_SCOPE || (scope[0]?.logins?.length || 0) > 1

    $('vibeToDraftBtn').hidden = !hasResult || items.length === 0

    // Warnings bar (partial failures, unknown accounts, rate limits)
    const warnWrap = $('vibeWarnings')
    const warnings = lastResult?.warnings || []
    if (warnings.length > 0 && !loading) {
      warnWrap.hidden = false
      warnWrap.replaceChildren(...warnings.map(w => {
        const row = el('div', 'vibeWarnRow')
        row.append(Controls.icon('warn'), el('span', '', w))
        return row
      }))
    } else {
      warnWrap.hidden = true
      warnWrap.replaceChildren()
    }

    // Pulse & Filters visibility
    const ghUnavailable = ghStatus && (!ghStatus.installed || !ghStatus.authenticated)
    const showControls = !ghUnavailable && scope.length > 0
    $('vibeFilters').hidden = !showControls
    $('vibePulse').hidden = !showControls || !lastResult
    if (showControls) placeKinds?.(true)

    if (showControls && lastResult) {
      const sum = computeLocalSummary(items, scope)
      $('vibeStatCommits').textContent = String(sum.commits)
      $('vibeStatPrs').textContent = String(items.filter(i => i.kind === 'pr').length)
      const prSub = []
      if (sum.prMerged > 0) prSub.push(`合 ${sum.prMerged}`)
      if (sum.additions > 0 || sum.deletions > 0) prSub.push(`+${sum.additions} -${sum.deletions}`)
      $('vibeStatPrSub').textContent = prSub.join(' · ')

      $('vibeStatIssues').textContent = String(items.filter(i => i.kind === 'issue').length)
      const issueSub = []
      if (sum.issueOpened > 0) issueSub.push(`开 ${sum.issueOpened}`)
      if (sum.issueClosed > 0) issueSub.push(`关 ${sum.issueClosed}`)
      $('vibeStatIssueSub').textContent = issueSub.join(' · ')
      $('vibeStatRepos').textContent = String(sum.reposCount)

      // 24-hour pulse bars
      const maxH = Math.max(1, ...sum.hourly)
      const hoursEl = $('vibeHours')
      hoursEl.replaceChildren(...sum.hourly.map((n, h) => {
        const ratio = n / maxH
        const lv = n === 0 ? '' : ratio <= 0.25 ? ' lv1' : ratio <= 0.5 ? ' lv2' : ratio <= 0.75 ? ' lv3' : ' lv4'
        const bar = el('span', 'vibeHourBar' + lv)
        bar.style.height = n === 0 ? '3px' : `${Math.max(22, Math.round(ratio * 100))}%`
        const hh = String(h).padStart(2, '0')
        bar.dataset.tip = `${hh}:00–${hh}:59 · ${n} 条`
        return bar
      }))

      // Multi-person comparison (only when viewing all >= 2 people)
      const cmp = $('vibeCompare')
      if (selectedPersonId === ALL_SCOPE && sum.byPerson.length >= 2) {
        cmp.hidden = false
        const maxP = Math.max(1, ...sum.byPerson.map(p => p.total))
        const sorted = [...sum.byPerson].sort((a, b) => b.total - a.total)
        cmp.replaceChildren(...sorted.map(p => {
          const row = el('button', 'vibeCompRow')
          row.type = 'button'
          const name = el('span', 'vibeCompName', p.personName)
          const track = el('span', 'vibeCompTrack')
          const fill = el('span', 'vibeCompFill')
          fill.style.width = p.total === 0 ? '0%' : `${Math.max(6, Math.round((p.total / maxP) * 100))}%`
          track.append(fill)
          const nums = el('span', 'vibeCompNums', `${p.total} 条 · ${p.commits} 提 / ${p.prs} PR / ${p.issues} 议题`)
          row.append(name, track, nums)
          row.onclick = () => selectPerson(p.personId)
          return row
        }))
      } else {
        cmp.hidden = true
        cmp.replaceChildren()
      }
    }

    // Feed body
    const feed = $('vibeFeed')
    if (loading) {
      feed.replaceChildren(el('div', 'vibeSkelRow'), el('div', 'vibeSkelRow'), el('div', 'vibeSkelRow'))
      return
    }

    if (ghUnavailable) {
      const empty = el('div', 'vibeEmpty')
      const unclear = probeUnclear()
      empty.append(el('b', '', unclear ? '未能确认 gh 状态' : ghStatus.installed ? '本机 gh CLI 尚未登录' : '尚未检测到本机 gh CLI'))
      const desc = el('p')
      if (unclear) desc.textContent = ghStatus.detail || '请稍后重新检测。'
      else if (ghStatus.installed) {
        desc.append('在终端运行 ', el('code', '', 'gh auth login'), ' 登录 github.com 后，即可按本机权限统计公有与私有仓库的当日流水账。')
      } else {
        desc.append('先安装 GitHub CLI 并运行 ', el('code', '', 'gh auth login'), '，Longe 会直接复用本机 gh 权限且不读取令牌。')
      }
      const acts = el('div', 'vibeEmptyActs')
      const retry = el('button', 'btn primary', '重新检测')
      retry.type = 'button'
      retry.onclick = () => void bootAndLoad(true)
      acts.append(retry)
      empty.append(desc, acts)
      feed.replaceChildren(empty)
      return
    }

    if (!scope.length) {
      const empty = el('div', 'vibeEmpty')
      empty.append(el('b', '', '还没有追踪的 GitHub 账号'), el('p', '', '点左侧「添加人物」，可把自己的多个账号归并到同一名称下，或添加想关注的开发者。'))
      feed.replaceChildren(empty)
      return
    }

    if (!lastResult) {
      const empty = el('div', 'vibeEmpty')
      if (lastError) {
        const acts = el('div', 'vibeEmptyActs')
        const retry = el('button', 'btn primary', '重试')
        retry.type = 'button'
        retry.onclick = () => void runQuery({ forceRefresh: false })
        acts.append(retry)
        empty.append(el('b', '', `没能读取 ${vibeDate} 的 GitHub 痕迹`), el('p', '', lastError), acts)
      }
      feed.replaceChildren(...(lastError ? [empty] : []))
      return
    }

    if (!items.length) {
      const incomplete = warnings.length > 0 || lastResult.truncated || (lastResult.accountStatuses || []).some(s => s.status !== 'ok')
      const hasActiveFilter = filterKind !== 'all' || !!filterLogin || !!filterRepo || filterVisibility !== 'all' || filterHideMerges || !!filterQuery.trim()
      const empty = el('div', 'vibeEmpty')
      if (rawItems.length > 0 && hasActiveFilter) {
        empty.append(el('b', '', '当前筛选条件下没有记录'), el('p', '', `这一天共有 ${rawItems.length} 条痕迹，放宽筛选条件即可查看。`))
        const acts = el('div', 'vibeEmptyActs')
        const clearBtn = el('button', 'btn', '清空筛选')
        clearBtn.type = 'button'
        clearBtn.onclick = clearAllFilters
        acts.append(clearBtn)
        empty.append(acts)
      } else {
        // Zero items next to a failure is not evidence of a quiet day (R-8).
        if (incomplete) empty.append(el('b', '', `没能读全 ${vibeDate} 的 GitHub 痕迹`), el('p', '', '部分查询没有成功，不能据此判断当天没有产出。'))
        else empty.append(el('b', '', `${vibeDate} 暂无 GitHub 痕迹`), el('p', '', '当天没有检测到符合条件的新建 Issue/PR、合并 PR 或提交记录。'))
        const acts = el('div', 'vibeEmptyActs')
        const prevBtn = el('button', 'btn quiet', '看前一天')
        prevBtn.type = 'button'
        prevBtn.onclick = () => void setVibeDate(shiftDate(vibeDate, -1))
        const refBtn = el('button', 'btn', '强制刷新')
        refBtn.type = 'button'
        refBtn.onclick = () => void bootAndLoad(true)
        acts.append(prevBtn, refBtn)
        empty.append(acts)
      }
      feed.replaceChildren(empty)
      return
    }

    feed.replaceChildren(...items.map(item => {
      const row = el('button', 'vibeRow')
      row.type = 'button'
      const badge = badgeInfo(item)
      const badgeEl = el('span', 'vibeBadge ' + badge.cls, badge.text)

      const main = el('span', 'vibeRowMain')
      main.append(el('span', 'vibeRowTitle', item.title || '(无标题)'))

      const sub = el('span', 'vibeRowSub')
      const repoSpan = el('span', 'vibeRowRepo')
      if (item.isPrivate) repoSpan.append(Controls.icon('lock'))
      repoSpan.append(el('span', '', item.repo))
      sub.append(repoSpan)

      const actText = actionLabel(item)
      if (actText) sub.append(el('span', 'vibeTag', actText))

      if (item.kind === 'pr' && (item.additions != null || item.deletions != null)) {
        const diff = el('span', 'vibeDiff')
        diff.append(el('span', 'add', `+${item.additions ?? 0}`), ' ', el('span', 'del', `-${item.deletions ?? 0}`))
        sub.append(diff)
      }

      if (multiScope) {
        const who = selectedPersonId !== ALL_SCOPE
          ? item.githubLogin
          : (item.personName.toLowerCase() === item.githubLogin.toLowerCase()
            ? item.githubLogin
            : `${item.personName} (${item.githubLogin})`)
        sub.append(el('span', 'vibeTag', who))
      }

      main.append(sub)

      const right = el('span', 'vibeRowRight')
      right.append(el('time', '', item.time || ''), Controls.icon('jump'))

      row.append(badgeEl, main, right)
      row.onclick = () => {
        if (item.url && typeof window.Longe.calendarOpenGithubUrl === 'function') {
          void window.Longe.calendarOpenGithubUrl(item.url).catch(err => ctx.setStatus(ctx.explainError(err), 'error'))
        }
      }
      return row
    }))
  }

  function clearAllFilters() {
    filterKind = 'all'
    filterLogin = ''
    filterRepo = ''
    filterVisibility = 'all'
    filterHideMerges = false
    filterQuery = ''
    $('vibeHideMerges').checked = false
    $('vibeFilterInput').value = ''
    $('vibeFilterClearBtn').hidden = true
    setVisControl?.('all')
    setAccountControl?.('')
    for (const b of $('vibeKindSeg').querySelectorAll('button')) {
      b.setAttribute('aria-pressed', String(b.dataset.kind === 'all'))
    }
    placeKinds?.()
    renderReposSidebar()
    renderContent()
  }

  async function selectPerson(id) {
    if (selectedPersonId === id) return
    selectedPersonId = id
    filterLogin = ''
    filterRepo = ''
    renderPeopleList()
    rebuildAccountChooser()
    await runQuery({ forceRefresh: false })
  }

  async function setVibeDate(dateStr) {
    if (!/^(20\d{2})-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$/.test(dateStr)) return
    vibeDate = dateStr
    filterRepo = ''
    renderDateHeader()
    await runQuery({ forceRefresh: false })
  }

  function toConfig(res) {
    return {
      defaultPersonId: res.defaultPersonId || null,
      hideMerges: !!res.hideMerges,
      people: Array.isArray(res.people) ? res.people : []
    }
  }

  function samePeople(a, b) {
    const shape = c => JSON.stringify([c.defaultPersonId, c.people.map(p => [p.id, p.name, !!p.isSelf, p.logins])])
    return shape(a) === shape(b)
  }

  async function loadConfig() {
    try {
      // Reading must not advance the calendar's own revision: that is how it notices outside changes.
      config = toConfig(await ctx.ask('getVibeConfig', {}))
      filterHideMerges = config.hideMerges
      $('vibeHideMerges').checked = filterHideMerges
      configLoaded = true
    } catch (err) {
      ctx.setStatus(ctx.explainError(err), 'error')
    }
  }

  async function loadStatus() {
    if (typeof window.Longe.calendarVibeStatus !== 'function') {
      ghStatus = { installed: false, authenticated: false, activeLogin: null, accounts: [], detail: '当前宿主版本不支持 Vibe 痕迹接口。' }
      return
    }
    try {
      ghStatus = await window.Longe.calendarVibeStatus()
    } catch (err) {
      ghStatus = { installed: false, authenticated: false, activeLogin: null, accounts: [], detail: ctx.explainError(err), probeFailed: true }
    }
  }

  async function runQuery({ forceRefresh = false } = {}) {
    // Every call supersedes the one in flight, including calls answered from what is already shown.
    const seq = ++querySeq
    loading = false
    lastError = ''
    resolveSelection()
    const people = scopePeople()
    const scopeKey = currentScopeKey(people)
    // Never show one day's or person's result under another's heading.
    if (lastQueryKey !== scopeKey) lastResult = null
    renderPeopleList()
    rebuildAccountChooser()

    if (!ghStatus?.installed || !ghStatus?.authenticated || !people.length) {
      lastResult = null
      lastQueryKey = ''
      renderReposSidebar()
      renderContent()
      return
    }

    if (!forceRefresh && lastResult && lastQueryKey === scopeKey) {
      renderReposSidebar()
      renderContent()
      return
    }

    if (typeof window.Longe.calendarVibeQuery !== 'function') return
    loading = true
    renderContent()

    try {
      const date = vibeDate
      const parts = []
      for (const batch of batchPeople(people)) {
        parts.push(await window.Longe.calendarVibeQuery({
          date,
          tzOffsetMinutes: tzOffsetFor(date),
          people: batch.map(p => ({ id: p.id, name: p.name, logins: p.logins })),
          forceRefresh,
          includePrBranchCommits: true
        }))
        if (seq !== querySeq) return
      }
      lastResult = mergeResults(parts)
      lastQueryKey = scopeKey
      loading = false
      renderPeopleList()
      renderReposSidebar()
      renderContent()
      if (forceRefresh && active) ctx.setStatus('已刷新 GitHub 流水账', 'ok')
    } catch (err) {
      if (seq !== querySeq) return
      loading = false
      lastError = ctx.explainError(err)
      if (active) ctx.setStatus(lastError, 'error')
      renderReposSidebar()
      renderContent()
    }
  }

  async function bootAndLoad(forceStatus = false) {
    if (forceStatus) { loading = true; renderContent() }
    if (!configLoaded) await loadConfig()
    if (!ghStatus || forceStatus) await loadStatus()
    renderDateHeader()
    renderGhLine()
    resolveSelection()
    renderPeopleList()
    rebuildAccountChooser()
    await runQuery({ forceRefresh: forceStatus })
  }

  // ---- Person Editor ----

  function showEditorError(msg) {
    const err = $('vibeEditorErr')
    err.textContent = msg || ''
    err.hidden = !msg
  }

  function renderEditorChips() {
    const chips = $('vibeLoginChips')
    chips.replaceChildren(...editorLogins.map(login => {
      const chip = el('span', 'vibeChip')
      chip.append(el('span', '', login))
      const rm = el('button', 'mini')
      rm.type = 'button'
      rm.setAttribute('aria-label', `移除账号 ${login}`)
      rm.append(Controls.icon('close'))
      rm.onclick = () => {
        editorLogins = editorLogins.filter(x => x.toLowerCase() !== login.toLowerCase())
        renderEditorChips()
        renderLocalSuggestions()
      }
      chip.append(rm)
      return chip
    }))
  }

  function renderLocalSuggestions() {
    const wrap = $('vibeLocalSuggestions')
    const accounts = (ghStatus?.accounts || []).map(a => a.login)
      .filter(l => !editorLogins.some(x => x.toLowerCase() === l.toLowerCase()))
    if (!accounts.length) {
      wrap.hidden = true
      wrap.replaceChildren()
      return
    }
    wrap.hidden = false
    wrap.replaceChildren(el('span', '', '本机 gh：'), ...accounts.map(l => {
      const b = el('button', 'vibeSuggestBtn', '+ ' + l)
      b.type = 'button'
      b.onclick = () => { addLoginToken(l); $('vibeLoginInput').focus() }
      return b
    }))
  }

  function addLoginToken(raw) {
    showEditorError('')
    const tokens = String(raw || '').split(/[\s,，;；]+/).map(s => s.trim()).filter(Boolean)
    if (!tokens.length) return true
    for (const token of tokens) {
      if (!LOGIN_RE.test(token)) {
        showEditorError(`GitHub 账号「${token}」格式无效（仅限字母、数字与连字符）。`)
        return false
      }
      if (editorLogins.some(x => x.toLowerCase() === token.toLowerCase())) continue
      if (editorLogins.length >= 10) {
        showEditorError('单个人物最多绑定 10 个 GitHub 账号。')
        return false
      }
      editorLogins.push(token)
    }
    renderEditorChips()
    renderLocalSuggestions()
    return true
  }

  function openEditor(person = null) {
    editingId = person && !person.implicit ? person.id : null
    editorLogins = person ? [...person.logins] : []
    $('vibeEditorTitle').textContent = person ? (person.implicit ? '自定义本人与账号组' : `编辑「${person.name}」`) : '添加追踪人物'
    $('vibePersonNameInput').value = person ? person.name : ''
    $('vibeLoginInput').value = ''
    $('vibePersonSelfCheck').checked = person ? !!person.isSelf : effectivePeople().every(p => !p.isSelf)
    $('vibeEditorDeleteBtn').hidden = !editingId
    showEditorError('')
    renderEditorChips()
    renderLocalSuggestions()
    $('vibePersonEditor').hidden = false
    $('vibePersonNameInput').focus()
  }

  function closeEditor() {
    $('vibePersonEditor').hidden = true
    editingId = null
    editorLogins = []
    showEditorError('')
  }

  async function savePersonEditor() {
    const pendingInput = $('vibeLoginInput').value.trim()
    if (pendingInput) {
      if (!addLoginToken(pendingInput)) return
      $('vibeLoginInput').value = ''
    }
    if (!editorLogins.length) {
      showEditorError('请至少输入 1 个 GitHub 账号。')
      $('vibeLoginInput').focus()
      return
    }
    const name = $('vibePersonNameInput').value.trim() || editorLogins[0]
    const isSelf = $('vibePersonSelfCheck').checked

    const nextPeople = config.people.map(p => ({
      id: p.id,
      name: p.name,
      isSelf: isSelf ? false : !!p.isSelf,
      logins: [...p.logins]
    }))

    // Keep implicit local gh self when user's first saved entry is another person.
    if (nextPeople.length === 0 && !editingId && !isSelf && ghStatus?.authenticated && ghStatus.activeLogin &&
      !editorLogins.some(x => x.toLowerCase() === ghStatus.activeLogin.toLowerCase())) {
      nextPeople.push({
        id: 'p_self',
        name: ghStatus.activeLogin,
        isSelf: true,
        logins: [ghStatus.activeLogin]
      })
    }

    let targetId = editingId
    if (editingId) {
      const idx = nextPeople.findIndex(p => p.id === editingId)
      if (idx >= 0) nextPeople[idx] = { id: editingId, name, isSelf, logins: [...editorLogins] }
    } else {
      targetId = isSelf && !nextPeople.some(p => p.id === 'p_self')
        ? 'p_self'
        : 'p_' + Date.now().toString(36) + '_' + Math.random().toString(36).slice(2, 6)
      nextPeople.push({ id: targetId, name, isSelf, logins: [...editorLogins] })
    }

    const nextDefault = isSelf ? targetId : (config.defaultPersonId || (nextPeople.find(p => p.isSelf)?.id ?? null))
    await persistConfig(nextPeople, nextDefault, { closeAfter: true, selectId: targetId })
  }

  async function deleteEditingPerson() {
    if (!editingId) return
    const nextPeople = config.people.filter(p => p.id !== editingId)
    const nextDefault = config.defaultPersonId === editingId ? null : config.defaultPersonId
    await persistConfig(nextPeople, nextDefault, { closeAfter: true, selectId: '' })
  }

  function persistConfig(nextPeople, nextDefaultId, { closeAfter = false, selectId = '' } = {}) {
    const run = async () => {
      try {
        const peoplePayload = nextPeople ?? config.people
        const defaultPayload = nextPeople ? (nextDefaultId || null) : config.defaultPersonId
        // The calendar's revision moves with every event and journal edit, so read the current one and
        // only refuse when the people themselves changed elsewhere.
        const current = await ctx.ask('getVibeConfig', {})
        if (!samePeople(toConfig(current), config)) throw new Error('STALE')
        const res = await ctx.ask('saveVibeConfig', {
          revision: current.revision,
          defaultPersonId: defaultPayload,
          hideMerges: filterHideMerges,
          people: peoplePayload
        })
        if (ctx.getRevision() === current.revision) ctx.setRevision(res.revision)
        config = toConfig(res)
        if (closeAfter) {
          const savedMatch = selectId ? config.people.find(p => p.id === selectId) : null
          if (savedMatch) selectedPersonId = savedMatch.id
          else { selectedPersonId = ''; resolveSelection() }
          closeEditor()
          ctx.setStatus('已保存人物配置', 'ok')
          lastQueryKey = ''
          renderPeopleList()
          rebuildAccountChooser()
          await runQuery({ forceRefresh: false })
        }
      } catch (err) {
        const msg = err?.detail || ctx.explainError(err)
        if (closeAfter) showEditorError(msg)
        else ctx.setStatus(msg, 'error')
        if (err?.message === 'STALE') {
          await loadConfig()
          renderPeopleList()
          rebuildAccountChooser()
          renderContent()
        }
      }
    }
    saveQueue = saveQueue.then(run, run)
    return saveQueue
  }

  async function pushFeedToJournalDraft() {
    const items = applyLocalFilters(lastResult?.items || [])
    if (!items.length) return
    const scope = scopePeople()
    const titleLabel = selectedPersonId === ALL_SCOPE ? '全部人物' : (scope[0]?.name || '')
    const lines = [`【Vibe Coding 痕迹 · ${titleLabel}】`]
    const prs = items.filter(i => i.kind === 'pr')
    const issues = items.filter(i => i.kind === 'issue')
    const commits = items.filter(i => i.kind === 'commit')
    if (prs.length) {
      lines.push(`PR（${prs.length}）：`)
      for (const p of prs) lines.push(`- [${p.time}] ${p.repo}#${p.number} ${p.title}（${actionLabel(p)}）`)
    }
    if (issues.length) {
      lines.push(`Issue（${issues.length}）：`)
      for (const i of issues) lines.push(`- [${i.time}] ${i.repo}#${i.number} ${i.title}（${actionLabel(i)}）`)
    }
    if (commits.length) {
      lines.push(`提交（${commits.length}）：`)
      for (const c of commits.slice(0, 30)) lines.push(`- [${c.time}] ${c.repo} ${c.shortSha} ${c.title}`)
      if (commits.length > 30) lines.push(`- …其余 ${commits.length - 30} 条提交`)
    }
    await ctx.appendToDraft(vibeDate, lines.join('\n'))
  }

  function wireDom() {
    setVibeDateControl = Controls.dateField($('vibeDateBtn'), d => void setVibeDate(d), { compact: true })
    setVisControl = Controls.chooser($('vibeVisFilter'), VIS_OPTIONS, {
      align: 'start',
      onPick: val => {
        filterVisibility = val
        setVisControl(val)
        renderContent()
      }
    })
    setVisControl('all')

    placeKinds = Controls.glide($('vibeKindSeg'), () => $('vibeKindSeg').querySelector('[aria-pressed="true"]'))
    for (const btn of $('vibeKindSeg').querySelectorAll('button')) {
      btn.onclick = () => {
        filterKind = btn.dataset.kind || 'all'
        for (const b of $('vibeKindSeg').querySelectorAll('button')) {
          b.setAttribute('aria-pressed', String(b === btn))
        }
        placeKinds()
        renderContent()
      }
    }

    $('vibeTodayBtn').onclick = () => void setVibeDate(Almanac.todayStr())
    $('vibePrevDayBtn').onclick = () => void setVibeDate(shiftDate(vibeDate, -1))
    $('vibeNextDayBtn').onclick = () => void setVibeDate(shiftDate(vibeDate, 1))
    $('vibeRefreshBtn').onclick = () => void bootAndLoad(true)
    $('vibeToDraftBtn').onclick = () => void pushFeedToJournalDraft()
    $('vibeClearRepoBtn').onclick = () => { filterRepo = ''; renderReposSidebar(); renderContent() }

    $('vibeHideMerges').onchange = () => {
      filterHideMerges = $('vibeHideMerges').checked
      renderContent()
      if (config.people.length > 0) void persistConfig(null, null, { closeAfter: false })
    }

    $('vibeFilterInput').oninput = () => {
      filterQuery = $('vibeFilterInput').value
      $('vibeFilterClearBtn').hidden = !filterQuery
      renderContent()
    }
    $('vibeFilterClearBtn').onclick = () => {
      filterQuery = ''
      $('vibeFilterInput').value = ''
      $('vibeFilterClearBtn').hidden = true
      renderContent()
      $('vibeFilterInput').focus()
    }

    $('vibeAddPersonBtn').onclick = () => openEditor(null)
    $('vibeEditorCloseBtn').onclick = closeEditor
    $('vibeEditorCancelBtn').onclick = closeEditor
    $('vibeEditorSaveBtn').onclick = () => void savePersonEditor()
    $('vibeEditorDeleteBtn').onclick = () => void deleteEditingPerson()

    $('vibeLoginInput').addEventListener('keydown', e => {
      if (e.isComposing) return
      if (e.key === 'Enter' || e.key === ',' || e.key === '，') {
        e.preventDefault()
        if (addLoginToken($('vibeLoginInput').value)) $('vibeLoginInput').value = ''
      } else if (e.key === 'Backspace' && !$('vibeLoginInput').value && editorLogins.length) {
        editorLogins.pop()
        renderEditorChips()
        renderLocalSuggestions()
      }
    })
    $('vibeLoginBox').onclick = e => {
      if (!e.target.closest('button')) $('vibeLoginInput').focus()
    }
    $('vibePersonNameInput').addEventListener('keydown', e => {
      if (e.key === 'Enter' && !e.isComposing) {
        e.preventDefault()
        $('vibeLoginInput').focus()
      }
    })
  }

  function init(context) {
    if (initialized) return
    ctx = context
    initialized = true
    vibeDate = ctx.getSelectedDate() || Almanac.todayStr()
    wireDom()
    renderDateHeader()
  }

  function activate() {
    if (!initialized) return
    active = true
    const calDate = ctx.getSelectedDate()
    // Later calendar selections arrive through syncDate; returning must not undo the day picked here.
    if (calDate && !opened) vibeDate = calDate
    opened = true
    renderDateHeader()
    void bootAndLoad(false)
  }

  function deactivate() {
    active = false
  }

  function syncDate(dateStr) {
    if (!dateStr || dateStr === vibeDate) return
    vibeDate = dateStr
    if (active) {
      filterRepo = ''
      renderDateHeader()
      void runQuery({ forceRefresh: false })
    }
  }

  function onExternalRevision() {
    configLoaded = false
    if (active) void bootAndLoad(false)
  }

  return Object.freeze({ init, activate, deactivate, syncDate, onExternalRevision })
})()
globalThis.LongeCalendarVibe = LongeCalendarVibe
