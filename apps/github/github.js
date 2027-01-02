(() => {
  'use strict'

  const Longe = window.Longe
  const Sanitizer = globalThis.LongeFragmentSanitizer
  const DEST = 'github-api'
  const SLOT = 'github'

  const $ = id => document.getElementById(id)
  const el = (tag, text, cls) => {
    const n = document.createElement(tag)
    if (text != null) n.textContent = text
    if (cls) n.className = cls
    return n
  }

  let account = { available: false, displayName: null, scopes: [] }
  let activeView = 'inbox'
  let inboxFilter = 'review'
  let inboxItems = []
  let currentItem = null
  let currentEtag = null
  let uiPrefs = { mergeHintDismissed: false }
  let draftTimer = 0
  let pendingExternalUrl = ''

  function setStatus(text) {
    $('statusText').textContent = text
  }

  function showPartialBanner(msg) {
    const b = $('partialBanner')
    if (!msg) { b.hidden = true; b.replaceChildren(); return }
    b.hidden = false
    b.replaceChildren(el('span', msg))
  }

  function updateRateLimit(headers) {
    if (!headers) return
    const rem = headers['x-ratelimit-remaining']
    const lim = headers['x-ratelimit-limit']
    const pill = $('rateLimitBadge')
    if (rem != null && lim != null) {
      pill.textContent = `额度 ${rem}/${lim}`
      pill.hidden = false
    }
  }

  function renderSafeContent(container, markdown, rawHtml = null) {
    container.replaceChildren()
    if (rawHtml && String(rawHtml).trim()) {
      container.append(Sanitizer.sanitizeGitHubFragment(String(rawHtml), document, DOMParser))
      return
    }
    if (!markdown || !String(markdown).trim()) {
      container.append(el('p', '（无正文内容）', 'ghSubtle'))
      return
    }
    const frag = Sanitizer.renderGitHubMarkdown(String(markdown), document, DOMParser)
    container.append(frag)
  }

  // External link click handler: NEVER auto-navigates, displays validated full hostname + copy action.
  document.addEventListener('click', ev => {
    const btn = ev.target?.closest?.('.gh-ext-link, .gh-ext-img')
    if (!btn) return
    const url = btn.getAttribute('data-external-url')
    if (!url) return
    pendingExternalUrl = url
    $('externalUrlText').textContent = '外链地址：' + url
    $('externalUrlToast').hidden = false
  })

  $('copyExternalUrlBtn').onclick = async () => {
    if (!pendingExternalUrl) return
    try { await navigator.clipboard?.writeText(pendingExternalUrl) } catch {}
    setStatus('已复制外链地址')
  }
  $('closeExternalUrlBtn').onclick = () => { $('externalUrlToast').hidden = true }

  function switchView(name) {
    activeView = name
    for (const tab of document.querySelectorAll('.ghNavTab')) {
      const on = tab.dataset.view === name
      tab.classList.toggle('active', on)
      tab.setAttribute('aria-selected', on ? 'true' : 'false')
    }
    $('viewInbox').hidden = name !== 'inbox'
    $('viewReview').hidden = name !== 'review'
    $('viewActivity').hidden = name !== 'activity'
  }

  for (const tab of document.querySelectorAll('.ghNavTab')) {
    tab.onclick = () => switchView(tab.dataset.view)
  }

  for (const btn of document.querySelectorAll('.ghFilterBtn')) {
    btn.onclick = () => {
      inboxFilter = btn.dataset.inboxFilter
      for (const b of document.querySelectorAll('.ghFilterBtn'))
        b.classList.toggle('active', b === btn)
      renderInbox()
    }
  }

  // ---- Account & Pending Unknown Outcomes ----

  async function refreshAccountState() {
    try {
      account = await Longe.accountStatus(SLOT)
    } catch {
      account = { available: false, displayName: null, scopes: [] }
    }
    const badge = $('accountBadge')
    if (account.available) {
      badge.textContent = account.displayName || '已登录'
      badge.classList.add('active')
      $('signedOutGate').hidden = true
      $('mainWorkspace').hidden = false
      $('refreshBtn').disabled = false
      $('newIssueToggleBtn').disabled = false
      const idText = `将以 ${account.displayName || '当前 GitHub 账户'} 身份发送`
      $('composerIdentityNote').textContent = idText
      $('newIssueIdentityNote').textContent = idText
    } else {
      badge.textContent = '未登录'
      badge.classList.remove('active')
      $('signedOutGate').hidden = false
      $('mainWorkspace').hidden = true
      $('refreshBtn').disabled = true
      $('newIssueToggleBtn').disabled = true
      setStatus('请在「设置 → 账户」中登录 GitHub')
    }
    return account.available
  }

  async function refreshUnknownOutcomes() {
    const banner = $('unknownOutcomeBanner')
    if (!account.available) { banner.hidden = true; return }
    try {
      const pending = await Longe.githubPending()
      const unknowns = pending?.unknownOutcomes || []
      if (!unknowns.length) {
        banner.hidden = true
        banner.replaceChildren()
        return
      }
      const latest = unknowns[0]
      banner.hidden = false
      banner.replaceChildren()
      const msg = latest.state === 'notFoundUncertain'
        ? `上次 ${latest.action}（${latest.owner}/${latest.repo}${latest.number ? '#' + latest.number : ''}）：没有查到，可能仍会出现；草稿已保留，由你决定是否重发。`
        : `上次 ${latest.action}（${latest.owner}/${latest.repo}${latest.number ? '#' + latest.number : ''}）结果不明，已阻止自动重发，请先只读核对一次。`
      banner.append(el('span', msg))
      const checkBtn = el('button', '立即只读核对', 'ghBtn')
      checkBtn.type = 'button'
      checkBtn.dataset.reconcileId = latest.recordId
      checkBtn.onclick = async () => {
        checkBtn.disabled = true
        try {
          const res = await Longe.githubReconcile(latest.recordId)
          setStatus(res.message || '已完成只读核对')
          if (res.phase === 'settled' && currentItem &&
              currentItem.owner === latest.owner && currentItem.repo === latest.repo && currentItem.number === latest.number) {
            await clearDraftFor(draftKeyFor(currentItem))
            $('revDraftInput').value = ''
          }
          await refreshUnknownOutcomes()
        } catch (err) {
          setStatus(err?.detail || err?.message || '只读核对失败')
        } finally {
          checkBtn.disabled = false
        }
      }
      banner.append(checkBtn)
    } catch {
      banner.hidden = true
    }
  }

  // ---- Inbox (GraphQL Read-Only Queries + Partial Error Handling + Worker Cache) ----

  function normalizeSearchNodes(nodes, category) {
    if (!Array.isArray(nodes)) return []
    const out = []
    for (const n of nodes) {
      if (!n || !n.number || !n.repository?.nameWithOwner) continue
      const [owner, repo] = String(n.repository.nameWithOwner).split('/')
      if (!owner || !repo) continue
      const isPr = Object.hasOwn(n, 'headRefOid') || Object.hasOwn(n, 'merged')
      const vis = n.repository.visibility
        ? String(n.repository.visibility).toLowerCase()
        : (n.repository.isPrivate ? 'private' : 'public')
      out.push({
        category,
        owner,
        repo,
        kind: isPr ? 'pull' : 'issues',
        number: n.number,
        title: n.title || '',
        state: String(n.merged ? 'merged' : (n.state || 'open')).toLowerCase(),
        author: n.author?.login || '',
        visibility: vis,
        updatedAt: n.updatedAt || '',
        headSha: n.headRefOid || '',
        labels: (n.labels?.nodes || []).map(l => l?.name).filter(Boolean),
        unread: true
      })
    }
    return out
  }

  async function syncInbox() {
    if (!account.available) return
    setStatus('正在同步收件箱…')
    showPartialBanner('')
    const partialErrors = []
    const combined = []

    // Check /user/installations for 0-installation onboarding notice
    try {
      const inst = await Longe.request(DEST, { path: '/user/installations', method: 'GET', account: SLOT })
      updateRateLimit(inst.headers)
      if (inst.status === 200) {
        const parsed = JSON.parse(inst.body || '{}')
        $('zeroInstallBanner').hidden = (parsed.total_count ?? 1) > 0
      }
    } catch {}

    const queries = [
      ['inbox-review-requested', 'review', 'is:open is:pr review-requested:@me'],
      ['inbox-authored', 'authored', 'is:open author:@me'],
      ['inbox-mentioned', 'mentioned', 'is:open involves:@me']
    ]

    for (const [queryId, cat, q] of queries) {
      try {
        const res = await Longe.request(DEST, {
          path: '/graphql',
          method: 'POST',
          account: SLOT,
          queryId,
          variables: { q, first: 25 }
        })
        updateRateLimit(res.headers)
        const parsed = JSON.parse(res.body || '{}')
        if (Array.isArray(parsed.errors) && parsed.errors.length) {
          partialErrors.push(...parsed.errors.map(e => e?.message || '部分数据受限'))
        }
        combined.push(...normalizeSearchNodes(parsed.data?.search?.nodes, cat))
      } catch (err) {
        partialErrors.push(err?.detail || err?.message || `读取 ${cat} 失败`)
      }
    }

    if (partialErrors.length) {
      showPartialBanner('部分仓库或查询返回受限提示（已展示其余可用条目）：' + partialErrors[0])
    }

    inboxItems = combined
    renderInbox()

    try {
      await Longe.worker('saveInbox', {
        fetchedAt: new Date().toISOString(),
        accountLogin: account.displayName || '',
        items: inboxItems
      })
    } catch {}

    setStatus(`收件箱已更新（${inboxItems.length} 条）`)
  }

  function renderInbox() {
    const counts = { review: 0, authored: 0, mentioned: 0 }
    for (const it of inboxItems) {
      if (Object.hasOwn(counts, it.category)) counts[it.category]++
    }
    $('cntReview').textContent = String(counts.review)
    $('cntAuthored').textContent = String(counts.authored)
    $('cntMentioned').textContent = String(counts.mentioned)

    const list = $('inboxList')
    list.replaceChildren()
    const visible = inboxItems.filter(it => it.category === inboxFilter)
    $('inboxEmpty').hidden = visible.length > 0
    list.hidden = visible.length === 0

    for (const it of visible) {
      const btn = el('button', null, 'ghListItem')
      btn.type = 'button'
      btn.dataset.itemRef = `${it.owner}/${it.repo}/${it.kind}/${it.number}`
      const main = el('div', null, 'ghItemMain')
      main.append(el('span', it.title || `${it.owner}/${it.repo}#${it.number}`, 'ghItemTitle'))
      const sub = el('div', null, 'ghItemSub')
      sub.append(
        el('span', `${it.owner}/${it.repo}#${it.number}`, 'ghMono'),
        el('span', it.kind === 'pull' ? 'PR' : 'Issue', 'ghPill quiet'),
        el('span', it.visibility === 'public' ? '公开' : '私有/受限', 'ghPill quiet')
      )
      if (it.author) sub.append(el('span', '@' + it.author))
      for (const lbl of (it.labels || []).slice(0, 4)) sub.append(el('span', lbl, 'ghTagChip'))
      main.append(sub)
      const pill = el('span', it.state === 'merged' ? '已合并' : it.state === 'closed' ? '已关闭' : '打开', 'ghPill ' + it.state)
      btn.append(main, pill)
      btn.onclick = () => openItem(it.owner, it.repo, it.kind, it.number)
      list.append(btn)
    }
  }

  // ---- Focused Review View (ETag 304, Sanitized Markdown, Collapsible Diff, Drafts, Actions) ----

  function draftKeyFor(item) {
    return `${item.owner}/${item.repo}/${item.kind}/${item.number}`
  }

  async function loadDraftFor(targetKey) {
    try {
      const res = await Longe.worker('getDraft', { targetKey })
      if (res?.found && res.draft?.body) {
        $('revDraftInput').value = res.draft.body
        $('draftSavedStatus').textContent = '已恢复本地草稿'
      } else {
        $('revDraftInput').value = ''
        $('draftSavedStatus').textContent = ''
      }
    } catch {
      $('revDraftInput').value = ''
    }
  }

  async function saveDraftFor(targetKey, body) {
    try {
      await Longe.worker('saveDraft', { targetKey, kind: 'comment', body })
      $('draftSavedStatus').textContent = body.trim() ? '草稿已存至本机分区' : ''
    } catch {}
  }

  async function clearDraftFor(targetKey) {
    try { await Longe.worker('deleteDraft', { targetKey }) } catch {}
    $('draftSavedStatus').textContent = ''
  }

  $('revDraftInput').addEventListener('input', () => {
    if (!currentItem) return
    const key = draftKeyFor(currentItem)
    const val = $('revDraftInput').value
    clearTimeout(draftTimer)
    draftTimer = setTimeout(() => { void saveDraftFor(key, val) }, 220)
  })

  async function openItem(owner, repo, kind, number, useConditional = false) {
    switchView('review')
    setStatus(`正在读取 ${owner}/${repo}#${number}…`)
    currentItem = { owner, repo, kind, number }
    $('reviewEmpty').hidden = true
    $('reviewShell').hidden = false

    // Try cached snapshot first (and capture stored ETag for conditional 304)
    let cached = null
    try {
      const c = await Longe.worker('getPrCache', { owner, repo, kind, number })
      if (c?.found && c.item) {
        cached = c.item
        currentEtag = c.item.etag || null
      } else {
        currentEtag = null
      }
    } catch {
      currentEtag = null
    }

    const basePath = kind === 'pull'
      ? `/repos/${owner}/${repo}/pulls/${number}`
      : `/repos/${owner}/${repo}/issues/${number}`
    const reqOpts = { path: basePath, method: 'GET', account: SLOT }
    if (useConditional && currentEtag) reqOpts.ifNoneMatch = currentEtag

    try {
      const res = await Longe.request(DEST, reqOpts)
      updateRateLimit(res.headers)
      if (res.status === 304 && cached) {
        renderReviewDetail(cached, '命中 304 缓存未变动')
        await loadDraftFor(draftKeyFor(cached))
        setStatus(`已使用缓存（304）：${owner}/${repo}#${number}`)
        return
      }
      if (res.status === 403 || res.status === 404) {
        try { await Longe.worker('purgeRepoCache', { owner, repo }) } catch {}
        throw new Error(`仓库不可访问（HTTP ${res.status}），已清除本地缓存`)
      }
      if (res.status < 200 || res.status >= 300) throw new Error(`HTTP ${res.status}`)

      const data = JSON.parse(res.body || '{}')
      const etag = res.headers?.etag || currentEtag
      currentEtag = etag

      // Fetch repository visibility authoritatively
      let visibility = 'unknown'
      try {
        const repoRes = await Longe.request(DEST, { path: `/repos/${owner}/${repo}`, method: 'GET', account: SLOT })
        if (repoRes.status === 200) {
          const rj = JSON.parse(repoRes.body || '{}')
          visibility = rj.visibility ? String(rj.visibility).toLowerCase() : (rj.private ? 'private' : 'public')
        }
      } catch {}

      // Fetch comments
      let comments = []
      try {
        const cRes = await Longe.request(DEST, {
          path: `/repos/${owner}/${repo}/issues/${number}/comments`,
          query: { per_page: '50' },
          method: 'GET',
          account: SLOT
        })
        if (cRes.status === 200) {
          const arr = JSON.parse(cRes.body || '[]')
          if (Array.isArray(arr)) {
            comments = arr.map(c => ({
              id: String(c.id || ''),
              author: c.user?.login || '',
              createdAt: c.created_at || '',
              bodyMarkdown: c.body || '',
              bodyHtml: c.body_html || null
            }))
          }
        }
      } catch {}

      // Fetch PR files (Diff) & status checks if Pull Request
      let diffSummary = []
      let checks = []
      const headSha = data.head?.sha || ''
      if (kind === 'pull') {
        try {
          const fRes = await Longe.request(DEST, {
            path: `/repos/${owner}/${repo}/pulls/${number}/files`,
            query: { per_page: '50' },
            method: 'GET',
            account: SLOT
          })
          if (fRes.status === 200) {
            const arr = JSON.parse(fRes.body || '[]')
            if (Array.isArray(arr)) {
              diffSummary = arr.map(f => ({
                filename: f.filename || '',
                status: f.status || 'modified',
                additions: Number(f.additions || 0),
                deletions: Number(f.deletions || 0),
                patch: f.patch || ''
              }))
            }
          }
        } catch {}
        if (headSha) {
          try {
            const chkRes = await Longe.request(DEST, {
              path: `/repos/${owner}/${repo}/commits/${headSha}/check-runs`,
              method: 'GET',
              account: SLOT
            })
            if (chkRes.status === 200) {
              const cj = JSON.parse(chkRes.body || '{}')
              checks = (cj.check_runs || []).map(r => ({
                name: r.name || '',
                status: r.status || '',
                conclusion: r.conclusion || 'pending'
              }))
            }
          } catch {}
        }
      }

      const item = {
        owner,
        repo,
        kind,
        number,
        visibility,
        title: data.title || '',
        state: data.merged ? 'merged' : String(data.state || 'open').toLowerCase(),
        author: data.user?.login || '',
        authorId: data.user?.id != null ? String(data.user.id) : '',
        headSha,
        baseRef: data.base?.ref || '',
        headRef: data.head?.ref || '',
        merged: Boolean(data.merged),
        etag,
        fetchedAt: new Date().toISOString(),
        labels: (data.labels || []).map(l => typeof l === 'string' ? l : l?.name).filter(Boolean),
        bodyMarkdown: data.body || '',
        bodyHtml: data.body_html || null,
        comments,
        diffSummary,
        checks
      }

      currentItem = item
      renderReviewDetail(item, etag ? `ETag ${etag}` : '实时拉取')
      await loadDraftFor(draftKeyFor(item))

      // Persist to zero-network worker (Worker strictly enforces D-144 Q8: private/internal/unknown never write bodies to disk!)
      try {
        await Longe.worker('savePrCache', item)
      } catch {}

      setStatus(`已加载 ${owner}/${repo}#${number}`)
    } catch (err) {
      if (cached) {
        currentItem = cached
        renderReviewDetail(cached, '离线缓存视图')
        await loadDraftFor(draftKeyFor(cached))
      }
      setStatus(err?.detail || err?.message || '读取失败')
    }
  }

  function renderReviewDetail(item, cacheNote) {
    currentItem = item
    const pill = $('revStatePill')
    pill.textContent = item.state === 'merged' ? '已合并' : item.state === 'closed' ? '已关闭' : '打开'
    pill.className = 'ghPill ' + item.state
    $('revVisPill').textContent = item.visibility === 'public' ? '公开仓' : item.visibility === 'private' ? '私有仓' : item.visibility === 'internal' ? '内部仓' : '可见性未知'
    $('revTitle').textContent = item.title || `${item.owner}/${item.repo}#${item.number}`
    $('revRef').textContent = `${item.owner}/${item.repo}#${item.number}`
    $('revBranches').textContent = item.kind === 'pull' && item.headRef ? `${item.headRef} → ${item.baseRef || 'main'} (${(item.headSha || '').slice(0, 7)})` : ''
    $('revCacheNote').textContent = cacheNote || ''

    const toggleBtn = $('revToggleStateBtn')
    toggleBtn.textContent = item.state === 'closed' ? '重新打开' : '关闭'
    toggleBtn.hidden = item.state === 'merged'

    const isOpenPr = item.kind === 'pull' && item.state === 'open' && !item.merged
    $('reviewCommentBtn').hidden = !isOpenPr
    $('reviewApproveBtn').hidden = !isOpenPr
    $('reviewRequestChangesBtn').hidden = !isOpenPr

    // Q3 subtle merge hint footer for unmerged open PRs
    const showMergeHint = isOpenPr && !uiPrefs.mergeHintDismissed
    $('mergeHintFooter').hidden = !showMergeHint
    $('mergeInstallBox').hidden = true

    renderSafeContent($('revBodyHtml'), item.bodyMarkdown, item.bodyHtml)

    // Timeline
    const timeline = $('revTimeline')
    timeline.replaceChildren()
    const comments = item.comments || []
    $('revCommentCount').textContent = String(comments.length)
    if (!comments.length) {
      timeline.append(el('p', '暂无评论。', 'ghSubtle'))
    } else {
      for (const c of comments) {
        const card = el('div', null, 'ghCommentCard')
        const head = el('div', null, 'ghCommentHead')
        head.append(el('strong', '@' + (c.author || 'unknown')), el('span', c.createdAt ? c.createdAt.slice(0, 16).replace('T', ' ') : ''))
        const body = el('div', null, 'ghMarkdown')
        renderSafeContent(body, c.bodyMarkdown, c.bodyHtml)
        card.append(head, body)
        timeline.append(card)
      }
    }

    // Diff section
    const diffSec = $('revDiffSection')
    const diffList = $('revDiffList')
    diffList.replaceChildren()
    const files = item.diffSummary || []
    if (item.kind === 'pull') {
      diffSec.hidden = false
      $('revFileCount').textContent = String(files.length)
      $('revDiffNotice').textContent = files.length ? '单文件折叠展示，总大小受 1 MiB 限制' : '暂无变更文件'
      for (const f of files) {
        const det = el('details', null, 'ghDiffFile')
        const sum = el('summary')
        sum.append(el('span', f.filename), el('span', `+${f.additions} / -${f.deletions}`))
        const pre = el('pre', null, 'ghDiffPatch')
        const lines = String(f.patch || '（二进制或超大文件省略 diff）').split('\n')
        for (const ln of lines) {
          const span = el('span', ln, 'ghDiffLine' + (ln.startsWith('+') ? ' add' : ln.startsWith('-') ? ' del' : ''))
          pre.append(span, document.createTextNode('\n'))
        }
        det.append(sum, pre)
        diffList.append(det)
      }
    } else {
      diffSec.hidden = true
    }

    // Aside meta
    const dl = $('revMetaDl')
    dl.replaceChildren()
    const metaRows = [
      ['作者', item.author ? '@' + item.author : '未知'],
      ['类型', item.kind === 'pull' ? 'Pull Request' : 'Issue'],
      ['可见性', item.visibility || 'unknown']
    ]
    if (item.headSha) metaRows.push(['Head SHA', item.headSha.slice(0, 12)])
    for (const [k, v] of metaRows) dl.append(el('dt', k), el('dd', v))

    const labelsBox = $('revLabels')
    labelsBox.replaceChildren()
    for (const lbl of item.labels || []) {
      const chip = el('span', null, 'ghTagChip')
      chip.append(el('span', lbl))
      const rm = el('button', '×')
      rm.type = 'button'
      rm.title = `移除标签 ${lbl}`
      rm.onclick = () => runAction('removeLabel', { owner: item.owner, repo: item.repo, number: item.number, label: lbl })
      chip.append(rm)
      labelsBox.append(chip)
    }

    const checksBlock = $('revChecksBlock')
    const checksList = $('revChecksList')
    checksList.replaceChildren()
    if (Array.isArray(item.checks) && item.checks.length) {
      checksBlock.hidden = false
      for (const chk of item.checks) {
        const row = el('div', `${chk.name}：${chk.conclusion || chk.status}`)
        checksList.append(row)
      }
    } else {
      checksBlock.hidden = true
    }

    $('revPrivacyNote').textContent = item.visibility === 'public'
      ? '公开仓：允许在本机账户分区缓存正文与 Diff，退登时整分区擦除。'
      : '私有/内部/未知仓：按 D-144 Q8 仅缓存标题、状态与元信息，正文与 Diff 绝不落盘（你的未发草稿除外）。'
  }

  // ---- Write Actions via Host Closed Action Channel (#440) ----

  async function runAction(action, input, clearDraftOnSuccess = false) {
    setStatus(`正在执行 ${action}…`)
    try {
      const res = await Longe.githubAction(action, input)
      setStatus(res?.message || '已发送到 GitHub')
      if (clearDraftOnSuccess && currentItem) {
        await clearDraftFor(draftKeyFor(currentItem))
        $('revDraftInput').value = ''
      }
      if (currentItem) await openItem(currentItem.owner, currentItem.repo, currentItem.kind, currentItem.number, false)
      await refreshUnknownOutcomes()
      return res
    } catch (err) {
      const code = err?.message || err?.code || 'ERROR'
      setStatus(err?.detail || code)
      if (code === 'GITHUB_WRITE_OUTCOME_UNKNOWN') await refreshUnknownOutcomes()
      return null
    }
  }

  $('revRefreshBtn').onclick = () => {
    if (currentItem) void openItem(currentItem.owner, currentItem.repo, currentItem.kind, currentItem.number, true)
  }

  $('revToggleStateBtn').onclick = () => {
    if (!currentItem) return
    const nextState = currentItem.state === 'closed' ? 'open' : 'closed'
    void runAction('setIssueState', {
      owner: currentItem.owner, repo: currentItem.repo, number: currentItem.number, state: nextState
    })
  }

  $('sendCommentBtn').onclick = () => {
    if (!currentItem) return
    const body = $('revDraftInput').value.trim()
    if (!body) { setStatus('请输入评论内容'); return }
    void runAction('comment', {
      owner: currentItem.owner, repo: currentItem.repo, number: currentItem.number, body
    }, true)
  }

  for (const btn of [$('reviewCommentBtn'), $('reviewApproveBtn'), $('reviewRequestChangesBtn')]) {
    btn.onclick = () => {
      if (!currentItem || !currentItem.headSha) { setStatus('缺少当前分支提交 headSha，请先刷新 PR'); return }
      const reviewEvent = btn.dataset.reviewEvent
      const body = $('revDraftInput').value.trim()
      if ((reviewEvent === 'COMMENT' || reviewEvent === 'REQUEST_CHANGES') && !body) {
        setStatus('请填写审查意见后再提交')
        return
      }
      void runAction('submitReview', {
        owner: currentItem.owner,
        repo: currentItem.repo,
        number: currentItem.number,
        reviewEvent,
        headSha: currentItem.headSha,
        body: body || undefined
      }, true)
    }
  }

  $('addLabelBtn').onclick = () => {
    if (!currentItem) return
    const val = $('addLabelInput').value.trim()
    if (!val) return
    $('addLabelInput').value = ''
    void runAction('addLabels', {
      owner: currentItem.owner, repo: currentItem.repo, number: currentItem.number, labels: [val]
    })
  }

  $('newIssueToggleBtn').onclick = () => { $('newIssuePanel').hidden = !$('newIssuePanel').hidden }
  $('closeNewIssueBtn').onclick = () => { $('newIssuePanel').hidden = true }
  $('submitNewIssueBtn').onclick = async () => {
    const repoText = $('newIssueRepo').value.trim()
    const title = $('newIssueTitle').value.trim()
    const body = $('newIssueBody').value.trim()
    const [owner, repo] = repoText.split('/')
    if (!owner || !repo || !title) { setStatus('请填写有效的 owner/repo 和标题'); return }
    const res = await runAction('createIssue', { owner, repo, title, body: body || undefined })
    if (res) {
      $('newIssueTitle').value = ''
      $('newIssueBody').value = ''
      $('newIssuePanel').hidden = true
    }
  }

  // ---- Workbench Ask Offer & Q3 Merge Hint ----

  $('revAskWorkbenchBtn').onclick = async () => {
    if (!currentItem) return
    const ptr = `longe://github/${currentItem.owner}/${currentItem.repo}/${currentItem.kind}/${currentItem.number}`
    const sens = currentItem.visibility === 'public' ? 'public'
      : (currentItem.visibility === 'private' || currentItem.visibility === 'internal') ? 'confidential' : 'secret'
    const summaryText = [
      `# ${currentItem.owner}/${currentItem.repo}#${currentItem.number} ${currentItem.title}`,
      `状态：${currentItem.state} | 可见性：${currentItem.visibility} | Head：${currentItem.headSha || '无'}`,
      '',
      currentItem.bodyMarkdown || ''
    ].join('\n').slice(0, 24000)
    try {
      await Longe.call('ai.longe.workbench.ask@1', 'offer', {
        pointer: ptr,
        label: `GitHub ${currentItem.owner}/${currentItem.repo}#${currentItem.number}`,
        text: summaryText,
        question: `请帮我审阅 ${currentItem.owner}/${currentItem.repo}#${currentItem.number}（${currentItem.title}）的改动与潜在问题。`,
        sensitivity: sens,
        guide: '审阅 PR 时若建议修改或回复，请提出具体意见，写操作将经宿主确认后再发送。'
      })
      setStatus('已将审阅材料送到工作台输入框')
    } catch (err) {
      setStatus(err?.detail || err?.message || '请先在接线中连接工作台')
    }
  }

  $('mergeDismissBtn').onclick = async () => {
    uiPrefs.mergeHintDismissed = true
    $('mergeHintFooter').hidden = true
    try { await Longe.worker('saveUiPrefs', { mergeHintDismissed: true }) } catch {}
  }

  $('mergeAskAgentBtn').onclick = async () => {
    if (!currentItem) return
    const ptr = `longe://github/${currentItem.owner}/${currentItem.repo}/pull/${currentItem.number}`
    const cmd = `gh pr merge ${currentItem.number} --repo ${currentItem.owner}/${currentItem.repo}${currentItem.headSha ? ` --match-head-commit ${currentItem.headSha}` : ''}`
    const sens = currentItem.visibility === 'public' ? 'public'
      : (currentItem.visibility === 'private' || currentItem.visibility === 'internal') ? 'confidential' : 'secret'
    try {
      await Longe.call('ai.longe.workbench.ask@1', 'offer', {
        pointer: ptr,
        label: `合并参考 ${currentItem.owner}/${currentItem.repo}#${currentItem.number}`,
        text: `请核对本机 gh 登录账号与当前 GitHub 应用账号（${account.displayName || '当前账号'}），确认无误后再执行（绝不使用 --admin）：\n${cmd}`,
        question: `帮我检查并准备合并 ${currentItem.owner}/${currentItem.repo}#${currentItem.number}（要求 --match-head-commit ${currentItem.headSha || ''}，不使用 --admin；如本机未安装 gh 请给出安装命令）。`,
        sensitivity: sens,
        guide: '仅预填在输入框，等待用户确认发送。'
      })
      setStatus('已在工作台输入框预填合并指令（未自动发送）')
    } catch {
      const box = $('mergeInstallBox')
      box.hidden = false
      box.replaceChildren(
        el('div', '未连接到工作台，可在终端安装并登录 gh 后执行：'),
        el('code', cmd, 'ghMono')
      )
    }
  }

  // ---- Direct Lookup & Pointer Handling ----

  function parseLookupText(raw) {
    const s = String(raw || '').trim()
    const ptr = /^longe:\/\/github\/([A-Za-z0-9._-]+)\/([A-Za-z0-9._-]+)\/(pull|issues)\/([1-9][0-9]*)$/.exec(s)
    if (ptr) return { owner: ptr[1], repo: ptr[2], kind: ptr[3], number: Number(ptr[4]) }
    const short = /^([A-Za-z0-9._-]+)\/([A-Za-z0-9._-]+)#([1-9][0-9]*)$/.exec(s)
    if (short) return { owner: short[1], repo: short[2], kind: 'pull', number: Number(short[3]) }
    return null
  }

  $('directLookupBtn').onclick = () => {
    const target = parseLookupText($('directLookupInput').value)
    if (!target) { setStatus('请输入 owner/repo#编号 或 longe://github/...'); return }
    void openItem(target.owner, target.repo, target.kind, target.number)
  }

  window.addEventListener('longe:workspace', ev => {
    const d = ev.detail || {}
    if (typeof d.pointer === 'string') {
      const target = parseLookupText(d.pointer)
      if (target) void openItem(target.owner, target.repo, target.kind, target.number)
    }
  })

  // ---- Activity Stream (Saved to Worker for Calendar Vibe Coding) ----

  async function syncActivity() {
    if (!account.available) return
    setStatus('正在同步自然日活动流…')
    const to = new Date()
    const from = new Date(to.getTime() - 30 * 24 * 3600 * 1000)
    const byDate = new Map()
    const addEntry = (ts, entry) => {
      const day = String(ts || '').slice(0, 10)
      if (!/^\d{4}-\d{2}-\d{2}$/.test(day)) return
      if (!byDate.has(day)) byDate.set(day, [])
      byDate.get(day).push(entry)
    }

    try {
      const res = await Longe.request(DEST, {
        path: '/graphql',
        method: 'POST',
        account: SLOT,
        queryId: 'activity-overview',
        variables: { from: from.toISOString(), to: to.toISOString() }
      })
      updateRateLimit(res.headers)
      const parsed = JSON.parse(res.body || '{}')
      const cc = parsed.data?.viewer?.contributionsCollection
      if (cc) {
        for (const repoNode of cc.commitContributionsByRepository || []) {
          const rName = repoNode.repository?.nameWithOwner || ''
          const vis = repoNode.repository?.visibility ? String(repoNode.repository.visibility).toLowerCase() : (repoNode.repository?.isPrivate ? 'private' : 'public')
          for (const c of repoNode.contributions?.nodes || []) {
            addEntry(c.occurredAt, {
              kind: 'commit', host: 'github.com', repo: rName,
              title: `${c.commitCount || 1} 次提交`, visibility: vis, timestamp: c.occurredAt || ''
            })
          }
        }
        for (const n of cc.pullRequestContributions?.nodes || []) {
          const pr = n.pullRequest
          if (!pr) continue
          addEntry(n.occurredAt, {
            kind: 'pr', host: 'github.com', repo: pr.repository?.nameWithOwner || '',
            number: pr.number, title: pr.title || '', state: pr.state || '',
            visibility: pr.repository?.isPrivate ? 'private' : 'public', timestamp: n.occurredAt || ''
          })
        }
        for (const n of cc.issueContributions?.nodes || []) {
          const iss = n.issue
          if (!iss) continue
          addEntry(n.occurredAt, {
            kind: 'issue', host: 'github.com', repo: iss.repository?.nameWithOwner || '',
            number: iss.number, title: iss.title || '', state: iss.state || '',
            visibility: iss.repository?.isPrivate ? 'private' : 'public', timestamp: n.occurredAt || ''
          })
        }
        for (const n of cc.pullRequestReviewContributions?.nodes || []) {
          const pr = n.pullRequest
          if (!pr) continue
          addEntry(n.occurredAt, {
            kind: 'review', host: 'github.com', repo: pr.repository?.nameWithOwner || '',
            number: pr.number, title: `审阅：${pr.title || ''}`, state: pr.state || '',
            visibility: pr.repository?.isPrivate ? 'private' : 'public', timestamp: n.occurredAt || ''
          })
        }
      }
    } catch (err) {
      setStatus(err?.detail || err?.message || '同步活动流失败')
      return
    }

    const days = [...byDate.entries()]
      .sort((a, b) => b[0].localeCompare(a[0]))
      .map(([date, entries]) => ({ date, entries }))
    const fetchedAt = new Date().toISOString()

    try {
      await Longe.worker('saveActivitySnapshot', {
        fetchedAt, accountLogin: account.displayName || '', days
      })
    } catch {}

    renderActivity({ fetchedAt, days })
    setStatus(`活动流已同步（${days.length} 天）`)
  }

  function renderActivity(snapshot) {
    const box = $('activityDays')
    box.replaceChildren()
    const days = snapshot?.days || []
    $('activityEmpty').hidden = days.length > 0
    if (snapshot?.fetchedAt) {
      $('activityMeta').textContent = `只含已授权仓库 · 最近同步：${snapshot.fetchedAt.slice(0, 16).replace('T', ' ')}`
    }
    for (const day of days) {
      const card = el('article', null, 'ghDayCard')
      card.append(el('h3', day.date))
      const ul = el('ul', null, 'ghDayEntries')
      for (const e of day.entries || []) {
        const li = el('li')
        li.append(
          el('span', e.kind === 'pr' ? 'PR' : e.kind === 'review' ? '审阅' : e.kind === 'issue' ? 'Issue' : '提交', 'ghPill quiet'),
          el('span', e.repo, 'ghMono'),
          el('span', e.title || '')
        )
        ul.append(li)
      }
      card.append(ul)
      box.append(card)
    }
  }

  $('syncActivityBtn').onclick = () => { void syncActivity() }
  $('refreshBtn').onclick = async () => {
    if (activeView === 'activity') await syncActivity()
    else if (activeView === 'review' && currentItem) await openItem(currentItem.owner, currentItem.repo, currentItem.kind, currentItem.number, true)
    else await syncInbox()
  }

  // ---- Boot ----

  async function boot() {
    const signedIn = await refreshAccountState()
    if (signedIn) {
      try {
        const st = await Longe.worker('state', {})
        if (st?.prefs) uiPrefs = { ...uiPrefs, ...st.prefs }
        const cachedInbox = await Longe.worker('getInbox', {})
        if (Array.isArray(cachedInbox?.items) && cachedInbox.items.length) {
          inboxItems = cachedInbox.items
          renderInbox()
        }
        const cachedAct = await Longe.worker('getActivitySnapshot', {})
        if (Array.isArray(cachedAct?.days) && cachedAct.days.length) {
          renderActivity(cachedAct)
        }
      } catch {}
      await refreshUnknownOutcomes()
      setStatus('就绪')
    }
    Longe.ready()
  }

  window.addEventListener('longe:account-changed', () => { void boot() })
  window.addEventListener('longe:theme', ev => {
    document.documentElement.dataset.theme = ev.detail || 'light'
  })

  void boot()
})()
