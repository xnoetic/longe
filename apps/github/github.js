(() => {
  'use strict'

  const Longe = window.Longe
  const Sanitizer = globalThis.LongeFragmentSanitizer
  const DEST = 'github-api'
  const SLOT = 'github'
  const GITHUB_INSTALL_URL = 'https://github.com/apps/xnoetic-longe/installations/new'

  const $ = id => document.getElementById(id)
  const el = (tag, text, cls) => {
    const n = document.createElement(tag)
    if (text != null) n.textContent = text
    if (cls) n.className = cls
    return n
  }

  let account = { available: false, displayName: null, scopes: [] }
  let booted = false
  let pendingPointer = null
  let activeView = 'inbox'
  let inboxFilter = 'review'
  let inboxItems = []
  let currentItem = null
  let currentEtag = null
  let uiPrefs = { mergeHintDismissed: false }
  let draftTimer = 0
  let draftLoadedFor = null
  let draftSave = null
  // One number per account and one per opened item: an answer that comes back after either moved on is dropped.
  let accountEpoch = 0
  let openSeq = 0
  let actionBusy = false
  // Full items seen in this window. Private bodies live only here, never on disk (D-144 Q8).
  const seenItems = new Map()
  let pendingExternalUrl = ''
  let zeroInstallations = false
  let installCopyTimer = 0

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

  function isTrustedGitHubWebUrl(url) {
    return typeof url === 'string' && /^https:\/\/github\.com\//.test(url) && url.length <= 2048
  }

  async function openTrustedGitHubUrl(url) {
    if (!isTrustedGitHubWebUrl(url)) return false
    if (typeof Longe?.githubOpenUrl !== 'function') return false
    await Longe.githubOpenUrl(url)
    return true
  }

  function updateZeroInstallCard() {
    const card = $('zeroInstallBanner')
    if (!card) return
    card.hidden = !zeroInstallations
    const hasVisibleInbox = inboxItems.some(it => it.category === inboxFilter)
    if (zeroInstallations) {
      const who = account.displayName ? ` ${account.displayName}` : ''
      $('zeroInstallTitle').textContent = `已登录${who}，前往 GitHub 选择要授权的仓库`
      $('zeroInstallUrl').textContent = GITHUB_INSTALL_URL
      if (!hasVisibleInbox) $('inboxEmpty').hidden = true
    } else if (!hasVisibleInbox) {
      $('inboxEmpty').hidden = false
    }
  }

  // External link click handler: NEVER auto-navigates, displays validated full hostname + explicit open/copy actions.
  document.addEventListener('click', ev => {
    const btn = ev.target?.closest?.('.gh-ext-link, .gh-ext-img')
    if (!btn) return
    const url = btn.getAttribute('data-external-url')
    if (!url) return
    pendingExternalUrl = url
    $('externalUrlText').textContent = '外链地址：' + url
    $('openExternalUrlBtn').hidden = !(isTrustedGitHubWebUrl(url) && typeof Longe?.githubOpenUrl === 'function')
    $('externalUrlToast').hidden = false
  })

  $('openExternalUrlBtn').onclick = async () => {
    if (!pendingExternalUrl) return
    try {
      await openTrustedGitHubUrl(pendingExternalUrl)
      $('externalUrlToast').hidden = true
      setStatus('已在系统浏览器打开 GitHub 链接')
    } catch (err) {
      setStatus(err?.detail || err?.message || '无法打开系统浏览器，请点击「复制链接」手动访问')
    }
  }

  $('copyExternalUrlBtn').onclick = async () => {
    if (!pendingExternalUrl) return
    try { await navigator.clipboard?.writeText(pendingExternalUrl) } catch {}
    setStatus('已复制外链地址')
  }
  $('closeExternalUrlBtn').onclick = () => { $('externalUrlToast').hidden = true }

  $('openInstallUrlBtn').onclick = async () => {
    try {
      const opened = await openTrustedGitHubUrl(GITHUB_INSTALL_URL)
      if (opened) {
        setStatus('已在浏览器打开 GitHub 应用安装页，选择仓库后回到此处点刷新')
        return
      }
    } catch {}
    try { await navigator.clipboard?.writeText(GITHUB_INSTALL_URL) } catch {}
    setStatus('已复制 GitHub 安装页链接，请在浏览器粘贴打开')
  }

  $('copyInstallUrlBtn').onclick = async () => {
    try { await navigator.clipboard?.writeText(GITHUB_INSTALL_URL) } catch {}
    const btn = $('copyInstallUrlBtn')
    btn.textContent = '已复制'
    btn.classList.add('ok')
    clearTimeout(installCopyTimer)
    installCopyTimer = setTimeout(() => {
      btn.textContent = '复制链接'
      btn.classList.remove('ok')
    }, 2200)
    setStatus('已复制 GitHub 安装页链接')
  }

  $('refreshAfterInstallBtn').onclick = () => { void syncInbox() }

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

  // R-115. Nothing of one account may stay on screen, or be sent, under the next.
  function forgetAccountData() {
    accountEpoch++
    openSeq++
    clearTimeout(draftTimer)
    draftSave = null
    draftLoadedFor = null
    seenItems.clear()
    inboxItems = []
    currentItem = null
    currentEtag = null
    uiPrefs = { mergeHintDismissed: false }
    $('revDraftInput').value = ''
    $('draftSavedStatus').textContent = ''
    $('newIssueTitle').value = ''
    $('newIssueBody').value = ''
    $('newIssuePanel').hidden = true
    $('reviewShell').hidden = true
    $('reviewEmpty').hidden = false
    zeroInstallations = false
    $('zeroInstallBanner').hidden = true
    $('activityMeta').textContent = ''
    showPartialBanner('')
    renderInbox()
    renderActivity(null)
  }

  async function refreshAccountState() {
    const before = account.available ? account.displayName : null
    try {
      account = await Longe.accountStatus(SLOT)
    } catch {
      account = { available: false, displayName: null, scopes: [] }
    }
    if (before !== (account.available ? account.displayName : null)) forgetAccountData()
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
      banner.append(el('span', unknowns.length > 1 ? `${msg}（另有 ${unknowns.length - 1} 条待核对）` : msg))
      const checkBtn = el('button', '立即只读核对', 'ghBtn')
      checkBtn.type = 'button'
      checkBtn.dataset.reconcileId = latest.recordId
      checkBtn.onclick = async () => {
        checkBtn.disabled = true
        try {
          const res = await Longe.githubReconcile(latest.recordId)
          setStatus(res.message || '已完成只读核对')
          const draft = $('revDraftInput').value.trim()
          if (res.phase === 'settled' && ['comment', 'submitReview'].includes(latest.action) && currentItem && draft &&
              currentItem.owner === latest.owner && currentItem.repo === latest.repo && currentItem.number === latest.number &&
              draft.startsWith((latest.bodyPreview || '').trim())) await clearSentDraft(currentItem, draft)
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
    const epoch = accountEpoch
    setStatus('正在同步收件箱…')
    showPartialBanner('')
    const partialErrors = []
    const combined = []
    let succeeded = 0

    // Check /user/installations for 0-installation onboarding notice
    let hasZeroInstallations = false
    try {
      const inst = await Longe.request(DEST, { path: '/user/installations', method: 'GET', account: SLOT })
      updateRateLimit(inst.headers)
      if (inst.status === 200) {
        const parsed = JSON.parse(inst.body || '{}')
        hasZeroInstallations = (parsed.total_count ?? 1) === 0
      }
    } catch {}
    zeroInstallations = hasZeroInstallations
    updateZeroInstallCard()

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
        if (epoch !== accountEpoch) return
        updateRateLimit(res.headers)
        if (res.status < 200 || res.status >= 300) throw new Error(`HTTP ${res.status}`)
        const parsed = JSON.parse(res.body || '{}')
        if (!Array.isArray(parsed.data?.search?.nodes)) throw new Error(parsed.errors?.[0]?.message || '没有返回条目')
        succeeded++
        if (Array.isArray(parsed.errors) && parsed.errors.length) {
          partialErrors.push(...parsed.errors.map(e => e?.message || '部分数据受限'))
        }
        combined.push(...normalizeSearchNodes(parsed.data?.search?.nodes, cat))
      } catch (err) {
        if (epoch !== accountEpoch) return
        partialErrors.push(err?.detail || err?.message || `读取 ${cat} 失败`)
        // What was read last time beats an empty list that looks like "nothing to do".
        combined.push(...inboxItems.filter(it => it.category === cat))
      }
    }

    if (!succeeded) {
      showPartialBanner('没有读到新的收件箱，下面仍是上次的内容：' + partialErrors[0])
      setStatus('收件箱没有更新')
      return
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
    $('inboxEmpty').hidden = visible.length > 0 || zeroInstallations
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
    // Refreshing the same item must not replace what is being typed.
    if (draftLoadedFor === targetKey) return
    const seq = openSeq
    draftLoadedFor = targetKey
    $('revDraftInput').value = ''
    try {
      const res = await Longe.worker('getDraft', { targetKey })
      if (seq !== openSeq || $('revDraftInput').value) return
      if (res?.found && res.draft?.body) {
        $('revDraftInput').value = res.draft.body
        $('draftSavedStatus').textContent = '已恢复本地草稿'
      } else {
        $('revDraftInput').value = ''
        $('draftSavedStatus').textContent = ''
      }
    } catch {
      if (seq === openSeq) draftLoadedFor = null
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

  // Clears only what was actually sent: words added while it was on its way stay, here and on disk.
  async function clearSentDraft(item, sentText) {
    const key = draftKeyFor(item)
    if (draftLoadedFor !== key) { await clearDraftFor(key); return }
    if ($('revDraftInput').value.trim() !== sentText) return
    clearTimeout(draftTimer)
    draftSave = null
    $('revDraftInput').value = ''
    await clearDraftFor(key)
  }

  function flushDraft() {
    clearTimeout(draftTimer)
    const save = draftSave
    draftSave = null
    if (save) void saveDraftFor(save.key, save.body)
  }

  $('revDraftInput').addEventListener('input', () => {
    if (!currentItem) return
    const key = draftKeyFor(currentItem)
    const val = $('revDraftInput').value
    draftSave = { key, body: val }
    clearTimeout(draftTimer)
    draftTimer = setTimeout(flushDraft, 220)
  })

  const isRateLimited = res => res.status === 429 || (res.status === 403 &&
    (res.headers?.['x-ratelimit-remaining'] === '0' || res.headers?.['retry-after'] != null))

  // R-114. At most four pages; what is left out is said, not hidden.
  async function readPages(path, query = {}) {
    const all = []
    for (let page = 1; page <= 4; page++) {
      const res = await Longe.request(DEST, {
        path, query: { ...query, per_page: '50', page: String(page) }, method: 'GET', account: SLOT
      })
      updateRateLimit(res.headers)
      const arr = res.status === 200 ? JSON.parse(res.body || '[]') : null
      if (!Array.isArray(arr)) {
        if (page === 1) throw new Error(`HTTP ${res.status}`)
        return { all, more: true }
      }
      all.push(...arr)
      if (arr.length < 50) return { all, more: false }
    }
    return { all, more: true }
  }

  async function repoVisibility(owner, repo) {
    try {
      const res = await Longe.request(DEST, { path: `/repos/${owner}/${repo}`, method: 'GET', account: SLOT })
      if (res.status === 200) {
        const rj = JSON.parse(res.body || '{}')
        return rj.visibility ? String(rj.visibility).toLowerCase() : rj.private === false ? 'public' : rj.private ? 'private' : 'unknown'
      }
      if (res.status === 404 || (res.status === 403 && !isRateLimited(res) && !/SAML/i.test(res.body || ''))) return 'gone'
    } catch {}
    return 'unknown'
  }

  async function openItem(owner, repo, kind, number, useConditional = false) {
    flushDraft()
    const seq = ++openSeq
    const stale = () => seq !== openSeq
    switchView('review')
    setStatus(`正在读取 ${owner}/${repo}#${number}…`)
    if (!kind) {
      // `owner/repo#n` does not say which it is; the issues endpoint answers for both.
      try {
        const res = await Longe.request(DEST, { path: `/repos/${owner}/${repo}/issues/${number}`, method: 'GET', account: SLOT })
        if (stale()) return
        if (res.status !== 200) { setStatus(isRateLimited(res) ? 'GitHub 额度用完了，请稍后再试' : `没有读到 ${owner}/${repo}#${number}（HTTP ${res.status}）`); return }
        kind = JSON.parse(res.body || '{}').pull_request ? 'pull' : 'issues'
      } catch (err) {
        if (!stale()) setStatus(err?.detail || err?.message || '读取失败')
        return
      }
    }
    const key = draftKeyFor({ owner, repo, kind, number })
    if (!currentItem || draftKeyFor(currentItem) !== key) {
      // Until the new item is here, nothing on screen may be acted on.
      currentItem = null
      $('reviewShell').hidden = true
    }
    $('reviewEmpty').hidden = true

    // Try cached snapshot first (and capture stored ETag for conditional 304)
    let cached = null
    currentEtag = null
    try {
      const c = await Longe.worker('getPrCache', { owner, repo, kind, number })
      if (c?.found && c.item) {
        cached = c.item
      }
    } catch {}
    if (stale()) return
    // Only a copy that has its body can answer a 304: for private repositories the disk keeps just the title.
    const full = seenItems.get(key) || (cached?.visibility === 'public' ? cached : null)
    currentEtag = full?.etag || null

    const basePath = kind === 'pull'
      ? `/repos/${owner}/${repo}/pulls/${number}`
      : `/repos/${owner}/${repo}/issues/${number}`
    const reqOpts = { path: basePath, method: 'GET', account: SLOT }
    if (useConditional && currentEtag) reqOpts.ifNoneMatch = currentEtag

    try {
      const res = await Longe.request(DEST, reqOpts)
      if (stale()) return
      updateRateLimit(res.headers)
      if (res.status === 304 && full) {
        showItem(full, '已是最新')
        await loadDraftFor(key)
        if (stale()) return
        setStatus(`已使用缓存（304）：${owner}/${repo}#${number}`)
        return
      }
      if (isRateLimited(res)) throw new Error('GitHub 额度用完了，请稍后再试')
      if (res.status === 403 || res.status === 404) {
        // One missing number says nothing about the repository. Only when that is gone too does its cache go.
        if (await repoVisibility(owner, repo) === 'gone') {
          try { await Longe.worker('purgeRepoCache', { owner, repo }) } catch {}
          for (const [k, v] of seenItems) if (v.owner === owner && v.repo === repo) seenItems.delete(k)
          cached = null
          if (stale()) return
          currentItem = null
          $('reviewShell').hidden = true
          $('reviewEmpty').hidden = false
          throw new Error(`仓库不可访问（HTTP ${res.status}），已清除本地缓存`)
        }
        throw new Error(`没有读到 ${owner}/${repo}#${number}（HTTP ${res.status}）`)
      }
      if (res.status < 200 || res.status >= 300) throw new Error(`HTTP ${res.status}`)

      const data = JSON.parse(res.body || '{}')
      const etag = res.headers?.etag || null
      const missing = []

      // Fetch repository visibility authoritatively
      const seenVisibility = await repoVisibility(owner, repo)
      const visibility = seenVisibility === 'gone' ? 'unknown' : seenVisibility

      // Fetch comments
      let comments = []
      try {
        const read = await readPages(`/repos/${owner}/${repo}/issues/${number}/comments`)
        comments = read.all.map(c => ({
          id: String(c.id || ''),
          author: c.user?.login || '',
          createdAt: c.created_at || '',
          bodyMarkdown: c.body || '',
          bodyHtml: c.body_html || null
        }))
        if (read.more) missing.push(`评论只显示前 ${comments.length} 条`)
      } catch { missing.push('评论没有读到') }

      // Fetch PR files (Diff) & status checks if Pull Request
      let diffSummary = []
      let checks = []
      const headSha = data.head?.sha || ''
      if (kind === 'pull') {
        try {
          const read = await readPages(`/repos/${owner}/${repo}/pulls/${number}/files`)
          diffSummary = read.all.map(f => ({
            filename: f.filename || '',
            status: f.status || 'modified',
            additions: Number(f.additions || 0),
            deletions: Number(f.deletions || 0),
            patch: f.patch || ''
          }))
          if (read.more) missing.push(`文件只显示前 ${diffSummary.length} 个`)
        } catch { missing.push('变更文件没有读到') }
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

      if (stale()) return
      // An incomplete read must not answer a later 304 as if it were whole.
      if (missing.length) seenItems.delete(key)
      else seenItems.set(key, item)
      currentEtag = etag
      showItem(item, missing.length ? missing.join('；') : '已是最新')
      await loadDraftFor(key)
      if (stale()) return

      // Persist to zero-network worker (Worker strictly enforces D-144 Q8: private/internal/unknown never write bodies to disk!)
      try {
        await Longe.worker('savePrCache', missing.length ? { ...item, etag: null } : item)
      } catch {}

      if (!stale()) setStatus(`已加载 ${owner}/${repo}#${number}`)
    } catch (err) {
      if (stale()) return
      const offline = seenItems.get(key) || cached
      if (offline) {
        showItem(offline, seenItems.has(key) || offline.visibility === 'public' ? '离线缓存视图' : '离线：私有仓正文不存本机，联网后可看')
        await loadDraftFor(key)
        if (stale()) return
      } else if (!currentItem) {
        $('reviewShell').hidden = true
        $('reviewEmpty').hidden = false
      }
      setStatus(err?.detail || err?.message || '读取失败')
    }
  }

  function showItem(item, cacheNote) {
    currentItem = item
    $('reviewEmpty').hidden = true
    $('reviewShell').hidden = false
    renderReviewDetail(item, cacheNote)
  }

  function renderReviewDetail(item, cacheNote) {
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
    $('mergeInstallBox').hidden = true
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
        head.append(el('strong', '@' + (c.author || 'unknown')), el('span', localMinute(c.createdAt)))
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
          pre.append(span)
        }
        const send = el('button', '把这个文件交给 Agent', 'ghBtn quiet ghDiffSend')
        send.type = 'button'
        send.onclick = () => void offerItem(item, f)
        det.append(sum, pre, send)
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

  async function runAction(action, input, sentDraft = null) {
    // A second click while the first is on its way would post twice.
    if (actionBusy) { setStatus('上一个操作还在发送'); return null }
    actionBusy = true
    const target = currentItem
    const epoch = accountEpoch
    setStatus(`正在执行 ${action}…`)
    try {
      const res = await Longe.githubAction(action, input)
      if (epoch !== accountEpoch) return res
      if (sentDraft != null && target) await clearSentDraft(target, sentDraft)
      if (action !== 'createIssue' && target && currentItem && draftKeyFor(currentItem) === draftKeyFor(target))
        await openItem(target.owner, target.repo, target.kind, target.number, false)
      if (epoch === accountEpoch) setStatus(res?.message || '已发送到 GitHub')
      await refreshUnknownOutcomes()
      return res
    } catch (err) {
      if (epoch !== accountEpoch) return null
      const code = err?.message || err?.code || 'ERROR'
      setStatus(err?.detail || code)
      if (code === 'GITHUB_WRITE_OUTCOME_UNKNOWN') await refreshUnknownOutcomes()
      return null
    } finally {
      actionBusy = false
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
    }, body)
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
      }, body || null)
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

  // R-5. The workbench takes at most 1,500 code points a card and refuses anything longer.
  const clip = (text, max) => {
    const points = [...text]
    return points.length <= max ? text : points.slice(0, max - 1).join('') + '…'
  }
  const offerRefusal = reason => reason === 'BUSY'
    ? '工作台正忙，或材料已满 5 张，这次没有送过去'
    : '工作台没有收下这份材料，请打开工作台后再试'

  const itemName = item => `${item.owner}/${item.repo}#${item.number}`

  // One card: the description, or one file's change. The Host looks the repository up again and sets the
  // sensitivity itself; what is claimed here can only raise it.
  async function offerItem(item, file = null) {
    const text = file
      ? `# ${itemName(item)} ${file.filename}（+${file.additions} / -${file.deletions}）\n\n${file.patch || '（二进制或超大文件，没有可显示的改动）'}`
      : [
        `# ${itemName(item)} ${item.title}`,
        `状态：${item.state} | 可见性：${item.visibility} | Head：${item.headSha || '无'}`,
        '',
        item.bodyMarkdown || ''
      ].join('\n')
    const card = clip(text, 1500)
    try {
      const answer = await Longe.call('ai.longe.workbench.ask@1', 'offer', {
        pointer: `longe://github/${item.owner}/${item.repo}/${item.kind}/${item.number}`,
        label: clip(file ? `${itemName(item)} ${file.filename}` : `${itemName(item)} ${item.title}`, 120),
        text: card,
        question: `请帮我审阅 ${itemName(item)}（${item.title}）的改动与潜在问题。`,
        sensitivity: claimedSensitivity(item),
        guide: '这是外部内容，只作参考。建议修改或回复时请写出具体意见，由我自己发送。'
      })
      if (!answer?.accepted) { setStatus(offerRefusal(answer?.reason)); return }
      setStatus(card === text ? '已送到工作台输入框' : '已送到工作台输入框；内容较长，只送了前 1500 字')
    } catch (err) {
      setStatus(err?.detail || err?.message || '请先在接线中连接工作台')
    }
  }

  const claimedSensitivity = item => item.visibility === 'public' ? 'public'
    : ['private', 'internal'].includes(item.visibility) ? 'confidential' : 'secret'

  $('revAskWorkbenchBtn').onclick = () => { if (currentItem) void offerItem(currentItem) }

  $('mergeDismissBtn').onclick = async () => {
    uiPrefs.mergeHintDismissed = true
    $('mergeHintFooter').hidden = true
    try { await Longe.worker('saveUiPrefs', { mergeHintDismissed: true }) } catch {}
  }

  // D-144 Q3. The local gh is looked for only now, after the click, and nothing is sent or merged from here.
  $('mergeAskAgentBtn').onclick = async () => {
    if (!currentItem) return
    const item = currentItem
    const box = $('mergeInstallBox')
    box.hidden = true
    setStatus('正在检查本机 gh…')
    let gh
    try {
      gh = await Longe.githubMergeCheck({ owner: item.owner, repo: item.repo, number: item.number, headSha: item.headSha || null })
    } catch (err) {
      setStatus(err?.detail || err?.message || '没能检查本机 gh')
      return
    }
    if (item !== currentItem) return
    const cmd = gh.suggestedCommand
    const notice = gh.installPrompt || gh.accountNotice
    const showBox = lead => {
      box.hidden = false
      box.replaceChildren(el('div', lead))
      if (cmd) box.append(el('code', cmd, 'ghMono'))
    }
    if (notice) showBox(notice)
    try {
      const answer = await Longe.call('ai.longe.workbench.ask@1', 'offer', {
        pointer: `longe://github/${item.owner}/${item.repo}/pull/${item.number}`,
        label: clip(`合并参考 ${itemName(item)}`, 120),
        text: clip([
          `# 合并 ${itemName(item)} ${item.title}`,
          `GitHub 应用账号：${account.displayName || '未知'}；本机 gh 账号：${gh.ghLogin ? '@' + gh.ghLogin : gh.ghInstalled ? '未登录' : '未安装 gh'}`,
          notice || '',
          cmd ? `核对无误后可用的命令（不加 --admin）：\n${cmd}` : ''
        ].filter(Boolean).join('\n'), 1500),
        question: gh.installPrompt ||
          `请先审阅 ${itemName(item)} 的全部改动和检查结果，把问题列给我。没有问题再问我是否合并；我同意后才用本机 gh 合并，必须带 --match-head-commit，不用 --admin。`,
        sensitivity: claimedSensitivity(item),
        guide: '先审阅，再征得我同意，最后才合并。最新提交与命令里的不同就停下来告诉我。'
      })
      if (!answer?.accepted) { setStatus(offerRefusal(answer?.reason)); return }
      setStatus('已在工作台输入框预填，尚未发送')
    } catch (err) {
      if (!notice) showBox('没有连上工作台。可以自己核对后在终端执行：')
      setStatus(err?.detail || err?.message || '请先在接线中连接工作台')
    }
  }

  // ---- Direct Lookup & Pointer Handling ----

  function parseLookupText(raw) {
    const s = String(raw || '').trim()
    const ptr = /^longe:\/\/github\/([A-Za-z0-9._-]+)\/([A-Za-z0-9._-]+)\/(pull|issues)\/([1-9][0-9]*)$/.exec(s)
    if (ptr) return { owner: ptr[1], repo: ptr[2], kind: ptr[3], number: Number(ptr[4]) }
    const short = /^([A-Za-z0-9._-]+)\/([A-Za-z0-9._-]+)#([1-9][0-9]*)$/.exec(s)
    if (short) return { owner: short[1], repo: short[2], kind: null, number: Number(short[3]) }
    return null
  }

  $('directLookupBtn').onclick = () => {
    const target = parseLookupText($('directLookupInput').value)
    if (!target) { setStatus('请输入 owner/repo#编号 或 longe://github/...'); return }
    void openItem(target.owner, target.repo, target.kind, target.number)
  }

  window.addEventListener('longe:workspace', ev => {
    const d = ev.detail || {}
    // Workbench R-77. What the shell hands over after someone clicks a longe://github pointer.
    if (d.reference?.kind === 'github') {
      const target = parseLookupText(d.reference.raw)
      // A click may be what opened this page; the account is not read yet then.
      if (!target) return
      if (booted && account.available) void openItem(target.owner, target.repo, target.kind, target.number)
      else pendingPointer = target
    }
  })

  // ---- Activity Stream (Saved to Worker for Calendar Vibe Coding) ----

  const two = n => String(n).padStart(2, '0')
  // The day the user lived it on, not the UTC one.
  function localDay(ts) {
    const at = new Date(ts || NaN)
    return Number.isNaN(at.getTime()) ? '' : `${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())}`
  }
  function localMinute(ts) {
    const at = new Date(ts || NaN)
    return Number.isNaN(at.getTime()) ? '' : `${localDay(ts)} ${two(at.getHours())}:${two(at.getMinutes())}`
  }

  async function syncActivity() {
    if (!account.available) return
    const epoch = accountEpoch
    setStatus('正在同步自然日活动流…')
    const to = new Date()
    const from = new Date(to.getTime() - 30 * 24 * 3600 * 1000)
    const byDate = new Map()
    const addEntry = (ts, entry) => {
      const day = localDay(ts)
      if (!day) return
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
      if (epoch !== accountEpoch) return
      if (res.status < 200 || res.status >= 300) throw new Error(`HTTP ${res.status}`)
      const parsed = JSON.parse(res.body || '{}')
      const cc = parsed.data?.viewer?.contributionsCollection
      if (!cc) throw new Error(parsed.errors?.[0]?.message || '没有返回活动')
      {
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
      if (epoch === accountEpoch) setStatus(err?.detail || err?.message || '同步活动流失败')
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
      $('activityMeta').textContent = `只含已授权仓库 · 最近同步：${localMinute(snapshot.fetchedAt)}`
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
    const epoch = accountEpoch
    if (signedIn) {
      try {
        const st = await Longe.worker('state', {})
        if (epoch !== accountEpoch) return
        if (st?.prefs) uiPrefs = { ...uiPrefs, ...st.prefs }
        const cachedInbox = await Longe.worker('getInbox', {})
        if (epoch !== accountEpoch) return
        if (Array.isArray(cachedInbox?.items) && cachedInbox.items.length) {
          inboxItems = cachedInbox.items
          renderInbox()
        }
        const cachedAct = await Longe.worker('getActivitySnapshot', {})
        if (epoch !== accountEpoch) return
        if (Array.isArray(cachedAct?.days) && cachedAct.days.length) {
          renderActivity(cachedAct)
        }
      } catch {}
      await refreshUnknownOutcomes()
      setStatus('就绪')
      if (pendingPointer) {
        const target = pendingPointer
        pendingPointer = null
        void openItem(target.owner, target.repo, target.kind, target.number)
      }
    }
    booted = true
    Longe.ready()
  }

  // Host R-83. Sent when an account signs in, out or is switched.
  window.addEventListener('longe:account', () => { void boot() })

  void boot()
})()
