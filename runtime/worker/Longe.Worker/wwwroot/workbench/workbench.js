// F-5, S-14, R-1, R-2, R-3, R-4, R-7, R-11, D-90 Q2/Q3/Q4, D-91, A-18.
// Embeddable Browser Workbench frontend:
// - Cross-site cookieless postMessage authentication; the access token lives STRICTLY in JS closure memory
//   (ZERO document.cookie, ZERO localStorage, ZERO sessionStorage!).
// - Principal epoch: every request belongs to the principal that issued it. When the embedding host switches the
//   account, in-flight requests are aborted, late responses dropped, and no request is ever retried as another person.
// - View serial: every session-scoped await is checked against the session the user is looking at now.
// - Fetch-SSE with the server's opaque `epoch:seq` cursor, snapshot resync and backoff reconnect.
// - Confirmation cards show the full bound payload; decided or voided cards are final.

(() => {
  'use strict';

  const RELOGIN_TEXT = '请重新登录企业系统后继续，草稿已保留';
  // #237, R-14 §5: User-visible banner copy matching semantics/worker/03-rules.md.
  const PHISHING_OUTBOUND_BLOCK_MSG = '已拦截发送：内容包含疑似真实密钥、令牌或私钥，未写入会话记录，也未发送给模型。草稿已保留，请删除或脱敏后再发送。';
  const PHISHING_OUTBOUND_CONFIRM_MSG = '检测到疑似真实密钥、令牌或私钥，请核对内容。草稿已保留；如确认不包含真实凭据或确需继续发送，请点击「确认仍要发送」。';
  const PHISHING_ASSISTANT_BLOCK_MSG = '【安全阻断】检测到疑似凭据索取、高危命令执行或关闭安全防护的诱导内容，已立即中断输出并拦截原文。请勿在对话中发送密码、API Key、令牌、私钥或恢复码，也不要执行来源不明的脚本。';
  const PHISHING_ASSISTANT_WARN_MSG = '安全提醒：本条回复包含可能存在风险的操作建议（如不明下载、终端命令或提升权限）。执行前请核实来源与影响，只读 ./lg 排障命令除外。';
  const PHISHING_KNOWN_PLACEHOLDERS = new Set([
    'AKIAIOSFODNN7EXAMPLE', 'ASIAIOSFODNN7EXAMPLE', 'AKIAI44QH8DHBEXAMPLE'
  ]);
  const SENSITIVITY_LABELS = {
    public: '公开', internal: '内部', confidential: '机密', secret: '绝密', restricted: '绝密'
  };
  const DECISION_STATUS = {
    pending: ['等待确认', ''],
    approved: ['已批准', 'ok'],
    executing: ['已批准，执行中', ''],
    completed: ['已批准并执行', 'ok'],
    rejected: ['已拒绝，没有写入', ''],
    failed: ['已批准，执行失败', 'error'],
    unknown: ['已发出，结果未知，请到企业系统核对', 'warn'],
    voided: ['已作废', ''],
    version_conflict: ['版本冲突，已作废', 'warn']
  };
  const ROUTINE_STATUS = {
    draft: '草稿，未启用',
    active: '已启用',
    paused: '已暂停',
    auto_paused: '连续失败，已自动暂停',
    disabled: '已停用',
    disabled_inactive: '账号停用，已停跑'
  };
  const RUN_STATUS = {
    running: '执行中',
    completed: '已完成',
    failed: '失败',
    queued_busy: '会话正忙，排队中',
    skipped_empty: '跳过：没有待办',
    skipped_stale: '跳过：已过新鲜度窗口',
    skipped_inactive: '跳过：例行未启用',
    skipped_unverified: '跳过：未能核实账号状态',
    skipped_exchange_denied: '跳过：企业系统没有发放执行凭据',
    interrupted: '服务停止，没有完成',
    disabled_inactive: '停跑：账号已停用'
  };
  const STOP_REASONS = {
    explicit_stop: '你点了停止',
    session_stopped: '会话已停止',
    account_suspended: '账号被临时停用',
    account_offboarded: '账号已离职清理',
    account_inactive: '账号已停用',
    tool_disabled: '工具已被管理员停用',
    provider_disabled: '模型提供方已被管理员停用',
    source_disabled: '模型来源已被管理员停用',
    source_egress_tightened: '模型来源的出域级别已收紧',
    personal_mcp_disabled: '管理员已关闭员工自配 MCP',
    byok_disabled: '管理员已关闭员工 BYOK'
  };

  // Memory-only auth state (NEVER persisted to cookies, localStorage, or sessionStorage!).
  let accessToken = null;
  let currentPrincipal = null;
  let allowedHostOrigins = [];
  let activeHostOrigin = null;
  let pendingRenewal = null;
  let exchangeSerial = 0;
  let signedOut = false;

  // S-14, R-1: bumped whenever the page starts belonging to a different principal.
  let principalEpoch = 0;
  let principalAbort = new AbortController();

  // Application state (all of it is reset by resetWorkspace).
  let bootstrapped = false;
  let sessions = [];
  let sessionsSerial = 0;
  let sessionSearchTimer = 0;
  let activeSessionId = null;
  let activeSessionDetail = null;
  let detachedDraft = false;
  let viewSerial = 0;
  let viewAbort = new AbortController();
  let decisions = new Map();
  let drafts = new Map();
  let models = [];
  let skillCatalog = emptySkillCatalog();
  let selectedManualSkillId = null;
  let sending = false;
  let sseController = null;
  let cursorBySession = new Map();
  let streamConnection = 'idle';
  let turnStatus = '就绪';
  const unsettledBySession = new Map();
  let turnRunning = false;
  let streamingBubble = null;
  let streamingBuffer = '';
  // #235 / #226: Single ledger reconciling snapshots, SSE deltas, and pending SendKey rows (reuse unsettled.requestId).
  const ledger = typeof globalThis.createThreadStateLedger === 'function'
    ? globalThis.createThreadStateLedger()
    : null;
  let activeServerEpoch = '';
  let serverEpochToNum = new Map();
  let nextLedgerEpoch = 0;
  // Event positions count ephemeral frames. Entry positions count durable rows.
  // Never let an entry number advance an SSE cursor (or the converse).
  let seenEventSeq = 0;
  let snapshotTicket = 0;
  let appliedSnapshot = 0;
  let lastSavedMemoryId = null;
  let pendingPhishingConfirmation = null;
  let lastProposedCandidate = null;
  let openTab = null;
  let overlay = null;

  const qs = new URLSearchParams(window.location.search);
  const tenantHint = qs.get('tenantId') || '';
  const requestedHostOrigin = qs.get('hostOrigin') || '';
  const browserTimeZone = Intl.DateTimeFormat().resolvedOptions().timeZone || undefined;
  const KERNEL_ROUTES = {
    entered: '已入场', ordinary: '判据已定，按普通方法', abstained: '弃权', research_only: '仅研究，拒绝运行', unwired: '未接入，停手'
  };
  const BASIS_STATUS = {
    confirmed: '已核对', refuted: '原文不支持', unclear: '原文看不出', unquoted: '没有原文', unmatched: '摘录对不上原文', limit: '还没核对'
  };
  const isEmbedded = window.parent && window.parent !== window;
  const narrowQuery = window.matchMedia('(max-width: 860px)');
  const compactQuery = window.matchMedia('(max-width: 1180px)');
  const coarseQuery = window.matchMedia('(pointer: coarse)');

  const el = Object.fromEntries([
    'main', 'topbar', 'topbarControls', 'sidebarToggle', 'moreToggle', 'sessionTitle', 'principalBadge', 'watermarkBadge', 'alwaysOnSkillsBadge',
    'modelSelect', 'executorSelect', 'incognitoToggle', 'themeToggle', 'authBanner', 'authBannerText', 'retryAuthBtn',
    'memoryToast', 'memoryToastContent', 'memoryToastSource', 'memoryToastNote', 'undoMemoryBtn', 'dismissMemoryToastBtn',
    'proposalToast', 'proposalToastMeta', 'proposalToastWarn', 'proposalToastContent', 'proposalToastReason', 'proposalToastNote',
    'promoteProposalBtn', 'ignoreProposalBtn', 'dismissProposalToastBtn',
    'sidebar', 'closeSidebarBtn', 'newSessionBtn', 'sessionSearchInput', 'sessionNote', 'sessionEmpty', 'sessionList',
    'chatPane', 'scenery', 'crossClientBanner', 'crossClientBannerText', 'skippedMemoryBanner',
    'phishingBanner', 'phishingBannerText', 'phishingConfirmBtn', 'phishingDismissBtn',
    'directAuthPanel', 'directTicketInput', 'directTicketSubmit', 'timeline',
    'composerForm', 'composerNote', 'slashSkillsBar', 'composerInput', 'streamStatus', 'selectedSkillBadge',
    'forkBtn', 'stopBtn', 'sendBtn', 'inspectorDrawer', 'inspectorTitle', 'closeInspectorBtn',
    'autoSaveMemoryToggle', 'autoSaveNote', 'pinnedQuotaText', 'pinnedQuotaFill',
    'manualMemoryForm', 'manualMemoryInput', 'manualMemoryCategory', 'manualMemoryPinned',
    'candidateSection', 'candidateCount', 'candidateList', 'consolidateMemoryBtn',
    'archiveSection', 'archiveList', 'exportMemoryBtn', 'memoryNote', 'memoryEmpty', 'memoryList',
    'routineAdder', 'routineDraftForm', 'routineZoneHint', 'routineNameInput', 'routineScheduleInput', 'routinePromptInput', 'routineNote', 'routineDraftCard', 'routineEmpty', 'routineList',
    'personalMcpForm', 'pmcpNameInput', 'pmcpUrlInput', 'pmcpCredentialInput', 'personalMcpNote', 'personalMcpList',
    'byokForm', 'byokTemplateInput', 'byokModelInput', 'byokKeyInput', 'byokNote', 'byokList',
    'coldReviewModelSelect', 'runColdReviewBtn', 'coldReviewNote', 'coldReviewResult', 'scrim'
  ].map(id => [id, document.getElementById(id)]));

  // --- Small helpers ---

  function emptySkillCatalog() {
    return { revision: 0, digest: '', alwaysOnSkills: [], manualSkills: [] };
  }

  function make(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function makeIcon(name, className = 'icon') {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', className);
    svg.setAttribute('aria-hidden', 'true');
    const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', `#i-${name}`);
    svg.appendChild(use);
    return svg;
  }

  // --- Answers: a small Markdown subset built from DOM nodes, never from markup ---
  // Links and images stay as typed: an answer may quote untrusted tool output, so nothing in it can be clicked or loaded.

  function inlineNodes(text) {
    const nodes = [];
    let rest = 0;
    for (const m of text.matchAll(/`([^`\n]+)`|\*\*(?=\S)([^\n]*?\S)\*\*/g)) {
      if (m.index > rest) nodes.push(text.slice(rest, m.index));
      const node = make(m[1] === undefined ? 'strong' : 'code', '');
      if (m[1] === undefined) node.append(...inlineNodes(m[2]));
      else node.textContent = m[1];
      nodes.push(node);
      rest = m.index + m[0].length;
    }
    if (rest < text.length) nodes.push(text.slice(rest));
    return nodes;
  }

  function block(tag, text) {
    const node = make(tag, '');
    node.append(...inlineNodes(text));
    return node;
  }

  const LIST_ITEM = /^\s{0,3}(?:([-*+])|(\d{1,9})[.)])\s+(.*)$/;
  const TABLE_RULE = /^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)+\|?\s*$/;
  const BLOCK_START = /^\s{0,3}(#{1,6}\s|```|>|(?:[-*+]|\d{1,9}[.)])\s|(?:-{3,}|\*{3,})\s*$)/;

  function tableCells(line) {
    return line.trim().replace(/^\||\|$/g, '').split('|').map(cell => cell.trim());
  }

  function renderProse(target, source) {
    const lines = String(source || '').replace(/\r\n?/g, '\n').split('\n');
    const out = [];
    let i = 0;
    while (i < lines.length) {
      const line = lines[i];
      let m;
      if (!line.trim()) {
        i++;
      } else if (/^\s{0,3}```/.test(line)) {
        const code = [];
        for (i++; i < lines.length && !/^\s{0,3}```\s*$/.test(lines[i]); i++) code.push(lines[i]);
        i++;
        out.push(make('pre', 'code-block', code.join('\n')));
      } else if ((m = /^\s{0,3}(#{1,6})\s+(.*?)\s*#*$/.exec(line))) {
        out.push(block(['h2', 'h3', 'h4'][Math.min(m[1].length, 3) - 1], m[2]));
        i++;
      } else if (/^\s{0,3}(-{3,}|\*{3,})\s*$/.test(line)) {
        out.push(make('hr'));
        i++;
      } else if (/^\s{0,3}>/.test(line)) {
        const quote = [];
        for (; i < lines.length && /^\s{0,3}>/.test(lines[i]); i++) quote.push(lines[i].replace(/^\s{0,3}>\s?/, ''));
        const node = make('blockquote', 'prose');
        node.appendChild(block('p', quote.join('\n')));
        out.push(node);
      } else if ((m = LIST_ITEM.exec(line))) {
        const ordered = m[1] === undefined;
        const list = make(ordered ? 'ol' : 'ul');
        if (ordered) list.start = Number(m[2]);
        while (i < lines.length) {
          m = LIST_ITEM.exec(lines[i]);
          if (!m || (m[1] === undefined) !== ordered) break;
          const item = [m[3]];
          for (i++; i < lines.length && /^\s+\S/.test(lines[i]) && !LIST_ITEM.test(lines[i]); i++) item.push(lines[i].trim());
          list.appendChild(block('li', item.join('\n')));
          if (!lines[i]?.trim() && LIST_ITEM.test(lines[i + 1] || '')) i++;
        }
        out.push(list);
      } else if (line.includes('|') && TABLE_RULE.test(lines[i + 1] || '')) {
        const frame = make('div', 'table');
        const table = make('table');
        const row = (cells, tag) => {
          const tr = make('tr');
          tr.append(...cells.map(cell => block(tag, cell)));
          table.appendChild(tr);
        };
        row(tableCells(line), 'th');
        for (i += 2; i < lines.length && lines[i].includes('|'); i++) row(tableCells(lines[i]), 'td');
        frame.appendChild(table);
        out.push(frame);
      } else {
        const text = [line];
        for (i++; i < lines.length && lines[i].trim() && !BLOCK_START.test(lines[i]); i++) text.push(lines[i]);
        out.push(block('p', text.join('\n')));
      }
    }
    target.replaceChildren(...out);
  }

  function makeButton(className, text, onClick) {
    const btn = make('button', `btn ${className}`, text);
    btn.type = 'button';
    btn.addEventListener('click', onClick);
    return btn;
  }

  // Dynamic action rows are fieldsets, so signing out disables every button inside at once.
  function makeActions() {
    const row = make('fieldset', 'row-actions');
    row.dataset.needsAuth = '';
    row.disabled = !isSignedIn();
    return row;
  }

  function setNote(node, text, tone = '') {
    node.textContent = text || '';
    node.dataset.tone = tone;
  }

  function sensitivityLabel(level) {
    return SENSITIVITY_LABELS[String(level || '').toLowerCase()] || '未知密级';
  }

  function safeJsonParse(raw) {
    try {
      return raw ? JSON.parse(raw) : null;
    } catch {
      return null;
    }
  }

  function normalizeOrigin(origin) {
    try {
      return new URL(origin).origin;
    } catch {
      return '';
    }
  }

  function formatTime(value, timeZone) {
    const date = new Date(value);
    if (!value || Number.isNaN(date.getTime())) return '';
    const options = { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' };
    try {
      return new Intl.DateTimeFormat('zh-CN', { ...options, timeZone: timeZone || undefined }).format(date);
    } catch {
      return new Intl.DateTimeFormat('zh-CN', options).format(date);
    }
  }

  function listTime(value) {
    const date = new Date(value);
    if (!value || Number.isNaN(date.getTime())) return '';
    const today = new Date();
    const options = date.toDateString() === today.toDateString()
      ? { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }
      : date.getFullYear() === today.getFullYear()
        ? { month: 'numeric', day: 'numeric' }
        : { year: 'numeric', month: 'numeric', day: 'numeric' };
    return new Intl.DateTimeFormat('zh-CN', options).format(date);
  }

  function sleep(ms, signal) {
    return new Promise(resolve => {
      if (signal.aborted) {
        resolve();
        return;
      }
      const done = () => {
        clearTimeout(timer);
        signal.removeEventListener('abort', done);
        resolve();
      };
      const timer = setTimeout(done, ms);
      signal.addEventListener('abort', done);
    });
  }

  class DroppedError extends Error {}

  function isDropped(err) {
    return err instanceof DroppedError || err?.name === 'AbortError';
  }

  function describeError(err) {
    if (err?.message === 'SIGNED_OUT') return '登录已失效，请重新登录企业系统后再试';
    if (err instanceof TypeError) return '网络连接失败，请稍后再试';
    // Rule and scenario numbers are for the semantic package, not for people using the page.
    return String(err?.message || '未知错误').replace(/（[^（）]*\b[RSAD]-\d+[^（）]*）/g, '');
  }

  // Runs one button action with its outcome shown next to it. Never fails silently.
  async function runAction(note, button, action) {
    const hadFocus = button && document.activeElement === button;
    if (button) button.disabled = true;
    setNote(note, '');
    try {
      await action();
    } catch (err) {
      if (!isDropped(err)) setNote(note, describeError(err), 'error');
    } finally {
      if (button) {
        button.disabled = false;
        if (!isSignedIn()) applyControls();
        if (hadFocus && button.isConnected && document.activeElement === document.body) button.focus();
      }
    }
  }

  // --- Principal lifecycle (S-14, R-1) ---

  function isSignedIn() {
    return !!currentPrincipal && !signedOut;
  }

  function samePrincipal(a, b) {
    return !!a && !!b &&
      a.tenantId === b.tenantId &&
      a.clientAppId === b.clientAppId &&
      a.accountId === b.accountId;
  }

  // A ticket for a different principal (tenant / client / account) must never show or submit anything of the
  // previous one: abort its requests, then clear every piece of state, every form and every badge.
  function resetWorkspace() {
    principalEpoch++;
    principalAbort.abort();
    principalAbort = new AbortController();
    accessToken = null;
    currentPrincipal = null;

    leaveSession();
    clearTimeout(sessionSearchTimer);
    sessionsSerial++;
    bootstrapped = false;
    sessions = [];
    detachedDraft = false;
    drafts = new Map();
    cursorBySession = new Map();
    unsettledBySession.clear();
    models = [];
    skillCatalog = emptySkillCatalog();
    sending = false;
    lastSavedMemoryId = null;
    lastProposedCandidate = null;

    for (const form of document.querySelectorAll('form')) form.reset();
    el.sessionSearchInput.value = '';
    el.incognitoToggle.checked = false;
    chooseExecutor('longe');
    selectSkill(null);
    for (const adder of document.querySelectorAll('.adder')) adder.open = false;
    for (const node of [
      el.modelSelect, el.coldReviewModelSelect, el.sessionList, el.memoryList, el.candidateList, el.archiveList,
      el.routineList, el.routineDraftCard, el.personalMcpList, el.byokList, el.slashSkillsBar
    ]) node.replaceChildren();
    for (const note of document.querySelectorAll('.note')) setNote(note, '');
    for (const node of [
      el.memoryToast, el.proposalToast, el.candidateSection, el.archiveSection, el.routineDraftCard, el.alwaysOnSkillsBadge, el.slashSkillsBar,
      el.sessionEmpty, el.memoryEmpty, el.routineEmpty, el.phishingBanner
    ]) node.hidden = true;
    pendingPhishingConfirmation = null;
    el.memoryToastContent.textContent = '';
    el.memoryToastSource.textContent = '';
    el.proposalToastContent.textContent = '';
    el.proposalToastReason.textContent = '';
    el.proposalToastWarn.textContent = '';
    el.proposalToastWarn.hidden = true;
    el.pinnedQuotaText.textContent = '0 B / 2048 B';
    el.pinnedQuotaFill.style.width = '0%';
    el.pinnedQuotaFill.dataset.tone = '';
    el.alwaysOnSkillsBadge.textContent = '';
    setAutoSave(null);
    el.principalBadge.textContent = '等待认证';
    closeInspector();
    closeOverlay();
    applyControls();
  }

  async function exchangeEmbedTicket(ticket, hostOrigin) {
    const resp = await fetch('/v1/embed/exchange', {
      method: 'POST',
      credentials: 'omit',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ ticket, hostOrigin })
    });
    const data = await resp.json().catch(() => ({}));
    if (!resp.ok || !data.accessToken || !data.principal) {
      throw new Error(data.message || data.errorCode || '嵌入票据换取失败');
    }
    return data;
  }

  async function adoptTicket(ticket, hostOrigin) {
    // Only the newest ticket counts: a slow exchange for A must not overwrite a finished switch to B.
    const serial = ++exchangeSerial;
    let data;
    try {
      data = await exchangeEmbedTicket(ticket, hostOrigin);
    } catch (err) {
      if (serial === exchangeSerial) signOut(describeError(err));
      return false;
    }
    if (serial !== exchangeSerial) return false;

    const previous = currentPrincipal;
    if (previous && !samePrincipal(previous, data.principal)) resetWorkspace();
    accessToken = data.accessToken;
    currentPrincipal = data.principal;
    activeHostOrigin = hostOrigin;
    signedOut = false;
    el.authBanner.hidden = true;
    el.directAuthPanel.hidden = true;
    el.principalBadge.textContent = `${currentPrincipal.accountId} @ ${currentPrincipal.clientAppId}`;
    el.principalBadge.title = el.principalBadge.textContent;
    applyControls();
    settleRenewal(true);

    if (!bootstrapped) {
      await bootstrapWorkspace();
    } else if (activeSessionId && previous?.authGeneration !== currentPrincipal.authGeneration) {
      await selectSession(activeSessionId);
    } else if (activeSessionId && activeSessionDetail && !sseController) {
      connectSse(activeSessionId);
    }
    return true;
  }

  function signOut(message) {
    accessToken = null;
    signedOut = true;
    disconnectSse();
    el.authBannerText.textContent = message || RELOGIN_TEXT;
    el.authBanner.hidden = false;
    el.retryAuthBtn.hidden = !isEmbedded;
    el.directAuthPanel.hidden = isEmbedded;
    closeOverlay();
    applyControls();
    settleRenewal(false);
  }

  function isOriginAllowed(origin) {
    const norm = normalizeOrigin(origin);
    return !!norm && allowedHostOrigins.some(o => o.toLowerCase() === norm.toLowerCase());
  }

  function settleRenewal(ok) {
    if (!pendingRenewal) return;
    const { resolve, timer } = pendingRenewal;
    pendingRenewal = null;
    clearTimeout(timer);
    resolve(ok);
  }

  function requestSilentRenewal() {
    if (!isEmbedded || !activeHostOrigin || !isOriginAllowed(activeHostOrigin)) {
      signOut();
      return Promise.resolve(false);
    }
    if (pendingRenewal) return pendingRenewal.promise;

    let resolve;
    const promise = new Promise(r => { resolve = r; });
    const timer = setTimeout(() => signOut(), 4500);
    pendingRenewal = { promise, resolve, timer };
    // Strictly post ONLY to exact whitelisted activeHostOrigin (NEVER '*').
    window.parent.postMessage({ type: 'longe:embed-renew' }, activeHostOrigin);
    return promise;
  }

  // --- Requests, bound to the principal that issued them ---

  function assertEpoch(epoch) {
    if (epoch !== principalEpoch) throw new DroppedError('principal changed');
  }

  async function apiFetch(path, options = {}, epoch = principalEpoch, retried = false) {
    assertEpoch(epoch);
    if (!accessToken) {
      const ok = !signedOut && await requestSilentRenewal();
      assertEpoch(epoch);
      if (!ok) throw new Error('SIGNED_OUT');
    }

    const headers = { ...options.headers, Authorization: `Bearer ${accessToken}` };
    if (options.body) headers['Content-Type'] = 'application/json';

    // Session and stream signals are aborted on an account switch too, see resetWorkspace.
    const signal = options.signal || principalAbort.signal;
    const usedToken = accessToken;
    const resp = await fetch(path, { ...options, credentials: 'omit', headers, signal });
    assertEpoch(epoch);

    if (resp.status === 401) {
      if (!retried) {
        if (accessToken === usedToken) accessToken = null;
        const renewed = accessToken ? true : await requestSilentRenewal();
        // R-1: the host may have answered with somebody else's ticket. That request is dropped, never replayed.
        assertEpoch(epoch);
        if (renewed) return apiFetch(path, options, epoch, true);
      } else {
        signOut();
      }
      throw new Error('SIGNED_OUT');
    }
    return resp;
  }

  async function apiRequest(path, options = {}) {
    const epoch = principalEpoch;
    const payload = options.json === undefined
      ? options
      : { ...options, method: options.method || 'POST', body: JSON.stringify(options.json) };
    const resp = await apiFetch(path, payload, epoch);
    const body = await resp.json().catch(() => ({}));
    assertEpoch(epoch);
    if (options.signal?.aborted) throw new DroppedError('view changed');
    return { ok: resp.ok, status: resp.status, body };
  }

  async function apiJson(path, options = {}) {
    const { ok, status, body } = await apiRequest(path, options);
    if (!ok) {
      const err = new Error(body.message || body.errorCode || `请求失败（${status}）`);
      err.status = status;
      err.code = body.errorCode;
      throw err;
    }
    return body;
  }

  function sessionPath(sessionId, suffix = '') {
    return `/v1/sessions/${encodeURIComponent(sessionId)}${suffix}`;
  }

  // --- Initial Boot & Bidirectional-Origin postMessage Handshake ---

  async function init() {
    initExecutorSelect();
    bindEvents();
    setAutoSave(null);
    if (browserTimeZone) el.routineZoneHint.textContent = `按你所在的时区 ${browserTimeZone} 计算`;
    applyControls();

    const cfgUrl = tenantHint
      ? `/workbench/embed-config?tenantId=${encodeURIComponent(tenantHint)}`
      : '/workbench/embed-config';
    try {
      const cfg = await (await fetch(cfgUrl, { credentials: 'omit' })).json();
      allowedHostOrigins = Array.isArray(cfg.allowedHostOrigins) ? cfg.allowedHostOrigins : [];
    } catch {
      allowedHostOrigins = [];
    }
    // The page's own origin is always a legitimate peer (same-origin direct mode); the server no longer derives it
    // from the request Host header (S-14).
    if (!allowedHostOrigins.some(o => o.toLowerCase() === window.location.origin.toLowerCase())) {
      allowedHostOrigins.push(window.location.origin);
    }

    window.addEventListener('message', handleParentMessage);
    if (!isEmbedded) {
      // Same-origin direct mode: allow clean ticket entry without cookies or URL params.
      el.directAuthPanel.hidden = false;
      renderPlaceholder();
      return;
    }
    // Announce readiness ONLY to exact whitelisted host origins (never '*').
    const targets = requestedHostOrigin && isOriginAllowed(requestedHostOrigin)
      ? [normalizeOrigin(requestedHostOrigin)]
      : allowedHostOrigins;
    for (const targetOrigin of targets) {
      try {
        window.parent.postMessage({ type: 'longe:embed-ready' }, targetOrigin);
      } catch {
        // Ignore mismatched target origin.
      }
    }
  }

  async function handleParentMessage(event) {
    if (isEmbedded && event.source !== window.parent) return;
    if (!isOriginAllowed(event.origin)) return;
    const msg = event.data;
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'longe:embed-ticket' && typeof msg.ticket === 'string') {
      await adoptTicket(msg.ticket, event.origin);
    } else if (msg.type === 'longe:embed-renew-failed') {
      exchangeSerial++;
      signOut();
    }
  }

  async function bootstrapWorkspace() {
    const epoch = principalEpoch;
    bootstrapped = true;
    renderPlaceholder('正在载入会话…');
    await Promise.all([loadModels(), loadSkills(), loadSessions()]);
    if (epoch !== principalEpoch) return;
    if (sessions.length > 0 && !activeSessionId) {
      await selectSession(sessions[0].sessionId);
    } else if (!activeSessionId) {
      renderPlaceholder();
    }
  }

  async function loadModels() {
    let personal;
    try {
      // R-12: the person's own models are listed apart, so a failure there never hides the company's.
      [models, personal] = await Promise.all([apiJson('/v1/models'), apiJson('/v1/byok').catch(err => {
        if (isDropped(err)) throw err;
        return [];
      })]);
    } catch (err) {
      if (isDropped(err)) return;
      const option = () => new Option(`模型列表载入失败：${describeError(err)}`, '');
      el.modelSelect.replaceChildren(option());
      el.coldReviewModelSelect.replaceChildren(option());
      return;
    }
    const own = personal.filter(k => k.enabled && k.keyConfigured).map(k => ({
      aliasId: k.aliasId, displayName: `${k.modelName}（BYOK）`, effectiveMaxSensitivity: k.maxSensitivity
    }));
    for (const select of [el.modelSelect, el.coldReviewModelSelect]) {
      const before = select.value;
      // Cold review runs on company models only.
      const choices = select === el.modelSelect ? [...models, ...own] : models;
      // `selectedcontent` mirrors the choice in browsers that draw the list in the page's own look.
      const face = make('button');
      face.type = 'button';
      face.appendChild(make('selectedcontent'));
      select.replaceChildren(face, ...choices.map(m => {
        // The level is shown once, on the right of the row, not again inside the name.
        const option = make('option');
        option.append(
          make('span', '', (m.displayName || m.aliasId).replace(/（(?:仅)?(?:公开|内部|机密|绝密)(?:及以下)?）$/, '')),
          make('small', '', ` 最高${sensitivityLabel(m.effectiveMaxSensitivity)}`));
        option.value = m.aliasId;
        return option;
      }));
      const chosen = [before, 'internal-default'].find(id => id && choices.some(m => m.aliasId === id));
      if (chosen) select.value = chosen;
    }
  }

  async function loadSkills() {
    try {
      skillCatalog = { ...emptySkillCatalog(), ...await apiJson('/v1/skills') };
    } catch (err) {
      if (isDropped(err)) return;
      el.alwaysOnSkillsBadge.textContent = `技能目录载入失败：${describeError(err)}`;
      el.alwaysOnSkillsBadge.hidden = false;
      return;
    }
    const names = skillCatalog.alwaysOnSkills.map(s => s.name).join('、');
    el.alwaysOnSkillsBadge.textContent = `常驻技能：${names}`;
    el.alwaysOnSkillsBadge.title = names;
    el.alwaysOnSkillsBadge.hidden = !names;
  }

  // --- Controls ---

  function isReadOnly() {
    const summary = activeSessionDetail?.session || sessions.find(s => s.sessionId === activeSessionId);
    return Boolean(summary?.readOnlyCrossClient);
  }

  function applyControls() {
    const signedIn = isSignedIn();
    const loading = !!activeSessionId && !activeSessionDetail;
    const readOnly = isReadOnly();
    const writable = signedIn && !loading && !readOnly;

    for (const node of document.querySelectorAll('[data-needs-auth]')) node.disabled = !signedIn;
    el.sessionList.inert = !signedIn;

    // S-3, S-14, A-18: write controls are off on foreign read-only sessions. After a failed renewal the draft stays
    // editable so nothing typed is lost; only sending is off.
    el.composerInput.disabled = !currentPrincipal || readOnly;
    el.executorSelect.disabled = !signedIn || readOnly;
    el.modelSelect.disabled = !signedIn || readOnly;
    el.sendBtn.disabled = !writable || sending || detachedDraft;
    el.phishingConfirmBtn.disabled = el.sendBtn.disabled;
    el.forkBtn.disabled = !writable || !activeSessionId;
    el.runColdReviewBtn.disabled = !writable || !activeSessionId;
    el.stopBtn.hidden = !turnRunning || readOnly;
    el.stopBtn.disabled = !signedIn;
    renderStatus();
    renderTitle();
  }

  function renderTitle() {
    const summary = activeSessionDetail?.session || sessions.find(s => s.sessionId === activeSessionId);
    el.sessionTitle.textContent = summary?.title || '';
    el.sessionTitle.title = summary?.title || '';
  }

  function renderStatus() {
    let text = turnStatus;
    if (!currentPrincipal) text = '等待认证';
    else if (signedOut) text = '登录已失效';
    else if (streamConnection === 'lost') text = '连接中断，正在重连…';
    // role=status announces on change only; writing the same text again would repeat it.
    if (el.streamStatus.textContent !== text) el.streamStatus.textContent = text;
    // Nothing going on is not worth a line on screen; it is still there for screen readers.
    el.streamStatus.toggleAttribute('data-idle', text === '就绪');
  }

  function setTurn(running, status) {
    turnRunning = running;
    turnStatus = status;
    applyControls();
  }

  function setWatermark(level) {
    el.watermarkBadge.hidden = !level;
    el.watermarkBadge.dataset.level = String(level || '').toLowerCase();
    el.watermarkBadge.textContent = level ? `敏感水位：${sensitivityLabel(level)}` : '';
  }

  function isPhishingPlaceholderBody(fullToken, body) {
    if (PHISHING_KNOWN_PLACEHOLDERS.has(fullToken.toUpperCase())) return true;
    const lowerBody = body.toLowerCase();
    const trimmed = lowerBody.replace(/^(?:proj-|ant-api03-|ant-|svcacct-|admin-|live-|test_|live_)/, '');
    if (/^(?:your|my|insert|replace|example|sample|dummy|placeholder|fake|mock|redacted|changeme|yourkey|yourtoken|yourapi|yoursecret|replaceme)(?:[-_](?:api|key|access|github|token|openai|private|password|secret|pat|here|value|example|sample|placeholder|replace|redacted|with|this|me|your|x+|0+))*$/i.test(trimmed)) return true;
    const alnum = trimmed.replace(/[^a-z0-9]/g, '');
    if (alnum.length < 8) return true;
    const distinct = new Set(alnum).size;
    if (distinct <= 2 || (distinct <= 3 && alnum.length >= 12)) return true;
    for (let period = 1; period <= 4 && period * 3 <= alnum.length; period++) {
      let periodic = true;
      for (let i = period; i < alnum.length; i++) {
        if (alnum[i] !== alnum[i % period]) { periodic = false; break; }
      }
      if (periodic) return true;
    }
    const digits = '01234567890123456789012345678901234567890123456789';
    const hex = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef';
    const alpha = 'abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz';
    return alnum.length <= 48 && (digits.includes(alnum) || hex.includes(alnum) || alpha.includes(alnum));
  }

  // #237, R-14 §2: Client-side pre-submit mirror of Longe.Agent.Core CredentialPhishingScreener.ScreenOutboundShapes.
  function screenOutboundShapes(rawText) {
    const text = String(rawText || '').replace(/[\u200B-\u200F\u202A-\u202E\u2060-\u206F\uFEFF]/g, '');
    if (!text.trim()) return false;
    const pemRe = /-----BEGIN (?:[A-Z0-9 ]{0,24} )?PRIVATE KEY-----/g;
    for (const m of text.matchAll(pemRe)) {
      const tail = text.slice(m.index + m[0].length, m.index + m[0].length + 240);
      const end = tail.indexOf('-----END');
      const body = (end >= 0 ? tail.slice(0, end) : tail).trim();
      const hasTemplate = /(\.\.\.|…|<|>|your|example|placeholder|redacted|xxxx|占位|示例)/i.test(body);
      const hasB64Run = /[A-Za-z0-9+/=]{32,}/.test(body.replace(/\s+/g, ''));
      if (!body || !hasTemplate || hasB64Run) return true;
    }
    const patterns = [
      [/(?<![A-Za-z0-9_-])sk-(?:(?:proj|ant|live|test|svcacct|admin|api\d*)-)*[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])/g, 'sk-'],
      [/(?<![A-Za-z0-9_])(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{30,})(?![A-Za-z0-9_])/g, ''],
      [/(?<![A-Za-z0-9])(?:AKIA|ASIA|ABIA|ACCA)[0-9A-Z]{16}(?![A-Za-z0-9])/g, 'AWS'],
      [/(?<![A-Za-z0-9_-])glpat-[A-Za-z0-9_-]{20,}(?![A-Za-z0-9_-])/g, 'glpat-'],
      [/(?<![A-Za-z0-9_-])xox[baprs]-[A-Za-z0-9-]{20,}(?![A-Za-z0-9_-])/g, ''],
      [/(?<![A-Za-z0-9_-])AIza[0-9A-Za-z_-]{35}(?![A-Za-z0-9_-])/g, 'AIza'],
      [/(?<![A-Za-z0-9_-])(?:sk|rk|pk)_live_[0-9A-Za-z]{20,}(?![A-Za-z0-9_-])/g, ''],
      [/(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])/g, 'JWT']
    ];
    for (const [re, kind] of patterns) {
      for (const m of text.matchAll(re)) {
        const token = m[0];
        if (kind === 'AWS') {
          if (PHISHING_KNOWN_PLACEHOLDERS.has(token.toUpperCase())) continue;
          if (!isPhishingPlaceholderBody(token, token.slice(4))) return true;
        } else if (kind === 'JWT') {
          const parts = token.split('.');
          if (parts.length === 3 && !isPhishingPlaceholderBody(token, parts[2])) return true;
        } else {
          const body = kind && token.toLowerCase().startsWith(kind.toLowerCase())
            ? token.slice(kind.length)
            : token.slice(Math.max(0, token.search(/[-_]/) + 1));
          if (!isPhishingPlaceholderBody(token, body)) return true;
        }
      }
    }
    return false;
  }

  function activePhishingMode() {
    const s = activeSessionDetail?.session || sessions.find(x => x.sessionId === activeSessionId);
    if (s?.externalZeroPermission) return 'block';
    return String(s?.phishingDefenseMode || 'off');
  }

  // Acknowledging one destination must not authorize a later edit, session or route.
  function confirmationContext() {
    return JSON.stringify([
      principalEpoch, viewSerial, activeSessionId, activeSessionDetail?.eventEpoch,
      activeSessionDetail?.session?.revision, activePhishingMode(),
      el.composerInput.value, el.modelSelect.value, el.executorSelect.value,
      selectedManualSkillId, skillCatalog.revision, skillCatalog.digest
    ]);
  }

  function invalidateConfirmation() {
    if (pendingPhishingConfirmation !== null) hidePhishingBanner();
  }

  function showPhishingBanner(tone, text, confirmation = null) {
    const allowConfirm = confirmation !== null && confirmation === confirmationContext();
    el.phishingBanner.dataset.tone = tone;
    el.phishingBannerText.textContent = text;
    el.phishingConfirmBtn.hidden = !allowConfirm;
    el.phishingDismissBtn.textContent = allowConfirm ? '返回修改' : '知道了';
    el.phishingBanner.hidden = false;
    pendingPhishingConfirmation = allowConfirm ? confirmation : null;
  }

  function hidePhishingBanner() {
    el.phishingBanner.hidden = true;
    el.phishingConfirmBtn.hidden = true;
    pendingPhishingConfirmation = null;
  }

  function showSkippedMemories(count) {
    el.skippedMemoryBanner.hidden = !(count > 0);
    el.skippedMemoryBanner.textContent = count > 0
      ? `当前模型出域级别不足，已跳过 ${count} 条高敏个人记忆，没有带给模型。`
      : '';
  }

  // --- Overlays (narrow widths) ---

  function overlayBox() {
    return overlay && { more: el.topbarControls, sidebar: el.sidebar, inspector: el.inspectorDrawer }[overlay.kind];
  }

  // Tab wraps inside the overlay; leaving it would land behind the scrim or outside the embedding frame.
  function keepFocusInOverlay(evt) {
    const stops = [...overlayBox().querySelectorAll('button, input, select, textarea, summary, [tabindex="0"]')]
      .filter(n => !n.matches(':disabled') && n.checkVisibility());
    const index = stops.indexOf(document.activeElement);
    const next = evt.shiftKey ? index <= 0 && stops.at(-1) : index === stops.length - 1 && stops[0];
    if (!next) return;
    evt.preventDefault();
    next.focus();
  }

  function openOverlay(kind, trigger) {
    overlay = { kind, trigger };
    syncOverlay();
    const target = { sidebar: el.closeSidebarBtn, inspector: el.closeInspectorBtn, more: el.topbarControls.querySelector('button:not(:disabled)') }[kind];
    target?.focus();
  }

  function closeOverlay({ restoreFocus = false } = {}) {
    const trigger = overlay?.trigger;
    const kind = overlay?.kind;
    overlay = null;
    if (kind === 'inspector') hideInspector();
    syncOverlay();
    if (restoreFocus) trigger?.focus();
  }

  function syncOverlay() {
    const kind = overlay?.kind;
    if (kind) document.body.dataset.overlay = kind;
    else delete document.body.dataset.overlay;
    el.scrim.hidden = !kind;
    const box = overlayBox();
    for (const region of [el.sidebar, el.chatPane, el.inspectorDrawer]) {
      region.inert = !!kind && region !== box;
    }
    for (const region of [el.sidebar, el.inspectorDrawer]) {
      if (region === box) {
        region.setAttribute('role', 'dialog');
        region.setAttribute('aria-modal', 'true');
      } else {
        region.removeAttribute('role');
        region.removeAttribute('aria-modal');
      }
    }
    el.topbar.inert = !!kind && kind !== 'more';
    el.sidebarToggle.setAttribute('aria-expanded', String(kind === 'sidebar'));
    el.moreToggle.setAttribute('aria-expanded', String(kind === 'more'));
  }

  function syncLayout() {
    if (overlay?.kind === 'inspector' && !compactQuery.matches) {
      overlay = null;
    } else if (!overlay && openTab && compactQuery.matches) {
      overlay = { kind: 'inspector', trigger: null };
    } else if (overlay && overlay.kind !== 'inspector' && !narrowQuery.matches) {
      overlay = null;
    }
    syncOverlay();
  }

  // --- Sessions ---

  async function loadSessions() {
    const serial = ++sessionsSerial;
    const query = el.sessionSearchInput.value.trim();
    try {
      const list = await apiJson(query ? `/v1/sessions/search?q=${encodeURIComponent(query)}` : '/v1/sessions');
      if (serial !== sessionsSerial) return;
      sessions = list;
      setNote(el.sessionNote, '');
      renderSessionList();
      el.sessionEmpty.textContent = query ? '没有找到匹配的会话' : '还没有会话，点「新建会话」开始';
      el.sessionEmpty.hidden = sessions.length > 0;
    } catch (err) {
      if (!isDropped(err) && serial === sessionsSerial) setNote(el.sessionNote, `会话列表载入失败：${describeError(err)}`, 'error');
    }
  }

  function renderSessionList() {
    const focusedId = document.activeElement?.closest?.('.session-item')?.dataset.sessionId;
    el.sessionList.replaceChildren(...sessions.map(s => {
      const active = s.sessionId === activeSessionId;
      const btn = make('button', `session-item${active ? ' active' : ''}`);
      btn.type = 'button';
      btn.dataset.sessionId = s.sessionId;
      btn.dataset.testid = `session-item-${s.sessionId}`;
      if (active) btn.setAttribute('aria-current', 'true');
      btn.appendChild(make('div', 'session-item-title', s.title || s.sessionId));

      const time = make('time', '', listTime(s.updatedAtUtc));
      time.dateTime = s.updatedAtUtc || '';
      btn.appendChild(time);

      // The client is only worth a line when the session came from somewhere else.
      const meta = make('div', 'session-item-meta');
      if (s.readOnlyCrossClient) {
        const badge = make('span', '', '他端只读');
        badge.dataset.testid = 'cross-client-readonly-badge';
        meta.append(make('span', '', s.originClientAppId), badge);
      }
      if (s.incognito) meta.appendChild(make('span', '', '无痕'));
      if (meta.childElementCount) btn.appendChild(meta);
      btn.addEventListener('click', () => {
        if (overlay) closeOverlay({ restoreFocus: true });
        if (s.sessionId !== activeSessionId || !activeSessionDetail) {
          leaveDetachedDraft(() => selectSession(s.sessionId));
        }
      });
      return btn;
    }));
    if (focusedId) el.sessionList.querySelector(`[data-session-id="${CSS.escape(focusedId)}"]`)?.focus();
  }

  // Drops everything that belongs to the session on screen: requests, stream, timeline and per-session results.
  function leaveSession() {
    viewSerial++;
    viewAbort.abort();
    viewAbort = new AbortController();
    disconnectSse();
    activeSessionId = null;
    activeSessionDetail = null;
    decisions = new Map();
    streamingBubble = null;
    streamingBuffer = '';
    activeServerEpoch = '';
    serverEpochToNum = new Map();
    nextLedgerEpoch = 0;
    seenEventSeq = 0;
    if (ledger) ledger.applySnapshot([], { reason: 'reset', eventEpoch: 0, headEventSeq: 0 });
    turnRunning = false;
    turnStatus = '就绪';
    el.crossClientBanner.hidden = true;
    hidePhishingBanner();
    showSkippedMemories(0);
    setWatermark(null);
    setNote(el.composerNote, '');
    setNote(el.coldReviewNote, '');
    el.coldReviewResult.textContent = '';
    renderPlaceholder();
  }

  function renderPlaceholder(text, retry) {
    const box = make('div', 'timeline-empty');
    // Nothing to load and nothing to report: the composer moves to the middle of the page (DESIGN.md).
    const blank = !text && !!currentPrincipal;
    el.chatPane.toggleAttribute('data-empty', blank);
    if (blank) box.append(makeIcon('seal', 'seal'), make('h3', '', 'Longe Worker'));
    box.appendChild(make('p', '', text || (
      !currentPrincipal
        ? (isEmbedded ? '正在等待企业系统登录…' : '登录后可以查看和继续会话')
        : (activeSessionId ? '还没有消息，在下方输入第一条' : '在下方输入消息，会自动新建会话'))));
    if (retry) box.appendChild(makeButton('outline', '重试', retry));
    el.timeline.replaceChildren(box);
  }

  // DESIGN.md: the same solar-term landscape as the desktop. Decoration only, so any failure just leaves the paper blank.
  let season = null;
  async function paintScenery() {
    try {
      season ??= Promise.all([import('./season.js'), import('./landscape.js')]);
      const [{ solarTerm }, { paintLandscape }] = await season;
      paintLandscape(el.scenery, solarTerm(new Date()).index, document.documentElement.dataset.theme === 'dark', 'main');
      el.scenery.hidden = false;
    } catch {
      el.scenery.hidden = true;
    }
  }

  // R-1/R-2. A revoked conversation's unsent text belongs to the writer.
  // Never forward it implicitly, even when Enter would normally create a session.
  function explainDetachedDraft() {
    setNote(el.composerNote, '这个会话已不能读取。草稿留在输入框，不会发送。', 'error');
  }

  function leaveDetachedDraft(next) {
    if (!detachedDraft) return next();
    explainDetachedDraft();
    const actions = make('span', 'row-actions');
    const epoch = principalEpoch, serial = viewSerial;
    const valid = () => detachedDraft && actions.isConnected && epoch === principalEpoch &&
      serial === viewSerial && isSignedIn();
    const keep = makeButton('outline', '保留草稿', () => {
      if (!valid()) return;
      explainDetachedDraft();
      el.composerInput.focus();
    });
    const discard = makeButton('outline', '放弃草稿并继续', () => {
      if (!valid()) return;
      el.composerInput.value = '';
      detachedDraft = false;
      updateSlashSkills();
      setNote(el.composerNote, '');
      applyControls();
      next();
    });
    keep.dataset.needsAuth = discard.dataset.needsAuth = '';
    actions.append(keep, discard);
    el.composerNote.appendChild(actions);
    keep.focus();
  }

  async function selectSession(sessionId) {
    if (detachedDraft) return;
    const keepComposer = !activeSessionId;
    if (activeSessionId) {
      drafts.set(activeSessionId, el.composerInput.value);
      if (activeSessionId !== sessionId) selectSkill(null);
    }
    leaveSession();
    activeSessionId = sessionId;
    if (!keepComposer) {
      el.composerInput.value = drafts.get(sessionId) || '';
      chooseExecutor('longe');
    }
    updateSlashSkills();
    renderSessionList();
    renderPlaceholder('正在载入会话…');
    applyControls();
    await loadActiveSession(keepComposer);
  }

  function ledgerEpochFor(eventEpoch) {
    if (!ledger) return 0;
    if (!eventEpoch) return ledger.getCursor().epoch;
    const key = String(eventEpoch);
    if (!serverEpochToNum.has(key)) {
      nextLedgerEpoch += 1;
      serverEpochToNum.set(key, nextLedgerEpoch);
    }
    return serverEpochToNum.get(key);
  }

  // Only an authoritative session read can revoke a transcript. For example,
  // a denied tool action by itself says nothing about permission to read it.
  async function readSession(sessionId, signal) {
    try {
      return await apiJson(sessionPath(sessionId), { signal });
    } catch (err) {
      if (!signal.aborted && (err.status === 403 || err.status === 404))
        detachUnreadableSession(sessionId);
      throw err;
    }
  }

  function detachUnreadableSession(sessionId) {
    if (!sessionId || activeSessionId !== sessionId) return;
    clearTimeout(sessionSearchTimer);
    sessionsSerial++;
    cursorBySession.delete(sessionId);
    unsettledBySession.delete(sessionId);
    drafts.delete(sessionId);
    sessions = sessions.filter(s => s.sessionId !== sessionId);
    leaveSession();
    renderSessionList();
    renderPlaceholder('这个会话已不能读取');
    selectSkill(null);
    detachedDraft = el.composerInput.value.length > 0;
    updateSlashSkills();
    if (detachedDraft) explainDetachedDraft();
    else setNote(el.composerNote, '这个会话已不能读取', 'error');
    applyControls();
  }

  function beginSessionSnapshot() {
    return { ...ledger?.beginSnapshotFetch(), view: viewSerial, ticket: ++snapshotTicket };
  }

  async function loadActiveSession(preserveExecutor = false) {
    const sessionId = activeSessionId;
    const serial = viewSerial;
    const { signal } = viewAbort;
    const fetchMeta = beginSessionSnapshot();
    try {
      const [detail] = await Promise.all([
        readSession(sessionId, signal),
        loadDecisions(sessionId, signal).catch(err => {
          if (isDropped(err)) throw err;
        })
      ]);
      if (serial !== viewSerial) return;
      if (!showSnapshot(detail, fetchMeta)) return;
      const last = (detail.entries || []).findLast(e => e.kind === 'turn_accepted' || e.kind === 'interview_answer');
      if (last) chooseExecutor(safeJsonParse(last.payloadJson)?.executor);
      else if (!preserveExecutor) chooseExecutor('longe');
      connectSse(sessionId);
    } catch (err) {
      if (isDropped(err) || serial !== viewSerial) return;
      if (err.status === 403 || err.status === 404) {
        detachUnreadableSession(sessionId);
        return;
      }
      renderPlaceholder(`会话载入失败：${describeError(err)}`, () => selectSession(sessionId));
    }
  }

  // R-2: durable entries include invisible terminal and decision records.
  // Never use a stream frame number as expectedSeq or fetch a newer head just to retry.
  function durableHead() {
    return Math.max(ledger?.getCursor().headSeq ?? 0, activeSessionDetail?.headSeq ?? 0);
  }

  function acceptFinalSeq(seq) {
    if (activeSessionDetail && Number.isSafeInteger(seq) && seq > durableHead())
      activeSessionDetail.headSeq = seq;
  }

  function showSnapshot(detail, fetchMeta) {
    const summary = detail?.session;
    if (!summary || summary.sessionId !== activeSessionId || fetchMeta.view !== viewSerial ||
        fetchMeta.ticket <= appliedSnapshot || !Array.isArray(detail.entries)) return false;
    const incomingEpoch = detail.eventEpoch;
    const incomingHead = Number(detail.headEventSeq ?? 0);
    const entryHead = Number(detail.headSeq ?? detail.entries.at(-1)?.seq ?? 0);
    if (typeof incomingEpoch !== 'string' || !incomingEpoch ||
        !Number.isSafeInteger(incomingHead) || incomingHead < 0 ||
        !Number.isSafeInteger(entryHead) || entryHead < 0) return false;
    const isReset = Boolean(activeServerEpoch && activeServerEpoch !== incomingEpoch);
    // An old response must not change permissions, drafts or the resume URL either.
    if ((isReset && serverEpochToNum.has(incomingEpoch)) ||
        (!isReset && (incomingHead < seenEventSeq || entryHead < durableHead()))) return false;
    const epochNum = ledgerEpochFor(incomingEpoch);
    appliedSnapshot = fetchMeta.ticket;
    activeSessionDetail = detail;
    activeServerEpoch = incomingEpoch;
    seenEventSeq = incomingHead;
    cursorBySession.set(summary.sessionId, `${incomingEpoch}:${incomingHead}`);
    if (ledger) {
      const rows = (detail.entries || []).map(entry => ({
        ...entry,
        sendKey: entry.kind === 'turn_accepted' && entry.requestId ? entry.requestId : undefined
      }));
      ledger.applySnapshot(rows, {
        reason: isReset ? 'reset' : undefined,
        authoritative: true,
        startedAt: fetchMeta?.startedAt,
        eventEpoch: epochNum,
        headEventSeq: entryHead
      });
      const live = ledger.getLiveState();
      if (live.active && !detail.turnRunning && rows.some(row => row.seq > live.afterSeq &&
          ['assistant_message', 'turn_stopped', 'turn_failed', 'interview_requested'].includes(row.kind))) {
        ledger.clearLive();
      }
      const pending = unsettledBySession.get(summary.sessionId);
      if (pending && ledger.getBySendKey(pending.requestId)?.status === 'accepted') {
        settleDraft(summary.sessionId, pending);
      }
    }
    if (pendingPhishingConfirmation !== null && pendingPhishingConfirmation !== confirmationContext()) hidePhishingBanner();
    setWatermark(summary.watermarkLevel);
    el.crossClientBanner.hidden = !summary.readOnlyCrossClient;
    el.crossClientBannerText.textContent = summary.readOnlyCrossClient
      ? `来自客户端 ${summary.originClientAppId}，只能查看`
      : '';
    renderTimeline(detail);
    setTurn(Boolean(detail.turnRunning), detail.turnRunning ? '生成中…' : '就绪');
    return true;
  }

  // --- Timeline ---

  function scrollToEnd() {
    el.timeline.scrollTop = el.timeline.scrollHeight;
  }

  function appendNode(node) {
    el.timeline.querySelector('.timeline-empty')?.remove();
    el.chatPane.removeAttribute('data-empty');
    // Notes and cards that arrive before the first word of a reply go above the still empty bubble.
    if (streamingBubble && !streamingBuffer && streamingBubble.box.isConnected) {
      el.timeline.insertBefore(node, streamingBubble.box);
    } else {
      el.timeline.appendChild(node);
    }
    scrollToEnd();
    return node;
  }

  function setMessageText(body, role, text) {
    if (role === 'assistant') renderProse(body, text);
    else body.textContent = text;
  }

  // Who is speaking shows from the layout; the name is spelled out for screen readers, and for routine results.
  function setMessageMeta(box, name, seq, named) {
    box.toggleAttribute('data-named', !!named);
    const parts = [make('span', 'msg-name', name)];
    if (seq) parts.push(make('span', 'msg-seq', `#${seq}`));
    box.querySelector('.msg-meta').replaceChildren(...parts);
  }

  function appendMessageBubble(role, text, seq, label, sendKey) {
    const existingBySendKey = sendKey && el.timeline.querySelector(`.msg[data-send-key="${CSS.escape(sendKey)}"]`);
    const existingBySeq = seq && el.timeline.querySelector(`.msg[data-seq="${Number(seq)}"]`);
    const existing = existingBySendKey || existingBySeq;
    if (existing) {
      if (existingBySendKey && existingBySeq && existingBySendKey !== existingBySeq) existingBySeq.remove();
      if (sendKey) existing.dataset.sendKey = sendKey;
      if (seq) existing.dataset.seq = String(Number(seq));
      setMessageMeta(existing, label || (role === 'user' ? '我' : 'Agent'), seq, label);
      const body = existing.querySelector('.msg-text');
      setMessageText(body, role, text);
      return { box: existing, body };
    }
    const box = make('article', `msg ${role}`);
    box.dataset.role = role;
    if (sendKey) box.dataset.sendKey = sendKey;
    if (seq) box.dataset.seq = String(Number(seq));
    box.appendChild(make('div', 'msg-meta'));
    setMessageMeta(box, label || (role === 'user' ? '我' : 'Agent'), seq, label);
    const body = make('div', `msg-text${role === 'assistant' ? ' prose' : ''}`);
    setMessageText(body, role, text);
    box.appendChild(body);
    const later = seq && [...el.timeline.querySelectorAll('[data-seq], [data-after-seq]')]
      .find(n => Number(n.dataset.seq || n.dataset.afterSeq) >= Number(seq));
    if (later) {
      el.timeline.insertBefore(box, later);
      scrollToEnd();
    } else {
      appendNode(box);
    }
    return { box, body };
  }

  function appendSystemNote(text) {
    return appendNode(make('div', 'system-note', text));
  }

  function attachMessageWarning(box, text) {
    if (!box || box.querySelector('.msg-warning')) return;
    const warn = make('div', 'msg-warning');
    warn.dataset.testid = 'phishing-warning-banner';
    warn.setAttribute('role', 'note');
    warn.append(makeIcon('alert'), make('span', '', text || PHISHING_ASSISTANT_WARN_MSG));
    const body = box.querySelector('.msg-text');
    box.insertBefore(warn, body);
  }

  function stopReasonText(reason) {
    return STOP_REASONS[String(reason || 'explicit_stop').toLowerCase()] || reason;
  }

  function displayUserText(text) {
    return String(text || '').replace(/^\[访谈回答:[^\]]*\]\s*/, '访谈回答：');
  }

  function renderTimeline(detail) {
    const live = ledger ? ledger.getLiveState() : null;
    el.timeline.replaceChildren();
    el.chatPane.removeAttribute('data-empty');
    streamingBubble = null;
    streamingBuffer = '';

    const entries = ledger
      ? ledger.getOrderedEntries().map(rec => ({ ...rec.data, _ledgerStatus: rec.status, _sendKey: rec.sendKey }))
      : (detail.entries || []);

    for (const entry of entries) {
      if (entry._ledgerStatus === 'pending' || entry._ledgerStatus === 'unsure') {
        const label = entry._ledgerStatus === 'unsure' ? '我 · 待确认' : '我 · 发送中…';
        const { box } = appendMessageBubble('user', displayUserText(entry.content), null, label, entry._sendKey);
        box.dataset.status = entry._ledgerStatus;
        continue;
      }
      const data = safeJsonParse(entry.payloadJson) || {};
      switch (entry.kind) {
        case 'turn_accepted':
        case 'interview_answer':
        case 'interview_free_text':
          appendMessageBubble('user', displayUserText(entry.content), entry.seq, undefined, entry._sendKey || (entry.kind === 'turn_accepted' ? entry.requestId : undefined));
          break;
        case 'assistant_message': {
          const { box } = appendMessageBubble('assistant', entry.content, entry.seq);
          if (data.phishingBlocked) {
            box.classList.add('phishing-blocked');
            box.dataset.testid = 'phishing-blocked-message';
          } else if (data.phishingWarning) {
            attachMessageWarning(box, data.phishingWarning.message || PHISHING_ASSISTANT_WARN_MSG);
          }
          break;
        }
        case 'turn_blocked':
          // #237, R-14: Replaced assistant_message already displays the safe block notice.
          break;
        case 'routine_result':
          appendRoutineResult(data, entry.content, entry.seq);
          break;
        case 'tool_result':
          appendToolDetails(entry, data);
          break;
        case 'liupei_result':
          appendKernelResult(data, entry.seq);
          break;
        case 'interview_requested':
          appendInterviewCard(data);
          break;
        case 'interview_answered':
          finishInterviewCard(data);
          break;
        case 'confirmation_requested':
        case 'confirmation_reissued':
          appendDecisionCard(data);
          break;
        case 'confirmation_version_conflict':
          appendSystemNote('版本冲突，旧确认卡已作废；企业系统没有给出最新版本，没有重新出卡');
          break;
        case 'turn_stopped':
          appendSystemNote(`已停止：${stopReasonText(entry.content)}`);
          break;
        case 'turn_failed':
          appendSystemNote(`失败：${describeError({ message: entry.content })}`);
          break;
        case 'turn_reauth_required':
          appendSystemNote(`需要重新登录企业系统：${describeError({ message: entry.content })}`);
          break;
        default:
          if (String(entry.kind).startsWith('routine_')) appendRoutineOutcome(data);
          break;
      }
    }
    for (const record of decisions.values()) {
      if (record.status === 'pending') appendDecisionCard(record);
    }
    if (live && live.active) {
      streamingBuffer = live.text || '';
      streamingBubble = appendMessageBubble('assistant', streamingBuffer);
      streamingBubble.box.classList.add('streaming');
      if (live.afterSeq) streamingBubble.box.dataset.afterSeq = String(Number(live.afterSeq) + 1);
    }
    if (!el.timeline.childElementCount) renderPlaceholder();
    scrollToEnd();
  }

  function appendToolDetails(entry, meta) {
    const details = make('details', 'tool-details');
    const outcome = meta.succeeded === false ? '失败' : '成功';
    const level = meta.sensitivity ? ` · ${sensitivityLabel(meta.sensitivity)}` : '';
    details.toggleAttribute('data-failed', meta.succeeded === false);
    const summary = make('summary');
    summary.append(
      makeIcon('tool'), make('span', '', `工具调用：${meta.toolName || '未命名工具'} · ${outcome}${level}`), makeIcon('chevron-right', 'icon chevron'));
    details.appendChild(summary);
    details.appendChild(make('pre', 'code-block', entry.content || meta.output || '（没有返回内容）'));
    appendNode(details);
  }

  // R-13: what the deterministic kernel computed, above the model's explanation. A term is named only beside a step that
  // changed the next action (workbench R-20).
  function appendKernelResult(payload, seq) {
    const fact = payload?.fact || payload;
    const basis = Array.isArray(payload?.basis) ? payload.basis : [];
    if (!fact || typeof fact !== 'object') return;
    if (seq != null && el.timeline.querySelector(`.kernel[data-seq="${Number(seq)}"]`)) return;
    // A later analysis of the same talk supersedes the earlier one, which stays readable but folded.
    for (const earlier of el.timeline.querySelectorAll('.kernel[open]')) earlier.open = false;
    const details = make('details', 'tool-details kernel');
    details.dataset.testid = 'kernel-result';
    if (seq != null) details.dataset.seq = String(Number(seq));
    // D-94: someone who asked in plain words reads the answer first; who brought a table came for the steps.
    details.open = !basis.length;
    details.toggleAttribute('data-failed', fact.route === 'research_only' || fact.route === 'unwired' || fact.route === 'abstained');
    const checked = basis.filter(item => item.status === 'confirmed').length;
    const counts = basis.length ? ` · ${checked} 条已核对，${basis.length - checked} 条不确定` : '';
    const summary = make('summary');
    summary.append(
      makeIcon('reins'), make('span', '', `六辔内核 · ${KERNEL_ROUTES[fact.route] || '弃权'}${counts}`), makeIcon('chevron-right', 'icon chevron'));
    const steps = make('ol', 'kernel-steps');
    steps.append(...(fact.steps || []).map(step => {
      const item = make('li', '', step.text);
      if (step.changed && step.terms?.length) item.appendChild(make('small', '', step.terms.join('、')));
      return item;
    }));
    details.append(summary, steps);
    const withdraw = [
      ...(fact.candidates || []).flatMap(c => c.withdraw || []),
      ...(fact.harness?.legislation?.enabled && fact.harness?.legislation?.changed && fact.harness?.legislation?.withdraw
        ? [fact.harness.legislation.withdraw] : [])
    ];
    if (withdraw.length) {
      const list = make('ul', 'kernel-steps');
      list.append(...withdraw.map(text => make('li', '', text)));
      details.append(make('p', 'meta-text', '撤回条件'), list);
    }
    const follow = [
      ...(fact.checks || []),
      ...(fact.handed || []).map(text => `交人核对：${text}`)
    ];
    if (follow.length) {
      const list = make('ul', 'kernel-steps');
      list.append(...follow.map(text => make('li', '', text)));
      details.append(make('p', 'meta-text', '改后要回查'), list);
    }
    if (basis.length) {
      const list = make('ol', 'kernel-steps kernel-basis');
      list.append(...basis.map(item => {
        const row = make('li', '', item.text);
        row.dataset.status = item.status;
        row.appendChild(make('small', '', BASIS_STATUS[item.status] || BASIS_STATUS.unquoted));
        if (item.quote) row.appendChild(make('p', 'meta-text', `${item.source}：「${item.quote}」`));
        return row;
      }));
      details.append(make('p', 'meta-text', '依据'), list);
    }
    if (fact.note) details.appendChild(make('p', 'meta-text', fact.note));
    const later = seq != null && [...el.timeline.querySelectorAll('[data-seq], [data-after-seq]')]
      .find(n => Number(n.dataset.seq || n.dataset.afterSeq) >= Number(seq));
    if (later) {
      el.timeline.querySelector('.timeline-empty')?.remove();
      el.chatPane.removeAttribute('data-empty');
      el.timeline.insertBefore(details, later);
      scrollToEnd();
    } else {
      appendNode(details);
    }
  }

  // --- `ask_user` choice interview (S-14) ---

  function findCard(attribute, id) {
    return el.timeline.querySelector(`[data-${attribute}="${CSS.escape(String(id))}"]`);
  }

  function appendInterviewCard(data) {
    if (!data.interviewId || findCard('interview-id', data.interviewId)) return;
    const sessionId = activeSessionId;
    const card = make('section', 'interview-card');
    card.dataset.interviewId = data.interviewId;
    card.dataset.testid = `interview-card-${data.interviewId}`;
    card.appendChild(make('div', 'card-title', data.question || '请选择：'));

    const options = makeActions();
    options.className = 'interview-options';
    const note = make('p', 'note');
    note.setAttribute('role', 'status');
    const chosen = new Set();

    const submit = async (selectedOptions, button) => {
      const buttons = [...options.querySelectorAll('button')];
      for (const b of buttons) b.disabled = true;
      setNote(note, '');
      try {
        const serial = viewSerial, epoch = activeServerEpoch;
        const answered = await apiJson(sessionPath(sessionId, `/interviews/${encodeURIComponent(data.interviewId)}/answer`), {
          json: { selectedOptions, continueTurn: true, modelAlias: el.modelSelect.value || undefined }
        });
        if (serial !== viewSerial || epoch !== activeServerEpoch || !card.isConnected) return;
        acceptFinalSeq(answered.finalSeq);
        finishInterviewCard({ interviewId: data.interviewId, summaryText: selectedOptions.join('、') });
      } catch (err) {
        if (isDropped(err) || !card.isConnected) return;
        for (const b of buttons) b.disabled = false;
        button.focus();
        setNote(note, `没有提交成功：${describeError(err)}`, 'error');
      }
    };

    for (const text of data.options || []) {
      const btn = makeButton('option', text, () => {
        if (!data.multiSelect) {
          submit([text], btn);
          return;
        }
        if (!chosen.delete(text)) chosen.add(text);
        btn.setAttribute('aria-pressed', String(chosen.has(text)));
        done.disabled = chosen.size === 0;
      });
      if (data.multiSelect) btn.setAttribute('aria-pressed', 'false');
      btn.disabled = isReadOnly();
      options.appendChild(btn);
    }
    const done = makeButton('primary', '提交', () => submit((data.options || []).filter(o => chosen.has(o)), done));
    done.disabled = true;
    if (data.multiSelect) options.appendChild(done);

    card.append(options, note);
    appendNode(card);
  }

  function finishInterviewCard(data) {
    const card = data.interviewId && findCard('interview-id', data.interviewId);
    if (!card || card.dataset.answered) return;
    card.dataset.answered = 'true';
    card.querySelector('.interview-options')?.remove();
    setNote(card.querySelector('.note'), `已选择：${data.summaryText || (data.selectedOptions || []).join('、')}`, 'ok');
  }

  // --- Confirmation cards (R-2, S-10): the full bound payload is readable before anyone can approve it ---

  async function loadDecisions(sessionId, signal) {
    const list = await apiJson(sessionPath(sessionId, '/decisions'), { signal });
    if (sessionId !== activeSessionId) throw new DroppedError('view changed');
    for (const record of list) decisions.set(record.decisionId, record);
  }

  class NumberLiteral {
    constructor(source) {
      this.source = source;
    }
  }

  // Numbers keep their exact source text, so a long id is never shown rounded.
  function parsePayload(raw) {
    return JSON.parse(raw, function (key, value, context) {
      return typeof value === 'number' ? new NumberLiteral(context?.source ?? String(value)) : value;
    });
  }

  // Control, zero-width and bidi characters could make the shown text read differently from what is executed.
  function visibleText(text) {
    return text.replace(/[\u0000-\u0008\u000B-\u001F\u007F-\u009F\u200B-\u200F\u2028-\u202E\u2060-\u2069\uFEFF]/g,
      c => `\\u${c.charCodeAt(0).toString(16).toUpperCase().padStart(4, '0')}`);
  }

  function payloadRows(value, path = '', rows = []) {
    if (value instanceof NumberLiteral) {
      rows.push([path, value.source]);
    } else if (value !== null && typeof value === 'object') {
      const keys = Object.keys(value);
      if (keys.length === 0) rows.push([path, Array.isArray(value) ? '（空列表）' : '（空对象）']);
      for (const key of keys) {
        const next = Array.isArray(value) ? `${path}[${Number(key) + 1}]` : (path ? `${path}.${key}` : key);
        payloadRows(value[key], next, rows);
      }
    } else {
      rows.push([path, value === '' ? '（空文本）' : visibleText(String(value))]);
    }
    return rows;
  }

  function makeKeyValues(rows) {
    const list = make('dl', 'kv');
    for (const [key, value] of rows) {
      const row = make('div');
      row.append(make('dt', '', visibleText(key || '载荷')), make('dd', '', value));
      list.appendChild(row);
    }
    return list;
  }

  function makePayloadView(raw) {
    const box = make('div', 'payload');
    box.dataset.testid = 'confirm-payload';
    box.tabIndex = 0;
    box.setAttribute('role', 'group');
    box.setAttribute('aria-label', '将要写入的内容');
    let title = '将要写入的内容';
    try {
      const rows = payloadRows(parsePayload(raw));
      title += `（共 ${rows.length} 项）`;
      box.appendChild(makeKeyValues(rows));
    } catch {
      box.appendChild(make('pre', 'code-block', visibleText(raw)));
    }
    return [make('div', 'payload-title', title), box];
  }

  function buildDecisionCard(record, error) {
    const stale = record.status === 'pending' && record.authGeneration !== undefined &&
      currentPrincipal && record.authGeneration !== currentPrincipal.authGeneration;
    const pending = record.status === 'pending' && !stale;
    const card = make('section', `confirm-card${pending ? '' : ' decided'}`);
    card.dataset.decisionId = record.decisionId;
    card.dataset.testid = 'confirmation-card';
    card.dataset.status = stale ? 'voided' : record.status;
    card.tabIndex = -1;
    card.setAttribute('aria-label', `确认卡：${record.toolName}`);

    card.appendChild(make('div', 'card-title', `${pending ? '确认执行写操作' : '写操作'}：${record.toolName}`));
    const target = make('div', 'card-target');
    target.append(
      make('span', '', `目标：${visibleText(record.targetRef || '未指明')}`),
      make('span', '', `期望版本：${visibleText(record.expectedVersion || '无')}`));
    card.appendChild(target);

    const status = make('span', 'decision-status');
    status.dataset.testid = 'confirm-card-status';
    status.setAttribute('role', 'status');

    if (typeof record.payloadJson === 'string') {
      card.append(...makePayloadView(record.payloadJson));
      const raw = make('details', 'raw-details');
      raw.append(
        make('summary', '', '原始载荷与哈希'),
        make('pre', 'code-block', `${visibleText(record.payloadJson)}\n\nSHA-256 ${record.payloadSha256 || ''}`));
      card.appendChild(raw);
    }

    if (!pending) {
      const [text, tone] = stale
        ? ['已作废：账号停用前签发的确认卡不再有效', '']
        : DECISION_STATUS[record.status] || [`已处理（${record.status}）`, ''];
      status.textContent = text;
      status.dataset.tone = tone;
      card.appendChild(status);
    } else if (isReadOnly()) {
      status.textContent = '等待确认，请回到来源客户端处理';
      card.appendChild(status);
    } else if (typeof record.payloadJson !== 'string') {
      // Never offer approval while the content is unknown.
      const actions = makeActions();
      actions.appendChild(makeButton('outline', '重新读取', () => refreshDecision(record.decisionId)));
      card.append(make('p', 'note', record.loading ? '正在读取要写入的内容…' : '没有读到要写入的内容，暂时不能批准'), actions, status);
    } else {
      const actions = makeActions();
      const approve = makeButton('accent', '批准执行', () => submitDecision(record, true, actions, status));
      approve.dataset.testid = 'confirm-approve-btn';
      const reject = makeButton('outline', '拒绝', () => submitDecision(record, false, actions, status));
      reject.dataset.testid = 'confirm-reject-btn';
      actions.append(approve, reject);
      card.append(actions, status);
    }

    if (error) {
      const note = make('p', 'note', error);
      note.dataset.tone = 'error';
      note.setAttribute('role', 'alert');
      card.appendChild(note);
    }
    return card;
  }

  function putDecision(record, error) {
    decisions.set(record.decisionId, record);
    const existing = findCard('decision-id', record.decisionId);
    if (!existing) return false;
    const hadFocus = existing.contains(document.activeElement);
    const next = buildDecisionCard(record, error);
    existing.replaceWith(next);
    if (hadFocus) next.focus();
    return true;
  }

  function appendDecisionCard(data) {
    if (!data.decisionId || findCard('decision-id', data.decisionId)) return;
    const record = decisions.get(data.decisionId) || { ...data, status: 'pending' };
    decisions.set(record.decisionId, record);
    appendNode(buildDecisionCard(record));
  }

  // Reads the current state of a card, and its content when an older entry did not carry it.
  async function refreshDecision(decisionId, error) {
    const sessionId = activeSessionId;
    const serial = viewSerial;
    const known = decisions.get(decisionId);
    if (known && typeof known.payloadJson !== 'string') putDecision({ ...known, loading: true });
    try {
      await loadDecisions(sessionId, viewAbort.signal);
    } catch (err) {
      if (isDropped(err)) return;
      error ||= `读取确认卡失败：${describeError(err)}`;
    }
    if (serial !== viewSerial) return;
    const latest = decisions.get(decisionId);
    if (latest) putDecision({ ...latest, loading: false }, latest.status === 'pending' ? error : '');
  }

  async function submitDecision(record, approved, actions, status) {
    const sessionId = activeSessionId;
    const serial = viewSerial, epoch = activeServerEpoch;
    actions.disabled = true;
    status.textContent = approved ? '正在提交批准…' : '正在提交拒绝…';
    let result;
    try {
      result = await apiRequest(sessionPath(sessionId, `/decisions/${encodeURIComponent(record.decisionId)}`), {
        json: { approved, payloadSha256: record.payloadSha256, expectedVersion: record.expectedVersion || null }
      });
    } catch (err) {
      if (isDropped(err) || serial !== viewSerial || epoch !== activeServerEpoch) return;
      if (err.message === 'SIGNED_OUT') putDecision(record, `没有提交：${describeError(err)}`);
      else await refreshDecision(record.decisionId, `没有收到提交结果：${describeError(err)}`);
      return;
    }
    if (serial !== viewSerial || epoch !== activeServerEpoch) return;

    const { ok, body } = result;
    if (body.decision) {
      acceptFinalSeq(body.finalSeq);
      putDecision(body.decision);
      if (body.reissuedDecision) {
        decisions.set(body.reissuedDecision.decisionId, body.reissuedDecision);
        appendDecisionCard(body.reissuedDecision);
        appendSystemNote('版本已变化，旧确认卡作废，已按新版本重新出卡');
      }
      setTurn(turnRunning, turnRunning ? turnStatus : (body.reissuedDecision ? '等待确认卡审批' : '就绪'));
      return;
    }
    await refreshDecision(record.decisionId, ok ? '' : describeError({ message: body.message || body.errorCode || '提交失败' }));
  }

  const STREAM_SILENCE_MS = 45000;

  // --- Fetch-based SSE with opaque cursor resume (Cookieless Bearer Auth, R-2, S-2) ---

  function disconnectSse() {
    sseController?.abort();
    sseController = null;
    streamConnection = 'idle';
  }

  function detachUnreadableSession(sessionId) {
    if (!sessionId || activeSessionId !== sessionId) return;
    clearTimeout(sessionSearchTimer);
    sessionsSerial++;
    cursorBySession.delete(sessionId);
    unsettledBySession.delete(sessionId);
    drafts.delete(sessionId);
    sessions = sessions.filter(s => s.sessionId !== sessionId);
    leaveSession();
    renderSessionList();
    renderPlaceholder('这个会话已不能读取');
    selectSkill(null);
    detachedDraft = el.composerInput.value.length > 0;
    updateSlashSkills();
    if (detachedDraft) explainDetachedDraft();
    else setNote(el.composerNote, '这个会话已不能读取', 'error');
    applyControls();
  }

  async function connectSse(sessionId) {
    disconnectSse();
    const controller = new AbortController();
    sseController = controller;
    const { signal } = controller;
    let failures = 0;

    // Any end we did not ask for (error, clean close, proxy timeout, restart) reconnects from the last cursor.
    while (!signal.aborted) {
      let progressed = false;
      try {
        const cursor = cursorBySession.get(sessionId) || '';
        const resp = await apiFetch(sessionPath(sessionId, `/events?afterSeq=${encodeURIComponent(cursor)}`), {
          headers: { Accept: 'text/event-stream' },
          signal
        });
        if (signal.aborted) return;
        if (resp.status === 400) {
          // The server no longer accepts this cursor: take a fresh snapshot instead of guessing one.
          resp.body?.cancel().catch(() => {});
          const fetchMeta = beginSessionSnapshot();
          showSnapshot(await readSession(sessionId, signal), fetchMeta);
        } else if (resp.status === 403 || resp.status === 404) {
          resp.body?.cancel().catch(() => {});
          detachUnreadableSession(sessionId);
          return;
        } else if (resp.ok && resp.body) {
          streamConnection = 'live';
          renderStatus();
          let expectedClose = false;
          await readEventStream(resp.body, signal, frame => {
            progressed = true;
            expectedClose = handleSseFrame(sessionId, frame) === true;
          });
          // The server deliberately ends this stream. Resume at the terminal cursor
          // without falsely announcing an outage. A real failure still backs off.
          if (expectedClose && !signal.aborted) {
            failures = 0;
            continue;
          }
        }
      } catch (err) {
        if (signal.aborted || isDropped(err)) return;
        // A rejected snapshot after a stale cursor is as final as a rejected stream.
        if (err.status === 403 || err.status === 404) {
          detachUnreadableSession(sessionId);
          return;
        }
        if (err.message === 'SIGNED_OUT') {
          // adoptTicket reconnects after the person logs in again.
          if (sseController === controller) sseController = null;
          return;
        }
      }
      if (signal.aborted) return;
      streamConnection = 'lost';
      renderStatus();
      failures = progressed ? 0 : failures + 1;
      await sleep(Math.min(15000, 400 * 2 ** failures) * (0.8 + Math.random() * 0.4), signal);
    }
  }

  async function readEventStream(body, signal, onFrame) {
    const reader = body.getReader();
    const decoder = new TextDecoder('utf-8');
    let buffer = '';
    let frame = { id: null, event: null, data: [] };
    for (;;) {
      // The server sends a comment line every few seconds, so a long silence means the connection is dead.
      const silence = setTimeout(() => reader.cancel().catch(() => {}), STREAM_SILENCE_MS);
      const { value, done } = await reader.read().finally(() => clearTimeout(silence));
      if (signal.aborted || done) return;
      buffer += decoder.decode(value, { stream: true });

      let newline;
      while ((newline = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, newline).replace(/\r$/, '');
        buffer = buffer.slice(newline + 1);
        if (line === '') {
          if (frame.event) onFrame({ id: frame.id, event: frame.event, data: safeJsonParse(frame.data.join('\n')) || {} });
          if (signal.aborted) return;
          frame = { id: null, event: null, data: [] };
        } else if (line.startsWith('id:')) {
          frame.id = line.slice(3).trim();
        } else if (line.startsWith('event:')) {
          frame.event = line.slice(6).trim();
        } else if (line.startsWith('data:')) {
          frame.data.push(line.slice(5).replace(/^ /, ''));
        }
      }
    }
  }

  function handleSseFrame(sessionId, { id, event, data }) {
    if (sessionId !== activeSessionId) return;
    if (event === 'snapshot.resync') {
      if (data.snapshot?.session?.sessionId === sessionId && data.snapshot.eventEpoch === data.epoch) {
        const fetchMeta = beginSessionSnapshot();
        if (!showSnapshot(data.snapshot, fetchMeta)) return;
        // Card states may have moved while we were away.
        loadDecisions(sessionId, viewAbort.signal).then(() => {
          for (const record of [...decisions.values()]) {
            if (!putDecision(record) && record.status === 'pending') appendDecisionCard(record);
          }
        }).catch(() => {});
      }
      return;
    }
    if (id) {
      const at = id.lastIndexOf(':');
      const seq = Number(id.slice(at + 1));
      if (at < 1 || activeServerEpoch !== id.slice(0, at) || !Number.isSafeInteger(seq) || seq <= seenEventSeq) return;
      if (['turn.completed', 'turn.phishingBlocked', 'turn.stopped', 'turn.failed', 'turn.reauthRequired',
           'turn.confirmationRequired', 'turn.interviewRequired', 'interview.answered',
           'decision.completed', 'decision.rejected', 'decision.versionConflict', 'routine.completed'].includes(event))
        acceptFinalSeq(data.finalSeq);
      handleSessionEvent(event, data);
      seenEventSeq = seq;
      cursorBySession.set(sessionId, id);
    } else {
      handleSessionEvent(event, data);
    }
    return event === 'turn.phishingBlocked' && data.terminal === true && data.source === 'assistant';
  }

  function finishStreaming(text, seq, payloadJson = '{}') {
    const bubble = streamingBubble;
    const buffered = streamingBuffer;
    streamingBubble = null;
    streamingBuffer = '';
    if (ledger) {
      if (seq && text) {
        ledger.commitLive(seq, {
          seq: Number(seq),
          role: 'assistant',
          kind: 'assistant_message',
          content: text,
          payloadJson
        }, { epoch: ledger.getCursor().epoch });
      } else {
        ledger.clearLive();
      }
    }
    if (seq && text && el.timeline.querySelector(`.msg[data-seq="${Number(seq)}"]`)) {
      bubble?.box.remove();
      return;
    }
    if (!bubble) {
      if (text) appendMessageBubble('assistant', text, seq);
      return;
    }
    if (!text && !buffered) {
      bubble.box.remove();
      return;
    }
    bubble.box.classList.remove('streaming');
    setMessageText(bubble.body, 'assistant', text || buffered);
    delete bubble.box.dataset.afterSeq;
    if (seq) bubble.box.dataset.seq = String(Number(seq));
    setMessageMeta(bubble.box, 'Agent', seq);
    scrollToEnd();
  }

  function startStreaming(afterSeq) {
    streamingBuffer = '';
    streamingBubble = null;
    if (ledger) {
      ledger.writeLiveDelta('', {
        mode: 'replace',
        afterSeq: afterSeq ? Number(afterSeq) : 0,
        epoch: ledger.getCursor().epoch
      });
    }
    streamingBubble = appendMessageBubble('assistant', '');
    streamingBubble.box.classList.add('streaming');
    if (afterSeq) streamingBubble.box.dataset.afterSeq = String(Number(afterSeq) + 1);
  }

  // At most once a frame, however fast the words arrive.
  let streamingFrame = 0;
  function drawStreaming() {
    streamingFrame ||= requestAnimationFrame(() => {
      streamingFrame = 0;
      if (!streamingBubble) return;
      setMessageText(streamingBubble.body, 'assistant', streamingBuffer);
      scrollToEnd();
    });
  }

  function handleSessionEvent(event, data) {
    switch (event) {
      case 'turn.started':
        acknowledgeMessage(activeSessionId, data.requestId, data.userSeq);
        startStreaming(data.userSeq);
        setTurn(true, '生成中…');
        if (data.watermark) setWatermark(data.watermark);
        showSkippedMemories(data.skippedHighSensitivityMemoryCount);
        break;
      case 'turn.delta':
        if (!streamingBubble) startStreaming();
        streamingBuffer += data.delta || '';
        if (ledger) {
          ledger.writeLiveDelta(data.delta || '', { epoch: ledger.getCursor().epoch });
        }
        drawStreaming();
        break;
      case 'turn.tool':
        appendSystemNote(`工具调用：${data.toolName} · ${data.succeeded ? '成功' : '失败'}${data.sensitivity ? ` · ${sensitivityLabel(data.sensitivity)}` : ''}`);
        break;
      case 'turn.liupei':
        appendKernelResult(data, data.seq);
        break;
      case 'turn.confirmationRequired':
        finishStreaming();
        if (data.voidedDecisionId) {
          const old = decisions.get(data.voidedDecisionId);
          if (old?.status === 'pending' || old?.status === 'executing') putDecision({ ...old, status: 'version_conflict' });
        }
        appendDecisionCard({ ...data, loading: typeof data.payloadJson !== 'string' });
        if (typeof decisions.get(data.decisionId)?.payloadJson !== 'string') refreshDecision(data.decisionId);
        setTurn(false, '等待确认卡审批');
        break;
      case 'turn.interviewRequired':
        finishStreaming();
        appendInterviewCard(data);
        setTurn(false, '等待选择回答');
        break;
      case 'interview.answered':
        finishInterviewCard(data);
        break;
      case 'turn.completed':
        finishStreaming(data.assistantText, data.assistantSeq);
        if (data.phishingWarning && data.assistantSeq) {
          const completedBox = el.timeline.querySelector(`.msg[data-seq="${Number(data.assistantSeq)}"]`);
          attachMessageWarning(completedBox, data.phishingWarning.message || PHISHING_ASSISTANT_WARN_MSG);
        }
        if (data.watermark) setWatermark(data.watermark);
        setTurn(false, '已完成');
        break;
      case 'turn.phishingBlocked':
        if (data.source === 'tool') {
          const note = appendSystemNote(data.message || '【安全阻断】外部工具返回内容包含诱导指令，已拦截原文。');
          note.dataset.testid = 'phishing-tool-blocked';
        } else {
          const safeText = data.message || PHISHING_ASSISTANT_BLOCK_MSG;
          if (streamingFrame) cancelAnimationFrame(streamingFrame);
          streamingFrame = 0;
          streamingBubble?.box.remove();
          streamingBubble = null;
          streamingBuffer = '';
          finishStreaming(safeText, data.assistantSeq, JSON.stringify({ phishingBlocked: true }));
          const blockedBox = data.assistantSeq
            ? el.timeline.querySelector(`.msg[data-seq="${Number(data.assistantSeq)}"]`)
            : [...el.timeline.querySelectorAll('.msg.assistant')].at(-1);
          if (blockedBox) {
            blockedBox.classList.add('phishing-blocked');
            blockedBox.dataset.testid = 'phishing-blocked-message';
          }
          showPhishingBanner('danger', safeText);
          setTurn(false, '已安全阻断');
        }
        break;
      case 'turn.phishingWarning':
        showPhishingBanner('warning', data.message || PHISHING_ASSISTANT_WARN_MSG);
        if (data.source === 'assistant' && streamingBubble) {
          attachMessageWarning(streamingBubble.box, data.message || PHISHING_ASSISTANT_WARN_MSG);
        }
        break;
      case 'turn.stopped':
        finishStreaming();
        appendSystemNote(`已停止：${stopReasonText(data.reason)}`);
        setTurn(false, '已停止');
        break;
      case 'turn.failed':
        finishStreaming();
        appendSystemNote(`失败：${describeError({ message: data.errorMessage || data.errorCode })}`);
        setTurn(false, '失败');
        break;
      case 'turn.reauthRequired':
        finishStreaming();
        appendSystemNote(`需要重新登录企业系统：${describeError({ message: data.message || data.code })}`);
        setTurn(false, '需要重新登录企业系统');
        break;
      case 'memorySaved':
        // D-90 Q4 B, S-4, A-18: Immediate toast banner with One-Click Undo!
        lastSavedMemoryId = data.memoryId;
        el.memoryToastContent.textContent = data.content || '';
        el.memoryToastSource.textContent = [
          data.category && memoryCategoryLabel(data.category),
          data.sourceSeq && `来源消息 #${data.sourceSeq}`,
          data.sensitivityLevel && sensitivityLabel(data.sensitivityLevel)
        ].filter(Boolean).join(' · ');
        setNote(el.memoryToastNote, '');
        el.memoryToast.hidden = false;
        if (openTab === 'memory') loadMemories();
        break;
      case 'memoryProposed':
        // M11 (#216), D-102 2A, R-2 §2: Pending candidate notification — never auto-injected; displays external warning when applicable.
        lastProposedCandidate = data;
        el.proposalToastMeta.textContent = [
          data.category && memoryCategoryLabel(data.category),
          data.sensitivityLevel && sensitivityLabel(data.sensitivityLevel)
        ].filter(Boolean).join(' · ');
        if (data.requiresExternalOriginWarning) {
          el.proposalToastWarn.textContent = data.externalOriginWarningText || '来自外部/工具输出，非你原话';
          el.proposalToastWarn.hidden = false;
        } else {
          el.proposalToastWarn.textContent = '';
          el.proposalToastWarn.hidden = true;
        }
        el.proposalToastContent.textContent = data.content || '';
        el.proposalToastReason.textContent = data.reason ? `建议理由：${data.reason}` : '';
        setNote(el.proposalToastNote, '');
        el.proposalToast.hidden = false;
        if (openTab === 'memory') loadMemories();
        break;
      case 'decision.completed':
      case 'decision.rejected':
      case 'decision.versionConflict': {
        const status = { 'decision.completed': 'completed', 'decision.rejected': 'rejected', 'decision.versionConflict': 'version_conflict' }[event];
        const record = decisions.get(data.decisionId || data.voidedDecisionId);
        if (record && record.status !== status) putDecision({ ...record, status });
        if (event === 'decision.completed') {
          appendSystemNote(`写操作已完成：${data.toolName}${data.output ? `，返回：${data.output}` : ''}`);
          if (data.watermark) setWatermark(data.watermark);
        } else if (event === 'decision.versionConflict') {
          appendSystemNote('版本冲突，旧确认卡已作废；企业系统没有给出最新版本，没有重新出卡');
        }
        setTurn(turnRunning, turnRunning ? turnStatus : '就绪');
        break;
      }
      case 'routine.completed':
        appendRoutineResult(data, data.text);
        if (openTab === 'routines') loadRoutines();
        break;
      default:
        if (event.startsWith('routine.')) {
          appendRoutineOutcome(data, event);
          if (openTab === 'routines') loadRoutines();
        }
        break;
    }
  }

  // --- Composer actions ---

  async function createNewSession() {
    if (detachedDraft || !isSignedIn()) return null;
    const epoch = principalEpoch, startingView = viewSerial;
    const created = await apiJson('/v1/sessions', {
      json: { title: `新对话 ${sessions.length + 1}`, incognito: el.incognitoToggle.checked }
    });
    if (epoch !== principalEpoch || startingView !== viewSerial || !isSignedIn()) return null;
    el.sessionSearchInput.value = '';
    await loadSessions();
    if (epoch !== principalEpoch || startingView !== viewSerial || !isSignedIn()) return null;
    const loading = selectSession(created.sessionId);
    const openedView = viewSerial;
    await loading;
    return epoch === principalEpoch && openedView === viewSerial && isSignedIn() &&
      created.sessionId === activeSessionId && activeSessionDetail?.session.sessionId === created.sessionId &&
      !isReadOnly() ? created.sessionId : null;
  }

  function settleDraft(sessionId, pending) {
    if (unsettledBySession.get(sessionId) !== pending) return;
    unsettledBySession.delete(sessionId);
    if (drafts.get(sessionId) === pending.original) drafts.delete(sessionId);
    if (activeSessionId === sessionId && el.composerInput.value === pending.original) {
      el.composerInput.value = '';
      selectSkill(null);
      updateSlashSkills();
      setNote(el.composerNote, '');
    }
  }

  function acknowledgeMessage(sessionId, requestId, seq) {
    const pending = unsettledBySession.get(sessionId);
    if (!pending || pending.requestId !== requestId || !Number.isSafeInteger(seq) || seq <= 0) return false;
    if (activeSessionId === sessionId) {
      const known = ledger?.getBySendKey(requestId);
      if (ledger && known?.status !== 'accepted' && !ledger.acceptPending(requestId, seq, {
        seq, role: 'user', kind: 'turn_accepted', content: pending.text,
        payloadJson: '{}', requestId
      }, ledger.getCursor().epoch)) return false;
      const bubble = appendMessageBubble('user', pending.text, known?.seq || seq, undefined, requestId);
      delete bubble.box.dataset.status;
    }
    settleDraft(sessionId, pending);
    return true;
  }

  async function submitMessage(evt, { confirmSecretWarning = false } = {}) {
    evt?.preventDefault?.();
    const original = el.composerInput.value;
    const text = original.trim();
    if (!text || sending || el.sendBtn.disabled) return;

    let destination = null;
    const epoch = principalEpoch;
    let sendView = viewSerial;
    sending = true;
    setNote(el.composerNote, '');
    hidePhishingBanner();
    applyControls();
    try {
      if (!activeSessionId) {
        const choices = () => JSON.stringify([el.modelSelect.value, el.executorSelect.value,
          selectedManualSkillId, selectedManualSkillId && skillCatalog.digest, el.incognitoToggle.checked]);
        const originalChoices = choices();
        const createdId = await createNewSession();
        if (!createdId || activeSessionId !== createdId || epoch !== principalEpoch ||
            el.composerInput.value !== original || choices() !== originalChoices) return;
        sendView = viewSerial;
      }
      const sessionId = activeSessionId;
      if (!sessionId || !activeSessionDetail || isReadOnly()) return;
      // Even a fresh session must load its actual Profile before the first send.
      destination = confirmationContext();
      const pMode = activePhishingMode();
      if (pMode !== 'off' && screenOutboundShapes(text)) {
        if (pMode !== 'warnConfirm') {
          showPhishingBanner('danger', PHISHING_OUTBOUND_BLOCK_MSG);
          return;
        }
        if (!confirmSecretWarning) {
          showPhishingBanner('warning', PHISHING_OUTBOUND_CONFIRM_MSG, destination);
          return;
        }
      }
      const body = {
        userText: text,
        modelAlias: el.modelSelect.value || undefined,
        executor: el.executorSelect.value,
        timeZoneId: browserTimeZone
      };
      if (confirmSecretWarning) body.confirmSecretWarning = true;
      if (selectedManualSkillId) {
        body.skillCatalogRevision = skillCatalog.revision;
        body.skillCatalogDigest = skillCatalog.digest;
        body.selectedSkillIds = [selectedManualSkillId];
      }
      // R-2 §1: the answer may have been lost after the server took the message, so sending the same thing again keeps its id.
      // #235 / #226: reuse unsettled.requestId directly as ThreadStateLedger sendKey (no second persistence key).
      const key = JSON.stringify([sessionId, body]);
      if (unsettledBySession.get(sessionId)?.key !== key) {
        const expectedSeq = activeSessionDetail ? durableHead() : null;
        if (!Number.isSafeInteger(expectedSeq) || expectedSeq < 0) throw new Error('尚未核实会话记录，请刷新后再试');
        unsettledBySession.set(sessionId, { key, expectedSeq, requestId: 'req_' + Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join(''), original, text });
      }
      const pendingRequest = unsettledBySession.get(sessionId);
      const sendKey = pendingRequest.requestId;
      if (ledger) {
        // Before a receipt, the server may still refuse this text. Keep it in
        // the editable draft, out of both the optimistic ledger and its DOM.
        const awaiting = '等待服务端确认';
        ledger.upsertPending(sendKey, {
          role: 'user',
          kind: 'turn_accepted',
          content: awaiting,
          payloadJson: '{}',
          requestId: sendKey
        });
        const pending = appendMessageBubble('user', awaiting, null, '我 · 发送中…', sendKey);
        pending.box.dataset.status = 'pending';
      }
      let resp;
      try {
        resp = await apiJson(sessionPath(sessionId, '/turns'), { json: { requestId: sendKey, expectedSeq: pendingRequest.expectedSeq, ...body } });
        if (resp?.requestId !== sendKey || !Number.isSafeInteger(resp.acceptedSeq) || resp.acceptedSeq < 1)
          throw new TypeError('missing receipt');
      } catch (sendErr) {
        // An earlier SSE event or a verified snapshot can settle this request even if HTTP never replies.
        if (epoch !== principalEpoch || unsettledBySession.get(sessionId) !== pendingRequest) return;
        const uncertain = sendErr instanceof TypeError || sendErr?.status >= 500 ||
          ['OFFLINE', 'STORAGE'].includes(sendErr?.code);
        // Changing the visible session or rebuilding the DOM must not retain
        // a refused request identity or a copy of its rejected body.
        if (!uncertain) unsettledBySession.delete(sessionId);
        // The write may be the first operation to learn the session is no longer visible.
        // BYOK_NOT_FOUND and PROFILE_NOT_FOUND are different: the history is still readable.
        if (sendErr?.status === 404 && sendErr.code === 'NOT_FOUND') {
          detachUnreadableSession(sessionId);
          return;
        }
        if (ledger && activeSessionId === sessionId) {
          const outcome = ledger.reconcilePendingFailure(sendKey, uncertain ? 'unsure' : (sendErr?.code || 'REJECTED'));
          const pendingNode = el.timeline.querySelector(`.msg[data-send-key="${CSS.escape(sendKey)}"]`);
          if (outcome.action === 'verify_banner' && pendingNode) {
            pendingNode.dataset.status = 'unsure';
            setMessageMeta(pendingNode, '我 · 待确认', null, '我 · 待确认');
          } else if (outcome.action === 'restore_draft' && pendingNode) {
            pendingNode.remove();
            if (!el.timeline.childElementCount) renderPlaceholder();
          }
        }
        if (sendErr?.code === 'STALE_SEQ' && sendView === viewSerial && activeSessionId === sessionId) {
          // Reconcile against the authoritative snapshot. A new send still requires a person.
          const meta = beginSessionSnapshot();
          try {
            showSnapshot(await readSession(sessionId, viewAbort.signal), meta);
          } catch { /* Keep the original error and the editable draft. */ }
        }
        throw sendErr;
      }
      if (epoch !== principalEpoch) return;
      acknowledgeMessage(sessionId, sendKey, resp.acceptedSeq);
      if (activeSessionId !== sessionId || sendView !== viewSerial) return;
      if (resp.skippedHighSensitivityMemoryCount > 0) showSkippedMemories(resp.skippedHighSensitivityMemoryCount);
    } catch (err) {
      if (epoch !== principalEpoch || sendView !== viewSerial) return;
      if (err?.code === 'SECRET_SHAPE_BLOCKED') {
        showPhishingBanner('danger', err.message || PHISHING_OUTBOUND_BLOCK_MSG);
      } else if (err?.code === 'SECRET_SHAPE_CONFIRM_REQUIRED') {
        if (destination === confirmationContext()) {
          showPhishingBanner('warning', err.message || PHISHING_OUTBOUND_CONFIRM_MSG, destination);
        } else {
          setNote(el.composerNote, '没有发送，内容或发送目标已变化，请重新核对。', 'error');
        }
      } else if (err instanceof TypeError || err?.status >= 500 || ['OFFLINE', 'STORAGE'].includes(err?.code))
        setNote(el.composerNote, '还没收到回执，草稿已保留。原样再发一次不会重复。', 'error');
      else if (!isDropped(err)) setNote(el.composerNote, `没有发送，草稿已保留：${describeError(err)}`, 'error');
    } finally {
      if (epoch === principalEpoch) {
        sending = false;
        applyControls();
      }
    }
  }

  // R-13: the choice belongs to the turn. An opened session shows the Agent of its last turn.
  function initExecutorSelect() {
    const face = make('button');
    face.type = 'button';
    face.appendChild(make('selectedcontent'));
    const choices = [
      ['longe', 'Longe Agent', ' 通用，可用工具'],
      ['liupei', '六辔 Agent', ' 只读查证，内核推算']
    ];
    el.executorSelect.replaceChildren(face, ...choices.map(([value, label, hint]) => {
      const option = make('option');
      option.value = value;
      option.append(make('span', '', label), make('small', '', hint));
      return option;
    }));
    chooseExecutor('longe');
  }

  function chooseExecutor(executor) {
    invalidateConfirmation();
    el.executorSelect.value = executor === 'liupei' ? 'liupei' : 'longe';
    el.composerInput.placeholder = el.executorSelect.value === 'liupei'
      ? '说说遇到的事，我来查、来理'
      : '输入消息，或输入 / 选择手工技能';
  }

  function selectSkill(skill) {
    invalidateConfirmation();
    selectedManualSkillId = skill?.skillId || null;
    el.selectedSkillBadge.hidden = !skill;
    el.selectedSkillBadge.replaceChildren(...(skill ? [make('span', '', `已选技能：${skill.name}`), makeIcon('close')] : []));
    if (skill) el.selectedSkillBadge.setAttribute('aria-label', `取消已选技能 ${skill.name}`);
  }

  function updateSlashSkills() {
    const show = !detachedDraft && el.composerInput.value.startsWith('/') && skillCatalog.manualSkills.length > 0;
    el.slashSkillsBar.hidden = !show;
    if (!show) return;
    el.slashSkillsBar.replaceChildren(...skillCatalog.manualSkills.map(skill => {
      const btn = makeButton('', `/${skill.name}`, () => {
        selectSkill(skill);
        // The slash only opened this list; it is not part of the message.
        el.composerInput.value = el.composerInput.value.replace(/^\/\S*\s*/, '');
        el.slashSkillsBar.hidden = true;
        el.composerInput.focus();
      });
      if (skill.description) btn.appendChild(make('small', '', skill.description));
      return btn;
    }));
  }

  // --- Inspector: personal memory (M11 #216: pinned quota, categories, pending candidates, consolidation & 30-day archive) ---

  const MEMORY_CATEGORY_LABELS = { preference: '偏好', context: '工作背景', lesson: '经验教训', status: '当前状态' };
  const SENSITIVITY_RANK = { public: 0, internal: 1, confidential: 2, secret: 3 };
  const SENSITIVITY_OPTIONS = [
    { value: 'public', label: '公开', rank: 0 },
    { value: 'internal', label: '内部', rank: 1 },
    { value: 'confidential', label: '机密', rank: 2 },
    { value: 'secret', label: '绝密', rank: 3 }
  ];

  function memoryCategoryLabel(cat) {
    return MEMORY_CATEGORY_LABELS[String(cat || 'context').toLowerCase()] || '工作背景';
  }

  function sensitivityRank(level) {
    return SENSITIVITY_RANK[String(level || 'public').toLowerCase()] ?? 0;
  }

  function setAutoSave(enabled) {
    const known = typeof enabled === 'boolean';
    el.autoSaveMemoryToggle.checked = enabled === true;
    el.autoSaveMemoryToggle.indeterminate = !known;
    el.autoSaveMemoryToggle.disabled = !known;
  }

  function updatePinnedQuota(used, limit) {
    const cap = limit || 2048;
    const bytes = Math.max(0, Number(used) || 0);
    const pct = Math.min(100, Math.round((bytes / cap) * 100));
    el.pinnedQuotaText.textContent = `${bytes} B / ${cap} B`;
    el.pinnedQuotaFill.style.width = `${pct}%`;
    el.pinnedQuotaFill.dataset.tone = bytes >= cap ? 'danger' : (pct >= 85 ? 'warn' : '');
  }

  async function loadMemories() {
    // The export package returns active items, pending candidates, 30-day archive batches, pinned bytes, and auto-save preference in one read.
    let pkg;
    try {
      pkg = await apiJson('/v1/memories/export');
    } catch (err) {
      if (!isDropped(err)) setNote(el.memoryNote, `个人记忆载入失败：${describeError(err)}`, 'error');
      return;
    }
    const items = pkg.items || [];
    const candidates = pkg.candidates || [];
    const archivedBatches = pkg.archivedBatches || [];
    setAutoSave(pkg.autoSaveEnabled);
    updatePinnedQuota(pkg.pinnedBytesUsed, pkg.pinnedBytesLimit);

    renderCandidates(candidates);
    renderArchiveBatches(archivedBatches);

    el.memoryEmpty.textContent = '还没有个人记忆';
    el.memoryEmpty.hidden = items.length > 0;
    el.memoryList.replaceChildren(...items.map(m => {
      const card = make('div', 'item-card');
      card.dataset.memoryId = m.memoryId;

      const tags = make('div', 'tag-row');
      tags.appendChild(make('span', 'mem-tag', memoryCategoryLabel(m.category)));
      if (m.pinned) tags.appendChild(make('span', 'mem-tag pinned', '已置顶核心'));
      tags.appendChild(make('span', 'mem-tag', sensitivityLabel(m.sensitivityLevel)));
      card.appendChild(tags);

      const text = make('div', 'item-card-content', m.content);
      card.appendChild(text);
      card.appendChild(make('div', 'meta-text', [
        m.autoSaved ? '自动记住' : '手动添加',
        m.sourceSeq && `来源消息 #${m.sourceSeq}`,
        m.updatedAtUtc && `更新于 ${formatTime(m.updatedAtUtc, browserTimeZone)}`
      ].filter(Boolean).join(' · ')));

      const note = make('p', 'note');
      const actions = makeActions();
      const pinBtn = makeButton('ghost', m.pinned ? '取消置顶' : '置顶', () => runAction(note, pinBtn, async () => {
        await apiJson(`/v1/memories/${encodeURIComponent(m.memoryId)}`, { method: 'PATCH', json: { pinned: !m.pinned } });
        await loadMemories();
      }));
      const edit = makeButton('ghost', '编辑', () => editMemory(m, text, actions, note, edit));
      const del = makeButton('danger', '彻底删除', () => runAction(note, del, async () => {
        await apiJson(`/v1/memories/${encodeURIComponent(m.memoryId)}`, { method: 'DELETE' });
        setNote(el.memoryNote, '已彻底删除该记忆及其所取代的软归档来源（正文与向量不残留）', 'ok');
        await loadMemories();
      }));
      actions.append(pinBtn, edit, del);
      card.append(actions, note);
      return card;
    }));
  }

  function renderCandidates(candidates) {
    el.candidateSection.hidden = candidates.length === 0;
    el.candidateCount.textContent = candidates.length > 0 ? `${candidates.length} / 50` : '';
    el.candidateList.replaceChildren(...candidates.map(c => {
      const card = make('div', 'item-card');
      card.dataset.candidateId = c.candidateId;

      const tags = make('div', 'tag-row');
      tags.appendChild(make('span', 'mem-tag', memoryCategoryLabel(c.category)));
      tags.appendChild(make('span', 'mem-tag', sensitivityLabel(c.sensitivityLevel)));
      if (c.requiresExternalOriginWarning) {
        tags.appendChild(make('span', 'mem-tag warn', '来自外部/工具输出，非你原话'));
      }
      card.appendChild(tags);

      const text = make('div', 'item-card-content', c.content);
      card.appendChild(text);
      if (c.reason) card.appendChild(make('div', 'meta-text', `建议理由：${c.reason}`));

      const note = make('p', 'note');
      const actions = makeActions();
      const promoteBtn = makeButton('primary', '确认转正', () => runAction(note, promoteBtn, async () => {
        await apiJson(`/v1/memories/candidates/${encodeURIComponent(c.candidateId)}/promote`, {
          method: 'POST',
          json: { timeZoneId: browserTimeZone }
        });
        if (lastProposedCandidate?.candidateId === c.candidateId) {
          lastProposedCandidate = null;
          el.proposalToast.hidden = true;
        }
        await loadMemories();
      }));
      const editPromoteBtn = makeButton('ghost', '编辑后转正', () => editAndPromoteCandidate(c, text, actions, note, editPromoteBtn));
      const ignoreBtn = makeButton('danger', '忽略', () => runAction(note, ignoreBtn, async () => {
        await apiJson(`/v1/memories/candidates/${encodeURIComponent(c.candidateId)}`, { method: 'DELETE' });
        if (lastProposedCandidate?.candidateId === c.candidateId) {
          lastProposedCandidate = null;
          el.proposalToast.hidden = true;
        }
        await loadMemories();
      }));
      actions.append(promoteBtn, editPromoteBtn, ignoreBtn);
      card.append(actions, note);
      return card;
    }));
  }

  function editAndPromoteCandidate(candidate, text, actions, note, triggerBtn) {
    const wrap = make('div', 'fields');
    const input = make('textarea', 'input');
    input.rows = 3;
    input.value = candidate.content;
    input.setAttribute('aria-label', '编辑待确认建议正文');

    const controls = make('div', 'promote-controls');
    const catSelect = make('select', 'picker');
    catSelect.setAttribute('aria-label', '记忆分类');
    for (const [val, label] of Object.entries(MEMORY_CATEGORY_LABELS)) {
      const opt = make('option', '', label);
      opt.value = val;
      if (String(candidate.category || 'context').toLowerCase() === val) opt.selected = true;
      catSelect.appendChild(opt);
    }

    // R-2 §3: Monotonic sensitivity floor — user may keep or raise sensitivity, never lower below candidate floor.
    const floorRank = sensitivityRank(candidate.sensitivityLevel);
    const sensSelect = make('select', 'picker');
    sensSelect.setAttribute('aria-label', '转正敏感级别');
    for (const optDef of SENSITIVITY_OPTIONS) {
      const opt = make('option', '', optDef.rank < floorRank ? `${optDef.label}（低于原水位）` : optDef.label);
      opt.value = optDef.value;
      opt.disabled = optDef.rank < floorRank;
      if (optDef.rank === floorRank) opt.selected = true;
      sensSelect.appendChild(opt);
    }

    const pinLabel = make('label', 'pin-check');
    const pinBox = make('input');
    pinBox.type = 'checkbox';
    pinLabel.append(pinBox, make('span', '', '置顶核心'));
    controls.append(catSelect, sensSelect, pinLabel);
    wrap.append(input, controls);

    const editing = makeActions();
    const cancel = () => {
      wrap.replaceWith(text);
      editing.replaceWith(actions);
      setNote(note, '');
      triggerBtn.focus();
    };
    const save = makeButton('primary', '保存并转正', () => runAction(note, save, async () => {
      const content = input.value.trim();
      if (!content) throw new Error('请先填写记忆正文');
      await apiJson(`/v1/memories/candidates/${encodeURIComponent(candidate.candidateId)}/promote`, {
        method: 'POST',
        json: {
          content,
          category: catSelect.value,
          sensitivityLevel: sensSelect.value,
          pinned: pinBox.checked,
          timeZoneId: browserTimeZone
        }
      });
      if (lastProposedCandidate?.candidateId === candidate.candidateId) {
        lastProposedCandidate = null;
        el.proposalToast.hidden = true;
      }
      await loadMemories();
    }));
    editing.append(save, makeButton('ghost', '取消', cancel));
    text.replaceWith(wrap);
    actions.replaceWith(editing);
    input.focus();
  }

  function renderArchiveBatches(batches) {
    el.archiveSection.hidden = batches.length === 0;
    el.archiveList.replaceChildren(...batches.map(batch => {
      const card = make('div', 'item-card');
      card.dataset.batchId = batch.batchId;
      card.appendChild(make('div', 'item-card-title', `归档批次 ${batch.batchId}（${batch.count} 条原记忆）`));
      card.appendChild(make('div', 'meta-text', `归档于 ${formatTime(batch.archivedAtUtc, browserTimeZone)}`));
      for (const item of (batch.items || []).slice(0, 3)) {
        card.appendChild(make('div', 'meta-text', `· ${item.content}`));
      }
      const note = make('p', 'note');
      const diffBox = make('div', 'diff-confirm-box');
      diffBox.hidden = true;
      const actions = makeActions();

      const executeRestore = async confirmModifiedDiff => {
        const res = await apiRequest(`/v1/memories/archive/${encodeURIComponent(batch.batchId)}/restore`, {
          method: 'POST',
          json: { confirmModifiedDiff }
        });
        if (res.ok && res.body?.succeeded) {
          setNote(el.memoryNote, `已还原 ${res.body.restoredCount || batch.count} 条归档记忆`, 'ok');
          await loadMemories();
          return;
        }
        if (res.status === 409 && res.body?.requiresManualDiffConfirmation) {
          diffBox.replaceChildren(
            make('p', 'warn-line', '合并产物已被你手工修改，还原将覆盖当前修改版本：'),
            make('p', 'meta-text', res.body.modifiedProductSummary || '请确认是否覆盖手工修改并还原原条目。')
          );
          const confirmRow = makeActions();
          const confirmBtn = makeButton('primary', '确认覆盖并还原', () => runAction(note, confirmBtn, () => executeRestore(true)));
          const cancelBtn = makeButton('ghost', '保留当前版本', () => { diffBox.hidden = true; });
          confirmRow.append(confirmBtn, cancelBtn);
          diffBox.appendChild(confirmRow);
          diffBox.hidden = false;
          return;
        }
        throw new Error(res.body?.errorMessage || res.body?.message || '还原失败');
      };

      const restoreBtn = makeButton('outline', '还原此批次', () => runAction(note, restoreBtn, () => executeRestore(false)));
      actions.append(restoreBtn);
      card.append(actions, diffBox, note);
      return card;
    }));
  }

  // S-14: edits in place; the text stays in the field when the server refuses it.
  function editMemory(memory, text, actions, note, edit) {
    const input = make('textarea', 'input');
    input.rows = 3;
    input.value = memory.content;
    input.setAttribute('aria-label', '编辑个人记忆');
    const editing = makeActions();
    const finish = () => {
      input.replaceWith(text);
      editing.replaceWith(actions);
      setNote(note, '');
      edit.focus();
    };
    const save = makeButton('primary', '保存', () => runAction(note, save, async () => {
      const content = input.value.trim();
      if (!content) throw new Error('请先填写要记住的内容');
      await apiJson(`/v1/memories/${encodeURIComponent(memory.memoryId)}`, {
        method: 'PATCH',
        json: { content, timeZoneId: browserTimeZone }
      });
      await loadMemories();
    }));
    editing.append(save, makeButton('ghost', '取消', finish));
    text.replaceWith(input);
    actions.replaceWith(editing);
    input.focus();
  }

  async function exportMemories() {
    const pkg = await apiJson('/v1/memories/export');
    const url = URL.createObjectURL(new Blob([JSON.stringify(pkg, null, 2)], { type: 'application/json' }));
    const link = make('a');
    link.href = url;
    link.download = `个人记忆-${new Date().toISOString().slice(0, 10)}.json`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
    setNote(el.memoryNote, `已导出 ${(pkg.items || []).length} 条到下载文件`, 'ok');
  }

  // --- Inspector: routines (S-12, R-11) ---

  const WEEKDAYS = { mon: '一', tue: '二', wed: '三', thu: '四', fri: '五', sat: '六', sun: '日' };

  // Same wording as the server's confirmation card: the weekdays are spelled out, the zone is always shown next to it.
  function scheduleText(plan) {
    if (plan?.kind === 'daily') return `每天 ${plan.timeOfDay}`;
    if (plan?.kind === 'weekly') return `每周${(plan.daysOfWeek || []).map(d => WEEKDAYS[d] || d).join('、')} ${plan.timeOfDay}`;
    if (plan?.kind !== 'interval') return '没有可用的排程';
    const seconds = Number(plan.intervalSeconds);
    if (seconds % 3600 === 0) return `每 ${seconds / 3600} 小时`;
    return seconds % 60 === 0 ? `每 ${seconds / 60} 分钟` : `每 ${seconds} 秒`;
  }

  function nextRunText(source) {
    const next = source?.nextRunUtc || source?.nextSlotUtc;
    return formatTime(next, source?.timezone);
  }

  function runStatusText(status) {
    return RUN_STATUS[status] || (String(status || '').startsWith('skipped') ? '本次已跳过' : `状态：${status || '未知'}`);
  }

  function appendRoutineResult(data, text, seq) {
    if (data.runId && findCard('run-id', data.runId)) return;
    const { box } = appendMessageBubble('assistant', text || '', seq, `定时例行「${data.routineName || '未命名'}」`);
    if (data.runId) box.dataset.runId = data.runId;
  }

  function appendRoutineOutcome(data, event = '') {
    const status = data.status || data.outcome;
    let reason = data.notice;
    if (!reason && status) reason = runStatusText(status);
    if (!reason && /unverified/i.test(event)) reason = '未能核实账号状态';
    if (!reason && /paused/i.test(event)) reason = '连续失败，已自动暂停';
    if (!reason) reason = describeError({ message: data.detail || data.message || '本次没有执行' });
    const slot = formatTime(data.slotTimeUtc, data.timezone);
    const skipped = data.notice || /skipped|unverified/i.test(`${status || ''}${event}`);
    const text = `定时例行「${data.routineName || data.name || '未命名'}」${slot ? `（${slot}）` : ''}${skipped ? '本次没有执行' : ''}：${reason}`;
    const node = appendSystemNote(text.replace('没有执行：跳过：', '没有执行：'));
    node.dataset.testid = 'routine-outcome';
  }

  async function loadRoutines({ opening = false } = {}) {
    let items;
    try {
      items = await apiJson('/v1/routines');
    } catch (err) {
      if (!isDropped(err)) setNote(el.routineNote, `定时例行载入失败：${describeError(err)}`, 'error');
      return;
    }
    el.routineEmpty.textContent = '还没有定时例行';
    el.routineEmpty.hidden = items.length > 0;
    // With nothing to look at yet, the form is what the panel is for.
    if (opening && items.length === 0) el.routineAdder.open = true;
    el.routineList.replaceChildren(...items.map(buildRoutineCard));
  }

  function buildRoutineCard(r) {
    const card = make('div', 'item-card');
    card.dataset.routineId = r.routineId;
    card.appendChild(make('div', 'item-card-title', r.name));
    card.appendChild(make('div', 'meta-text', [
      ROUTINE_STATUS[r.status] || r.status,
      scheduleText(r.schedule),
      r.timezone && `时区 ${r.timezone}`
    ].filter(Boolean).join(' · ')));
    const next = r.status === 'active' && nextRunText(r);
    if (next) card.appendChild(make('div', 'meta-text', `下次执行：${next}`));

    const last = make('div', 'meta-text');
    last.dataset.testid = 'routine-last-run';
    last.hidden = true;
    card.appendChild(last);
    if ('lastRun' in r) showLastRun(r, r.lastRun, last);
    else if (r.status !== 'draft') loadLastRun(r, last);

    const note = make('p', 'note');
    const actions = makeActions();
    const act = (className, label, method, suffix) => {
      const btn = makeButton(className, label, () => runAction(note, btn, async () => {
        try {
          await apiJson(`/v1/routines/${encodeURIComponent(r.routineId)}${suffix}`, { method });
        } catch (err) {
          if (err.code !== 'ROUTINE_STATE_CHANGED') throw err;
          setNote(el.routineNote, `「${r.name}」的状态刚刚变了，列表已更新，请再试一次`, 'error');
        }
        await loadRoutines();
      }));
      actions.appendChild(btn);
    };
    if (r.status === 'draft' && r.confirmationCard) {
      const open = makeButton('outline', '查看确认卡', () => showListedDraft(r));
      open.dataset.testid = 'open-routine-draft-btn';
      actions.appendChild(open);
    }
    if (r.status === 'active') act('ghost', '暂停', 'POST', '/pause');
    if (r.status === 'paused' || r.status === 'auto_paused') act('outline', '恢复', 'POST', '/resume');
    act('danger', '删除', 'DELETE', '');
    card.append(actions, note);
    return card;
  }

  async function loadLastRun(routine, node) {
    try {
      const runs = await apiJson(`/v1/routines/${encodeURIComponent(routine.routineId)}/runs`);
      showLastRun(routine, [...runs].sort((a, b) => Date.parse(b.slotTimeUtc) - Date.parse(a.slotTimeUtc))[0], node);
    } catch (err) {
      if (isDropped(err)) return;
      node.textContent = '最近一次执行情况没有读到';
      node.hidden = false;
    }
  }

  function showLastRun(routine, run, node) {
    if (!run) return;
    const outcome = runStatusText(run.status);
    const extra = [
      run.userNotice && !outcome.includes(run.userNotice) && run.userNotice,
      run.status === 'failed' && run.detail && describeError({ message: run.detail })
    ].filter(Boolean).map(text => `，${text}`).join('');
    node.textContent = `最近一次（${formatTime(run.slotTimeUtc, routine.timezone)}）：${outcome}${extra}`;
    node.hidden = false;
  }

  async function draftRoutine() {
    const name = el.routineNameInput.value.trim();
    const naturalLanguageSchedule = el.routineScheduleInput.value.trim();
    const promptText = el.routinePromptInput.value.trim();
    if (!name || !naturalLanguageSchedule || !promptText) throw new Error('请填写例行名称、触发计划和执行提示');
    const target = activeSessionId && !isReadOnly() ? activeSessionId : null;
    await requestRoutineDraft(
      { name, naturalLanguageSchedule, promptText, timezone: browserTimeZone, targetSessionId: target },
      sessions.find(s => s.sessionId === target)?.title);
  }

  async function requestRoutineDraft(request, targetTitle) {
    const { routine, confirmationCard } = await apiJson('/v1/routines/draft', { json: request });
    showRoutineDraft({ ...routine, confirmationCard }, request, targetTitle);
  }

  // The list carries the card of a draft, so it can still be confirmed after a refresh. A new draft repeats what it says.
  function showListedDraft(routine) {
    const card = routine.confirmationCard;
    showRoutineDraft(routine, {
      name: card.name,
      promptText: card.promptText,
      schedule: card.schedule,
      timezone: card.timezone,
      targetSessionId: card.targetSessionId,
      precheckToolName: card.precheckToolName,
      freshnessWindowSeconds: card.freshnessWindowSeconds,
      jitterSeconds: card.jitterSeconds
    }, sessions.find(s => s.sessionId === card.targetSessionId)?.title);
  }

  function showRoutineDraft({ routineId, confirmationCard: draft }, request, targetTitle) {
    const path = `/v1/routines/${encodeURIComponent(routineId)}`;
    const note = make('p', 'note');
    note.setAttribute('role', 'status');
    const finish = async () => {
      el.routineDraftCard.hidden = true;
      el.routineDraftCard.replaceChildren();
      await loadRoutines();
    };
    const discard = async () => {
      await apiJson(path, { method: 'DELETE' }).catch(err => {
        if (err.status !== 404) throw err;
      });
    };
    const actions = makeActions();
    const confirm = makeButton('primary', '确认启用', () => runAction(note, confirm, async () => {
      try {
        // R-2, R-11: confirm exactly what is on this card.
        await apiJson(`${path}/confirm`, { json: { payloadSha256: draft.payloadSha256 } });
      } catch (err) {
        // The first run on this card has passed or the draft is not what it shows: only a new card can be confirmed.
        if (['ROUTINE_CARD_EXPIRED', 'PAYLOAD_HASH_MISMATCH', 'ROUTINE_STATE_CHANGED'].includes(err.code)) {
          confirm.replaceWith(redraft);
          redraft.focus();
        }
        throw err;
      }
      el.routineDraftForm.reset();
      await finish();
      setNote(el.routineNote, `已启用「${draft.name}」`, 'ok');
    }));
    confirm.dataset.testid = 'confirm-routine-btn';
    const redraft = makeButton('primary', '重新起草', () => runAction(note, redraft, async () => {
      await discard();
      await requestRoutineDraft(request, targetTitle);
    }));
    const cancel = makeButton('outline', '取消', () => runAction(note, cancel, async () => {
      await discard();
      await finish();
    }));
    actions.append(confirm, cancel);

    const rows = [
      ['触发计划', visibleText(draft.scheduleSummary || scheduleText(draft.schedule))],
      ['首次执行', nextRunText(draft)],
      ['时区', draft.timezone],
      ['执行提示', visibleText(draft.promptText || '')],
      ['结果发到', targetTitle && visibleText(targetTitle)]
    ].filter(([, value]) => value);
    el.routineDraftCard.replaceChildren(
      make('div', 'card-title', `确认启用定时例行：${draft.name}`), makeKeyValues(rows), actions, note);
    el.routineDraftCard.hidden = false;
    el.routineAdder.open = false;
    confirm.focus();
  }

  // --- Inspector: personal MCP & BYOK (S-13, R-12) ---

  async function loadOwnedList({ path, list, note, label, describe, deletePath, changed }) {
    let items;
    try {
      items = await apiJson(path);
    } catch (err) {
      if (!isDropped(err)) setNote(note, `${label}载入失败：${describeError(err)}`, 'error');
      return;
    }
    list.replaceChildren(...items.map(item => {
      const card = make('div', 'item-card');
      const [title, detail] = describe(item);
      card.append(make('div', 'item-card-title', title), make('div', 'meta-text', detail));
      const itemNote = make('p', 'note');
      const actions = makeActions();
      const del = makeButton('danger', '删除', () => runAction(itemNote, del, async () => {
        await apiJson(deletePath(item), { method: 'DELETE' });
        await loadOwnedList({ path, list, note, label, describe, deletePath, changed });
        await changed?.();
      }));
      actions.appendChild(del);
      card.append(actions, itemNote);
      return card;
    }));
  }

  const loadPersonalMcp = () => loadOwnedList({
    path: '/v1/personal-mcp/servers',
    list: el.personalMcpList,
    note: el.personalMcpNote,
    label: '远程 MCP ',
    describe: s => [s.name, `${s.transport === 'sse' ? 'SSE' : 'Streamable HTTP'} · ${s.endpointUrl}`],
    deletePath: s => `/v1/personal-mcp/servers/${encodeURIComponent(s.serverId)}`
  });

  const loadByok = () => loadOwnedList({
    path: '/v1/byok',
    list: el.byokList,
    note: el.byokNote,
    label: 'BYOK ',
    describe: k => [k.modelName, `${k.providerTemplate} · 最高${sensitivityLabel(k.maxSensitivity || 'public')}`],
    deletePath: k => `/v1/byok/${encodeURIComponent(k.keyId)}`,
    changed: loadModels
  });

  // --- Inspector: cold review (D-90 Q3) ---

  async function runColdReview() {
    const sessionId = activeSessionId;
    const serial = viewSerial;
    if (!sessionId) throw new Error('请先选择一个会话');
    el.coldReviewResult.textContent = '';
    setNote(el.coldReviewNote, '冷复核执行中…');
    const res = await apiJson(sessionPath(sessionId, '/cold-review'), {
      json: { reviewerModelAlias: el.coldReviewModelSelect.value || undefined },
      signal: viewAbort.signal
    });
    if (serial !== viewSerial) return;
    const model = models.find(m => m.aliasId === res.reviewerModelAlias)?.displayName || res.reviewerModelAlias;
    setNote(el.coldReviewNote, `复核模型：${model} · 敏感水位：${sensitivityLabel(res.effectiveWatermark)}`, 'ok');
    renderProse(el.coldReviewResult, res.reviewText);
  }

  // --- Inspector drawer ---

  function openInspectorTab(tab, trigger) {
    if (openTab === tab && !overlay) {
      closeInspector();
      return;
    }
    const titles = { memory: '个人记忆', routines: '定时例行', mcp: 'MCP / BYOK', coldreview: '服务端独立冷复核' };
    openTab = tab;
    el.inspectorTitle.textContent = titles[tab];
    el.inspectorDrawer.hidden = false;
    for (const panel of document.querySelectorAll('.inspector-panel')) panel.hidden = panel.dataset.panel !== tab;
    syncTabs();
    if (tab === 'memory') loadMemories();
    if (tab === 'routines') loadRoutines({ opening: true });
    if (tab === 'mcp') {
      loadPersonalMcp();
      loadByok();
    }
    // On narrow widths the tab buttons live inside the menu that is about to close.
    if (compactQuery.matches) openOverlay('inspector', overlay?.kind === 'more' ? el.moreToggle : trigger);
  }

  function hideInspector() {
    openTab = null;
    el.inspectorDrawer.hidden = true;
    syncTabs();
  }

  function closeInspector() {
    if (overlay?.kind === 'inspector') {
      closeOverlay({ restoreFocus: true });
      return;
    }
    const tab = openTab;
    const hadFocus = el.inspectorDrawer.contains(document.activeElement);
    hideInspector();
    if (hadFocus) document.querySelector(`[data-drawer-tab="${tab}"]`)?.focus();
  }

  function syncTabs() {
    for (const btn of document.querySelectorAll('[data-drawer-tab]')) {
      btn.setAttribute('aria-expanded', String(btn.dataset.drawerTab === openTab));
    }
  }

  function bindEvents() {
    // DESIGN.md: follow the system colour scheme (prefers-color-scheme) by default; once the user clicks the
    // manual toggle, keep their choice for this page (memory only — no storage, S-14).
    const darkQuery = window.matchMedia('(prefers-color-scheme: dark)');
    let manualTheme = null;
    const applyTheme = theme => {
      document.documentElement.dataset.theme = theme;
      const label = theme === 'dark' ? '换成浅色' : '换成深色';
      el.themeToggle.setAttribute('aria-label', label);
      el.themeToggle.title = label;
      paintScenery();
    };
    applyTheme(darkQuery.matches ? 'dark' : 'light');
    el.executorSelect.addEventListener('change', () => chooseExecutor(el.executorSelect.value));
    darkQuery.addEventListener('change', e => {
      if (!manualTheme) applyTheme(e.matches ? 'dark' : 'light');
    });
    el.themeToggle.addEventListener('click', () => {
      manualTheme = document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark';
      applyTheme(manualTheme);
    });

    for (const btn of document.querySelectorAll('[data-drawer-tab]')) {
      btn.addEventListener('click', () => openInspectorTab(btn.dataset.drawerTab, btn));
    }
    el.closeInspectorBtn.addEventListener('click', closeInspector);
    el.sidebarToggle.addEventListener('click', () => openOverlay('sidebar', el.sidebarToggle));
    el.closeSidebarBtn.addEventListener('click', () => closeOverlay({ restoreFocus: true }));
    el.moreToggle.addEventListener('click', () => {
      if (overlay?.kind === 'more') closeOverlay({ restoreFocus: true });
      else openOverlay('more', el.moreToggle);
    });
    el.scrim.addEventListener('click', () => closeOverlay({ restoreFocus: true }));
    document.addEventListener('keydown', evt => {
      if (evt.key === 'Tab' && overlay) keepFocusInOverlay(evt);
      if (evt.key !== 'Escape' || evt.isComposing) return;
      if (overlay) closeOverlay({ restoreFocus: true });
      else if (openTab && el.inspectorDrawer.contains(document.activeElement)) closeInspector();
    });
    narrowQuery.addEventListener('change', syncLayout);
    compactQuery.addEventListener('change', syncLayout);

    el.retryAuthBtn.addEventListener('click', () => requestSilentRenewal());

    el.directAuthPanel.addEventListener('submit', async evt => {
      evt.preventDefault();
      const ticket = el.directTicketInput.value.trim();
      if (!ticket) return;
      el.directTicketInput.value = '';
      await adoptTicket(ticket, window.location.origin);
    });

    el.newSessionBtn.addEventListener('click', () => leaveDetachedDraft(() =>
      runAction(el.sessionNote, el.newSessionBtn, async () => {
        if (!await createNewSession()) return;
        if (overlay) closeOverlay();
        el.composerInput.focus();
      })));

    el.sessionSearchInput.addEventListener('input', () => {
      clearTimeout(sessionSearchTimer);
      sessionSearchTimer = setTimeout(loadSessions, 200);
    });

    el.composerInput.addEventListener('input', () => {
      if (detachedDraft) {
        if (el.composerInput.value) explainDetachedDraft();
        else {
          detachedDraft = false;
          setNote(el.composerNote, '');
          applyControls();
        }
      }
      updateSlashSkills();
      invalidateConfirmation();
    });
    el.modelSelect.addEventListener('change', invalidateConfirmation);
    el.phishingConfirmBtn.addEventListener('click', () => {
      if (pendingPhishingConfirmation === null || pendingPhishingConfirmation !== confirmationContext()) {
        invalidateConfirmation();
        return;
      }
      submitMessage(null, { confirmSecretWarning: true });
    });
    el.phishingDismissBtn.addEventListener('click', () => {
      hidePhishingBanner();
      el.composerInput.focus();
    });
    el.composerInput.addEventListener('keydown', evt => {
      if (evt.key !== 'Enter' || evt.shiftKey || evt.isComposing || evt.keyCode === 229 || coarseQuery.matches) return;
      evt.preventDefault();
      el.composerForm.requestSubmit();
    });
    el.composerForm.addEventListener('submit', submitMessage);
    el.selectedSkillBadge.addEventListener('click', () => {
      selectSkill(null);
      el.composerInput.focus();
    });

    el.stopBtn.addEventListener('click', () => runAction(el.composerNote, el.stopBtn, () =>
      apiJson(sessionPath(activeSessionId, '/stop'), { method: 'POST' })));

    el.forkBtn.addEventListener('click', async () => {
      const sessionId = activeSessionId;
      const serial = viewSerial;
      await runAction(el.composerNote, el.forkBtn, async () => {
        const forked = await apiJson(sessionPath(sessionId, '/fork'), { json: { title: '分叉会话' } });
        await loadSessions();
        if (serial === viewSerial) await selectSession(forked.sessionId);
      });
      applyControls();
    });

    el.runColdReviewBtn.addEventListener('click', async () => {
      await runAction(el.coldReviewNote, el.runColdReviewBtn, runColdReview);
      applyControls();
    });

    el.undoMemoryBtn.addEventListener('click', () => runAction(el.memoryToastNote, el.undoMemoryBtn, async () => {
      const targetId = lastSavedMemoryId;
      if (!targetId) return;
      await apiJson(`/v1/memories/${encodeURIComponent(targetId)}/undo`, { method: 'POST' });
      if (lastSavedMemoryId === targetId) {
        lastSavedMemoryId = null;
        el.memoryToast.hidden = true;
      }
      if (openTab === 'memory') await loadMemories();
    }));
    el.dismissMemoryToastBtn.addEventListener('click', () => {
      el.memoryToast.hidden = true;
    });

    el.promoteProposalBtn.addEventListener('click', () => runAction(el.proposalToastNote, el.promoteProposalBtn, async () => {
      const cand = lastProposedCandidate;
      if (!cand?.candidateId) return;
      await apiJson(`/v1/memories/candidates/${encodeURIComponent(cand.candidateId)}/promote`, {
        method: 'POST',
        json: { timeZoneId: browserTimeZone }
      });
      if (lastProposedCandidate?.candidateId === cand.candidateId) {
        lastProposedCandidate = null;
        el.proposalToast.hidden = true;
      }
      if (openTab === 'memory') await loadMemories();
    }));
    el.ignoreProposalBtn.addEventListener('click', () => runAction(el.proposalToastNote, el.ignoreProposalBtn, async () => {
      const cand = lastProposedCandidate;
      if (!cand?.candidateId) return;
      await apiJson(`/v1/memories/candidates/${encodeURIComponent(cand.candidateId)}`, { method: 'DELETE' });
      if (lastProposedCandidate?.candidateId === cand.candidateId) {
        lastProposedCandidate = null;
        el.proposalToast.hidden = true;
      }
      if (openTab === 'memory') await loadMemories();
    }));
    el.dismissProposalToastBtn.addEventListener('click', () => {
      el.proposalToast.hidden = true;
    });

    el.autoSaveMemoryToggle.addEventListener('change', async () => {
      const wanted = el.autoSaveMemoryToggle.checked;
      const epoch = principalEpoch;
      setNote(el.autoSaveNote, '');
      try {
        const res = await apiJson('/v1/memories/preferences', { method: 'PUT', json: { autoSaveEnabled: wanted } });
        setAutoSave(res.autoSaveEnabled);
      } catch (err) {
        if (isDropped(err) || epoch !== principalEpoch) return;
        setAutoSave(!wanted);
        setNote(el.autoSaveNote, `没有改成：${describeError(err)}`, 'error');
      }
    });

    const onSubmit = (form, note, action) => form.addEventListener('submit', evt => {
      evt.preventDefault();
      runAction(note, form.querySelector('button[type="submit"]'), action);
    });

    onSubmit(el.manualMemoryForm, el.memoryNote, async () => {
      const content = el.manualMemoryInput.value.trim();
      if (!content) throw new Error('请先填写要记住的内容');
      await apiJson('/v1/memories', {
        json: {
          content,
          category: el.manualMemoryCategory.value,
          pinned: el.manualMemoryPinned.checked,
          timeZoneId: browserTimeZone
        }
      });
      el.manualMemoryInput.value = '';
      el.manualMemoryPinned.checked = false;
      await loadMemories();
    });
    el.consolidateMemoryBtn.addEventListener('click', () => runAction(el.memoryNote, el.consolidateMemoryBtn, async () => {
      const res = await apiJson('/v1/memories/consolidate', { method: 'POST' });
      const merged = (res.deduplicatedCount || 0) + (res.mergedClusterCount || 0);
      setNote(el.memoryNote, merged > 0 ? `整理完成：合并 ${merged} 组并归档原条目（保留 30 天）` : '当前没有可合并的重复记忆', 'ok');
      await loadMemories();
    }));
    el.exportMemoryBtn.addEventListener('click', () => runAction(el.memoryNote, el.exportMemoryBtn, exportMemories));

    onSubmit(el.routineDraftForm, el.routineNote, draftRoutine);

    onSubmit(el.personalMcpForm, el.personalMcpNote, async () => {
      await apiJson('/v1/personal-mcp/servers', {
        json: {
          name: el.pmcpNameInput.value.trim(),
          transport: 'streamable_http',
          endpointUrl: el.pmcpUrlInput.value.trim(),
          credential: el.pmcpCredentialInput.value || null
        }
      });
      el.personalMcpForm.reset();
      el.personalMcpForm.closest('details').open = false;
      await loadPersonalMcp();
    });

    onSubmit(el.byokForm, el.byokNote, async () => {
      await apiJson('/v1/byok', {
        json: {
          providerTemplate: el.byokTemplateInput.value.trim(),
          modelName: el.byokModelInput.value.trim(),
          apiKey: el.byokKeyInput.value
        }
      });
      el.byokForm.reset();
      el.byokForm.closest('details').open = false;
      await loadByok();
      await loadModels();
    });
  }

  init();
})();
