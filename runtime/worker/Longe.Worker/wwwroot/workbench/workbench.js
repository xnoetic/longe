// F-5, S-14, R-2, R-3, R-4, R-7, D-90 Q2/Q3/Q4, A-18.
// Embeddable Browser Workbench frontend:
// - Cross-site cookieless postMessage authentication storing accessToken STRICTLY in JS closure memory
//   (ZERO document.cookie, ZERO localStorage, ZERO sessionStorage!).
// - Bidirectional origin verification against `/workbench/embed-config` whitelisted host origins.
// - Silent renewal on 401 expiry; preserves unsent composer draft & prompts re-login if renewal fails.
// - Fetch-SSE streaming with `afterSeq` cursor resume, structured `ask_user` choice interviews,
//   Confirmation Cards (with version-conflict auto-reissue), `memorySaved` toast with One-Click Undo,
//   cross-client read-only enforcement, Routines, Personal MCP / BYOK, and Server Cold Review.

(() => {
  'use strict';

  // Memory-only auth state (NEVER persisted to cookies, localStorage, or sessionStorage!).
  let accessToken = null;
  let tokenExpiresAtMs = 0;
  let currentPrincipal = null;
  let allowedHostOrigins = [];
  let activeHostOrigin = null;
  let pendingRenewalPromise = null;
  let pendingRenewalResolve = null;

  // Application state
  let sessions = [];
  let activeSessionId = null;
  let activeSessionDetail = null;
  let models = [];
  let skillCatalog = { revision: 0, digest: '', alwaysOnSkills: [], manualSkills: [] };
  let selectedManualSkillId = null;
  let sseController = null;
  let lastEventSeqBySession = new Map();
  let streamingAssistantEl = null;
  let streamingBuffer = '';
  let lastSavedMemoryId = null;
  let pendingRoutineDraft = null;
  let isStreaming = false;
  let renewalFailedSticky = false;

  const qs = new URLSearchParams(window.location.search);
  const tenantHint = qs.get('tenantId') || '';
  const requestedHostOrigin = qs.get('hostOrigin') || '';
  const isEmbedded = window.parent && window.parent !== window;

  const el = {
    principalBadge: document.getElementById('principalBadge'),
    watermarkBadge: document.getElementById('watermarkBadge'),
    alwaysOnSkillsBadge: document.getElementById('alwaysOnSkillsBadge'),
    modelSelect: document.getElementById('modelSelect'),
    incognitoToggle: document.getElementById('incognitoToggle'),
    themeToggle: document.getElementById('themeToggle'),
    authBanner: document.getElementById('authBanner'),
    authBannerText: document.getElementById('authBannerText'),
    retryAuthBtn: document.getElementById('retryAuthBtn'),
    memoryToast: document.getElementById('memoryToast'),
    memoryToastContent: document.getElementById('memoryToastContent'),
    memoryToastSource: document.getElementById('memoryToastSource'),
    undoMemoryBtn: document.getElementById('undoMemoryBtn'),
    dismissMemoryToastBtn: document.getElementById('dismissMemoryToastBtn'),
    newSessionBtn: document.getElementById('newSessionBtn'),
    sessionSearchInput: document.getElementById('sessionSearchInput'),
    sessionList: document.getElementById('sessionList'),
    crossClientBanner: document.getElementById('crossClientBanner'),
    crossClientBannerText: document.getElementById('crossClientBannerText'),
    skippedMemoryBanner: document.getElementById('skippedMemoryBanner'),
    directAuthPanel: document.getElementById('directAuthPanel'),
    directTicketInput: document.getElementById('directTicketInput'),
    directTicketSubmit: document.getElementById('directTicketSubmit'),
    timeline: document.getElementById('timeline'),
    composerForm: document.getElementById('composerForm'),
    slashSkillsBar: document.getElementById('slashSkillsBar'),
    composerInput: document.getElementById('composerInput'),
    streamStatus: document.getElementById('streamStatus'),
    selectedSkillBadge: document.getElementById('selectedSkillBadge'),
    forkBtn: document.getElementById('forkBtn'),
    coldReviewBtn: document.getElementById('coldReviewBtn'),
    stopBtn: document.getElementById('stopBtn'),
    sendBtn: document.getElementById('sendBtn'),
    inspectorDrawer: document.getElementById('inspectorDrawer'),
    inspectorTitle: document.getElementById('inspectorTitle'),
    closeInspectorBtn: document.getElementById('closeInspectorBtn'),
    autoSaveMemoryToggle: document.getElementById('autoSaveMemoryToggle'),
    manualMemoryForm: document.getElementById('manualMemoryForm'),
    manualMemoryInput: document.getElementById('manualMemoryInput'),
    exportMemoryBtn: document.getElementById('exportMemoryBtn'),
    memoryList: document.getElementById('memoryList'),
    routineDraftForm: document.getElementById('routineDraftForm'),
    routineNameInput: document.getElementById('routineNameInput'),
    routineScheduleInput: document.getElementById('routineScheduleInput'),
    routinePromptInput: document.getElementById('routinePromptInput'),
    routineDraftCard: document.getElementById('routineDraftCard'),
    routineList: document.getElementById('routineList'),
    personalMcpForm: document.getElementById('personalMcpForm'),
    pmcpNameInput: document.getElementById('pmcpNameInput'),
    pmcpTransportSelect: document.getElementById('pmcpTransportSelect'),
    pmcpUrlInput: document.getElementById('pmcpUrlInput'),
    pmcpCredentialInput: document.getElementById('pmcpCredentialInput'),
    personalMcpList: document.getElementById('personalMcpList'),
    byokForm: document.getElementById('byokForm'),
    byokTemplateInput: document.getElementById('byokTemplateInput'),
    byokModelInput: document.getElementById('byokModelInput'),
    byokKeyInput: document.getElementById('byokKeyInput'),
    byokList: document.getElementById('byokList'),
    coldReviewModelSelect: document.getElementById('coldReviewModelSelect'),
    runColdReviewBtn: document.getElementById('runColdReviewBtn'),
    coldReviewResult: document.getElementById('coldReviewResult')
  };

  function normalizeOrigin(origin) {
    try {
      return new URL(origin).origin;
    } catch {
      return '';
    }
  }

  // S-14, R-1: a ticket for a different principal (tenant / client / account) must never show the previous
  // principal's sessions, memories, routines, tools or draft — reset all in-memory state and DOM, then reload.
  function samePrincipal(a, b) {
    return !!a && !!b &&
      a.tenantId === b.tenantId &&
      a.clientAppId === b.clientAppId &&
      a.accountId === b.accountId;
  }

  function resetWorkspaceForNewPrincipal() {
    disconnectSse();
    sessions = [];
    activeSessionId = null;
    activeSessionDetail = null;
    models = [];
    skillCatalog = { revision: 0, digest: '', alwaysOnSkills: [], manualSkills: [] };
    selectedManualSkillId = null;
    lastEventSeqBySession = new Map();
    streamingAssistantEl = null;
    streamingBuffer = '';
    lastSavedMemoryId = null;
    pendingRoutineDraft = null;
    isStreaming = false;
    el.sessionList.innerHTML = '';
    el.timeline.innerHTML = '';
    el.memoryList.innerHTML = '';
    el.routineList.innerHTML = '';
    el.personalMcpList.innerHTML = '';
    el.byokList.innerHTML = '';
    el.coldReviewResult.innerHTML = '';
    el.memoryToast.hidden = true;
    el.routineDraftCard.hidden = true;
    el.crossClientBanner.hidden = true;
    el.composerInput.value = '';
    el.sessionSearchInput.value = '';
  }

  async function adoptTicket(ticket, hostOrigin) {
    const previous = currentPrincipal;
    await exchangeEmbedTicket(ticket, hostOrigin);
    const switched = !!previous && !samePrincipal(previous, currentPrincipal);
    if (switched) {
      resetWorkspaceForNewPrincipal();
    }
    return !previous || switched;
  }

  function isOriginAllowed(origin) {
    const norm = normalizeOrigin(origin);
    if (!norm) return false;
    return allowedHostOrigins.some(o => o.toLowerCase() === norm.toLowerCase());
  }

  function showAuthPrompt(message) {
    renewalFailedSticky = true;
    el.authBannerText.textContent = message || '请重新登录企业系统后继续，草稿已保留';
    el.authBanner.hidden = false;
  }

  function hideAuthPrompt() {
    renewalFailedSticky = false;
    el.authBanner.hidden = true;
  }

  async function exchangeEmbedTicket(ticket, hostOrigin) {
    const resp = await fetch('/v1/embed/exchange', {
      method: 'POST',
      credentials: 'omit',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ ticket, hostOrigin })
    });
    const data = await resp.json().catch(() => ({}));
    if (!resp.ok || !data.accessToken) {
      throw new Error(data.message || data.errorCode || '嵌入票据换取失败');
    }
    accessToken = data.accessToken;
    tokenExpiresAtMs = Date.parse(data.expiresAtUtc || '') || (Date.now() + 240000);
    currentPrincipal = data.principal;
    activeHostOrigin = hostOrigin;
    hideAuthPrompt();
    el.directAuthPanel.hidden = true;
    el.principalBadge.textContent = `${currentPrincipal.accountId} @ ${currentPrincipal.clientAppId}`;
    return data;
  }

  function requestSilentRenewal() {
    if (!isEmbedded || !activeHostOrigin || !isOriginAllowed(activeHostOrigin)) {
      showAuthPrompt('请重新登录企业系统后继续，草稿已保留');
      return Promise.resolve(false);
    }
    if (pendingRenewalPromise) {
      return pendingRenewalPromise;
    }

    pendingRenewalPromise = new Promise(resolve => {
      const timer = setTimeout(() => {
        if (pendingRenewalResolve) {
          const done = pendingRenewalResolve;
          pendingRenewalResolve = null;
          pendingRenewalPromise = null;
          accessToken = null;
          showAuthPrompt('请重新登录企业系统后继续，草稿已保留');
          done(false);
        }
      }, 4500);

      pendingRenewalResolve = ok => {
        clearTimeout(timer);
        pendingRenewalResolve = null;
        pendingRenewalPromise = null;
        resolve(ok);
      };

      // Strictly post ONLY to exact whitelisted activeHostOrigin (NEVER '*').
      window.parent.postMessage({ type: 'longe:embed-renew' }, activeHostOrigin);
    });

    return pendingRenewalPromise;
  }

  async function apiFetch(path, options = {}, retried = false) {
    if (!accessToken) {
      const ok = await requestSilentRenewal();
      if (!ok) {
        throw new Error('UNAUTHENTICATED');
      }
    }

    const headers = Object.assign({ Authorization: `Bearer ${accessToken}` }, options.headers || {});
    if (options.body && !headers['Content-Type']) {
      headers['Content-Type'] = 'application/json';
    }

    const resp = await fetch(path, {
      ...options,
      credentials: 'omit',
      headers
    });

    if (resp.status === 401 && !retried) {
      accessToken = null;
      const renewed = await requestSilentRenewal();
      if (renewed) {
        return apiFetch(path, options, true);
      }
      showAuthPrompt('请重新登录企业系统后继续，草稿已保留');
      throw new Error('SESSION_EXPIRED');
    }

    return resp;
  }

  async function apiJson(path, options = {}) {
    const resp = await apiFetch(path, options);
    const body = await resp.json().catch(() => ({}));
    if (!resp.ok) {
      const err = new Error(body.message || body.errorCode || `HTTP ${resp.status}`);
      err.status = resp.status;
      err.code = body.errorCode;
      err.body = body;
      throw err;
    }
    return body;
  }

  // --- Initial Boot & Bidirectional-Origin postMessage Handshake ---

  async function init() {
    bindEvents();

    const cfgUrl = tenantHint
      ? `/workbench/embed-config?tenantId=${encodeURIComponent(tenantHint)}`
      : '/workbench/embed-config';
    try {
      const cfgResp = await fetch(cfgUrl, { credentials: 'omit' });
      const cfg = await cfgResp.json();
      allowedHostOrigins = Array.isArray(cfg.allowedHostOrigins) ? cfg.allowedHostOrigins : [];
    } catch {
      allowedHostOrigins = [];
    }
    // The page's own origin is always a legitimate peer (same-origin direct mode); the server no longer derives it
    // from the request Host header (S-14).
    if (!allowedHostOrigins.some(o => o.toLowerCase() === window.location.origin.toLowerCase())) {
      allowedHostOrigins.push(window.location.origin);
    }

    if (isEmbedded) {
      window.addEventListener('message', handleParentMessage);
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
    } else {
      // Same-origin direct mode: allow clean ticket entry without cookies or URL params.
      el.directAuthPanel.hidden = false;
      window.addEventListener('message', handleParentMessage);
    }
  }

  async function handleParentMessage(event) {
    if (isEmbedded && event.source !== window.parent) return;
    if (!isOriginAllowed(event.origin)) return;

    const msg = event.data;
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'longe:embed-ticket' && typeof msg.ticket === 'string') {
      try {
        const needsBootstrap = await adoptTicket(msg.ticket, event.origin);
        if (pendingRenewalResolve) {
          pendingRenewalResolve(true);
        }
        if (needsBootstrap) {
          await bootstrapWorkspace();
        }
      } catch (err) {
        if (pendingRenewalResolve) {
          pendingRenewalResolve(false);
        }
        showAuthPrompt(err.message || '嵌入认证失败，请重新登录企业系统后继续，草稿已保留');
      }
    } else if (msg.type === 'longe:embed-renew-failed') {
      accessToken = null;
      showAuthPrompt('请重新登录企业系统后继续，草稿已保留');
      if (pendingRenewalResolve) {
        pendingRenewalResolve(false);
      }
    }
  }

  async function bootstrapWorkspace() {
    await Promise.all([
      loadModels(),
      loadSkills(),
      loadSessions(),
      loadMemories(),
      loadRoutines()
    ]);

    if (sessions.length > 0 && !activeSessionId) {
      await selectSession(sessions[0].sessionId);
    }
  }

  async function loadModels() {
    try {
      models = await apiJson('/v1/models');
    } catch {
      models = [];
    }
    el.modelSelect.innerHTML = '';
    el.coldReviewModelSelect.innerHTML = '';
    for (const m of models) {
      const opt1 = document.createElement('option');
      opt1.value = m.aliasId;
      opt1.textContent = `${m.displayName || m.aliasId} (${m.effectiveMaxSensitivity})`;
      el.modelSelect.appendChild(opt1);

      const opt2 = opt1.cloneNode(true);
      el.coldReviewModelSelect.appendChild(opt2);
    }
    if (models.some(m => m.aliasId === 'internal-default')) {
      el.modelSelect.value = 'internal-default';
      el.coldReviewModelSelect.value = 'internal-default';
    }
  }

  async function loadSkills() {
    try {
      skillCatalog = await apiJson('/v1/skills');
    } catch {
      skillCatalog = { revision: 0, digest: '', alwaysOnSkills: [], manualSkills: [] };
    }
    if (skillCatalog.alwaysOnSkills && skillCatalog.alwaysOnSkills.length > 0) {
      el.alwaysOnSkillsBadge.textContent = '常驻技能：' + skillCatalog.alwaysOnSkills.map(s => s.name).join('、');
      el.alwaysOnSkillsBadge.hidden = false;
    } else {
      el.alwaysOnSkillsBadge.hidden = true;
    }
  }

  async function loadSessions(query = '') {
    const path = query ? `/v1/sessions/search?q=${encodeURIComponent(query)}` : '/v1/sessions';
    sessions = await apiJson(path);
    renderSessionList();
  }

  function renderSessionList() {
    el.sessionList.innerHTML = '';
    for (const s of sessions) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'session-item' + (s.sessionId === activeSessionId ? ' active' : '');
      btn.dataset.sessionId = s.sessionId;
      btn.dataset.testid = `session-item-${s.sessionId}`;

      const title = document.createElement('div');
      title.className = 'session-item-title';
      title.textContent = s.title || s.sessionId;
      btn.appendChild(title);

      const meta = document.createElement('div');
      meta.className = 'session-item-meta';

      const originBadge = document.createElement('span');
      originBadge.className = 'badge subtle';
      originBadge.textContent = s.originClientAppId;
      meta.appendChild(originBadge);

      if (s.readOnlyCrossClient) {
        const roBadge = document.createElement('span');
        roBadge.className = 'badge warning';
        roBadge.dataset.testid = 'cross-client-readonly-badge';
        roBadge.textContent = '他端只读';
        meta.appendChild(roBadge);
      }

      if (s.incognito) {
        const incBadge = document.createElement('span');
        incBadge.className = 'badge neutral';
        incBadge.textContent = '无痕';
        meta.appendChild(incBadge);
      }

      btn.appendChild(meta);
      btn.addEventListener('click', () => selectSession(s.sessionId));
      el.sessionList.appendChild(btn);
    }
  }

  async function selectSession(sessionId) {
    disconnectSse();
    activeSessionId = sessionId;
    renderSessionList();

    const detail = await apiJson(`/v1/sessions/${encodeURIComponent(sessionId)}`);
    activeSessionDetail = detail;
    applySessionState(detail);
    renderTimeline(detail);
    await loadPendingDecisions(sessionId);

    const headEvent = detail.headEventSeq || 0;
    if (!lastEventSeqBySession.has(sessionId)) {
      lastEventSeqBySession.set(sessionId, headEvent);
    }
    connectSse(sessionId, lastEventSeqBySession.get(sessionId));
  }

  function applySessionState(detail) {
    const s = detail.session;
    el.watermarkBadge.textContent = `水位：${s.watermarkLevel}`;
    const ro = Boolean(s.readOnlyCrossClient);

    el.crossClientBanner.hidden = !ro;
    if (ro) {
      el.crossClientBannerText.textContent = `来自客户端 ${s.originClientAppId} · 跨客户端只读查看`;
    }

    // S-3, S-14, A-18: Disable/hide write controls on foreign read-only sessions!
    el.composerInput.disabled = ro;
    el.sendBtn.disabled = ro;
    el.forkBtn.disabled = ro;
    el.coldReviewBtn.disabled = ro;
    el.stopBtn.disabled = ro;
    if (ro) {
      el.stopBtn.hidden = true;
    }
  }

  function renderTimeline(detail) {
    el.timeline.innerHTML = '';
    streamingAssistantEl = null;
    streamingBuffer = '';

    for (const entry of detail.entries || []) {
      if (entry.kind === 'turn_accepted') {
        appendMessageBubble('user', entry.content, `#${entry.seq}`);
      } else if (entry.kind === 'assistant_message' || entry.kind === 'routine_result') {
        appendMessageBubble('assistant', entry.content, `#${entry.seq}`);
      } else if (entry.kind === 'tool_result') {
        appendToolDetails(entry);
      } else if (entry.kind === 'interview_requested') {
        const data = safeJsonParse(entry.payloadJson);
        if (data) appendInterviewCard(data);
      } else if (entry.kind === 'confirmation_requested' || entry.kind === 'confirmation_reissued') {
        const data = safeJsonParse(entry.payloadJson);
        if (data) appendConfirmationCard(data);
      } else if (entry.kind === 'turn_stopped') {
        appendSystemNote(`回合已停止：${entry.content}`);
      } else if (entry.kind === 'turn_failed') {
        appendSystemNote(`回合失败：${entry.content}`);
      }
    }
    el.timeline.scrollTop = el.timeline.scrollHeight;
  }

  async function loadPendingDecisions(sessionId) {
    try {
      const decisions = await apiJson(`/v1/sessions/${encodeURIComponent(sessionId)}/decisions`);
      for (const d of decisions) {
        if (d.status === 'pending' && !el.timeline.querySelector(`[data-decision-id="${d.decisionId}"]`)) {
          appendConfirmationCard(d);
        }
      }
    } catch {
      // Ignore if unavailable.
    }
  }

  function appendMessageBubble(role, text, meta) {
    const box = document.createElement('article');
    box.className = `msg ${role}`;
    box.dataset.role = role;

    if (meta) {
      const m = document.createElement('div');
      m.className = 'msg-meta';
      m.textContent = meta;
      box.appendChild(m);
    }

    const body = document.createElement('div');
    body.className = 'msg-text';
    body.textContent = text;
    box.appendChild(body);
    el.timeline.appendChild(box);
    el.timeline.scrollTop = el.timeline.scrollHeight;
    return body;
  }

  function appendSystemNote(text) {
    const div = document.createElement('div');
    div.className = 'msg system-note';
    div.textContent = text;
    el.timeline.appendChild(div);
    el.timeline.scrollTop = el.timeline.scrollHeight;
  }

  function appendToolDetails(entry) {
    const meta = safeJsonParse(entry.payloadJson) || {};
    const details = document.createElement('details');
    details.className = 'tool-details';

    const sum = document.createElement('summary');
    sum.textContent = `工具调用：${meta.toolName || 'tool'} · ${meta.succeeded === false ? '失败' : '成功'} (${meta.sensitivity || ''})`;
    details.appendChild(sum);

    const pre = document.createElement('pre');
    pre.className = 'code-block';
    pre.textContent = entry.content || meta.output || '';
    details.appendChild(pre);

    el.timeline.appendChild(details);
    el.timeline.scrollTop = el.timeline.scrollHeight;
  }

  function appendInterviewCard(data) {
    if (!data.interviewId) return;
    if (el.timeline.querySelector(`[data-interview-id="${data.interviewId}"]`)) return;

    const ro = Boolean(activeSessionDetail?.session?.readOnlyCrossClient);
    const card = document.createElement('section');
    card.className = 'interview-card';
    card.dataset.interviewId = data.interviewId;
    card.dataset.testid = `interview-card-${data.interviewId}`;

    const title = document.createElement('div');
    title.className = 'card-title';
    title.textContent = data.question || '请选择：';
    card.appendChild(title);

    const optionsWrap = document.createElement('div');
    optionsWrap.className = 'interview-options';

    for (const opt of data.options || []) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'btn outline';
      btn.textContent = opt;
      btn.disabled = ro;
      btn.addEventListener('click', async () => {
        for (const b of optionsWrap.querySelectorAll('button')) b.disabled = true;
        try {
          await apiJson(`/v1/sessions/${encodeURIComponent(activeSessionId)}/interviews/${encodeURIComponent(data.interviewId)}/answer`, {
            method: 'POST',
            body: JSON.stringify({
              selectedOptions: [opt],
              continueTurn: true,
              modelAlias: el.modelSelect.value || undefined
            })
          });
          appendSystemNote(`已选择：${opt}`);
        } catch (err) {
          appendSystemNote(`提交访谈回答失败：${err.message}`);
        }
      });
      optionsWrap.appendChild(btn);
    }

    card.appendChild(optionsWrap);
    el.timeline.appendChild(card);
    el.timeline.scrollTop = el.timeline.scrollHeight;
  }

  function appendConfirmationCard(cardData) {
    if (!cardData.decisionId) return;
    if (el.timeline.querySelector(`[data-decision-id="${cardData.decisionId}"]`)) return;

    const ro = Boolean(activeSessionDetail?.session?.readOnlyCrossClient);
    const card = document.createElement('section');
    card.className = 'confirm-card';
    card.dataset.decisionId = cardData.decisionId;
    card.dataset.testid = 'confirmation-card';

    const title = document.createElement('div');
    title.className = 'card-title';
    title.textContent = `确认执行写操作：${cardData.toolName}`;
    card.appendChild(title);

    const meta = document.createElement('div');
    meta.className = 'card-kv';
    meta.textContent = `目标=${cardData.targetRef || '-'} | 版本=${cardData.expectedVersion || '无'} | SHA256=${cardData.payloadSha256 || ''}`;
    card.appendChild(meta);

    const actions = document.createElement('div');
    actions.className = 'row-actions';

    const approveBtn = document.createElement('button');
    approveBtn.type = 'button';
    approveBtn.className = 'btn primary';
    approveBtn.dataset.testid = 'confirm-approve-btn';
    approveBtn.textContent = '批准执行';
    approveBtn.disabled = ro;

    const rejectBtn = document.createElement('button');
    rejectBtn.type = 'button';
    rejectBtn.className = 'btn danger';
    rejectBtn.dataset.testid = 'confirm-reject-btn';
    rejectBtn.textContent = '拒绝';
    rejectBtn.disabled = ro;

    const statusSpan = document.createElement('span');
    statusSpan.className = 'meta-text';
    statusSpan.dataset.testid = 'confirm-card-status';

    async function submitChoice(approved) {
      approveBtn.disabled = true;
      rejectBtn.disabled = true;
      try {
        const resp = await apiFetch(`/v1/sessions/${encodeURIComponent(activeSessionId)}/decisions/${encodeURIComponent(cardData.decisionId)}`, {
          method: 'POST',
          body: JSON.stringify({
            approved,
            payloadSha256: cardData.payloadSha256,
            expectedVersion: cardData.expectedVersion || null
          })
        });
        const body = await resp.json().catch(() => ({}));
        if (resp.status === 409 && body.reissuedDecision) {
          statusSpan.textContent = '版本冲突，已按新版本重出确认卡';
          appendConfirmationCard(body.reissuedDecision);
          return;
        }
        if (!resp.ok) {
          statusSpan.textContent = `失败：${body.message || body.errorCode}`;
          return;
        }
        statusSpan.textContent = approved ? '已批准并执行' : '已拒绝（零副作用）';
      } catch (err) {
        statusSpan.textContent = `失败：${err.message}`;
      }
    }

    approveBtn.addEventListener('click', () => submitChoice(true));
    rejectBtn.addEventListener('click', () => submitChoice(false));

    actions.appendChild(approveBtn);
    actions.appendChild(rejectBtn);
    actions.appendChild(statusSpan);
    card.appendChild(actions);

    el.timeline.appendChild(card);
    el.timeline.scrollTop = el.timeline.scrollHeight;
  }

  // --- Fetch-based SSE with `afterSeq` Resume (Cookieless Bearer Auth) ---

  function disconnectSse() {
    if (sseController) {
      sseController.abort();
      sseController = null;
    }
  }

  async function connectSse(sessionId, afterSeq) {
    disconnectSse();
    const controller = new AbortController();
    sseController = controller;

    try {
      const resp = await apiFetch(
        `/v1/sessions/${encodeURIComponent(sessionId)}/events?afterSeq=${afterSeq}`,
        { headers: { Accept: 'text/event-stream' }, signal: controller.signal }
      );
      if (!resp.ok || !resp.body) return;

      const reader = resp.body.getReader();
      const decoder = new TextDecoder('utf-8');
      let buffer = '';
      let frameId = null;
      let frameEvent = null;
      let dataLines = [];

      while (!controller.signal.aborted) {
        const { value, done } = await reader.read();
        if (done) break;
        buffer += decoder.decode(value, { stream: true });

        let nlIdx;
        while ((nlIdx = buffer.indexOf('\n')) >= 0) {
          const line = buffer.slice(0, nlIdx).replace(/\r$/, '');
          buffer = buffer.slice(nlIdx + 1);

          if (line === '') {
            if (frameEvent) {
              handleSseFrame(sessionId, frameId, frameEvent, dataLines.join('\n'));
            }
            frameId = null;
            frameEvent = null;
            dataLines = [];
            continue;
          }

          if (line.startsWith('id:')) {
            const parsed = Number(line.slice(3).trim());
            if (!Number.isNaN(parsed)) frameId = parsed;
          } else if (line.startsWith('event:')) {
            frameEvent = line.slice(6).trim();
          } else if (line.startsWith('data:')) {
            dataLines.push(line.startsWith('data: ') ? line.slice(6) : line.slice(5));
          }
        }
      }
    } catch (err) {
      if (controller.signal.aborted) return;
      // S-2, A-18: Automatically reconnect using lastEventSeq cursor if stream dropped!
      if (activeSessionId === sessionId && !renewalFailedSticky) {
        setTimeout(() => {
          if (activeSessionId === sessionId && !renewalFailedSticky) {
            connectSse(sessionId, lastEventSeqBySession.get(sessionId) || 0);
          }
        }, 300);
      }
    }
  }

  function handleSseFrame(sessionId, id, eventType, dataStr) {
    if (sessionId !== activeSessionId) return;
    if (typeof id === 'number' && id > (lastEventSeqBySession.get(sessionId) || 0)) {
      lastEventSeqBySession.set(sessionId, id);
    }

    const data = safeJsonParse(dataStr) || {};

    switch (eventType) {
      case 'snapshot.resync':
        if (data.snapshot) {
          activeSessionDetail = data.snapshot;
          applySessionState(data.snapshot);
          renderTimeline(data.snapshot);
        }
        break;
      case 'turn.started':
        isStreaming = true;
        streamingBuffer = '';
        streamingAssistantEl = appendMessageBubble('assistant', '', '生成中…');
        el.streamStatus.textContent = '流式生成中…';
        el.stopBtn.hidden = false;
        if (data.watermark) el.watermarkBadge.textContent = `水位：${data.watermark}`;
        if (data.skippedHighSensitivityMemoryCount > 0) {
          el.skippedMemoryBanner.textContent = `当前模型出域级别不足，已跳过 ${data.skippedHighSensitivityMemoryCount} 条高敏个人记忆不予注入（R-7）。`;
          el.skippedMemoryBanner.hidden = false;
        } else {
          el.skippedMemoryBanner.hidden = true;
        }
        break;
      case 'turn.delta':
        if (!streamingAssistantEl) {
          streamingAssistantEl = appendMessageBubble('assistant', '', '生成中…');
        }
        streamingBuffer += data.delta || '';
        streamingAssistantEl.textContent = streamingBuffer;
        el.timeline.scrollTop = el.timeline.scrollHeight;
        break;
      case 'turn.tool':
        appendSystemNote(`执行工具：${data.toolName}（${data.succeeded ? '完成' : '失败'}）`);
        break;
      case 'turn.confirmationRequired':
        isStreaming = false;
        el.stopBtn.hidden = true;
        el.streamStatus.textContent = '等待确认卡审批';
        appendConfirmationCard(data);
        break;
      case 'turn.interviewRequired':
        isStreaming = false;
        el.stopBtn.hidden = true;
        el.streamStatus.textContent = '等待选择回答';
        appendInterviewCard(data);
        break;
      case 'turn.completed':
        isStreaming = false;
        el.stopBtn.hidden = true;
        el.streamStatus.textContent = '完成';
        if (streamingAssistantEl && data.assistantText) {
          streamingAssistantEl.textContent = data.assistantText;
        } else if (!streamingAssistantEl && data.assistantText) {
          appendMessageBubble('assistant', data.assistantText, `#${data.assistantSeq || ''}`);
        }
        streamingAssistantEl = null;
        streamingBuffer = '';
        if (data.watermark) el.watermarkBadge.textContent = `水位：${data.watermark}`;
        break;
      case 'turn.stopped':
        isStreaming = false;
        el.stopBtn.hidden = true;
        el.streamStatus.textContent = '已停止';
        streamingAssistantEl = null;
        appendSystemNote(`已停止（${data.reason || 'explicit_stop'}）`);
        break;
      case 'turn.failed':
        isStreaming = false;
        el.stopBtn.hidden = true;
        el.streamStatus.textContent = '失败';
        streamingAssistantEl = null;
        appendSystemNote(`失败：${data.errorMessage || data.errorCode || '未知错误'}`);
        break;
      case 'memorySaved':
        // D-90 Q4 B, S-4, A-18: Immediate toast banner with One-Click Undo!
        lastSavedMemoryId = data.memoryId;
        el.memoryToastContent.textContent = data.content || '';
        el.memoryToastSource.textContent = data.sourceSeq ? `来源消息 #${data.sourceSeq} · ${data.sensitivityLevel || ''}` : '';
        el.memoryToast.hidden = false;
        loadMemories().catch(() => {});
        break;
      case 'decision.completed':
        appendSystemNote(`写操作已完成：${data.toolName} -> ${data.output || 'ok'}`);
        break;
      case 'decision.rejected':
        appendSystemNote(`已拒绝写操作：${data.toolName}`);
        break;
      default:
        break;
    }
  }

  // --- Actions ---

  async function createNewSession() {
    const created = await apiJson('/v1/sessions', {
      method: 'POST',
      body: JSON.stringify({
        title: `新对话 ${sessions.length + 1}`,
        incognito: el.incognitoToggle.checked
      })
    });
    await loadSessions();
    await selectSession(created.sessionId);
  }

  async function submitMessage(evt) {
    evt.preventDefault();
    const text = el.composerInput.value.trim();
    if (!text) return;

    if (!activeSessionId) {
      await createNewSession();
    }

    const requestId = `req_${Date.now()}_${Math.random().toString(16).slice(2, 8)}`;
    const body = {
      requestId,
      userText: text,
      modelAlias: el.modelSelect.value || undefined
    };
    if (selectedManualSkillId) {
      body.skillCatalogRevision = skillCatalog.revision;
      body.skillCatalogDigest = skillCatalog.digest;
      body.selectedSkillIds = [selectedManualSkillId];
    }

    try {
      const resp = await apiJson(`/v1/sessions/${encodeURIComponent(activeSessionId)}/turns`, {
        method: 'POST',
        body: JSON.stringify(body)
      });
      // Only clear composer draft AFTER accepted! (Preserves unsent draft on 401/renewal failure or 409 stale skill!)
      el.composerInput.value = '';
      selectedManualSkillId = null;
      el.selectedSkillBadge.hidden = true;
      el.slashSkillsBar.hidden = true;
      appendMessageBubble('user', text, `#${resp.acceptedSeq}`);
      if (resp.skippedHighSensitivityMemoryCount > 0) {
        el.skippedMemoryBanner.textContent = `当前模型出域级别不足，已跳过 ${resp.skippedHighSensitivityMemoryCount} 条高敏个人记忆不予注入（R-7）。`;
        el.skippedMemoryBanner.hidden = false;
      }
    } catch (err) {
      if (err.message !== 'SESSION_EXPIRED' && err.message !== 'UNAUTHENTICATED') {
        appendSystemNote(`发送失败（草稿已保留）：${err.message}`);
      }
    }
  }

  // --- Inspector Panels: Memory, Routines, Personal MCP / BYOK, Cold Review ---

  async function loadMemories() {
    const items = await apiJson('/v1/memories');
    el.memoryList.innerHTML = '';
    for (const m of items) {
      const card = document.createElement('div');
      card.className = 'item-card';
      card.dataset.memoryId = m.memoryId;

      const text = document.createElement('div');
      text.className = 'item-card-content';
      text.textContent = m.content;
      card.appendChild(text);

      const meta = document.createElement('div');
      meta.className = 'meta-text';
      meta.textContent = `${m.autoSaved ? '自动记住' : '手动添加'} · 水位:${m.sensitivityLevel}` +
        (m.sourceSeq ? ` · 来源 #${m.sourceSeq}` : '');
      card.appendChild(meta);

      const actions = document.createElement('div');
      actions.className = 'row-actions';
      const delBtn = document.createElement('button');
      delBtn.type = 'button';
      delBtn.className = 'btn danger';
      delBtn.textContent = '删除';
      delBtn.addEventListener('click', async () => {
        await apiJson(`/v1/memories/${encodeURIComponent(m.memoryId)}`, { method: 'DELETE' });
        await loadMemories();
      });
      actions.appendChild(delBtn);
      card.appendChild(actions);
      el.memoryList.appendChild(card);
    }
  }

  async function loadRoutines() {
    try {
      const items = await apiJson('/v1/routines');
      el.routineList.innerHTML = '';
      for (const r of items) {
        const card = document.createElement('div');
        card.className = 'item-card';

        const title = document.createElement('div');
        title.className = 'item-card-content';
        title.textContent = `${r.name} [${r.status}]`;
        card.appendChild(title);

        const meta = document.createElement('div');
        meta.className = 'meta-text';
        meta.textContent = `间隔 ${r.cronOrIntervalSeconds}s · 时区 ${r.timezone}`;
        card.appendChild(meta);

        const actions = document.createElement('div');
        actions.className = 'row-actions';
        if (r.status === 'active') {
          const pauseBtn = document.createElement('button');
          pauseBtn.type = 'button';
          pauseBtn.className = 'btn outline';
          pauseBtn.textContent = '暂停';
          pauseBtn.addEventListener('click', async () => {
            await apiJson(`/v1/routines/${encodeURIComponent(r.routineId)}/pause`, { method: 'POST' });
            await loadRoutines();
          });
          actions.appendChild(pauseBtn);
        } else if (r.status === 'paused' || r.status === 'auto_paused') {
          const resumeBtn = document.createElement('button');
          resumeBtn.type = 'button';
          resumeBtn.className = 'btn outline';
          resumeBtn.textContent = '恢复';
          resumeBtn.addEventListener('click', async () => {
            await apiJson(`/v1/routines/${encodeURIComponent(r.routineId)}/resume`, { method: 'POST' });
            await loadRoutines();
          });
          actions.appendChild(resumeBtn);
        }
        const delBtn = document.createElement('button');
        delBtn.type = 'button';
        delBtn.className = 'btn danger';
        delBtn.textContent = '删除';
        delBtn.addEventListener('click', async () => {
          await apiJson(`/v1/routines/${encodeURIComponent(r.routineId)}`, { method: 'DELETE' });
          await loadRoutines();
        });
        actions.appendChild(delBtn);
        card.appendChild(actions);
        el.routineList.appendChild(card);
      }
    } catch {
      // Ignore if unavailable.
    }
  }

  async function loadPersonalMcpAndByok() {
    try {
      const servers = await apiJson('/v1/personal-mcp/servers');
      el.personalMcpList.innerHTML = '';
      for (const s of servers) {
        const card = document.createElement('div');
        card.className = 'item-card';
        const line = document.createElement('div');
        line.className = 'item-card-content';
        line.textContent = `${s.name} (${s.transport}) · ${s.endpointUrl}`;
        card.appendChild(line);
        const del = document.createElement('button');
        del.type = 'button';
        del.className = 'btn danger';
        del.textContent = '删除';
        del.addEventListener('click', async () => {
          await apiJson(`/v1/personal-mcp/servers/${encodeURIComponent(s.serverId)}`, { method: 'DELETE' });
          await loadPersonalMcpAndByok();
        });
        card.appendChild(del);
        el.personalMcpList.appendChild(card);
      }
    } catch {
      // Personal MCP may be disabled by admin.
    }

    try {
      const keys = await apiJson('/v1/byok');
      el.byokList.innerHTML = '';
      for (const k of keys) {
        const card = document.createElement('div');
        card.className = 'item-card';
        const line = document.createElement('div');
        line.className = 'item-card-content';
        line.textContent = `${k.aliasId} (${k.providerTemplate}/${k.modelName}) · 仅 Public`;
        card.appendChild(line);
        const del = document.createElement('button');
        del.type = 'button';
        del.className = 'btn danger';
        del.textContent = '删除';
        del.addEventListener('click', async () => {
          await apiJson(`/v1/byok/${encodeURIComponent(k.keyId)}`, { method: 'DELETE' });
          await loadPersonalMcpAndByok();
        });
        card.appendChild(del);
        el.byokList.appendChild(card);
      }
    } catch {
      // BYOK may be disabled by admin.
    }
  }

  function openInspectorTab(tab) {
    const titles = { memory: '个人记忆', routines: '定时例行', mcp: '员工自配 MCP / BYOK', coldreview: '服务端独立冷复核' };
    el.inspectorTitle.textContent = titles[tab] || '详情';
    el.inspectorDrawer.hidden = false;
    for (const p of document.querySelectorAll('.inspector-panel')) {
      p.hidden = p.dataset.panel !== tab;
    }
    if (tab === 'memory') loadMemories().catch(() => {});
    if (tab === 'routines') loadRoutines().catch(() => {});
    if (tab === 'mcp') loadPersonalMcpAndByok().catch(() => {});
  }

  function bindEvents() {
    // DESIGN.md: follow the system colour scheme (prefers-color-scheme) by default; once the user clicks the
    // manual toggle, keep their choice for this page (memory only — no storage, S-14).
    const darkQuery = window.matchMedia ? window.matchMedia('(prefers-color-scheme: dark)') : null;
    let manualTheme = null;
    const applyTheme = theme => {
      document.documentElement.dataset.theme = theme;
      el.themeToggle.textContent = theme === 'dark' ? '浅色' : '深色';
    };
    applyTheme(darkQuery && darkQuery.matches ? 'dark' : 'light');
    if (darkQuery) {
      darkQuery.addEventListener('change', e => {
        if (!manualTheme) applyTheme(e.matches ? 'dark' : 'light');
      });
    }
    el.themeToggle.addEventListener('click', () => {
      const isDark = document.documentElement.dataset.theme === 'dark';
      manualTheme = isDark ? 'light' : 'dark';
      applyTheme(manualTheme);
    });

    for (const btn of document.querySelectorAll('[data-drawer-tab]')) {
      btn.addEventListener('click', () => openInspectorTab(btn.dataset.drawerTab));
    }
    el.closeInspectorBtn.addEventListener('click', () => {
      el.inspectorDrawer.hidden = true;
    });

    el.retryAuthBtn.addEventListener('click', () => {
      requestSilentRenewal();
    });

    el.directTicketSubmit.addEventListener('click', async () => {
      const ticket = el.directTicketInput.value.trim();
      if (!ticket) return;
      try {
        await adoptTicket(ticket, window.location.origin);
        el.directTicketInput.value = '';
        await bootstrapWorkspace();
      } catch (err) {
        showAuthPrompt(err.message);
      }
    });

    el.newSessionBtn.addEventListener('click', () => createNewSession().catch(e => appendSystemNote(e.message)));

    el.sessionSearchInput.addEventListener('input', () => {
      loadSessions(el.sessionSearchInput.value.trim()).catch(() => {});
    });

    el.composerInput.addEventListener('input', () => {
      const v = el.composerInput.value;
      if (v.startsWith('/') && skillCatalog.manualSkills && skillCatalog.manualSkills.length > 0) {
        el.slashSkillsBar.innerHTML = '';
        for (const sk of skillCatalog.manualSkills) {
          const btn = document.createElement('button');
          btn.type = 'button';
          btn.className = 'btn outline';
          btn.textContent = `/${sk.name}`;
          btn.addEventListener('click', () => {
            selectedManualSkillId = sk.skillId;
            el.selectedSkillBadge.textContent = `已选技能：${sk.name}`;
            el.selectedSkillBadge.hidden = false;
            el.slashSkillsBar.hidden = true;
          });
          el.slashSkillsBar.appendChild(btn);
        }
        el.slashSkillsBar.hidden = false;
      } else {
        el.slashSkillsBar.hidden = true;
      }
    });

    el.composerForm.addEventListener('submit', submitMessage);

    el.stopBtn.addEventListener('click', async () => {
      if (!activeSessionId) return;
      await apiJson(`/v1/sessions/${encodeURIComponent(activeSessionId)}/stop`, { method: 'POST' });
    });

    el.forkBtn.addEventListener('click', async () => {
      if (!activeSessionId) return;
      const forked = await apiJson(`/v1/sessions/${encodeURIComponent(activeSessionId)}/fork`, {
        method: 'POST',
        body: JSON.stringify({ title: '分叉会话' })
      });
      await loadSessions();
      await selectSession(forked.sessionId);
    });

    el.coldReviewBtn.addEventListener('click', () => openInspectorTab('coldreview'));

    el.runColdReviewBtn.addEventListener('click', async () => {
      if (!activeSessionId) return;
      el.coldReviewResult.textContent = '冷复核执行中…';
      try {
        const res = await apiJson(`/v1/sessions/${encodeURIComponent(activeSessionId)}/cold-review`, {
          method: 'POST',
          body: JSON.stringify({ reviewerModelAlias: el.coldReviewModelSelect.value || undefined })
        });
        el.coldReviewResult.textContent = `复核模型：${res.reviewerModelAlias}（水位 ${res.effectiveWatermark}）\n\n${res.reviewText}`;
      } catch (err) {
        el.coldReviewResult.textContent = `冷复核被拒或失败：${err.message}`;
      }
    });

    el.undoMemoryBtn.addEventListener('click', async () => {
      if (!lastSavedMemoryId) return;
      const targetId = lastSavedMemoryId;
      await apiJson(`/v1/memories/${encodeURIComponent(targetId)}/undo`, { method: 'POST' });
      lastSavedMemoryId = null;
      el.memoryToast.hidden = true;
      await loadMemories();
    });

    el.dismissMemoryToastBtn.addEventListener('click', () => {
      el.memoryToast.hidden = true;
    });

    el.autoSaveMemoryToggle.addEventListener('change', async () => {
      await apiJson('/v1/memories/preferences', {
        method: 'PUT',
        body: JSON.stringify({ autoSaveEnabled: el.autoSaveMemoryToggle.checked })
      });
    });

    el.manualMemoryForm.addEventListener('submit', async evt => {
      evt.preventDefault();
      const content = el.manualMemoryInput.value.trim();
      if (!content) return;
      await apiJson('/v1/memories', {
        method: 'POST',
        body: JSON.stringify({ content })
      });
      el.manualMemoryInput.value = '';
      await loadMemories();
    });

    el.exportMemoryBtn.addEventListener('click', async () => {
      const pkg = await apiJson('/v1/memories/export');
      appendSystemNote(`已导出个人记忆（共 ${(pkg.items || []).length} 条）`);
    });

    el.routineDraftForm.addEventListener('submit', async evt => {
      evt.preventDefault();
      const name = el.routineNameInput.value.trim();
      const naturalLanguageSchedule = el.routineScheduleInput.value.trim();
      const promptText = el.routinePromptInput.value.trim();
      if (!name || !promptText) return;
      const res = await apiJson('/v1/routines/draft', {
        method: 'POST',
        body: JSON.stringify({
          name,
          naturalLanguageSchedule,
          promptText,
          targetSessionId: activeSessionId || null
        })
      });
      pendingRoutineDraft = res;
      el.routineDraftCard.innerHTML = '';
      const title = document.createElement('div');
      title.className = 'card-title';
      title.textContent = `确认启用定时例行：${res.confirmationCard.name}`;
      el.routineDraftCard.appendChild(title);
      const kv = document.createElement('div');
      kv.className = 'card-kv';
      kv.textContent = `计划=${res.confirmationCard.scheduleSummary} | 时区=${res.confirmationCard.timezone} | SHA256=${res.confirmationCard.payloadSha256}`;
      el.routineDraftCard.appendChild(kv);
      const confirmBtn = document.createElement('button');
      confirmBtn.type = 'button';
      confirmBtn.className = 'btn primary';
      confirmBtn.textContent = '确认启用';
      confirmBtn.addEventListener('click', async () => {
        await apiJson(`/v1/routines/${encodeURIComponent(res.routine.routineId)}/confirm`, {
          method: 'POST',
          body: JSON.stringify({ payloadSha256: res.confirmationCard.payloadSha256 })
        });
        pendingRoutineDraft = null;
        el.routineDraftCard.hidden = true;
        el.routineNameInput.value = '';
        el.routineScheduleInput.value = '';
        el.routinePromptInput.value = '';
        await loadRoutines();
      });
      el.routineDraftCard.appendChild(confirmBtn);
      el.routineDraftCard.hidden = false;
    });

    el.personalMcpForm.addEventListener('submit', async evt => {
      evt.preventDefault();
      await apiJson('/v1/personal-mcp/servers', {
        method: 'POST',
        body: JSON.stringify({
          name: el.pmcpNameInput.value.trim(),
          transport: el.pmcpTransportSelect.value,
          endpointUrl: el.pmcpUrlInput.value.trim(),
          credential: el.pmcpCredentialInput.value || null
        })
      });
      el.pmcpNameInput.value = '';
      el.pmcpUrlInput.value = '';
      el.pmcpCredentialInput.value = '';
      await loadPersonalMcpAndByok();
    });

    el.byokForm.addEventListener('submit', async evt => {
      evt.preventDefault();
      await apiJson('/v1/byok', {
        method: 'POST',
        body: JSON.stringify({
          providerTemplate: el.byokTemplateInput.value.trim(),
          modelName: el.byokModelInput.value.trim(),
          apiKey: el.byokKeyInput.value
        })
      });
      el.byokTemplateInput.value = '';
      el.byokModelInput.value = '';
      el.byokKeyInput.value = '';
      await loadPersonalMcpAndByok();
    });
  }

  function safeJsonParse(raw) {
    try {
      return raw ? JSON.parse(raw) : null;
    } catch {
      return null;
    }
  }

  init();
})();
