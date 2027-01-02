// M15-5 (#332), M15-11 / M15-12 / M15-14 (#339 Part 1), Shiye R-1, R-2, R-9, R-16, R-17, R-18.
// Bundled Shiye Notes & Manuscripts page backed by Longe.Shiye.Worker.
// Every page <-> worker round-trip stays within 64 KiB UTF-8 JSON; long notes & volumes stream in chunks.
// Opening a book or manuscript NEVER starts any model task and NEVER sends any network request.
const CHUNK_BUDGET = 36 * 1024
const Prov = globalThis.ShiyeProvenance
const Sanitizer = globalThis.LongeFragmentSanitizer

const el = id => document.getElementById(id)
const statusEl = el('status')
const saveBtn = el('saveBtn')
const discardBtn = el('discardBtn')
const draftConflictBanner = el('draftConflictBanner')
const openMigrateBtn = el('openMigrateBtn')
const migrateBanner = el('migrateBanner')
const migrateNowBtn = el('migrateNowBtn')
const dismissMigrateBtn = el('dismissMigrateBtn')
const tabBooks = el('tabBooks')
const tabManuscripts = el('tabManuscripts')
const booksTabCount = el('booksTabCount')
const manuscriptsTabCount = el('manuscriptsTabCount')
const middlePaneTitle = el('middlePaneTitle')
const middlePaneSpacer = el('middlePaneSpacer')
const bookSubTabs = el('bookSubTabs')
const subTabNotes = el('subTabNotes')
const subTabHighlights = el('subTabHighlights')
const notesTabCount = el('notesTabCount')
const highlightsTabCount = el('highlightsTabCount')
const bookListEl = el('bookList')
const manuscriptListEl = el('manuscriptList')
const noteListEl = el('noteList')
const highlightListEl = el('highlightList')
const volumeListEl = el('volumeList')
const newBookBtn = el('newBookBtn')
const newBookForm = el('newBookForm')
const newBookName = el('newBookName')
const confirmNewBook = el('confirmNewBook')
const newManuscriptBtn = el('newManuscriptBtn')
const newManuscriptForm = el('newManuscriptForm')
const newManuscriptTitle = el('newManuscriptTitle')
const confirmNewManuscript = el('confirmNewManuscript')
const newNoteBtn = el('newNoteBtn')
const newVolumeBtn = el('newVolumeBtn')
const bookEditorPane = el('bookEditorPane')
const manuscriptEditorPane = el('manuscriptEditorPane')
const bookBar = el('bookBar')
const bookNameInput = el('bookNameInput')
const bookIdTag = el('bookIdTag')
const bookSourceTag = el('bookSourceTag')
const rebindSourceBtn = el('rebindSourceBtn')
const bookSensitivityBtn = el('bookSensitivityBtn')
const copyBookToManuscriptBtn = el('copyBookToManuscriptBtn')
const rebindSourceForm = el('rebindSourceForm')
const rebindSourceInput = el('rebindSourceInput')
const confirmRebindBtn = el('confirmRebindBtn')
const cancelRebindBtn = el('cancelRebindBtn')
const deleteNoteBtn = el('deleteNoteBtn')
const emptyEditor = el('emptyEditor')
const emptyMessage = el('emptyMessage')
const editorBody = el('editorBody')
const noteIdTag = el('noteIdTag')
const noteChars = el('noteChars')
const noteUpdated = el('noteUpdated')
const noteTitle = el('noteTitle')
const noteBody = el('noteBody')
const subanCacheFoot = el('subanCacheFoot')
const openPickerFromFoot = el('openPickerFromFoot')
const footLastAgent = el('footLastAgent')
const footRecentAgents = el('footRecentAgents')
const noteSubanBar = el('noteSubanBar')
const viewRawBtn = el('viewRawBtn')
const viewSubanBtn = el('viewSubanBtn')
const viewSplitBtn = el('viewSplitBtn')
const typesetSplit = el('typesetSplit')
const typesetMainBtn = el('typesetMainBtn')
const typesetMainLabel = el('typesetMainLabel')
const typesetMainAgent = el('typesetMainAgent')
const typesetPickBtn = el('typesetPickBtn')
const subanRunStrip = el('subanRunStrip')
const subanRunSteps = el('subanRunSteps')
const cancelSubanRunBtn = el('cancelSubanRunBtn')
const subanSubBar = el('subanSubBar')
const sbProfileBadge = el('sbProfileBadge')
const sbAgentUsed = el('sbAgentUsed')
const sbZeroDiff = el('sbZeroDiff')
const sbStaleBadge = el('sbStaleBadge')
const scriptHansBtn = el('scriptHansBtn')
const scriptHantBtn = el('scriptHantBtn')
const notePopupBtn = el('notePopupBtn')
const noteInlineBtn = el('noteInlineBtn')
const palFiveBtn = el('palFiveBtn')
const palMonoBtn = el('palMonoBtn')
const sizeDownBtn = el('sizeDownBtn')
const sizeUpBtn = el('sizeUpBtn')
const indentBtn = el('indentBtn')
const grainBtn = el('grainBtn')
const receiptToggleBtn = el('receiptToggleBtn')
const subanReceiptDrawer = el('subanReceiptDrawer')
const noteWorkBody = el('noteWorkBody')
const rawBottomCue = el('rawBottomCue')
const rawCueText = el('rawCueText')
const rawQuickTypesetBtn = el('rawQuickTypesetBtn')
const rawQuickLabel = el('rawQuickLabel')
const subanStage = el('subanStage')
const subanPaper = el('subanPaper')
const untypesetCard = el('untypesetCard')
const emptyTypesetBtn = el('emptyTypesetBtn')
const emptyPickAgentBtn = el('emptyPickAgentBtn')
const emptyBackRawBtn = el('emptyBackRawBtn')
const agentBackdrop = el('agentBackdrop')
const agentPopover = el('agentPopover')
const apSearch = el('apSearch')
const apClearSearch = el('apClearSearch')
const apBody = el('apBody')
const autoRunOnPick = el('autoRunOnPick')
const inotePopup = el('inotePopup')
const inotePopupTitle = el('inotePopupTitle')
const inotePopupClose = el('inotePopupClose')
const inotePopupBody = el('inotePopupBody')
const subanToast = el('subanToast')
const highlightEditor = el('highlightEditor')
const hlIdTag = el('hlIdTag')
const hlColorTag = el('hlColorTag')
const hlLocationTag = el('hlLocationTag')
const hlVersionTag = el('hlVersionTag')
const hlUpdated = el('hlUpdated')
const hlDeletedBanner = el('hlDeletedBanner')
const hlPointerTag = el('hlPointerTag')
const hlQuote = el('hlQuote')
const hlThought = el('hlThought')
const highlightUserNote = el('highlightUserNote')
const saveHighlightNoteBtn = el('saveHighlightNoteBtn')

const manuscriptBar = el('manuscriptBar')
const manuscriptMetaRow = el('manuscriptMetaRow')
const msCoverDot = el('msCoverDot')
const msTitleInput = el('msTitleInput')
const msAuthorInput = el('msAuthorInput')
const msSummaryInput = el('msSummaryInput')
const msCoverPicker = el('msCoverPicker')
const msIdTag = el('msIdTag')
const msPublishedTag = el('msPublishedTag')
const msSensitivityBtn = el('msSensitivityBtn')
const typesetBtn = el('typesetBtn')
const typesetToggleBtn = el('typesetToggleBtn')
const publishBtn = el('publishBtn')
const deleteManuscriptBtn = el('deleteManuscriptBtn')
const typesetBar = el('typesetBar')
const typesetStatusText = el('typesetStatusText')
const typesetLoginBtn = el('typesetLoginBtn')
const typesetRevokeBtn = el('typesetRevokeBtn')
const publishReceiptPanel = el('publishReceiptPanel')
const publishStateBadge = el('publishStateBadge')
const publishNotCurrentBadge = el('publishNotCurrentBadge')
const publishReconcileBtn = el('publishReconcileBtn')
const publishCompleteBtn = el('publishCompleteBtn')
const publishRefreshBtn = el('publishRefreshBtn')
const publishGroupsBtn = el('publishGroupsBtn')
const publishWithdrawBtn = el('publishWithdrawBtn')
const publishReceiptMeta = el('publishReceiptMeta')
const publishReceiptReason = el('publishReceiptReason')
const typesetPanel = el('typesetPanel')
const typesetSummaryTitle = el('typesetSummaryTitle')
const typesetStaleBadge = el('typesetStaleBadge')
const typesetFormatBadge = el('typesetFormatBadge')
const typesetCloseBtn = el('typesetCloseBtn')
const typesetIssuesList = el('typesetIssuesList')
const typesetPreviewWrap = el('typesetPreviewWrap')
const typesetPreviewTabs = el('typesetPreviewTabs')
const typesetPreviewBody = el('typesetPreviewBody')
const emptyManuscript = el('emptyManuscript')
const emptyManuscriptMessage = el('emptyManuscriptMessage')
const volumeEditor = el('volumeEditor')
const volumeIdTag = el('volumeIdTag')
const volumeChars = el('volumeChars')
const volumeProvSummary = el('volumeProvSummary')
const deleteVolumeBtn = el('deleteVolumeBtn')
const volumeTitleInput = el('volumeTitleInput')
const paragraphListEl = el('paragraphList')
const addParagraphBtn = el('addParagraphBtn')

let viewMode = 'books' // 'books' | 'manuscripts'
let bookSubTab = 'notes' // 'notes' | 'highlights'
let revision = 0
let books = []
let notes = []
let highlights = []
let selectedBookId = null
let selectedNoteId = null
let activeNote = null // { id, kind, title, body, updatedAt, digest, isNew, ... }
let bookNameDirty = false
let noteDirty = false
let highlightNoteDirty = false

let manuscripts = []
let volumes = []
let selectedManuscriptId = null
let selectedVolumeId = null
let activeManuscript = null // { id, title, author, summary, coverColor, sourceBookId, hasLastPublished, lastPublishedVersion }
let activeVolume = null // { id, title, updatedAt, digest, paragraphs: [...] }
let manuscriptDirty = false
let volumeDirty = false
let activeTypesetStatus = null
let activeTypesetResult = null
let activePreviewVolumeId = null
let typesetPanelOpen = false
let typesetBusy = false
let publishBusy = false
let draftSeq = 0
let armedDelete = null

let busy = false
let migrationDismissed = false
let legacyAvailable = false
let loadSeq = 0

// D-145, Shiye S-33 / S-34 / R-25 / R-26: per-note Suban reading view & global Agent cache state.
let noteView = 'raw' // 'raw' | 'suban' | 'split'
let subanAgentsState = null
let activeNoteSuban = null
let subanPrefs = { script: 'hans', noteMode: 'popup', palette: 'five', size: 3, indent: 'off', grain: 'grain' }
let subanReceiptOpen = false
let subanReceiptShowMd = false
let subanRun = null // { token, bookId, noteId, agentId, agentLabel, step, timer }
let subanRunSeq = 0
let subanReadSeq = 0
let agentPickerOpen = false
let activeInotePin = null
let subanToastTimer = 0

const refusals = {
  stale: '内容刚在别处存过，请再试一次。',
  corrupted: '私有目录索引或数据文件损坏，未覆盖原文件。请先到应用管理导出数据。',
  not_found: '找不到目标笔记本、书稿或条目。',
  bad_id: '编号格式无效。',
  bad_color: '不支持的封面配色。',
  bad_index: '分卷排序位置无效。',
  bad_source_key: '来源书目键格式应为 <提供方应用身份>/<容器编号>。',
  duplicate_source_key: '另一本笔记本已关联该来源书目键，请先解除原关联。',
  not_highlight: '该条目不是划线记录。',
  too_large: '单条内容超出上限，请精简后再保存。',
  paragraph_too_large: '单段文字超过 44 KiB，请拆段后再保存。',
  bad_chunk: '分段保存校验失败，请重试。',
  incomplete: '正文未传完整，已取消保存。',
  busy: '正在进行的保存过多，请稍后再试。'
}
const hostErrors = {
  PROVIDER_STOPPED: '拾页后台程序暂不可用，请到应用管理检查或重试。',
  STORAGE_PAUSED: '本机存储已暂停写入，未保存。请先清理空间并重新检查。',
  PROVIDER_FAILED: '后台程序未完成答复，请重试。',
  ACCOUNT_SIGNIN_REQUIRED: '未登录灯下账户，可继续写作，暂不能试排。',
  ACCOUNT_CONSENT_REQUIRED: '尚未确认允许拾页使用该灯下账户。',
  TYPESET_CONSENT_REQUIRED: '这份书稿尚未同意发到灯下试排。',
  TYPESET_FILE_INVALID: '试排文件安全校验未通过，未发出任何网络请求。',
  TYPESET_DIGEST_MISMATCH: '试排文件摘要核对失败，未发出任何网络请求。',
  NETWORK_RATE_LIMITED: '试排频率已达上限，请稍后再试。',
  TYPESET_TOO_MANY_VOLUMES: '分卷太多，一次试排发不完，请先把较短的分卷并起来。',
  TYPESET_EMPTY: '这份书稿还没有分卷，没有可试排的内容。',
  TYPESET_UPSTREAM_FAILED: '灯下试排服务暂未返回有效结果，请稍后重试。',
  SUBAN_AGENT_UNAVAILABLE: '所选 Agent 当前不可用，请换一位可用的 Agent 或先在工作台配置模型。',
  SUBAN_NOTE_EMPTY: '笔记内容为空，先写下正文再排印。',
  SUBAN_NOTE_TOO_LARGE: '单篇笔记过长，请分段后再素版排印。',
  SUBAN_RESULT_TOO_LARGE: '素版排印结果超出保存上限，请精简后再试。',
  SUBAN_BUSY: '这篇笔记还在排印，排完会自动保存，请稍候。',
  SUBAN_TIMEOUT: '排印太久没有完成，已停止。可以重试或换一位 Agent。',
  SUBAN_RENDER_FAILED: '这次的排版稿素版排不出来，没有保存。可以重试或换一位 Agent。',
  OFFLINE: '与宿主的连接已断开。'
}
const explain = err => {
  if (err?.refused) return refusals[err.message] || err.detail || '操作未完成。'
  if (err?.message === 'SUBAN_AGENT_UNAVAILABLE' && err?.detail) return err.detail
  return hostErrors[err?.message] || err?.detail || '操作失败，请重试。'
}

function setStatus(text, tone = '') {
  statusEl.textContent = text
  statusEl.className = 'status' + (tone ? ' ' + tone : '')
  if (tone === 'dirty' && hasDirty()) markScratchDirty()
}

async function ask(operation, input = {}) {
  const answer = await window.Longe.worker(operation, input)
  if (answer?.refused) throw Object.assign(new Error(answer.refused), { refused: true, detail: answer.detail })
  return answer
}

// Slice text into surrogate-safe chunks whose JSON-escaped UTF-8 byte length stays <= CHUNK_BUDGET.
function sliceChunk(text, from) {
  let at = from
  let room = CHUNK_BUDGET
  for (; at < text.length; at++) {
    const code = text.charCodeAt(at)
    const need = code === 34 || code === 92 || code === 10 || code === 13 || code === 9 || code === 8 || code === 12
      ? 2 : code < 32 ? 6 : code < 0x80 ? 1 : code < 0x800 ? 2 : 3
    room -= need
    if (room < 0) break
  }
  if (at < text.length) {
    const code = text.charCodeAt(at)
    if (code >= 0xdc00 && code <= 0xdfff) at--
  }
  if (at === from && from < text.length) {
    const code = text.charCodeAt(from)
    at = code >= 0xd800 && code <= 0xdbff && from + 1 < text.length ? from + 2 : from + 1
  }
  return { chunk: text.slice(from, at), next: at < text.length ? at : null }
}

async function change(operation, input) {
  try { return await ask(operation, { ...input, revision }) }
  catch (err) {
    if (!err.refused || err.message !== 'stale') throw err
    revision = (await ask('state', { from: 0 })).revision
    return ask(operation, { ...input, revision })
  }
}

function shortId(id) {
  return id && id.length > 8 ? id.slice(-6) : (id || '')
}

const HL_COLOR_LABELS = { amber: '琥珀', jade: '竹青', crimson: '朱砂', slate: '黛青' }

const currentBook = () => books.find(b => b.id === selectedBookId) || null
const currentManuscript = () => manuscripts.find(m => m.id === selectedManuscriptId) || null
const hasDirty = () => bookNameDirty || noteDirty || highlightNoteDirty || manuscriptDirty || volumeDirty

function updateMigrationChrome() {
  openMigrateBtn.hidden = !legacyAvailable
  migrateBanner.hidden = !(legacyAvailable && !migrationDismissed)
}

function renderModeChrome() {
  const isBooks = viewMode === 'books'
  tabBooks.classList.toggle('active', isBooks)
  tabBooks.setAttribute('aria-selected', isBooks ? 'true' : 'false')
  tabManuscripts.classList.toggle('active', !isBooks)
  tabManuscripts.setAttribute('aria-selected', !isBooks ? 'true' : 'false')
  booksTabCount.textContent = String(books.length)
  manuscriptsTabCount.textContent = String(manuscripts.length)

  newBookBtn.hidden = !isBooks
  newManuscriptBtn.hidden = isBooks
  if (!isBooks) newBookForm.hidden = true
  if (isBooks) newManuscriptForm.hidden = true
  bookListEl.hidden = !isBooks
  manuscriptListEl.hidden = isBooks

  bookSubTabs.hidden = !isBooks
  middlePaneTitle.hidden = isBooks
  middlePaneSpacer.hidden = isBooks
  middlePaneTitle.textContent = '分卷'
  subTabNotes.classList.toggle('active', bookSubTab === 'notes')
  subTabNotes.setAttribute('aria-selected', bookSubTab === 'notes' ? 'true' : 'false')
  subTabHighlights.classList.toggle('active', bookSubTab === 'highlights')
  subTabHighlights.setAttribute('aria-selected', bookSubTab === 'highlights' ? 'true' : 'false')
  notesTabCount.textContent = String(notes.length + (activeNote?.isNew ? 1 : 0))
  highlightsTabCount.textContent = String(highlights.length)

  newNoteBtn.hidden = !isBooks
  newVolumeBtn.hidden = isBooks
  noteListEl.hidden = !(isBooks && bookSubTab === 'notes')
  highlightListEl.hidden = !(isBooks && bookSubTab === 'highlights')
  volumeListEl.hidden = isBooks

  bookEditorPane.hidden = !isBooks
  manuscriptEditorPane.hidden = isBooks
}

function renderBooks() {
  const nameCounts = new Map()
  for (const b of books) nameCounts.set(b.name, (nameCounts.get(b.name) || 0) + 1)
  bookListEl.textContent = ''
  if (!books.length) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '还没有笔记本。'
    bookListEl.append(empty)
    return
  }
  for (const b of books) {
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.role = 'option'
    btn.className = 'rowItem' + (b.id === selectedBookId ? ' selected' : '')
    btn.setAttribute('aria-selected', b.id === selectedBookId ? 'true' : 'false')
    btn.dataset.bookId = b.id
    const top = document.createElement('div')
    top.className = 'rowTop'
    const title = document.createElement('span')
    title.className = 'rowTitle'
    title.textContent = b.name
    const count = document.createElement('span')
    count.className = 'rowCount'
    count.textContent = String(b.noteCount ?? 0)
    top.append(title, count)
    btn.append(top)
    const sub = document.createElement('span')
    sub.className = 'rowSub'
    const sourceBadge = b.sourceKey ? ' · 已关联来源' : (b.isUncategorized ? ' · 未归类' : '')
    const hlBadge = (b.highlightCount || 0) > 0 ? ` · ${b.highlightCount} 条划线` : ''
    sub.textContent = (nameCounts.get(b.name) > 1 ? '同名 #' : '#') + shortId(b.id) + hlBadge + sourceBadge
    btn.append(sub)
    btn.onclick = () => goToBook(b.id)
    bookListEl.append(btn)
  }
}

function renderNotes() {
  const book = currentBook()
  newNoteBtn.disabled = !book || busy
  noteListEl.textContent = ''
  if (!book) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '先选一本笔记本。'
    noteListEl.append(empty)
    return
  }
  const displayNotes = [...notes]
  if (activeNote?.isNew && !displayNotes.some(n => n.id === activeNote.id)) {
    displayNotes.push({ id: activeNote.id, title: activeNote.title || '新笔记', updatedAt: '' })
  }
  if (!displayNotes.length) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '这本里还没有笔记。'
    noteListEl.append(empty)
    return
  }
  for (const n of displayNotes) {
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.role = 'option'
    btn.className = 'rowItem' + (n.id === selectedNoteId ? ' selected' : '')
    btn.setAttribute('aria-selected', n.id === selectedNoteId ? 'true' : 'false')
    btn.dataset.noteId = n.id
    const top = document.createElement('div')
    top.className = 'rowTop'
    const title = document.createElement('span')
    title.className = 'rowTitle'
    title.textContent = (n.id === activeNote?.id ? activeNote.title : n.title) || '无标题'
    top.append(title)
    const isRunningThis = !!(subanRun && subanRun.bookId === selectedBookId && subanRun.noteId === n.id)
    const liveState = isRunningThis
      ? 'running'
      : (n.id === activeNote?.id && activeNoteSuban && activeNoteSuban.noteId === n.id)
        ? (isActiveNoteSubanStale() ? 'stale' : 'ready')
        : (n.subanState || 'none')
    if (liveState !== 'none') {
      const pill = document.createElement('span')
      pill.className = 'notePill ' + liveState
      pill.textContent = liveState === 'running' ? '排印中' : liveState === 'stale' ? '原文已改' : '素版'
      top.append(pill)
    }
    const meta = document.createElement('div')
    meta.className = 'rowMeta'
    const sub = document.createElement('span')
    sub.className = 'rowSub'
    const agentLbl = (n.id === activeNote?.id && activeNoteSuban?.agentLabel) || n.subanAgentLabel || ''
    sub.textContent = n.id === activeNote?.id && activeNote.isNew
      ? '未保存草稿'
      : '#' + shortId(n.id) + (agentLbl ? ' · ' + agentLbl : '')
    meta.append(sub)
    btn.append(top, meta)
    btn.onclick = () => goToNote(n.id)
    noteListEl.append(btn)
  }
}

function formatHighlightLoc(h) {
  const parts = []
  if (h.volumeId) parts.push(h.volumeId)
  if (typeof h.spanStart === 'number' && typeof h.spanEnd === 'number') parts.push(`${h.spanStart}–${h.spanEnd}`)
  return parts.join(' · ')
}

function renderHighlights() {
  const book = currentBook()
  highlightListEl.textContent = ''
  if (!book) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '先选一本笔记本。'
    highlightListEl.append(empty)
    return
  }
  if (!highlights.length) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '这本下还没有自动收来的划线。在应用管理接通灯下与拾页后，划线会自动出现在这里。'
    highlightListEl.append(empty)
    return
  }
  for (const h of highlights) {
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.role = 'option'
    btn.className = 'rowItem hlRow' + (h.id === selectedNoteId ? ' selected' : '')
    btn.setAttribute('aria-selected', h.id === selectedNoteId ? 'true' : 'false')
    btn.dataset.noteId = h.id
    btn.dataset.highlightId = h.id
    if (h.color) btn.dataset.color = h.color

    const top = document.createElement('div')
    top.className = 'rowTop'
    const title = document.createElement('span')
    title.className = 'rowTitle'
    title.textContent = h.quotePreview || h.title || '划线摘录'
    top.append(title)
    btn.append(top)

    const loc = formatHighlightLoc(h)
    const sub = document.createElement('span')
    sub.className = 'rowSub'
    const colorText = h.color ? (HL_COLOR_LABELS[h.color] || h.color) : ''
    sub.textContent = [loc || '#' + shortId(h.id), colorText].filter(Boolean).join(' · ')
    btn.append(sub)

    if (h.thoughtPreview) {
      const th = document.createElement('span')
      th.className = 'hlPreviewThought'
      th.textContent = '想法：' + h.thoughtPreview
      btn.append(th)
    }

    if (h.sourceDeleted || h.hasUserNote) {
      const tags = document.createElement('div')
      tags.className = 'hlRowTags'
      if (h.sourceDeleted) {
        const delBadge = document.createElement('span')
        delBadge.className = 'hlBadge deleted'
        delBadge.textContent = '原划线已删'
        tags.append(delBadge)
      }
      if (h.hasUserNote) {
        const noteBadge = document.createElement('span')
        noteBadge.className = 'hlBadge userNote'
        noteBadge.textContent = '有我的话'
        tags.append(noteBadge)
      }
      btn.append(tags)
    }

    btn.onclick = () => goToNote(h.id)
    highlightListEl.append(btn)
  }
}

function renderLock(button, container, label) {
  const locked = container.sensitivity === 'secret'
  button.disabled = busy
  button.setAttribute('aria-pressed', String(locked))
  button.textContent = locked ? '仅本机' : '云端可读'
  button.title = locked
    ? '普通云端模型读不到' + label + '。点击切回云端可读'
    : '在 Agent 权限允许时，云端模型可以读取' + label + '。点击设为仅本机'
}

function renderEditor() {
  const book = currentBook()
  bookBar.hidden = !book
  if (book) {
    if (document.activeElement !== bookNameInput && !bookNameDirty) bookNameInput.value = book.name
    bookIdTag.textContent = book.id
    if (book.sourceKey) {
      bookSourceTag.hidden = false
      bookSourceTag.textContent = '来源 ' + book.sourceKey
      bookSourceTag.title = '来源书目键：' + book.sourceKey + '（改名不影响自动归类）'
    } else {
      bookSourceTag.hidden = true
      bookSourceTag.textContent = ''
    }
    rebindSourceBtn.disabled = busy
    renderLock(bookSensitivityBtn, book, '这本笔记')
    copyBookToManuscriptBtn.disabled = busy
    deleteNoteBtn.disabled = !activeNote || busy
  } else {
    rebindSourceForm.hidden = true
  }
  if (!book || !activeNote) {
    noteSubanBar.hidden = true
    subanRunStrip.hidden = true
    subanSubBar.hidden = true
    subanReceiptDrawer.hidden = true
    noteWorkBody.hidden = true
    editorBody.hidden = true
    subanStage.hidden = true
    highlightEditor.hidden = true
    emptyEditor.hidden = false
    emptyMessage.textContent = !book
      ? '新建或选择一本笔记本开始写作。'
      : bookSubTab === 'highlights'
        ? (highlights.length ? '在左侧划线栏选择一条划线查看详情并写下自己的话。' : '这本笔记本还没有划线记录。')
        : '点击「新建」在这本笔记本中写入笔记。'
    renderSubanCacheFoot()
    return
  }
  emptyEditor.hidden = true
  if (activeNote.kind === 'highlight') {
    noteSubanBar.hidden = true
    subanRunStrip.hidden = true
    subanSubBar.hidden = true
    subanReceiptDrawer.hidden = true
    noteWorkBody.hidden = true
    editorBody.hidden = true
    subanStage.hidden = true
    highlightEditor.hidden = false
    hlIdTag.textContent = activeNote.id
    if (activeNote.color) {
      hlColorTag.hidden = false
      hlColorTag.dataset.color = activeNote.color
      hlColorTag.textContent = HL_COLOR_LABELS[activeNote.color] || activeNote.color
      hlQuote.dataset.color = activeNote.color
    } else {
      hlColorTag.hidden = true
      hlColorTag.textContent = ''
      hlQuote.removeAttribute('data-color')
    }
    const loc = formatHighlightLoc(activeNote)
    if (loc) {
      hlLocationTag.hidden = false
      hlLocationTag.textContent = loc
    } else {
      hlLocationTag.hidden = true
      hlLocationTag.textContent = ''
    }
    if (activeNote.contentVersion) {
      hlVersionTag.hidden = false
      hlVersionTag.textContent = '版本 ' + activeNote.contentVersion
    } else {
      hlVersionTag.hidden = true
      hlVersionTag.textContent = ''
    }
    hlUpdated.textContent = activeNote.updatedAt
      ? new Date(activeNote.updatedAt).toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
      : ''
    hlDeletedBanner.hidden = !activeNote.sourceDeleted
    const primaryPtr = activeNote.sourcePointers?.[0] || ''
    if (primaryPtr) {
      hlPointerTag.hidden = false
      hlPointerTag.textContent = primaryPtr
    } else {
      hlPointerTag.hidden = true
      hlPointerTag.textContent = ''
    }
    hlQuote.textContent = activeNote.quote || '（无原文摘录）'
    if (activeNote.thought) {
      hlThought.textContent = activeNote.thought
      hlThought.classList.remove('empty')
    } else {
      hlThought.textContent = '（未附灯下想法）'
      hlThought.classList.add('empty')
    }
    // Never leave another highlight's words in the box: saving would attach them here.
    if (!highlightNoteDirty && highlightUserNote.value !== (activeNote.userNote || '')) {
      highlightUserNote.value = activeNote.userNote || ''
    }
    saveHighlightNoteBtn.disabled = busy || !highlightNoteDirty
    return
  }
  highlightEditor.hidden = true
  noteSubanBar.hidden = false
  noteWorkBody.hidden = false
  noteWorkBody.classList.toggle('split', noteView === 'split')
  editorBody.hidden = noteView === 'suban'
  subanStage.hidden = noteView === 'raw'
  noteIdTag.textContent = activeNote.isNew ? '保存后分配编号' : activeNote.id
  noteChars.textContent = `${activeNote.body.length.toLocaleString('zh-CN')} 字`
  noteUpdated.textContent = activeNote.updatedAt
    ? new Date(activeNote.updatedAt).toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
    : ''
  if (document.activeElement !== noteTitle) noteTitle.value = activeNote.title
  if (document.activeElement !== noteBody) noteBody.value = activeNote.body
  renderSubanChrome()
  renderSubanPaper()
  renderSubanCacheFoot()
}

// ---- Manuscripts UI rendering (M15 #339 Part 1, S-23 / S-24 / R-16 / R-17) ----

function renderManuscripts() {
  const titleCounts = new Map()
  for (const m of manuscripts) titleCounts.set(m.title, (titleCounts.get(m.title) || 0) + 1)
  manuscriptListEl.textContent = ''
  if (!manuscripts.length) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '还没有书稿。点「新建」或在笔记本里点「整理成书稿」。'
    manuscriptListEl.append(empty)
    return
  }
  for (const m of manuscripts) {
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.role = 'option'
    btn.className = 'rowItem' + (m.id === selectedManuscriptId ? ' selected' : '')
    btn.setAttribute('aria-selected', m.id === selectedManuscriptId ? 'true' : 'false')
    btn.dataset.manuscriptId = m.id
    const top = document.createElement('div')
    top.className = 'rowTop'
    const dot = document.createElement('span')
    dot.className = 'coverDot'
    dot.style.background = Prov.coverColorInfo(m.coverColor).swatch
    const title = document.createElement('span')
    title.className = 'rowTitle'
    title.textContent = m.title
    const count = document.createElement('span')
    count.className = 'rowCount'
    count.textContent = `${m.volumeCount ?? 0} 卷`
    top.append(dot, title, count)
    btn.append(top)
    const sub = document.createElement('span')
    sub.className = 'rowSub'
    const authorPart = m.author ? ` · ${m.author}` : ''
    sub.textContent = (titleCounts.get(m.title) > 1 ? '同名 #' : '#') + shortId(m.id) + authorPart
    btn.append(sub)
    btn.onclick = () => goToManuscript(m.id)
    manuscriptListEl.append(btn)
  }
}

function renderVolumes() {
  const ms = currentManuscript()
  newVolumeBtn.disabled = !ms || busy
  volumeListEl.textContent = ''
  if (!ms) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '先选一份书稿。'
    volumeListEl.append(empty)
    return
  }
  if (!volumes.length) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '这份书稿还没有分卷。'
    volumeListEl.append(empty)
    return
  }
  volumes.forEach((v, idx) => {
    const wrap = document.createElement('div')
    wrap.className = 'volRowWrap'
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.role = 'option'
    btn.className = 'rowItem' + (v.id === selectedVolumeId ? ' selected' : '')
    btn.setAttribute('aria-selected', v.id === selectedVolumeId ? 'true' : 'false')
    btn.dataset.volumeId = v.id
    const top = document.createElement('div')
    top.className = 'rowTop'
    const title = document.createElement('span')
    title.className = 'rowTitle'
    const liveTitle = v.id === activeVolume?.id ? activeVolume.title : v.title
    title.textContent = `${idx + 1}. ${liveTitle || '无题分卷'}`
    const count = document.createElement('span')
    count.className = 'rowCount'
    count.textContent = `${v.paragraphCount ?? 0} 段`
    top.append(title, count)
    btn.append(top)
    const sub = document.createElement('span')
    sub.className = 'rowSub'
    sub.textContent = '#' + shortId(v.id)
    btn.append(sub)
    btn.onclick = () => goToVolume(v.id)

    const moveBox = document.createElement('div')
    moveBox.className = 'volOrderBtns'
    const up = document.createElement('button')
    up.type = 'button'
    up.className = 'volMoveBtn quiet'
    up.textContent = '↑'
    up.title = '上移分卷'
    up.setAttribute('aria-label', '上移分卷')
    up.disabled = busy || idx === 0
    up.onclick = e => { e.stopPropagation(); void moveVolume(v.id, idx - 1) }
    const down = document.createElement('button')
    down.type = 'button'
    down.className = 'volMoveBtn quiet'
    down.textContent = '↓'
    down.title = '下移分卷'
    down.setAttribute('aria-label', '下移分卷')
    down.disabled = busy || idx === volumes.length - 1
    down.onclick = e => { e.stopPropagation(); void moveVolume(v.id, idx + 1) }
    moveBox.append(up, down)
    wrap.append(btn, moveBox)
    volumeListEl.append(wrap)
  })
}

function updateVolumeStats() {
  if (!activeVolume) return
  const paras = activeVolume.paragraphs
  const totalChars = Prov.joinCanonicalParagraphs(paras.map(p => p.text)).length
  let human = 0, model = 0, edited = 0
  for (const p of paras) {
    if (p.provenance === Prov.MODEL) model++
    else if (p.provenance === Prov.MODEL_EDITED) edited++
    else human++
  }
  volumeChars.textContent = `${totalChars.toLocaleString('zh-CN')} 字`
  volumeProvSummary.textContent = `共 ${paras.length} 段 · 人写 ${human} · 模型写 ${model} · 模型写经人修改 ${edited}`
}

function renderCoverPicker(selectedColor) {
  msCoverPicker.textContent = ''
  for (const c of Prov.COVER_COLORS) {
    const b = document.createElement('button')
    b.type = 'button'
    b.className = 'coverSwatch'
    b.dataset.color = c.id
    b.title = c.label
    b.setAttribute('aria-label', '封面配色 ' + c.label)
    b.setAttribute('aria-pressed', c.id === selectedColor ? 'true' : 'false')
    b.disabled = busy
    const fill = document.createElement('span')
    fill.className = 'coverSwatchFill'
    fill.style.background = c.swatch
    b.append(fill)
    b.onclick = () => {
      if (!activeManuscript || busy) return
      activeManuscript.coverColor = c.id
      manuscriptDirty = true
      setStatus('有修改未保存', 'dirty')
      msCoverDot.style.background = c.swatch
      renderCoverPicker(c.id)
      saveBtn.disabled = busy
    }
    msCoverPicker.append(b)
  }
}

// Where the caret is, counted in the whole volume. Paragraphs are joined by a blank line, so the count still holds
// after a save has turned one paragraph with blank lines into several.
function volumeCaret() {
  const box = document.activeElement
  const index = box?.classList?.contains('paraInput') ? Number(box.closest('.paraCard')?.dataset.index) : NaN
  if (!activeVolume || !Number.isInteger(index)) return null
  let before = 0
  for (const p of activeVolume.paragraphs.slice(0, index)) before += p.text.length + 2
  return [before + box.selectionStart, before + box.selectionEnd]
}

function placeVolumeCaret(start, end = start) {
  let before = 0
  const paras = activeVolume?.paragraphs || []
  for (let i = 0; i < paras.length; i++) {
    const length = paras[i].text.length
    if (start <= before + length + 1 || i === paras.length - 1) {
      const box = paragraphListEl.querySelector(`.paraCard[data-index="${i}"] .paraInput`)
      const at = n => Math.max(0, Math.min(length, n - before))
      box?.focus()
      box?.setSelectionRange(at(start), at(end))
      return
    }
    before += length + 2
  }
}

function renderParagraphList(caret = volumeCaret()) {
  drawParagraphList()
  if (caret) placeVolumeCaret(...caret)
}

function drawParagraphList() {
  paragraphListEl.textContent = ''
  if (!activeVolume) return
  const paras = activeVolume.paragraphs
  if (!paras.length) {
    const empty = document.createElement('div')
    empty.className = 'emptyPane'
    empty.textContent = '本卷暂无段落。点击下方「添加段落」开始写作。'
    paragraphListEl.append(empty)
    updateVolumeStats()
    return
  }
  paras.forEach((p, idx) => {
    const card = document.createElement('div')
    card.className = 'paraCard'
    card.dataset.paraId = p.id
    card.dataset.provenance = p.provenance
    card.dataset.index = String(idx)

    const head = document.createElement('div')
    head.className = 'paraHead'
    const num = document.createElement('span')
    num.className = 'paraIndex'
    num.textContent = `第 ${idx + 1} 段`
    const idBadge = document.createElement('span')
    idBadge.className = 'idTag'
    idBadge.textContent = p.isNew ? '保存后分配编号' : '#' + shortId(p.id)
    idBadge.title = p.isNew ? '保存后由后台分配稳定段落编号' : p.id
    const provBadge = document.createElement('span')
    provBadge.className = 'provBadge'
    provBadge.dataset.provenance = p.provenance
    provBadge.textContent = Prov.provenanceLabel(p.provenance)
    provBadge.title = '来源标记（按操作记）：' + Prov.provenanceLongLabel(p.provenance)

    const actions = document.createElement('div')
    actions.className = 'paraActions'
    const splitBtn = document.createElement('button')
    splitBtn.type = 'button'
    splitBtn.className = 'paraActBtn quiet paraSplitBtn'
    splitBtn.textContent = '拆段'
    splitBtn.title = '在光标处或中点拆成两段（拆段保留原来源，绝不退回人写）'
    splitBtn.disabled = busy
    const mergeBtn = document.createElement('button')
    mergeBtn.type = 'button'
    mergeBtn.className = 'paraActBtn quiet paraMergeBtn'
    mergeBtn.textContent = '与下段合并'
    mergeBtn.title = '与下一段合并（取最靠近模型的来源，绝不退回人写）'
    mergeBtn.disabled = busy || idx >= paras.length - 1
    const insertBtn = document.createElement('button')
    insertBtn.type = 'button'
    insertBtn.className = 'paraActBtn quiet paraInsertBtn'
    insertBtn.textContent = '下插段'
    insertBtn.disabled = busy
    const delBtn = document.createElement('button')
    delBtn.type = 'button'
    delBtn.className = 'paraActBtn quiet danger paraDeleteBtn'
    delBtn.textContent = '删段'
    delBtn.disabled = busy
    actions.append(splitBtn, mergeBtn, insertBtn, delBtn)
    head.append(num, idBadge, provBadge, actions)

    const ta = document.createElement('textarea')
    ta.className = 'paraInput'
    ta.value = p.text
    ta.placeholder = '输入或粘贴本段正文…（直接输入与粘贴新段按人写记）'
    ta.setAttribute('aria-label', `第 ${idx + 1} 段正文`)

    const syncCardProvenance = () => {
      card.dataset.provenance = p.provenance
      provBadge.dataset.provenance = p.provenance
      provBadge.textContent = Prov.provenanceLabel(p.provenance)
      provBadge.title = '来源标记（按操作记）：' + Prov.provenanceLongLabel(p.provenance)
      updateVolumeStats()
    }

    ta.onpaste = () => {
      if (!p.sourceIds.length) {
        p.originOp = 'paste'
      } else {
        p.originOp = 'paste'
        p.userEdited = true
        p.provenance = Prov.onUserPasteInto(p.provenance, true)
        syncCardProvenance()
      }
    }

    ta.oninput = () => {
      p.text = ta.value
      const changed = p.text !== p.originalText
      if (changed) p.userEdited = true
      p.provenance = p.sourceIds.length
        ? Prov.onUserEdit(p.provenance, changed || p.userEdited)
        : Prov.onUserNew(p.originOp === 'paste')
      volumeDirty = true
      setStatus('有修改未保存', 'dirty')
      saveBtn.disabled = busy
      syncCardProvenance()
      renderTypesetStaleOnly()
    }

    splitBtn.onclick = () => splitParagraphAt(idx, ta.selectionStart)
    mergeBtn.onclick = () => mergeParagraphWithNext(idx)
    insertBtn.onclick = () => insertParagraphAfter(idx)
    delBtn.onclick = () => deleteParagraphAt(idx)

    card.append(head, ta)
    paragraphListEl.append(card)
  })
  updateVolumeStats()
}

function splitParagraphAt(index, cursor) {
  if (!activeVolume || busy) return
  const p = activeVolume.paragraphs[index]
  if (!p) return
  const text = p.text || ''
  let cut = typeof cursor === 'number' && cursor > 0 && cursor < text.length
    ? cursor
    : Math.floor(text.length / 2)
  if (cut > 0 && cut < text.length) {
    const code = text.charCodeAt(cut)
    if (code >= 0xdc00 && code <= 0xdfff) cut--
  }
  const leftText = text.slice(0, cut)
  const rightText = text.slice(cut)
  const [leftProv, rightProv] = Prov.splitProvenance(p.provenance)
  const sharedSources = [...p.sourceIds]
  const left = {
    id: p.id,
    text: leftText,
    provenance: leftProv,
    baseProvenance: p.baseProvenance,
    originalText: p.originalText,
    sourceIds: [...sharedSources],
    originOp: sharedSources.length ? 'split' : 'new',
    userEdited: leftProv === Prov.MODEL_EDITED,
    isNew: p.isNew
  }
  const right = {
    id: 'p_draft_' + Date.now() + '_' + (++draftSeq),
    text: rightText,
    provenance: rightProv,
    baseProvenance: p.baseProvenance,
    originalText: p.originalText,
    sourceIds: [...sharedSources],
    originOp: sharedSources.length ? 'split' : 'new',
    userEdited: rightProv === Prov.MODEL_EDITED,
    isNew: true
  }
  activeVolume.paragraphs.splice(index, 1, left, right)
  volumeDirty = true
  setStatus('已拆段，有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderParagraphList(null)
  renderTypesetStaleOnly()
  const rightTa = paragraphListEl.querySelector(`.paraCard[data-index="${index + 1}"] .paraInput`)
  if (rightTa) rightTa.focus()
}

function mergeParagraphWithNext(index) {
  if (!activeVolume || busy) return
  const a = activeVolume.paragraphs[index]
  const b = activeVolume.paragraphs[index + 1]
  if (!a || !b) return
  const mergedProv = Prov.mergeProvenance(a.provenance, b.provenance)
  const mergedSources = [...new Set([...a.sourceIds, ...b.sourceIds])]
  const merged = {
    id: a.id,
    text: (a.text || '') + (b.text || ''),
    provenance: mergedProv,
    baseProvenance: mergedProv,
    originalText: (a.text || '') + (b.text || ''),
    sourceIds: mergedSources,
    originOp: mergedSources.length ? 'merge' : 'new',
    userEdited: mergedProv === Prov.MODEL_EDITED,
    isNew: a.isNew
  }
  activeVolume.paragraphs.splice(index, 2, merged)
  volumeDirty = true
  setStatus('已合并段落，有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderParagraphList(null)
  renderTypesetStaleOnly()
  const ta = paragraphListEl.querySelector(`.paraCard[data-index="${index}"] .paraInput`)
  if (ta) ta.focus()
}

function insertParagraphAfter(index) {
  if (!activeVolume || busy) return
  const next = {
    id: 'p_draft_' + Date.now() + '_' + (++draftSeq),
    text: '',
    provenance: Prov.onUserNew(false),
    baseProvenance: Prov.HUMAN,
    originalText: '',
    sourceIds: [],
    originOp: 'new',
    userEdited: false,
    isNew: true
  }
  const at = index < 0 ? activeVolume.paragraphs.length : index + 1
  activeVolume.paragraphs.splice(at, 0, next)
  volumeDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderParagraphList(null)
  renderTypesetStaleOnly()
  const ta = paragraphListEl.querySelector(`.paraCard[data-index="${at}"] .paraInput`)
  if (ta) ta.focus()
}

function deleteParagraphAt(index) {
  if (!activeVolume || busy) return
  activeVolume.paragraphs.splice(index, 1)
  volumeDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderParagraphList(null)
  renderTypesetStaleOnly()
}

function isCurrentTypesetStale() {
  return !!(activeTypesetResult?.hasResult && (activeTypesetResult.stale || manuscriptDirty || volumeDirty))
}

function isCurrentTypesetPassed() {
  const res = activeTypesetResult
  return !!(res && res.hasResult && res.ok && (res.issueCount || 0) === 0 && !isCurrentTypesetStale())
}

function renderTypesetStaleOnly() {
  if (activeTypesetResult?.hasResult) {
    typesetStaleBadge.hidden = !isCurrentTypesetStale()
  }
  renderPublishControls()
}

const PUBLISH_STATE_LABELS = {
  live: '已上架',
  review: '审核中',
  ready: '已提交、未上架',
  uploading: '未提交完',
  returned: '已退回',
  retired: '已有更新的一版',
  removed: '已被撤下',
  withdrawn: '已撤回',
  unknown: '结果不明'
}

function renderPublishControls() {
  const ms = activeManuscript
  if (!ms) {
    publishBtn.disabled = true
    publishReceiptPanel.hidden = true
    return
  }
  const st = activeTypesetStatus
  const pr = ms.publishReceipt || null
  const loggedInAndConsented = !!(st && st.accountSignedIn && st.accountSlotConsented)
  const isUnknown = pr?.state === 'unknown'

  // Shiye R-23 / Issue #340:
  // - If not logged in (or slot unconsented) and has volumes: clicking Publish guides directly to trusted login!
  // - Once logged in: disabled whenever preflight has issues, is stale/unsaved, never ran, or outcome is unknown.
  if (busy || typesetBusy || publishBusy || !volumes.length) {
    publishBtn.disabled = true
    publishBtn.title = !volumes.length ? '请先添加分卷' : ''
  } else if (!loggedInAndConsented) {
    publishBtn.disabled = false
    publishBtn.title = '点击先登录并连接灯下账户'
  } else if (isUnknown) {
    publishBtn.disabled = true
    publishBtn.title = '上次发布结果不明，请先点击「查询远端状态」'
  } else if (!isCurrentTypesetPassed()) {
    publishBtn.disabled = true
    publishBtn.title = '请先通过当前稿的试排预检（无格式问题且未改动）后再发布'
  } else {
    publishBtn.disabled = false
    publishBtn.title = '经宿主受信确认发布到灯下'
  }
  publishBtn.textContent = publishBusy ? '发布中…' : '发布到灯下'

  // Local publish receipt panel (Shiye R-24, zero network calls on render)
  publishReceiptPanel.hidden = !pr
  if (!pr) return

  const stateKey = pr.state || 'unknown'
  publishStateBadge.dataset.state = stateKey
  publishStateBadge.textContent = PUBLISH_STATE_LABELS[stateKey] || stateKey
  const notCurrent = !!(pr.notCurrent || manuscriptDirty || volumeDirty)
  publishNotCurrentBadge.hidden = !notCurrent

  publishReconcileBtn.hidden = stateKey !== 'unknown'
  publishReconcileBtn.disabled = busy || typesetBusy || publishBusy
  publishCompleteBtn.hidden = stateKey !== 'ready' || notCurrent
  publishCompleteBtn.disabled = busy || typesetBusy || publishBusy
  publishRefreshBtn.hidden = stateKey === 'unknown'
  publishRefreshBtn.disabled = busy || typesetBusy || publishBusy
  const canManageRemote = stateKey === 'live' || stateKey === 'review'
  publishGroupsBtn.hidden = stateKey !== 'live'
  publishGroupsBtn.disabled = busy || typesetBusy || publishBusy
  publishWithdrawBtn.hidden = !canManageRemote
  publishWithdrawBtn.disabled = busy || typesetBusy || publishBusy

  publishReceiptMeta.textContent = ''
  const addMeta = (label, value, mono = false) => {
    const item = document.createElement('span')
    item.append(document.createTextNode(label + ' '))
    if (mono) {
      const c = document.createElement('code')
      c.textContent = value
      item.append(c)
    } else {
      item.append(document.createTextNode(value))
    }
    publishReceiptMeta.append(item)
  }
  if (pr.workId) addMeta('编号', pr.workId, true)
  if (pr.version != null) addMeta('版本', `第 ${pr.version} 版`)
  const grpNames = Array.isArray(pr.groups) && pr.groups.length
    ? pr.groups.map(g => g.name || `#${g.id}`).join('、')
    : '无'
  addMeta('分组', grpNames)
  if (pr.url) {
    const fullUrl = pr.destinationOrigin ? `${pr.destinationOrigin}${pr.url}` : pr.url
    addMeta('地址', fullUrl, true)
  }
  if (pr.publishedAt || pr.updatedAt) {
    addMeta('记录时间', (pr.publishedAt || pr.updatedAt).replace('T', ' ').slice(0, 19))
  }

  publishReceiptReason.hidden = !pr.reason
  publishReceiptReason.textContent = pr.reason || ''
}

function renderTypeset() {
  const ms = activeManuscript
  if (!ms) {
    typesetBar.hidden = true
    typesetPanel.hidden = true
    typesetToggleBtn.hidden = true
    return
  }
  const st = activeTypesetStatus
  typesetBar.hidden = false
  typesetBtn.disabled = busy || typesetBusy || !volumes.length
  typesetBtn.textContent = typesetBusy ? '试排中…' : '试排'

  if (!st || !st.accountSignedIn) {
    typesetStatusText.textContent = '未登录灯下账户，可继续写作，暂不能试排。'
    typesetLoginBtn.hidden = false
    typesetLoginBtn.textContent = '登录并连接灯下账户…'
    typesetLoginBtn.disabled = busy || typesetBusy
    typesetRevokeBtn.hidden = true
  } else if (!st.accountSlotConsented) {
    typesetStatusText.textContent = st.blockingMessage || '已登录同源账户，请先确认允许拾页连接灯下试排。'
    typesetLoginBtn.hidden = false
    typesetLoginBtn.textContent = '确认连接灯下账户…'
    typesetLoginBtn.disabled = busy || typesetBusy
    typesetRevokeBtn.hidden = true
  } else if (!st.manuscriptConsented) {
    const who = st.accountDisplayName || st.accountSubject || st.issuer
    typesetStatusText.textContent = `已连接灯下账户（${who}）；点击「试排」将先请你在宿主对话框确认一次试排同意。`
    typesetLoginBtn.hidden = true
    typesetRevokeBtn.hidden = true
  } else {
    const who = st.accountDisplayName || st.accountSubject || st.issuer
    typesetStatusText.textContent = `已同意把这份书稿发到灯下试排（${who} · 仅试排不发布）`
    typesetLoginBtn.hidden = true
    typesetRevokeBtn.hidden = false
    typesetRevokeBtn.disabled = busy || typesetBusy
  }

  const res = activeTypesetResult
  const hasRes = !!(res && res.hasResult)
  typesetToggleBtn.hidden = !hasRes
  if (hasRes) {
    const cnt = res.issueCount ?? (res.issues?.length || 0)
    typesetToggleBtn.textContent = typesetPanelOpen
      ? '收起试排结果'
      : (isCurrentTypesetStale() ? '试排结果（不是这一稿的）' : (cnt > 0 ? `试排结果（${cnt} 处问题）` : '试排通过 · 预览'))
  }
  typesetPanel.hidden = !(hasRes && typesetPanelOpen)
  renderPublishControls()
  if (!hasRes || !typesetPanelOpen) return

  const stale = isCurrentTypesetStale()
  typesetStaleBadge.hidden = !stale
  typesetFormatBadge.hidden = !res.formatVersion
  typesetFormatBadge.textContent = res.formatVersion ? `格式版本 ${res.formatVersion}` : ''
  const issues = Array.isArray(res.issues) ? res.issues : []
  const issueCount = res.issueCount ?? issues.length
  typesetSummaryTitle.textContent = issues.length === 0
    ? '试排通过，未发现格式问题'
    : `试排发现 ${issueCount} 处格式问题`

  typesetIssuesList.textContent = ''
  if (issues.length === 0) {
    const okRow = document.createElement('div')
    okRow.className = 'typesetIssueMeta'
    okRow.textContent = '全稿符合当前灯下书稿格式要求。'
    typesetIssuesList.append(okRow)
  } else {
    for (const iss of issues) {
      const btn = document.createElement('button')
      btn.type = 'button'
      btn.className = 'typesetIssueRow'
      btn.setAttribute('role', 'listitem')
      const head = document.createElement('div')
      const title = document.createElement('strong')
      title.textContent = `${iss.volumeTitle || iss.volume || '分卷'} · 第 ${iss.line || 1} 行 · ${iss.code || ''}`
      head.append(title)
      const msg = document.createElement('div')
      msg.textContent = iss.message || ''
      const fix = document.createElement('div')
      fix.className = 'typesetIssueFix'
      fix.textContent = iss.fix ? `改法：${iss.fix}` : ''
      btn.append(head, msg)
      if (iss.fix) btn.append(fix)
      if (iss.volumeId) {
        btn.onclick = () => { void goToVolume(iss.volumeId) }
      }
      typesetIssuesList.append(btn)
    }
    if (issueCount > issues.length) {
      const more = document.createElement('div')
      more.className = 'typesetIssueMeta'
      more.textContent = `先列出前 ${issues.length} 处，还有 ${issueCount - issues.length} 处。改好后再试排，会接着列出。`
      typesetIssuesList.append(more)
    }
  }

  const previews = Array.isArray(res.previews) ? res.previews : []
  typesetPreviewWrap.hidden = previews.length === 0
  if (previews.length > 0) {
    typesetPreviewTabs.textContent = ''
    const chosenId = res.previewVolumeId || activePreviewVolumeId || previews[0].volumeId
    for (const p of previews) {
      const tab = document.createElement('button')
      tab.type = 'button'
      tab.role = 'tab'
      tab.className = 'typesetPreviewTab' + (p.volumeId === chosenId ? ' active' : '')
      tab.setAttribute('aria-selected', p.volumeId === chosenId ? 'true' : 'false')
      tab.textContent = p.volumeTitle || p.title || p.volumeId
      tab.onclick = () => {
        activePreviewVolumeId = p.volumeId
        void fetchTypesetResult(ms.id, p.volumeId).then(renderTypeset)
      }
      typesetPreviewTabs.append(tab)
    }
    // Shiye R-22: ALWAYS render remote preview HTML strictly via shared DOM whitelist sanitizer!
    typesetPreviewBody.textContent = ''
    const shown = previews.find(p => p.volumeId === chosenId)
    if (shown && shown.pages > 1) {
      const pageNote = document.createElement('p')
      pageNote.className = 'typesetIssueMeta'
      pageNote.textContent = `本卷共 ${shown.pages} 页，这里只预览第 ${shown.page} 页；问题清单检查的是整卷。`
      typesetPreviewBody.append(pageNote)
    }
    const rawHtml = typeof res.previewHtml === 'string' ? res.previewHtml : ''
    if (Sanitizer && typeof Sanitizer.sanitizeFragment === 'function') {
      const clean = Sanitizer.sanitizeFragment(rawHtml, document, DOMParser)
      // Remote heading ids must not shadow this page's own controls.
      for (const node of clean.querySelectorAll('[id]')) node.removeAttribute('id')
      typesetPreviewBody.append(clean)
    } else {
      typesetPreviewBody.append(document.createTextNode(rawHtml))
    }
  }
}

function renderManuscriptEditor() {
  const ms = activeManuscript
  manuscriptBar.hidden = !ms
  manuscriptMetaRow.hidden = !ms
  if (ms) {
    msCoverDot.style.background = Prov.coverColorInfo(ms.coverColor).swatch
    if (document.activeElement !== msTitleInput) msTitleInput.value = ms.title
    if (document.activeElement !== msAuthorInput) msAuthorInput.value = ms.author
    if (document.activeElement !== msSummaryInput) msSummaryInput.value = ms.summary
    msIdTag.textContent = ms.id
    msPublishedTag.textContent = ms.hasLastPublished
      ? `上次发布 ${ms.lastPublishedVersion || '已存占位'}`
      : '尚无已发布稿'
    renderLock(msSensitivityBtn, ms, '这份书稿')
    deleteManuscriptBtn.disabled = busy
    renderCoverPicker(ms.coverColor)
  }
  renderTypeset()
  if (!ms || !activeVolume) {
    volumeEditor.hidden = true
    emptyManuscript.hidden = false
    emptyManuscriptMessage.textContent = ms
      ? '点击「新建分卷」为这份书稿添加分卷。'
      : '新建书稿，或在笔记本中点击「整理成书稿」生成独立副本。'
    return
  }
  emptyManuscript.hidden = true
  volumeEditor.hidden = false
  volumeIdTag.textContent = activeVolume.id
  deleteVolumeBtn.disabled = busy
  addParagraphBtn.disabled = busy
  if (document.activeElement !== volumeTitleInput) volumeTitleInput.value = activeVolume.title
  renderParagraphList()
}

function render() {
  disarmDelete()
  updateMigrationChrome()
  renderModeChrome()
  renderBooks()
  renderSubanCacheFoot()
  renderNotes()
  renderHighlights()
  renderEditor()
  renderManuscripts()
  renderVolumes()
  renderManuscriptEditor()
  saveBtn.disabled = busy || !hasDirty()
  if (discardBtn) discardBtn.hidden = busy || !hasDirty()
}

// ---- Worker fetches ----

async function fetchBooks() {
  for (let round = 0; round < 5; round++) {
    let part = await ask('state', { from: 0 })
    const rev = part.revision
    const list = [...(part.books || [])]
    migrationDismissed = !!part.migrationDismissed
    while (part.next != null) {
      part = await ask('state', { from: part.next })
      if (part.revision !== rev) break
      list.push(...(part.books || []))
    }
    if (part.revision === rev || round === 4) {
      revision = part.revision
      books = list
      return
    }
  }
}

async function fetchManuscripts() {
  for (let round = 0; round < 5; round++) {
    let part = await ask('manuscripts', { from: 0 })
    const rev = part.revision
    const list = [...(part.manuscripts || [])]
    while (part.next != null) {
      part = await ask('manuscripts', { from: part.next })
      if (part.revision !== rev) break
      list.push(...(part.manuscripts || []))
    }
    if (part.revision === rev || round === 4) {
      revision = part.revision
      manuscripts = list
      return
    }
  }
}

async function fetchBookNotes(bookId) {
  for (let round = 0; round < 5; round++) {
    let part = await ask('book', { bookId, from: 0 })
    const rev = part.revision
    const list = [...(part.notes || [])]
    while (part.next != null) {
      part = await ask('book', { bookId, from: part.next })
      if (part.revision !== rev) break
      list.push(...(part.notes || []))
    }
    if (part.revision === rev || round === 4) {
      if (bookId !== selectedBookId) return
      revision = part.revision
      const book = currentBook()
      if (book && part.book?.id === bookId) book.sensitivity = part.book.sensitivity
      notes = list.filter(n => n.kind !== 'highlight')
      highlights = list.filter(n => n.kind === 'highlight')
      return
    }
  }
}

async function fetchNoteBody(bookId, noteId) {
  // R-2 / A-21: the digest used by sendNote must describe every chunk in the editor.
  for (let attempt = 0; attempt < 3; attempt++) {
    let part = await ask('note', { bookId, noteId, from: 0 })
    const meta = part.note
    let body = part.text || ''
    while (part.next != null) {
      part = await ask('note', { bookId, noteId, from: part.next })
      if (part.note.digest !== meta.digest) break
      body += part.text || ''
    }
    if (part.note.digest !== meta.digest) continue
    revision = part.revision
    const fields = { quote: meta.quote || '', thought: meta.thought || '', userNote: meta.userNote || '' }
    // A long highlight does not fit one answer. Its fields then arrive piece by piece.
    if (meta.partsSeparate) {
      for (const name of Object.keys(fields)) {
        let from = 0
        while (from != null && part.note.digest === meta.digest) {
          part = await ask('note', { bookId, noteId, from, part: name })
          fields[name] += part.text || ''
          from = part.next
        }
      }
      if (part.note.digest !== meta.digest) continue
      revision = part.revision
    }
    return {
      id: meta.id,
      kind: meta.kind || 'note',
      title: meta.title || '',
      body,
      updatedAt: meta.updatedAt || '',
      digest: meta.digest,
      subanState: meta.subanState || 'none',
      subanAgentLabel: meta.subanAgentLabel || null,
      subanProfileLabel: meta.subanProfileLabel || null,
      sourcePointers: meta.sourcePointers || [],
      sessionPointer: meta.sessionPointer || null,
      sourceDeleted: !!meta.sourceDeleted,
      color: meta.color || null,
      contentVersion: meta.contentVersion || null,
      volumeId: meta.volumeId || null,
      spanStart: typeof meta.spanStart === 'number' ? meta.spanStart : null,
      spanEnd: typeof meta.spanEnd === 'number' ? meta.spanEnd : null,
      quote: fields.quote,
      thought: fields.thought,
      userNote: fields.userNote,
      userNoteUpdatedAt: meta.userNoteUpdatedAt || null,
      isNew: false
    }
  }
  throw Object.assign(new Error('stale'), { refused: true })
}

async function fetchManuscriptDetail(manuscriptId) {
  for (let round = 0; round < 5; round++) {
    let part = await ask('manuscript', { manuscriptId, from: 0 })
    const rev = part.revision
    const ms = part.manuscript
    const list = [...(part.volumes || [])]
    while (part.next != null) {
      part = await ask('manuscript', { manuscriptId, from: part.next })
      if (part.revision !== rev) break
      list.push(...(part.volumes || []))
    }
    if (part.revision === rev || round === 4) {
      revision = part.revision
      activeManuscript = {
        id: ms.id,
        sensitivity: ms.sensitivity,
        title: ms.title || '',
        author: ms.author || '',
        summary: ms.summary || '',
        coverColor: ms.coverColor || 'qingliu',
        sourceBookId: ms.sourceBookId || null,
        digest: ms.digest || '',
        hasLastPublished: !!ms.hasLastPublished,
        lastPublishedVersion: ms.lastPublishedVersion || null,
        lastTypeset: ms.lastTypeset || null,
        publishReceipt: ms.publishReceipt || null
      }
      volumes = list
      return
    }
  }
}

async function fetchVolumeDetail(manuscriptId, volumeId) {
  const paras = []
  let from = 0
  let meta = null
  while (from != null) {
    const part = await ask('volume', { manuscriptId, volumeId, from })
    revision = part.revision
    meta = part.volume
    for (const p of part.paragraphs || []) {
      paras.push({
        id: p.id,
        text: p.text || '',
        provenance: p.provenance || Prov.HUMAN,
        baseProvenance: p.provenance || Prov.HUMAN,
        originalText: p.text || '',
        sourceIds: [p.id],
        originOp: 'edit',
        userEdited: false,
        isNew: false
      })
    }
    from = part.next
  }
  return {
    id: meta.id,
    title: meta.title || '',
    updatedAt: meta.updatedAt || '',
    digest: meta.digest,
    paragraphs: paras
  }
}

// ---- Navigation & settling ----

async function settled() {
  if (busy) return false
  if (hasDirty()) await saveAll()
  return !busy && !hasDirty()
}

async function switchMode(nextMode) {
  if (nextMode === viewMode) return
  if (!await settled()) return
  viewMode = nextMode
  if (viewMode === 'manuscripts') {
    await fetchManuscripts()
    if (!selectedManuscriptId && manuscripts.length) {
      await selectManuscript(manuscripts[0].id)
      return
    }
    if (selectedManuscriptId && manuscripts.some(m => m.id === selectedManuscriptId)) {
      await selectManuscript(selectedManuscriptId, selectedVolumeId)
      return
    }
  } else {
    await fetchBooks()
    if (!selectedBookId && books.length) {
      await selectBook(books[0].id)
      return
    }
  }
  render()
}

async function goToBook(bookId) {
  if (bookId !== selectedBookId && await settled()) await selectBook(bookId)
}

async function goToNote(noteId) {
  if (noteId !== selectedNoteId && await settled()) await selectNote(noteId)
}

async function goToManuscript(manuscriptId) {
  if (manuscriptId !== selectedManuscriptId && await settled()) await selectManuscript(manuscriptId)
}

async function goToVolume(volumeId) {
  if (volumeId !== selectedVolumeId && await settled()) await selectVolume(volumeId)
}

async function switchBookSubTab(nextTab) {
  if (nextTab === bookSubTab) return
  if (!await settled()) return
  bookSubTab = nextTab
  const list = bookSubTab === 'highlights' ? highlights : notes
  if (!list.some(item => item.id === selectedNoteId)) {
    selectedNoteId = null
    activeNote = null
    if (list.length) {
      await selectNote(list[0].id)
      return
    }
  }
  render()
}

async function refreshOutside(bookId = selectedBookId, noteId = selectedNoteId, passive = false) {
  // A highlight that arrives by itself refreshes quietly: it never changes what is open or takes the caret.
  const quiet = passive && books.some(b => b.id === selectedBookId)
  if (!busy && !hasDirty() && !quiet) return reloadAll(bookId, noteId)
  const open = selectedBookId
  try {
    await fetchBooks()
    await fetchManuscripts()
    if (open && open === selectedBookId && books.some(b => b.id === open)) {
      await fetchBookNotes(open)
      if (activeNote?.kind === 'highlight') {
        const shown = activeNote.userNote
        const refreshed = await fetchNoteBody(open, activeNote.id).catch(() => null)
        if (refreshed && activeNote?.id === refreshed.id && (highlightNoteDirty || activeNote.userNote === shown))
          // The captured side follows the source; words not saved yet stay as typed.
          activeNote = highlightNoteDirty ? { ...refreshed, userNote: activeNote.userNote } : refreshed
      }
    }
    render()
  } catch { /* Keep current view; saving explains itself. */ }
}

// #336. A range counts Unicode code points; the text field counts UTF-16 units.
function units(text, points) {
  let at = 0
  for (let n = 0; n < points && at < text.length; n++) at += text.codePointAt(at) > 0xffff ? 2 : 1
  return at
}

async function openPointer(reference) {
  if (busy || hasDirty()) return setStatus('当前有未保存内容，请先保存，再点一次指针', 'error')
  if (typeof reference.id === 'string' && reference.id.startsWith('ms_')) {
    viewMode = 'manuscripts'
    await fetchManuscripts()
    if (!manuscripts.some(m => m.id === reference.id)) {
      render()
      return setStatus('找不到这份书稿，它可能已被删除', 'error')
    }
    await selectManuscript(reference.id, reference.itemId || null)
    if (reference.itemId && selectedVolumeId !== reference.itemId) {
      return setStatus('找不到这一卷，它可能已被删除', 'error')
    }
    if (reference.span && activeVolume?.id === reference.itemId) {
      const text = activeVolume.paragraphs.map(p => p.text).join('\n\n')
      placeVolumeCaret(units(text, reference.span.start), units(text, reference.span.end))
    }
    return
  }
  viewMode = 'books'
  await reloadAll(reference.id, reference.itemId)
  const known = selectedBookId === reference.id && (!reference.itemId || notes.some(n => n.id === reference.itemId) || highlights.some(h => h.id === reference.itemId))
  if (!known) return setStatus('找不到这条笔记，它可能已被删除', 'error')
  if (!reference.span || activeNote?.id !== reference.itemId || activeNote?.kind === 'highlight') return
  const text = noteBody.value
  noteBody.focus()
  noteBody.setSelectionRange(units(text, reference.span.start), units(text, reference.span.end))
}

async function selectBook(bookId, preferNoteId = null) {
  const seq = ++loadSeq
  selectedBookId = bookId
  selectedNoteId = null
  activeNote = null
  bookNameDirty = false
  noteDirty = false
  highlightNoteDirty = false
  rebindSourceForm.hidden = true
  notes = []
  highlights = []
  render()
  if (!bookId) return
  try {
    await fetchBookNotes(bookId)
    if (window.Longe.signal.aborted) return
    if (seq !== loadSeq) {
      if (bookId === selectedBookId) render()
      return
    }
    let targetNote = null
    if (preferNoteId && highlights.some(h => h.id === preferNoteId)) {
      bookSubTab = 'highlights'
      targetNote = preferNoteId
    } else if (preferNoteId && notes.some(n => n.id === preferNoteId)) {
      bookSubTab = 'notes'
      targetNote = preferNoteId
    } else if (bookSubTab === 'highlights') {
      if (highlights.length) targetNote = highlights[0].id
      else if (notes.length) { bookSubTab = 'notes'; targetNote = notes[0].id }
    } else {
      if (notes.length) targetNote = notes[0].id
      else if (highlights.length) { bookSubTab = 'highlights'; targetNote = highlights[0].id }
    }
    if (targetNote) await selectNote(targetNote, seq)
    else render()
  } catch (err) {
    if (seq === loadSeq) setStatus(explain(err), 'error')
  }
}

async function selectNote(noteId, parentSeq = null) {
  if (!selectedBookId || !noteId) return
  if (activeNote?.isNew && activeNote.id === noteId) {
    selectedNoteId = noteId
    render()
    return
  }
  const seq = parentSeq ?? ++loadSeq
  selectedNoteId = noteId
  noteDirty = false
  highlightNoteDirty = false
  activeNoteSuban = null
  subanReceiptOpen = false
  subanReceiptShowMd = false
  closeInotePopup()
  setStatus('正在读取笔记…')
  render()
  try {
    const loaded = await fetchNoteBody(selectedBookId, noteId)
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    if (hasDirty() && activeNote) { selectedNoteId = activeNote.id; render(); return }
    activeNote = loaded
    if (loaded.kind === 'highlight') bookSubTab = 'highlights'
    else bookSubTab = 'notes'
    // Pure local read from worker private storage: ZERO Agent calls and ZERO network on open (R-25).
    if (loaded.kind !== 'highlight' && loaded.subanState && loaded.subanState !== 'none') {
      await fetchNoteSuban(selectedBookId, noteId, subanPrefs.script).catch(() => {})
      if (seq !== loadSeq || window.Longe.signal.aborted) return
    }
    setStatus('已保存', 'ok')
    render()
  } catch (err) {
    if (seq !== loadSeq) return
    selectedNoteId = activeNote?.id ?? null
    setStatus(explain(err), 'error')
    render()
  }
}

async function fetchTypesetStatus(manuscriptId) {
  if (!manuscriptId || typeof window.Longe.typesetStatus !== 'function') {
    activeTypesetStatus = null
    return
  }
  try {
    const status = await window.Longe.typesetStatus(manuscriptId)
    if (manuscriptId === selectedManuscriptId) activeTypesetStatus = status
  } catch {
    if (manuscriptId === selectedManuscriptId) activeTypesetStatus = null
  }
}

let typesetReadSeq = 0
// A slower answer for another manuscript, or for an earlier tab, must never replace what is on screen.
async function fetchTypesetResult(manuscriptId, volumeId = null) {
  const seq = ++typesetReadSeq
  if (!manuscriptId) {
    activeTypesetResult = null
    return
  }
  let html = ''
  let from = 0
  let first = null
  while (from != null) {
    const payload = { manuscriptId, from }
    if (volumeId) payload.volumeId = volumeId
    const part = await ask('typesetResult', payload)
    if (seq !== typesetReadSeq || manuscriptId !== selectedManuscriptId) return
    // A new check finished between two pieces: start over rather than join halves of two results.
    if (first && part.checkedAt !== first.checkedAt) return fetchTypesetResult(manuscriptId, volumeId)
    if (!first) first = part
    if (!part.hasResult) {
      activeTypesetResult = { hasResult: false, stale: false, currentDigest: part.currentDigest }
      return
    }
    html += part.previewHtml || ''
    from = part.next
  }
  activeTypesetResult = {
    hasResult: true,
    ok: !!first.ok,
    stale: !!first.stale,
    manuscriptDigest: first.manuscriptDigest || '',
    currentDigest: first.currentDigest || '',
    formatVersion: first.formatVersion || '',
    checkedAt: first.checkedAt || '',
    destinationId: first.destinationId || '',
    destinationOrigin: first.destinationOrigin || '',
    accountDisplayName: first.accountDisplayName || null,
    issues: first.issues || [],
    issueCount: first.issueCount ?? (first.issues?.length || 0),
    previews: first.previews || [],
    previewVolumeId: first.previewVolumeId || volumeId || first.previews?.[0]?.volumeId || null,
    previewHtml: html
  }
  activePreviewVolumeId = activeTypesetResult.previewVolumeId
}

async function selectManuscript(manuscriptId, preferVolumeId = null) {
  const seq = ++loadSeq
  selectedManuscriptId = manuscriptId
  selectedVolumeId = null
  activeManuscript = null
  activeVolume = null
  activeTypesetStatus = null
  activeTypesetResult = null
  activePreviewVolumeId = null
  typesetPanelOpen = false
  manuscriptDirty = false
  volumeDirty = false
  volumes = []
  render()
  if (!manuscriptId) return
  try {
    await fetchManuscriptDetail(manuscriptId)
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    const targetVol = (preferVolumeId && volumes.some(v => v.id === preferVolumeId))
      ? preferVolumeId
      : (volumes[0]?.id || null)
    // Pure local reads only (Host ledger + local worker): ZERO outbound network requests on open (R-22).
    await Promise.all([
      fetchTypesetStatus(manuscriptId),
      fetchTypesetResult(manuscriptId, targetVol)
    ])
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    if (activeTypesetResult?.hasResult) typesetPanelOpen = true
    if (targetVol) await selectVolume(targetVol, seq)
    else { setStatus('已保存', 'ok'); render() }
  } catch (err) {
    if (seq === loadSeq) setStatus(explain(err), 'error')
  }
}

async function selectVolume(volumeId, parentSeq = null) {
  if (!selectedManuscriptId || !volumeId) return
  const seq = parentSeq ?? ++loadSeq
  selectedVolumeId = volumeId
  volumeDirty = false
  setStatus('正在读取分卷…')
  render()
  try {
    const loaded = await fetchVolumeDetail(selectedManuscriptId, volumeId)
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    if (hasDirty() && activeVolume) { selectedVolumeId = activeVolume.id; render(); return }
    activeVolume = loaded
    setStatus('已保存', 'ok')
    render()
  } catch (err) {
    if (seq === loadSeq) setStatus(explain(err), 'error')
  }
}

async function reloadAll(keepBookId = null, keepNoteId = null, keepMsId = null, keepVolId = null) {
  const seq = ++loadSeq
  const wasDirty = hasDirty()
  setStatus('正在加载…')
  try {
    await fetchBooks()
    await fetchManuscripts()
    await loadSubanAgentsState()
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    // R-2: what was typed while this was loading is kept; the next refresh takes in the rest.
    if (!wasDirty && hasDirty()) {
      setStatus('有修改未保存', 'dirty')
      render()
      return
    }
    if (viewMode === 'manuscripts') {
      const nextMs = (keepMsId && manuscripts.some(m => m.id === keepMsId))
        ? keepMsId
        : (selectedManuscriptId && manuscripts.some(m => m.id === selectedManuscriptId) ? selectedManuscriptId : (manuscripts[0]?.id || null))
      selectedManuscriptId = nextMs
      manuscriptDirty = false
      volumeDirty = false
      activeManuscript = null
      activeVolume = null
      volumes = []
      if (nextMs) {
        await selectManuscript(nextMs, keepVolId || selectedVolumeId)
      } else {
        setStatus('已就绪')
        render()
      }
      return
    }
    const nextBook = (keepBookId && books.some(b => b.id === keepBookId))
      ? keepBookId
      : (selectedBookId && books.some(b => b.id === selectedBookId) ? selectedBookId : (books[0]?.id || null))
    selectedBookId = nextBook
    bookNameDirty = false
    noteDirty = false
    highlightNoteDirty = false
    activeNote = null
    notes = []
    highlights = []
    if (nextBook) {
      await selectBook(nextBook, keepNoteId || selectedNoteId)
    } else {
      setStatus('已就绪')
      render()
    }
  } catch (err) {
    if (seq === loadSeq) {
      setStatus(explain(err), 'error')
      render()
    }
  }
}

// ---- Saving notes & volumes ----

async function sendNote(note, title, body) {
  for (let round = 0; ; round++) {
    if (!note.isNew) {
      let current = null
      try { current = await ask('note', { bookId: selectedBookId, noteId: note.id, from: 0 }) }
      catch (err) { if (!err.refused || err.message !== 'not_found') throw err }
      if (current?.note.digest !== note.digest) throw Object.assign(new Error('changed'), { refused: true })
      revision = current.revision
    }
    try {
      let offset = 0, uploadId = null
      while (true) {
        const { chunk, next } = sliceChunk(body, offset)
        const isLast = next == null
        const payload = { bookId: selectedBookId, chunk, offset, total: body.length, commit: isLast, revision }
        if (!note.isNew) payload.noteId = note.id
        if (uploadId) payload.uploadId = uploadId
        if (isLast) payload.title = title
        const res = await ask('saveNote', payload)
        revision = res.revision
        if (isLast) return res.note
        uploadId = res.uploadId
        offset = next
      }
    } catch (err) {
      if (!err.refused || err.message !== 'stale' || round === 2) throw err
      revision = (await ask('state', { from: 0 })).revision
    }
  }
}

// The volume changed elsewhere, so the text on screen becomes a volume of its own. If only the first half of that
// succeeds, the new volume is already the one being edited and the next save goes on from there.
async function keepAsNewVolume(manuscriptId, vol) {
  const res = await change('createVolume', { manuscriptId, title: (vol.title || '').trim().slice(0, 120) || '无题分卷' })
  revision = res.revision
  vol.sourceVolumeId = vol.id
  vol.id = res.volume.id
  vol.digest = res.volume.digest
  vol.changedElsewhere = false
  for (const p of vol.paragraphs) p.isNew = true
  selectedVolumeId = vol.id
}

async function sendVolume(manuscriptId, vol) {
  const serialized = JSON.stringify({
    sourceVolumeId: vol.sourceVolumeId || null,
    paragraphs: vol.paragraphs.map(p => ({
      id: p.isNew ? null : p.id,
      text: p.text,
      originOp: p.originOp || 'edit',
      sourceIds: p.sourceIds || [],
      userEdited: !!p.userEdited
    }))
  })
  const title = (vol.title || '').trim().slice(0, 120) || '无题分卷'
  for (let round = 0; ; round++) {
    let current = null
    try { current = await ask('volume', { manuscriptId, volumeId: vol.id, from: 0 }) }
    catch (err) { if (!err.refused || err.message !== 'not_found') throw err }
    if (current?.volume.digest !== vol.digest) throw Object.assign(new Error('changed'), { refused: true })
    revision = current.revision
    try {
      let offset = 0, uploadId = null
      while (true) {
        const { chunk, next } = sliceChunk(serialized, offset)
        const isLast = next == null
        const payload = {
          manuscriptId,
          volumeId: vol.id,
          chunk,
          offset,
          total: serialized.length,
          commit: isLast,
          revision
        }
        if (uploadId) payload.uploadId = uploadId
        if (isLast) payload.title = title
        const res = await ask('saveVolume', payload)
        revision = res.revision
        if (isLast) return res.volume
        uploadId = res.uploadId
        offset = next
      }
    } catch (err) {
      if (!err.refused || err.message !== 'stale' || round === 2) throw err
      revision = (await ask('state', { from: 0 })).revision
    }
  }
}

// What came back from the worker, plus what was typed while it was saving. Paragraphs cannot be added, moved or
// removed during a save, so the sent ones line up with the stored ones; one with blank lines became several.
function withLaterTyping(saved, live, sent) {
  if (live.title === sent.title && live.paragraphs.every((p, i) => p.text === sent.texts[i])) return saved
  let at = 0
  const paragraphs = live.paragraphs.flatMap((p, i) => {
    const stored = saved.paragraphs.slice(at, at += sent.texts[i].replace(/\n+$/, '').split('\n\n').length)
    if (p.text === sent.texts[i] || !stored.length) return stored
    const provenance = stored[0].provenance
    return [{
      ...stored[0],
      text: p.text,
      provenance: Prov.onUserEdit(provenance, true),
      sourceIds: stored.map(s => s.id),
      originOp: stored.length > 1 ? 'merge' : 'edit',
      userEdited: true
    }]
  })
  return { ...saved, title: live.title === sent.title ? saved.title : live.title, paragraphs }
}

async function saveAll() {
  if (busy || !hasDirty()) return
  busy = true
  saveBtn.disabled = true
  setStatus('保存中…')
  try {
    if (bookNameDirty && selectedBookId) {
      const typed = bookNameInput.value
      const renamed = await change('renameBook', { bookId: selectedBookId, name: typed.trim().slice(0, 48) || '未命名笔记本' })
      revision = renamed.revision
      const bk = currentBook()
      if (bk) bk.name = renamed.book.name
      bookNameDirty = bookNameInput.value !== typed
    }
    if (noteDirty && activeNote && activeNote.kind !== 'highlight' && selectedBookId) {
      const { title: typedTitle, body } = activeNote
      const saved = await sendNote(activeNote, typedTitle.slice(0, 120) || '无标题', body)
      const typedOn = activeNote.title !== typedTitle || activeNote.body !== body
      activeNote = {
        id: saved.id,
        kind: 'note',
        title: typedOn ? activeNote.title : saved.title,
        body: activeNote.body,
        updatedAt: saved.updatedAt,
        digest: saved.digest,
        subanState: saved.subanState || 'none',
        subanAgentLabel: saved.subanAgentLabel || null,
        subanProfileLabel: saved.subanProfileLabel || null,
        isNew: false
      }
      if (activeNoteSuban && activeNoteSuban.noteId === saved.id) {
        activeNoteSuban.stale = saved.subanState === 'stale'
      }
      selectedNoteId = saved.id
      noteDirty = typedOn
      await fetchBooks()
      await fetchBookNotes(selectedBookId)
    }
    if (highlightNoteDirty && activeNote && activeNote.kind === 'highlight' && selectedBookId) {
      const typedUserNote = activeNote.userNote ?? ''
      const res = await change('saveHighlightNote', {
        bookId: selectedBookId,
        noteId: activeNote.id,
        userNote: typedUserNote
      })
      revision = res.revision
      const typedOn = activeNote.userNote !== typedUserNote
      if (!typedOn) {
        activeNote.userNote = typedUserNote.trim() ? typedUserNote.trimEnd() : ''
        activeNote.userNoteUpdatedAt = res.note.userNoteUpdatedAt || null
        activeNote.updatedAt = res.note.updatedAt || activeNote.updatedAt
        activeNote.digest = res.note.digest || activeNote.digest
      }
      highlightNoteDirty = typedOn
      await fetchBooks()
      await fetchBookNotes(selectedBookId)
    }
    if (manuscriptDirty && activeManuscript && selectedManuscriptId) {
      const typed = { ...activeManuscript }
      const updated = await change('updateManuscript', {
        manuscriptId: selectedManuscriptId,
        title: activeManuscript.title.trim().slice(0, 64) || '未命名书稿',
        author: activeManuscript.author.trim().slice(0, 64),
        summary: activeManuscript.summary.trim().slice(0, 1000),
        coverColor: activeManuscript.coverColor
      })
      revision = updated.revision
      // What was typed while it was being saved is still unsaved.
      manuscriptDirty = false
      for (const field of ['title', 'author', 'summary', 'coverColor']) {
        if (activeManuscript[field] === typed[field]) activeManuscript[field] = updated.manuscript[field]
        else manuscriptDirty = true
      }
      activeManuscript.digest = updated.manuscript.digest || activeManuscript.digest
      activeManuscript.publishReceipt = updated.manuscript.publishReceipt || null
      activeManuscript.lastTypeset = updated.manuscript.lastTypeset || activeManuscript.lastTypeset
      await fetchManuscripts()
    }
    if (volumeDirty && activeVolume && selectedManuscriptId) {
      if (activeVolume.changedElsewhere) await keepAsNewVolume(selectedManuscriptId, activeVolume)
      const sent = { title: activeVolume.title, texts: activeVolume.paragraphs.map(p => p.text) }
      const stored = await sendVolume(selectedManuscriptId, activeVolume)
      activeVolume.digest = stored.digest
      await fetchManuscripts()
      const shown = activeManuscript
      await fetchManuscriptDetail(selectedManuscriptId)
      if (manuscriptDirty) activeManuscript = { ...activeManuscript, title: shown.title, author: shown.author, summary: shown.summary, coverColor: shown.coverColor }
      const saved = await fetchVolumeDetail(selectedManuscriptId, selectedVolumeId)
      const caret = volumeCaret()
      activeVolume = withLaterTyping(saved, activeVolume, sent)
      volumeDirty = activeVolume !== saved
      // The boxes on screen belong to the old paragraphs until this runs. Nothing may wait in between,
      // or words typed meanwhile go to paragraphs that are no longer kept.
      renderParagraphList(caret)
    }
    // The text is already saved. Failing to look up an old check result does not undo that.
    if (selectedManuscriptId && activeTypesetResult?.hasResult) {
      await fetchTypesetResult(selectedManuscriptId, activePreviewVolumeId || selectedVolumeId).catch(() => {})
    }
    if (hasDirty()) {
      setStatus('有修改未保存', 'dirty')
    } else {
      setStatus('已保存', 'ok')
      void clearScratch()
    }
  } catch (err) {
    if (err?.refused && err.message === 'changed') {
      if (viewMode === 'books' && activeNote) {
        activeNote = { ...activeNote, id: 'draft_' + Date.now(), updatedAt: '', digest: undefined, isNew: true }
        selectedNoteId = activeNote.id
        setStatus('这条笔记已在别处改过。再按保存，会把你写的另存为一条，两份都留。', 'error')
        await fetchBookNotes(selectedBookId).catch(() => {})
      } else {
        // The same for a volume: nothing is written over, and what is on screen can still be saved.
        if (activeVolume) activeVolume.changedElsewhere = true
        setStatus('这一卷已在别处改过。再按保存，会把你写的另存为新的一卷，两份都留。', 'error')
      }
    } else {
      setStatus(explain(err), 'error')
    }
  } finally {
    busy = false
    render()
  }
}

// ---- Event handlers ----

tabBooks.onclick = () => switchMode('books')
tabManuscripts.onclick = () => switchMode('manuscripts')
subTabNotes.onclick = () => switchBookSubTab('notes')
subTabHighlights.onclick = () => switchBookSubTab('highlights')

newBookBtn.onclick = () => {
  newBookForm.hidden = !newBookForm.hidden
  if (!newBookForm.hidden) {
    newBookName.value = ''
    newBookName.focus()
  }
}

async function createBook() {
  if (!await settled()) return
  const name = newBookName.value.trim().slice(0, 48) || '未命名笔记本'
  busy = true
  setStatus('正在新建笔记本…')
  render()
  try {
    const res = await change('createBook', { name })
    revision = res.revision
    newBookForm.hidden = true
    await fetchBooks()
    busy = false
    await selectBook(res.book.id)
    setStatus('已保存', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}
confirmNewBook.onclick = createBook
newBookName.onkeydown = e => {
  if (e.key === 'Enter') { e.preventDefault(); createBook() }
  else if (e.key === 'Escape') newBookForm.hidden = true
}

newManuscriptBtn.onclick = () => {
  newManuscriptForm.hidden = !newManuscriptForm.hidden
  if (!newManuscriptForm.hidden) {
    newManuscriptTitle.value = ''
    newManuscriptTitle.focus()
  }
}

async function createManuscript() {
  if (!await settled()) return
  const title = newManuscriptTitle.value.trim().slice(0, 64) || '未命名书稿'
  busy = true
  setStatus('正在新建书稿…')
  render()
  try {
    const res = await change('createManuscript', { title, author: '', summary: '', coverColor: 'qingliu' })
    revision = res.revision
    newManuscriptForm.hidden = true
    await fetchManuscripts()
    busy = false
    await selectManuscript(res.manuscript.id)
    setStatus('已保存', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}
confirmNewManuscript.onclick = createManuscript
newManuscriptTitle.onkeydown = e => {
  if (e.key === 'Enter') { e.preventDefault(); createManuscript() }
  else if (e.key === 'Escape') newManuscriptForm.hidden = true
}

copyBookToManuscriptBtn.onclick = async () => {
  const book = currentBook()
  if (!book || !await settled()) return
  busy = true
  setStatus('正在整理成书稿副本…')
  render()
  try {
    const res = await change('copyBookToManuscript', { bookId: book.id, coverColor: 'qingliu' })
    revision = res.revision
    await fetchManuscripts()
    viewMode = 'manuscripts'
    busy = false
    await selectManuscript(res.manuscript.id)
    setStatus('已生成独立书稿副本（改书稿不影响原笔记本）', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

newVolumeBtn.onclick = async () => {
  const ms = currentManuscript()
  if (!ms || !await settled()) return
  busy = true
  setStatus('正在新建分卷…')
  render()
  try {
    const res = await change('createVolume', { manuscriptId: ms.id })
    revision = res.revision
    await fetchManuscripts()
    busy = false
    await selectManuscript(ms.id, res.volume.id)
    setStatus('已新建分卷', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

async function moveVolume(volumeId, toIndex) {
  const ms = currentManuscript()
  if (!ms || !await settled()) return
  busy = true
  setStatus('正在调整分卷顺序…')
  render()
  try {
    const res = await change('reorderVolume', { manuscriptId: ms.id, volumeId, toIndex })
    revision = res.revision
    await fetchManuscriptDetail(ms.id)
    busy = false
    setStatus('已调整分卷顺序', 'ok')
    render()
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

// A volume or a manuscript is a lot of writing and there is no undo, so removing one takes a second press.
function disarmDelete() {
  if (!armedDelete) return
  clearTimeout(armedDelete.timer)
  armedDelete.button.textContent = armedDelete.label
  armedDelete = null
}

function confirmedDelete(button, question) {
  if (armedDelete?.button === button) { disarmDelete(); return true }
  disarmDelete()
  armedDelete = { button, label: button.textContent, timer: setTimeout(disarmDelete, 5000) }
  button.textContent = question
  return false
}

deleteVolumeBtn.onclick = async () => {
  const ms = currentManuscript()
  if (!ms || !activeVolume || busy || !confirmedDelete(deleteVolumeBtn, '再点一次，删除整卷')) return
  busy = true
  setStatus('正在删除分卷…')
  render()
  try {
    const res = await change('deleteVolume', { manuscriptId: ms.id, volumeId: activeVolume.id })
    revision = res.revision
    activeVolume = null
    selectedVolumeId = null
    volumeDirty = false
    void clearScratch()
    await fetchManuscripts()
    busy = false
    await selectManuscript(ms.id)
    setStatus('已删除分卷', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

deleteManuscriptBtn.onclick = async () => {
  const ms = currentManuscript()
  if (!ms || busy || !confirmedDelete(deleteManuscriptBtn, '再点一次，删除整部书稿')) return
  busy = true
  setStatus('正在删除书稿…')
  render()
  try {
    const res = await change('deleteManuscript', { manuscriptId: ms.id })
    revision = res.revision
    selectedManuscriptId = null
    selectedVolumeId = null
    activeManuscript = null
    activeVolume = null
    manuscriptDirty = false
    volumeDirty = false
    void clearScratch()
    await fetchManuscripts()
    busy = false
    if (manuscripts.length) await selectManuscript(manuscripts[0].id)
    else render()
    setStatus('已删除书稿', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

addParagraphBtn.onclick = () => insertParagraphAfter(-1)

msTitleInput.oninput = () => {
  if (!activeManuscript) return
  activeManuscript.title = msTitleInput.value.slice(0, 64)
  manuscriptDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderTypesetStaleOnly()
}

msAuthorInput.oninput = () => {
  if (!activeManuscript) return
  activeManuscript.author = msAuthorInput.value.slice(0, 64)
  manuscriptDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderTypesetStaleOnly()
}

msSummaryInput.oninput = () => {
  if (!activeManuscript) return
  activeManuscript.summary = msSummaryInput.value.slice(0, 1000)
  manuscriptDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
  renderTypesetStaleOnly()
}

volumeTitleInput.oninput = () => {
  if (!activeVolume) return
  activeVolume.title = volumeTitleInput.value.slice(0, 120)
  volumeDirty = true
  setStatus('有修改未保存', 'dirty')
  renderVolumes()
  saveBtn.disabled = busy
  renderTypesetStaleOnly()
}

typesetBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy) return
  if (!await settled()) return
  const id = activeManuscript?.id
  if (!id) return
  typesetBusy = true
  setStatus('正在发往灯下试排…')
  renderTypeset()
  try {
    const outcome = await window.Longe.typesetManuscript(id)
    if (id !== selectedManuscriptId) {
      setStatus(outcome?.ok ? '刚才那份书稿试排已完成，打开它可查看结果' : '刚才那份书稿没有完成试排')
      return
    }
    if (outcome?.status) activeTypesetStatus = outcome.status
    if (!outcome?.ok) {
      setStatus(outcome?.cancelled ? '已取消试排' : (activeTypesetStatus?.blockingMessage || '未完成试排'), outcome?.cancelled ? '' : 'error')
      return
    }
    await fetchTypesetResult(id, selectedVolumeId)
    if (id !== selectedManuscriptId) return
    typesetPanelOpen = true
    const cnt = activeTypesetResult?.issueCount || 0
    setStatus(cnt === 0 ? '试排通过，未发现格式问题' : `试排完成，发现 ${cnt} 处格式问题`, cnt === 0 ? 'ok' : 'dirty')
  } catch (err) {
    setStatus(explain(err), 'error')
  } finally {
    typesetBusy = false
    renderTypeset()
  }
}

typesetToggleBtn.onclick = () => {
  typesetPanelOpen = !typesetPanelOpen
  renderTypeset()
}

typesetCloseBtn.onclick = () => {
  typesetPanelOpen = false
  renderTypeset()
}

typesetLoginBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy) return
  const id = activeManuscript.id
  typesetBusy = true
  renderTypeset()
  try {
    const res = await window.Longe.openTypesetSetup(id, 'login')
    if (id !== selectedManuscriptId) return
    if (res?.status) activeTypesetStatus = res.status
    else await fetchTypesetStatus(id)
    if (res?.ok) setStatus('已连接灯下账户，可以点击「试排」', 'ok')
  } catch (err) {
    setStatus(explain(err), 'error')
  } finally {
    typesetBusy = false
    renderTypeset()
  }
}

typesetRevokeBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy) return
  const id = activeManuscript.id
  typesetBusy = true
  renderTypeset()
  try {
    const res = await window.Longe.revokeTypesetConsent(id)
    if (id !== selectedManuscriptId) return
    if (res?.status) activeTypesetStatus = res.status
    else await fetchTypesetStatus(id)
    setStatus('已收回这份书稿的试排同意', 'ok')
  } catch (err) {
    setStatus(explain(err), 'error')
  } finally {
    typesetBusy = false
    renderTypeset()
  }
}

async function refreshManuscriptAfterPublish(id) {
  if (!id || id !== selectedManuscriptId) return
  try {
    const data = await ask('manuscript', { manuscriptId: id, from: 0 })
    if (id !== selectedManuscriptId) return
    if (data?.manuscript) activeManuscript = data.manuscript
    await fetchTypesetStatus(id)
  } catch { /* ignore */ }
  renderManuscriptEditor()
}

// The confirmation window may close while the request is still on its way, or after a refusal.
function explainUnfinished(outcome) {
  if (outcome?.background) setStatus('窗口已关闭，但请求已经发出，仍在后台进行。稍后请刷新状态查看结果', 'dirty')
  else if (outcome?.failed) setStatus(outcome.detail, 'error')
  else return false
  return true
}

publishBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy || publishBusy) return
  if (!await settled()) return
  const id = activeManuscript?.id
  if (!id) return
  publishBusy = true
  renderPublishControls()
  try {
    const outcome = await window.Longe.publishManuscript(id, 'submit_and_publish')
    await refreshManuscriptAfterPublish(id)
    if (outcome?.ok && outcome.result) {
      setStatus(outcome.result.message || '发布已完成', 'ok')
    } else if (outcome?.ok && outcome.reconciled) {
      setStatus(outcome.reconciled.message || '已核对远端状态', 'ok')
    } else if (outcome?.loggedInNow) {
      setStatus(outcome.detail || '已登录灯下账户；请先试排通过后再发布', 'dirty')
    } else if (!explainUnfinished(outcome) && outcome?.cancelled) {
      setStatus('已取消发布')
    }
  } catch (err) {
    setStatus(explain(err), 'error')
    await refreshManuscriptAfterPublish(id)
  } finally {
    publishBusy = false
    renderPublishControls()
  }
}

publishCompleteBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy || publishBusy) return
  if (!await settled()) return
  const id = activeManuscript?.id
  if (!id) return
  publishBusy = true
  renderPublishControls()
  try {
    const outcome = await window.Longe.publishManuscript(id, 'publish_only')
    await refreshManuscriptAfterPublish(id)
    if (outcome?.ok && outcome.result) setStatus(outcome.result.message || '补办上架已完成', 'ok')
    else if (!explainUnfinished(outcome) && outcome?.cancelled) setStatus('已取消补办上架')
  } catch (err) {
    setStatus(explain(err), 'error')
    await refreshManuscriptAfterPublish(id)
  } finally {
    publishBusy = false
    renderPublishControls()
  }
}

async function runReconcileClick() {
  if (!activeManuscript || busy || typesetBusy || publishBusy) return
  const id = activeManuscript.id
  publishBusy = true
  setStatus('正在向灯下只读查询远端状态…')
  renderPublishControls()
  try {
    const res = await window.Longe.reconcilePublish(id)
    await refreshManuscriptAfterPublish(id)
    setStatus(res?.reconciled?.message || '已刷新远端状态', 'ok')
  } catch (err) {
    setStatus(explain(err), 'error')
  } finally {
    publishBusy = false
    renderPublishControls()
  }
}

publishReconcileBtn.onclick = runReconcileClick
publishRefreshBtn.onclick = runReconcileClick

publishGroupsBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy || publishBusy) return
  const id = activeManuscript.id
  publishBusy = true
  renderPublishControls()
  try {
    const res = await window.Longe.changePublishGroups(id)
    await refreshManuscriptAfterPublish(id)
    if (res?.ok) setStatus(res.result?.message || '已更新发布分组', 'ok')
    else if (!explainUnfinished(res) && res?.cancelled) setStatus('已取消修改分组')
  } catch (err) {
    setStatus(explain(err), 'error')
  } finally {
    publishBusy = false
    renderPublishControls()
  }
}

publishWithdrawBtn.onclick = async () => {
  if (!activeManuscript || busy || typesetBusy || publishBusy) return
  const id = activeManuscript.id
  publishBusy = true
  renderPublishControls()
  try {
    const res = await window.Longe.withdrawPublish(id)
    await refreshManuscriptAfterPublish(id)
    if (res?.ok) setStatus(res.result?.message || '已撤回发布', 'ok')
    else if (!explainUnfinished(res) && res?.cancelled) setStatus('已取消撤回')
  } catch (err) {
    setStatus(explain(err), 'error')
  } finally {
    publishBusy = false
    renderPublishControls()
  }
}

newNoteBtn.onclick = async () => {
  if (!currentBook() || !await settled()) return
  bookSubTab = 'notes'
  const draftId = 'draft_' + Date.now()
  loadSeq++ // A load still on its way must not replace this draft.
  activeNote = { id: draftId, kind: 'note', title: '新笔记', body: '', updatedAt: '', subanState: 'none', isNew: true }
  activeNoteSuban = null
  subanReceiptOpen = false
  subanReceiptShowMd = false
  closeInotePopup()
  if (noteView === 'suban') noteView = 'raw'
  selectedNoteId = draftId
  noteDirty = true
  setStatus('有修改未保存', 'dirty')
  render()
  noteTitle.focus()
  noteTitle.select()
}

deleteNoteBtn.onclick = async () => {
  const book = currentBook()
  if (!book || !activeNote || busy) return
  if (activeNote.isNew) {
    activeNote = null
    selectedNoteId = notes[0]?.id || null
    noteDirty = false
    void clearScratch()
    if (selectedNoteId) await selectNote(selectedNoteId)
    else { setStatus('已取消草稿'); render() }
    return
  }
  busy = true
  setStatus('正在删除…')
  render()
  try {
    const res = await change('deleteNote', { bookId: book.id, noteId: activeNote.id })
    revision = res.revision
    activeNote = null
    selectedNoteId = null
    noteDirty = false
    void clearScratch()
    await fetchBooks()
    busy = false
    await selectBook(book.id)
    setStatus('已删除', 'ok')
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

bookNameInput.oninput = () => {
  const book = currentBook()
  if (!book) return
  bookNameDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
}

noteTitle.oninput = () => {
  if (!activeNote) return
  activeNote.title = noteTitle.value.slice(0, 120)
  noteDirty = true
  setStatus('有修改未保存', 'dirty')
  renderNotes()
  renderSubanChrome()
  saveBtn.disabled = busy
}

noteBody.oninput = () => {
  if (!activeNote) return
  activeNote.body = noteBody.value
  noteDirty = true
  noteChars.textContent = `${activeNote.body.length.toLocaleString('zh-CN')} 字`
  setStatus('有修改未保存', 'dirty')
  renderNotes()
  renderSubanChrome()
  saveBtn.disabled = busy
}

highlightUserNote.oninput = () => {
  if (!activeNote || activeNote.kind !== 'highlight') return
  activeNote.userNote = highlightUserNote.value
  highlightNoteDirty = true
  setStatus('个人补充有修改未保存', 'dirty')
  saveBtn.disabled = busy
  saveHighlightNoteBtn.disabled = busy
}

saveHighlightNoteBtn.onclick = saveAll

if (bookSensitivityBtn) {
  bookSensitivityBtn.onclick = async () => {
    const book = currentBook()
    if (!book || busy) return
    const next = book.sensitivity === 'secret' ? 'public' : 'secret'
    busy = true
    render()
    try {
      const res = await change('renameBook', { bookId: book.id, sensitivity: next })
      revision = res.revision
      book.sensitivity = res.book?.sensitivity === 'secret' ? 'secret' : 'public'
      if (hasDirty()) setStatus('有修改未保存', 'dirty')
      else setStatus(book.sensitivity === 'secret' ? '已设为仅本机，普通云端模型读不到这本笔记。' : '已切回云端可读')
    } catch (e) {
      setStatus(`未能更新密级：${explain(e)}`, 'error')
    } finally {
      busy = false
      render()
    }
  }
}

if (msSensitivityBtn) {
  msSensitivityBtn.onclick = async () => {
    const ms = activeManuscript
    if (!ms || busy) return
    const next = ms.sensitivity === 'secret' ? 'public' : 'secret'
    busy = true
    render()
    try {
      const res = await change('updateManuscript', { manuscriptId: ms.id, sensitivity: next })
      revision = res.revision
      const sens = res.manuscript?.sensitivity === 'secret' ? 'secret' : 'public'
      ms.sensitivity = sens
      const meta = manuscripts.find(m => m.id === ms.id)
      if (meta) meta.sensitivity = sens
      if (hasDirty()) setStatus('有修改未保存', 'dirty')
      else setStatus(sens === 'secret' ? '已设为仅本机，普通云端模型读不到这份书稿。' : '已切回云端可读')
    } catch (e) {
      setStatus(`未能更新密级：${explain(e)}`, 'error')
    } finally {
      busy = false
      render()
    }
  }
}

rebindSourceBtn.onclick = () => {
  const book = currentBook()
  if (!book || busy) return
  rebindSourceForm.hidden = !rebindSourceForm.hidden
  if (!rebindSourceForm.hidden) {
    rebindSourceInput.value = book.sourceKey || ''
    rebindSourceInput.focus()
    rebindSourceInput.select()
  }
}

cancelRebindBtn.onclick = () => {
  rebindSourceForm.hidden = true
}

async function confirmRebindSource() {
  const book = currentBook()
  if (!book || busy) return
  const nextSourceKey = rebindSourceInput.value.trim()
  busy = true
  setStatus('正在关联来源…')
  render()
  try {
    const res = await change('rebindSource', { bookId: book.id, sourceKey: nextSourceKey })
    revision = res.revision
    rebindSourceForm.hidden = true
    await fetchBooks()
    busy = false
    setStatus(nextSourceKey ? '已关联新来源' : '已解除来源关联', 'ok')
    render()
  } catch (err) {
    busy = false
    setStatus(explain(err), 'error')
    render()
  }
}

confirmRebindBtn.onclick = confirmRebindSource
rebindSourceInput.onkeydown = e => {
  if (e.key === 'Enter') { e.preventDefault(); confirmRebindSource() }
  else if (e.key === 'Escape') rebindSourceForm.hidden = true
}

saveBtn.onclick = saveAll

document.addEventListener('keydown', e => {
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 's') {
    e.preventDefault()
    if (!saveBtn.disabled) saveBtn.click()
  } else if (e.key === 'Escape') {
    if (agentPickerOpen) closeAgentPicker()
    if (!inotePopup.hidden) closeInotePopup()
  }
})

// ---- D-145, Shiye S-33 / S-34 / R-25 / R-26: Suban one-click typesetting & global Agent cache ----

function subanCatalog() {
  return Array.isArray(subanAgentsState?.agents) ? subanAgentsState.agents : []
}

function subanCache() {
  return subanAgentsState?.cache || { lastAgentId: 'longe', lastCount: 0, recentAgents: [], autoRunOnPick: true }
}

function effectiveSubanAgent() {
  const catalog = subanCatalog()
  const effId = subanAgentsState?.effectiveLastAgentId || subanCache().lastAgentId || 'longe'
  return catalog.find(a => a.id === effId)
    || catalog.find(a => a.ready)
    || catalog[0]
    || { id: 'longe', label: 'Longe Agent', shortMark: 'LG', glyphTone: '4', group: 'workbench', groupLabel: 'Longe 工作台', sourceTag: '默认路由', subtitle: '工作台默认执行者', ready: false, unavailableReason: '等待连接宿主' }
}

function findSubanAgent(id) {
  return subanCatalog().find(a => a.id === id) || null
}

function isActiveNoteSubanStale() {
  if (!activeNoteSuban || !activeNote || activeNoteSuban.noteId !== activeNote.id) return false
  if (activeNoteSuban.stale || noteDirty) return true
  if (activeNote.digest && activeNoteSuban.noteDigest && activeNote.digest !== activeNoteSuban.noteDigest) return true
  return false
}

function showSubanToast(text) {
  subanToast.textContent = text
  subanToast.hidden = false
  clearTimeout(subanToastTimer)
  subanToastTimer = setTimeout(() => { subanToast.hidden = true }, 2800)
}

function makeAgentGlyph(agent, small = false) {
  const g = document.createElement('span')
  g.className = 'agentGlyph' + (small ? ' sm' : '')
  g.dataset.gl = String(agent?.glyphTone ?? '4')
  g.textContent = agent?.shortMark || 'AG'
  return g
}

function formatRelativeAgo(iso) {
  if (!iso) return ''
  const ms = Date.now() - Date.parse(iso)
  if (!Number.isFinite(ms) || ms < 0) return '刚刚'
  const sec = Math.floor(ms / 1000)
  if (sec < 60) return '刚刚'
  const min = Math.floor(sec / 60)
  if (min < 60) return `${min} 分钟前`
  const hr = Math.floor(min / 60)
  if (hr < 24) return `${hr} 小时前`
  return `${Math.floor(hr / 24)} 天前`
}

async function loadSubanAgentsState() {
  if (typeof window.Longe?.noteSubanAgents !== 'function') return
  try {
    const state = await window.Longe.noteSubanAgents()
    if (state && Array.isArray(state.agents)) {
      subanAgentsState = state
      renderSubanCacheFoot()
      renderSubanChrome()
      if (agentPickerOpen) renderAgentPopover()
    }
  } catch { /* Non-fatal in checking/fallback modes */ }
}

async function fetchNoteSuban(bookId, noteId, script = 'hans') {
  const seq = ++subanReadSeq
  let text = ''
  let from = 0
  let first = null
  while (from != null) {
    const part = await ask('noteSuban', { bookId, noteId, script, from })
    if (seq !== subanReadSeq || bookId !== selectedBookId || noteId !== selectedNoteId) return null
    if (!first) first = part
    if (!part.hasResult) {
      activeNoteSuban = null
      return null
    }
    text += (script === 'markdown' ? part.markdown : part.html) || ''
    from = part.next
  }
  const existing = (activeNoteSuban && activeNoteSuban.noteId === noteId && activeNoteSuban.noteDigest === first.noteDigest)
    ? activeNoteSuban
    : {
        bookId,
        noteId,
        noteDigest: first.noteDigest || '',
        stale: !!first.stale,
        agentId: first.agentId || '',
        agentLabel: first.agentLabel || '',
        profile: first.profile || 'ModernProse',
        profileLabel: first.profileLabel || '现代精排 · ModernProse',
        bodyClass: first.bodyClass || 'text modern',
        sourceChars: first.sourceChars || 0,
        renderedChars: first.renderedChars || 0,
        exactTextPreserved: !!first.exactTextPreserved,
        features: Array.isArray(first.features) ? first.features : [],
        typesetAt: first.typesetAt || '',
        htmlHans: null,
        htmlHant: null,
        subanMarkdown: null
      }
  existing.stale = !!first.stale
  if (script === 'hant') existing.htmlHant = text
  else if (script === 'markdown') existing.subanMarkdown = text
  else existing.htmlHans = text
  activeNoteSuban = existing
  return existing
}

function renderSubanCacheFoot() {
  const agent = effectiveSubanAgent()
  const cache = subanCache()
  footLastAgent.textContent = ''
  footLastAgent.append(makeAgentGlyph(agent, true))
  const name = document.createElement('span')
  name.className = 'cacheFootName'
  name.textContent = agent.label
  footLastAgent.append(name)
  const recentLabels = (cache.recentAgents || [])
    .map(r => findSubanAgent(r.agentId)?.label || r.agentId)
    .filter(Boolean)
  footRecentAgents.textContent = recentLabels.length
    ? '最近：' + recentLabels.join(' · ')
    : '最近使用会自动记住（最多 4 个）'
}

function renderSubanChrome() {
  if (!activeNote || activeNote.kind === 'highlight') return
  const agent = effectiveSubanAgent()
  const hasSuban = !!(activeNoteSuban && activeNoteSuban.noteId === activeNote.id)
  const stale = hasSuban && isActiveNoteSubanStale()
  const running = !!(subanRun && subanRun.bookId === selectedBookId && subanRun.noteId === activeNote.id)

  viewRawBtn.classList.toggle('active', noteView === 'raw')
  viewRawBtn.setAttribute('aria-selected', noteView === 'raw' ? 'true' : 'false')
  viewSubanBtn.classList.toggle('active', noteView === 'suban')
  viewSubanBtn.setAttribute('aria-selected', noteView === 'suban' ? 'true' : 'false')
  viewSplitBtn.classList.toggle('active', noteView === 'split')
  viewSplitBtn.setAttribute('aria-selected', noteView === 'split' ? 'true' : 'false')

  viewSubanBtn.textContent = '素版展示'
  if (hasSuban) {
    const dot = document.createElement('span')
    dot.className = 'dot' + (stale ? ' stale' : '')
    viewSubanBtn.append(dot)
  }

  typesetSplit.classList.toggle('needs-action', !running && (!hasSuban || stale))
  typesetSplit.classList.toggle('is-running', running)
  typesetMainBtn.disabled = busy || running
  typesetPickBtn.disabled = busy || running
  typesetMainLabel.textContent = running ? '排印中…' : stale ? '重新排印' : hasSuban ? '重新排印' : '素版排印'
  typesetMainAgent.textContent = agent.label
  typesetMainBtn.title = `使用「${agent.label}」一键转为素版排版`

  rawQuickTypesetBtn.disabled = busy || running
  rawQuickLabel.textContent = stale ? `用 ${agent.label} 重新排印` : hasSuban ? `用 ${agent.label} 更新素版` : `用 ${agent.label} 一键排印`
  rawCueText.textContent = stale
    ? '原文已修改，旧版素版展示仍保留；点击右侧按钮即可重新排印。'
    : hasSuban
      ? '已有素版排版，可随时切到「素版展示」或「对照」查看。'
      : '写完不必手排，点击右侧按钮即可交给上次记住的 Agent 自动排版并展示。'

  subanRunStrip.hidden = !running
  if (running) {
    const steps = [
      '读取当前笔记原文',
      `交由 ${subanRun.agentLabel} 转为素版结构`,
      '素版引擎渲染纸页并与原文逐字比对'
    ]
    subanRunSteps.textContent = ''
    steps.forEach((label, idx) => {
      const span = document.createElement('span')
      span.className = 'runStep' + (idx < subanRun.step ? ' done' : idx === subanRun.step ? ' current' : '')
      span.textContent = (idx < subanRun.step ? '✓ ' : `${idx + 1}. `) + label
      subanRunSteps.append(span)
    })
  }

  const showSubBar = hasSuban && noteView !== 'raw'
  subanSubBar.hidden = !showSubBar
  if (showSubBar) {
    sbProfileBadge.textContent = activeNoteSuban.profileLabel || activeNoteSuban.profile || '素版精排'
    sbAgentUsed.textContent = activeNoteSuban.agentLabel ? `由 ${activeNoteSuban.agentLabel} 排印` : ''
    sbZeroDiff.textContent = activeNoteSuban.exactTextPreserved
      ? `与原文一致 · ${activeNoteSuban.sourceChars.toLocaleString('zh-CN')} 字`
      : `与原文有出入 · 原文 ${activeNoteSuban.sourceChars} 字 / 素版 ${activeNoteSuban.renderedChars} 字`
    sbStaleBadge.hidden = !stale
    scriptHansBtn.classList.toggle('on', subanPrefs.script === 'hans')
    scriptHantBtn.classList.toggle('on', subanPrefs.script === 'hant')
    notePopupBtn.classList.toggle('on', subanPrefs.noteMode === 'popup')
    noteInlineBtn.classList.toggle('on', subanPrefs.noteMode === 'inline')
    palFiveBtn.classList.toggle('on', subanPrefs.palette === 'five')
    palMonoBtn.classList.toggle('on', subanPrefs.palette === 'mono')
    indentBtn.classList.toggle('on', subanPrefs.indent === 'indent')
    grainBtn.classList.toggle('on', subanPrefs.grain === 'grain')
    sizeDownBtn.disabled = subanPrefs.size <= 1
    sizeUpBtn.disabled = subanPrefs.size >= 5
    receiptToggleBtn.classList.toggle('on', subanReceiptOpen)
  }

  subanReceiptDrawer.hidden = !(showSubBar && subanReceiptOpen)
  if (!subanReceiptDrawer.hidden) renderReceiptDrawer()
}

function renderReceiptDrawer() {
  const res = activeNoteSuban
  subanReceiptDrawer.textContent = ''
  if (!res) return
  const addItem = (k, v) => {
    const box = document.createElement('div')
    box.className = 'rdItem'
    const key = document.createElement('span')
    key.className = 'rdKey'
    key.textContent = k
    const val = document.createElement('span')
    val.className = 'rdVal'
    val.textContent = v
    box.append(key, val)
    subanReceiptDrawer.append(box)
  }
  addItem('排印 Agent', `${res.agentLabel || res.agentId}（${res.agentId}）`)
  addItem('素版文体', res.profileLabel || res.profile)
  addItem('原文比对', res.exactTextPreserved
    ? `一致 · 原文 ${res.sourceChars} 字，除标题和引文标记外逐字相同`
    : `有出入 · 原文 ${res.sourceChars} 字，素版 ${res.renderedChars} 字（你的原文没动，请对照中间稿）`)
  addItem('已启用素版特性', (res.features && res.features.length) ? res.features.join('、') : '标准正文精排')
  addItem('排印时间', res.typesetAt ? new Date(res.typesetAt).toLocaleString('zh-CN') : '—')

  const mdWrap = document.createElement('div')
  mdWrap.className = 'rdItem'
  const mdBtn = document.createElement('button')
  mdBtn.type = 'button'
  mdBtn.className = 'miniBtn'
  mdBtn.textContent = subanReceiptShowMd ? '收起素版中间稿' : '查看素版中间稿'
  mdBtn.onclick = async () => {
    subanReceiptShowMd = !subanReceiptShowMd
    if (subanReceiptShowMd && activeNoteSuban && activeNoteSuban.subanMarkdown == null && selectedBookId && selectedNoteId) {
      await fetchNoteSuban(selectedBookId, selectedNoteId, 'markdown').catch(() => {})
    }
    renderReceiptDrawer()
  }
  mdWrap.append(mdBtn)
  subanReceiptDrawer.append(mdWrap)

  if (subanReceiptShowMd) {
    const pre = document.createElement('pre')
    pre.className = 'rdMarkdownBox'
    pre.textContent = res.subanMarkdown || '（无中间稿记录）'
    subanReceiptDrawer.append(pre)
  }
}

function applySubanStageAttrs() {
  subanStage.dataset.readerPrefs = '1'
  subanStage.dataset.noteMode = subanPrefs.noteMode
  subanStage.dataset.noteFont = 'kaiti'
  subanStage.dataset.palette = subanPrefs.palette
  subanStage.dataset.size = String(subanPrefs.size)
  subanStage.dataset.indent = subanPrefs.indent
  subanStage.dataset.paper = subanPrefs.grain
  subanStage.lang = subanPrefs.script === 'hant' ? 'zh-Hant' : 'zh-Hans'
}

function renderSubanPaper() {
  if (!activeNote || activeNote.kind === 'highlight' || noteView === 'raw') return
  applySubanStageAttrs()
  const hasSuban = !!(activeNoteSuban && activeNoteSuban.noteId === activeNote.id)
  if (!hasSuban) {
    subanPaper.hidden = true
    untypesetCard.hidden = false
    const agent = effectiveSubanAgent()
    emptyTypesetBtn.textContent = `用 ${agent.label} 一键排印`
    emptyTypesetBtn.disabled = busy || !!subanRun
    emptyPickAgentBtn.disabled = busy || !!subanRun
    return
  }

  untypesetCard.hidden = true
  subanPaper.hidden = false
  subanPaper.textContent = ''

  const book = currentBook()
  const res = activeNoteSuban
  const head = document.createElement('header')
  head.className = 'sb-page-head'

  const eyebrow = document.createElement('div')
  eyebrow.className = 'sb-eyebrow'
  const bSpan = document.createElement('span')
  bSpan.textContent = book?.name || '拾页笔记'
  const sep = document.createElement('span')
  sep.className = 'sep'
  sep.textContent = '·'
  const pSpan = document.createElement('span')
  pSpan.className = 'muted'
  pSpan.textContent = res.profileLabel || res.profile || '素版精排'
  eyebrow.append(bSpan, sep, pSpan)

  const h1 = document.createElement('h1')
  h1.textContent = activeNote.title || '无标题'

  const meta = document.createElement('p')
  meta.className = 'sb-meta'
  const m1 = document.createElement('span')
  m1.textContent = `由 ${res.agentLabel || res.agentId} 排印`
  const m2 = document.createElement('span')
  m2.textContent = subanPrefs.script === 'hant' ? '繁体字形' : '简体字形'
  meta.append(m1, m2)
  head.append(eyebrow, h1, meta)

  const contentWrap = document.createElement('div')
  contentWrap.className = res.bodyClass || 'text modern'
  contentWrap.lang = subanPrefs.script === 'hant' ? 'zh-Hant' : 'zh-Hans'
  const rawHtml = (subanPrefs.script === 'hant' ? (res.htmlHant || res.htmlHans) : res.htmlHans) || ''
  if (Sanitizer && typeof Sanitizer.sanitizeFragment === 'function') {
    const clean = Sanitizer.sanitizeFragment(rawHtml, document, DOMParser)
    for (const node of clean.querySelectorAll('[id]')) node.removeAttribute('id')
    // Re-enable only safe local Suban annotation pins/toggles inside the local Suban paper.
    for (const pin of clean.querySelectorAll('button.inote-pin, button.fnref-pin, button.fn-section-toggle')) {
      pin.removeAttribute('disabled')
    }
    contentWrap.append(clean)
  } else {
    contentWrap.append(document.createTextNode(rawHtml))
  }
  bindSubanPaperInteractions(contentWrap)

  const colophon = document.createElement('footer')
  colophon.className = 'sb-colophon'
  const cLeft = document.createElement('span')
  cLeft.textContent = `素版渲染 · ${res.agentLabel || res.agentId}`
  const cRight = document.createElement('span')
  cRight.textContent = res.typesetAt
    ? new Date(res.typesetAt).toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
    : ''
  colophon.append(cLeft, cRight)

  subanPaper.append(head, contentWrap, colophon)
}

function closeInotePopup() {
  inotePopup.hidden = true
  if (activeInotePin) {
    activeInotePin.setAttribute('aria-expanded', 'false')
    activeInotePin.closest('.inote, .fnref')?.classList.remove('ann-active')
    activeInotePin = null
  }
}

function openInotePopup(pin, title, bodyText) {
  if (activeInotePin === pin && !inotePopup.hidden) {
    closeInotePopup()
    return
  }
  closeInotePopup()
  activeInotePin = pin
  pin.setAttribute('aria-expanded', 'true')
  pin.closest('.inote, .fnref')?.classList.add('ann-active')
  inotePopupTitle.textContent = title
  inotePopupBody.textContent = bodyText
  inotePopup.hidden = false
  const rect = pin.getBoundingClientRect()
  const popW = Math.min(320, window.innerWidth - 24)
  const left = Math.max(12, Math.min(window.innerWidth - popW - 12, rect.left - popW / 2 + rect.width / 2))
  const top = rect.bottom + 8 + 140 > window.innerHeight
    ? Math.max(12, rect.top - 120)
    : rect.bottom + 8
  inotePopup.style.left = left + 'px'
  inotePopup.style.top = top + 'px'
}

function bindSubanPaperInteractions(rootEl) {
  rootEl.addEventListener('click', e => {
    const inoteBtn = e.target.closest('button.inote-pin')
    if (inoteBtn) {
      e.stopPropagation()
      const raw = inoteBtn.closest('.inote')?.querySelector('.inote-raw')?.textContent || ''
      const clean = raw.replace(/^（/, '').replace(/）$/, '').trim() || raw.trim()
      openInotePopup(inoteBtn, '原书夹注', clean)
      return
    }
    const fnToggle = e.target.closest('button.fn-section-toggle')
    if (fnToggle) {
      e.stopPropagation()
      const sec = fnToggle.closest('.fn-section')
      if (sec) {
        const opened = sec.classList.toggle('is-open')
        fnToggle.setAttribute('aria-expanded', opened ? 'true' : 'false')
      }
      return
    }
    const fnBtn = e.target.closest('button.fnref-pin')
    if (fnBtn) {
      e.stopPropagation()
      const wrap = fnBtn.closest('.fnref')
      const raw = wrap?.querySelector('.fnref-raw')?.textContent?.trim() || ''
      const label = fnBtn.getAttribute('aria-label') || '注释'
      const mark = fnBtn.dataset.mark || ''
      const def = wrap?.closest('.fn-standalone-wrap')?.querySelector('.fn-def-block')
        // 注释通常集中在文末；编号可能逐章重来，所以取这个圆点之后的第一条。
        || (raw && [...rootEl.querySelectorAll('.fn-def-block, .fn-section-body p')].find(el =>
          el.textContent.trim().startsWith(raw) && (fnBtn.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING)))
      const defText = def?.textContent?.trim() || ''
      const defBody = defText.startsWith(raw) ? defText.slice(raw.length).trim() : defText
      openInotePopup(fnBtn, mark ? `注释 ${mark}` : label, defBody || '没有找到这条注释的正文')
    }
  })
}

function openAgentPicker(anchorEl = typesetSplit) {
  if (busy || subanRun) return
  agentPickerOpen = true
  typesetPickBtn.setAttribute('aria-expanded', 'true')
  apSearch.value = ''
  apClearSearch.hidden = true
  autoRunOnPick.checked = subanCache().autoRunOnPick !== false
  renderAgentPopover()
  agentBackdrop.hidden = false
  agentPopover.hidden = false

  const rect = (anchorEl || typesetSplit).getBoundingClientRect()
  const popW = Math.min(372, window.innerWidth - 24)
  const popH = Math.min(520, window.innerHeight - 88)
  const left = Math.max(12, Math.min(window.innerWidth - popW - 12, rect.right - popW))
  const top = rect.bottom + 6 + popH > window.innerHeight
    ? Math.max(12, rect.top - popH - 6)
    : Math.max(12, rect.bottom + 6)
  agentPopover.style.left = left + 'px'
  agentPopover.style.top = top + 'px'
  void loadSubanAgentsState()
  apSearch.focus()
}

function closeAgentPicker() {
  agentPickerOpen = false
  typesetPickBtn.setAttribute('aria-expanded', 'false')
  agentBackdrop.hidden = true
  agentPopover.hidden = true
}

function makeAgentRow(agent, opts = {}) {
  const row = document.createElement('button')
  row.type = 'button'
  row.className = 'apRow' + (opts.active ? ' active' : '') + (opts.featured ? ' featured' : '')
  row.dataset.agentId = agent.id
  row.disabled = !agent.ready

  const main = document.createElement('div')
  main.className = 'apRowMain'
  const top = document.createElement('div')
  top.className = 'apRowTop'
  const name = document.createElement('span')
  name.className = 'apRowName'
  name.textContent = agent.label
  const tag = document.createElement('span')
  tag.className = 'apSourceTag'
  tag.textContent = agent.sourceTag || ''
  top.append(name)
  if (agent.sourceTag) top.append(tag)
  const sub = document.createElement('span')
  sub.className = 'apRowSub'
  sub.textContent = agent.ready ? (agent.subtitle || '') : (agent.unavailableReason || agent.subtitle || '当前不可用')
  main.append(top, sub)

  const right = document.createElement('div')
  right.className = 'apRowRight'
  if (opts.badge) {
    const b = document.createElement('span')
    b.className = 'apBadge'
    b.textContent = opts.badge
    right.append(b)
  }
  if (opts.meta) {
    const m = document.createElement('span')
    m.textContent = opts.meta
    right.append(m)
  }

  row.append(makeAgentGlyph(agent), main, right)
  row.onclick = () => { void pickSubanAgent(agent.id) }
  return row
}

function renderAgentPopover() {
  const q = apSearch.value.trim().toLowerCase()
  apClearSearch.hidden = !q
  apBody.textContent = ''
  const catalog = subanCatalog()
  const cache = subanCache()
  const effId = subanAgentsState?.effectiveLastAgentId || cache.lastAgentId

  if (!catalog.length) {
    const empty = document.createElement('div')
    empty.className = 'apEmpty'
    empty.textContent = '暂无可用 Agent 目录。'
    apBody.append(empty)
    return
  }

  const addSection = (title, actionLabel, onAction) => {
    const sec = document.createElement('div')
    sec.className = 'apSec'
    const head = document.createElement('div')
    head.className = 'apSecHead'
    const t = document.createElement('span')
    t.textContent = title
    head.append(t)
    if (actionLabel && onAction) {
      const btn = document.createElement('button')
      btn.type = 'button'
      btn.className = 'apSecAction'
      btn.textContent = actionLabel
      btn.onclick = onAction
      head.append(btn)
    }
    sec.append(head)
    apBody.append(sec)
    return sec
  }

  if (q) {
    const hits = catalog.filter(a =>
      `${a.label} ${a.id} ${a.groupLabel} ${a.sourceTag} ${a.subtitle}`.toLowerCase().includes(q))
    if (!hits.length) {
      const empty = document.createElement('div')
      empty.className = 'apEmpty'
      empty.textContent = `未找到匹配「${apSearch.value.trim()}」的 Agent`
      apBody.append(empty)
      return
    }
    const sec = addSection(`搜索结果（${hits.length}）`)
    for (const a of hits) {
      sec.append(makeAgentRow(a, { active: a.id === effId, badge: a.id === effId ? '上次使用' : '' }))
    }
    return
  }

  const lastAgent = findSubanAgent(effId)
  if (lastAgent) {
    const sec = addSection('上次使用（全局默认）')
    const meta = cache.lastCount > 0 && lastAgent.id === cache.lastAgentId ? `已用 ${cache.lastCount} 次` : ''
    sec.append(makeAgentRow(lastAgent, { active: true, featured: true, badge: '默认', meta }))
  }

  const recentEntries = (cache.recentAgents || []).filter(r => r.agentId !== effId)
  if (recentEntries.length) {
    const sec = addSection('最近使用', '清空记录', async () => {
      try {
        subanAgentsState = await window.Longe.saveNoteSubanAgent({ clearRecent: true })
        renderSubanCacheFoot()
        renderAgentPopover()
        showSubanToast('已清空最近使用列表（保留上次默认 Agent）')
      } catch (err) {
        showSubanToast(explain(err))
      }
    })
    for (const r of recentEntries) {
      const a = findSubanAgent(r.agentId)
      if (!a) continue
      sec.append(makeAgentRow(a, { meta: formatRelativeAgo(r.lastUsedAt) }))
    }
  }

  const groups = new Map()
  for (const a of catalog) {
    const key = a.groupLabel || a.group || '其他'
    if (!groups.has(key)) groups.set(key, [])
    groups.get(key).push(a)
  }
  for (const [groupName, items] of groups.entries()) {
    const sec = addSection(groupName)
    for (const a of items) {
      sec.append(makeAgentRow(a, {
        active: a.id === effId,
        badge: a.id === effId ? '默认' : ''
      }))
    }
  }
}

async function pickSubanAgent(agentId) {
  closeAgentPicker()
  const agent = findSubanAgent(agentId)
  if (!agent || !agent.ready) {
    showSubanToast(agent?.unavailableReason || '该 Agent 当前不可用')
    return
  }
  try {
    subanAgentsState = await window.Longe.saveNoteSubanAgent({ selectAgentId: agentId })
    renderSubanCacheFoot()
    renderSubanChrome()
  } catch (err) {
    setStatus(explain(err), 'error')
    showSubanToast(explain(err))
    return
  }
  const autoRun = subanCache().autoRunOnPick !== false
  const canRunNow = viewMode === 'books' && activeNote && activeNote.kind !== 'highlight' &&
    (activeNote.title.trim() || activeNote.body.trim())
  if (autoRun && canRunNow) {
    await runNoteSubanTypeset(agentId)
  } else {
    showSubanToast(`已将全局默认排印 Agent 切换为「${agent.label}」`)
  }
}

async function runNoteSubanTypeset(agentIdOverride = null) {
  if (!selectedBookId || !activeNote || activeNote.kind === 'highlight' || busy || subanRun) return
  if (!activeNote.title.trim() && !activeNote.body.trim()) {
    setStatus('笔记内容为空，先写下正文再排印', 'error')
    showSubanToast('笔记内容为空，先写下正文再排印')
    return
  }
  if (hasDirty() || activeNote.isNew) {
    await saveAll()
    if (hasDirty() || !activeNote || activeNote.isNew) return
  }

  const chosen = agentIdOverride ? findSubanAgent(agentIdOverride) : effectiveSubanAgent()
  const agentId = chosen?.id || agentIdOverride || 'longe'
  const agentLabel = chosen?.label || agentId
  const runBookId = selectedBookId
  const runNoteId = activeNote.id
  const token = ++subanRunSeq

  const timer = setInterval(() => {
    if (!subanRun || subanRun.token !== token) return
    if (subanRun.step < 2) {
      subanRun.step++
      renderSubanChrome()
    }
  }, 1800)

  subanRun = { token, bookId: runBookId, noteId: runNoteId, agentId, agentLabel, step: 0, timer }
  setStatus(`正在由 ${agentLabel} 转为素版排版…`)
  renderNotes()
  renderSubanChrome()

  // Immediately advance step 0 -> 1 on next frame so the user sees Agent invocation active.
  setTimeout(() => {
    if (subanRun && subanRun.token === token && subanRun.step === 0) {
      subanRun.step = 1
      renderSubanChrome()
    }
  }, 120)

  try {
    const res = await window.Longe.typesetNoteSuban({ bookId: runBookId, noteId: runNoteId, agentId })
    clearInterval(timer)
    if (!subanRun || subanRun.token !== token) {
      // User cancelled waiting; still update global cache & note badges silently.
      if (res?.agentsState) subanAgentsState = res.agentsState
      if (selectedBookId === runBookId) await fetchBookNotes(runBookId).catch(() => {})
      renderSubanCacheFoot()
      renderNotes()
      return
    }
    subanRun = null
    if (res?.agentsState) subanAgentsState = res.agentsState
    const r = res.result
    const loadedSuban = {
      bookId: runBookId,
      noteId: runNoteId,
      noteDigest: r.noteDigest,
      stale: !!res.stale,
      agentId: r.agentId,
      agentLabel: r.agentLabel,
      profile: r.profile,
      profileLabel: r.profileLabel,
      bodyClass: r.bodyClass || 'text modern',
      sourceChars: r.sourceChars,
      renderedChars: r.renderedChars,
      exactTextPreserved: !!r.exactTextPreserved,
      features: Array.isArray(r.features) ? r.features : [],
      typesetAt: r.typesetAt,
      htmlHans: r.htmlHans,
      htmlHant: r.htmlHant,
      subanMarkdown: r.subanMarkdown
    }
    if (selectedBookId === runBookId) await fetchBookNotes(runBookId).catch(() => {})
    if (selectedBookId === runBookId && selectedNoteId === runNoteId && activeNote) {
      activeNoteSuban = loadedSuban
      activeNote.subanState = res.stale ? 'stale' : 'ready'
      activeNote.subanAgentLabel = r.agentLabel
      activeNote.subanProfileLabel = r.profileLabel
      if (noteView === 'raw') noteView = 'suban'
      setStatus(`已完成素版排印（${r.agentLabel}）`, 'ok')
      showSubanToast(`已由 ${r.agentLabel} 排印为「${r.profileLabel}」`)
    } else {
      showSubanToast('刚才那篇笔记已完成素版排印，切回去即可查看')
    }
    render()
  } catch (err) {
    clearInterval(timer)
    const activeRun = subanRun && subanRun.token === token
    if (activeRun) subanRun = null
    const msg = explain(err)
    setStatus(msg, 'error')
    showSubanToast(msg)
    renderNotes()
    renderSubanChrome()
  }
}

viewRawBtn.onclick = () => {
  noteView = 'raw'
  closeInotePopup()
  renderEditor()
}
viewSubanBtn.onclick = async () => {
  noteView = 'suban'
  closeInotePopup()
  if (activeNote && !activeNoteSuban && activeNote.subanState && activeNote.subanState !== 'none') {
    await fetchNoteSuban(selectedBookId, activeNote.id, subanPrefs.script).catch(() => {})
  }
  renderEditor()
}
viewSplitBtn.onclick = async () => {
  noteView = 'split'
  closeInotePopup()
  if (activeNote && !activeNoteSuban && activeNote.subanState && activeNote.subanState !== 'none') {
    await fetchNoteSuban(selectedBookId, activeNote.id, subanPrefs.script).catch(() => {})
  }
  renderEditor()
}
typesetMainBtn.onclick = () => { void runNoteSubanTypeset(null) }
rawQuickTypesetBtn.onclick = () => { void runNoteSubanTypeset(null) }
emptyTypesetBtn.onclick = () => { void runNoteSubanTypeset(null) }
typesetPickBtn.onclick = () => {
  if (agentPickerOpen) closeAgentPicker()
  else openAgentPicker(typesetSplit)
}
openPickerFromFoot.onclick = () => openAgentPicker(subanCacheFoot)
emptyPickAgentBtn.onclick = () => openAgentPicker(emptyPickAgentBtn)
emptyBackRawBtn.onclick = () => { noteView = 'raw'; renderEditor() }
agentBackdrop.onclick = closeAgentPicker
apSearch.oninput = renderAgentPopover
apClearSearch.onclick = () => { apSearch.value = ''; renderAgentPopover(); apSearch.focus() }
autoRunOnPick.onchange = async () => {
  try {
    subanAgentsState = await window.Longe.saveNoteSubanAgent({ autoRunOnPick: autoRunOnPick.checked })
    renderSubanCacheFoot()
  } catch (err) {
    showSubanToast(explain(err))
  }
}
cancelSubanRunBtn.onclick = () => {
  if (!subanRun) return
  clearInterval(subanRun.timer)
  subanRun = null
  setStatus('已不再等待。Agent 仍在后台排，排完会自动保存')
  renderNotes()
  renderSubanChrome()
}

async function setSubanScript(nextScript) {
  if (subanPrefs.script === nextScript) return
  subanPrefs.script = nextScript
  closeInotePopup()
  if (activeNoteSuban && selectedBookId && selectedNoteId) {
    const missing = nextScript === 'hant' ? activeNoteSuban.htmlHant == null : activeNoteSuban.htmlHans == null
    if (missing) {
      await fetchNoteSuban(selectedBookId, selectedNoteId, nextScript).catch(() => {})
    }
  }
  renderSubanChrome()
  renderSubanPaper()
}
scriptHansBtn.onclick = () => { void setSubanScript('hans') }
scriptHantBtn.onclick = () => { void setSubanScript('hant') }
notePopupBtn.onclick = () => { subanPrefs.noteMode = 'popup'; closeInotePopup(); renderSubanChrome(); applySubanStageAttrs() }
noteInlineBtn.onclick = () => { subanPrefs.noteMode = 'inline'; closeInotePopup(); renderSubanChrome(); applySubanStageAttrs() }
palFiveBtn.onclick = () => { subanPrefs.palette = 'five'; renderSubanChrome(); applySubanStageAttrs() }
palMonoBtn.onclick = () => { subanPrefs.palette = 'mono'; renderSubanChrome(); applySubanStageAttrs() }
sizeDownBtn.onclick = () => { if (subanPrefs.size > 1) { subanPrefs.size--; renderSubanChrome(); applySubanStageAttrs() } }
sizeUpBtn.onclick = () => { if (subanPrefs.size < 5) { subanPrefs.size++; renderSubanChrome(); applySubanStageAttrs() } }
indentBtn.onclick = () => { subanPrefs.indent = subanPrefs.indent === 'indent' ? 'off' : 'indent'; renderSubanChrome(); applySubanStageAttrs() }
grainBtn.onclick = () => { subanPrefs.grain = subanPrefs.grain === 'grain' ? 'off' : 'grain'; renderSubanChrome(); applySubanStageAttrs() }
receiptToggleBtn.onclick = () => { subanReceiptOpen = !subanReceiptOpen; renderSubanChrome() }
inotePopupClose.onclick = closeInotePopup
document.addEventListener('click', e => {
  if (!inotePopup.hidden && !inotePopup.contains(e.target) && !e.target.closest('button.inote-pin, button.fnref-pin')) {
    closeInotePopup()
  }
})

migrateNowBtn.onclick = () => {
  if (window.Longe.openShiyeMigration) window.Longe.openShiyeMigration()
}
openMigrateBtn.onclick = () => {
  if (window.Longe.openShiyeMigration) window.Longe.openShiyeMigration()
}
dismissMigrateBtn.onclick = async () => {
  migrationDismissed = true
  updateMigrationChrome()
  try {
    const res = await ask('dismissMigration', { dismissed: true })
    revision = res.revision
  } catch { /* Non-fatal; keep hidden in current session */ }
}

// Signing in or out elsewhere (application management, another app) changes what this manuscript may do.
window.addEventListener('longe:account', () => {
  if (selectedManuscriptId) void fetchTypesetStatus(selectedManuscriptId).then(renderTypeset)
})

// An Agent may have checked this manuscript meanwhile. Coming back re-reads the stored result, locally.
window.addEventListener('focus', () => {
  if (!selectedManuscriptId || !activeManuscript || typesetBusy || busy) return
  void Promise.all([
    fetchTypesetStatus(selectedManuscriptId),
    fetchTypesetResult(selectedManuscriptId, activePreviewVolumeId || selectedVolumeId)
  ]).then(renderTypeset, () => {})
})

window.addEventListener('longe:workspace', ({ detail }) => {
  if (detail?.preferences?.theme) document.documentElement.dataset.theme = detail.preferences.theme
  if (detail?.agentAccessChanged) void refreshActiveLock()
  if (detail?.legacyMigration) {
    if (typeof detail.legacyMigration.available === 'boolean') {
      legacyAvailable = detail.legacyMigration.available
      updateMigrationChrome()
    }
    if (detail.legacyMigration.migrated) {
      refreshOutside()
    }
  }
  if (detail?.noteCaptured) {
    const ptr = typeof detail.noteCaptured.pointer === 'string' ? detail.noteCaptured.pointer : ''
    const match = ptr.match(/^longe:\/\/note\/([^/]+)\/([^/]+)$/)
    refreshOutside(match ? match[1] : selectedBookId, match ? match[2] : selectedNoteId, !!detail.noteCaptured.passive)
  }
  if (detail?.typesetChanged && detail.typesetChanged.manuscriptId === selectedManuscriptId) {
    if (selectedManuscriptId) {
      void Promise.all([
        fetchTypesetStatus(selectedManuscriptId),
        fetchTypesetResult(selectedManuscriptId, activePreviewVolumeId || selectedVolumeId)
      ]).then(() => {
        renderTypeset()
      })
    }
  }
  if (detail?.publishChanged && detail.publishChanged.manuscriptId === selectedManuscriptId) {
    void refreshManuscriptAfterPublish(selectedManuscriptId)
  }
  if (detail?.reference?.kind === 'note') openPointer(detail.reference)
})

window.Longe.signal.addEventListener('abort', () => {
  for (const elNode of document.querySelectorAll('button, input, textarea')) elNode.disabled = true
  setStatus('应用已停止或版本已变化', 'error')
})

// D-130 / R-2, R-4. A change in Settings must not replace the editor contents or consume
// the revision used to detect changes to the text in other windows.
let lockRefresh = 0
async function refreshActiveLock() {
  const isBook = viewMode === 'books'
  const current = isBook ? currentBook() : activeManuscript
  if (!current || window.Longe.checking || window.Longe.signal.aborted) return
  const seq = ++lockRefresh
  try {
    const part = isBook
      ? await ask('book', { bookId: current.id, from: 0 })
      : await ask('manuscript', { manuscriptId: current.id, from: 0 })
    if (seq !== lockRefresh || part.revision < revision || window.Longe.signal.aborted) return
    if (isBook && currentBook() === current && part.book?.id === current.id) {
      current.sensitivity = part.book.sensitivity
      renderLock(bookSensitivityBtn, current, '这本笔记')
    } else if (!isBook && activeManuscript === current && part.manuscript?.id === current.id) {
      current.sensitivity = part.manuscript.sensitivity
      renderLock(msSensitivityBtn, current, '这份书稿')
    }
  } catch { /* A failed background read leaves the last confirmed lock and the draft intact. */ }
}

async function syncExternalChanges() {
  if (scratchStarting || busy || window.Longe.checking || window.Longe.signal.aborted) return
  if (hasDirty()) return refreshActiveLock()
  try {
    const part = await ask('state', { from: 0 })
    if (part.revision !== revision && !busy && !hasDirty() && !window.Longe.signal.aborted) {
      await reloadAll(selectedBookId, selectedNoteId, selectedManuscriptId, selectedVolumeId)
    }
  } catch { /* Ignore background refresh errors */ }
}
window.addEventListener('focus', () => { void syncExternalChanges() })
document.addEventListener('visibilitychange', () => { if (!document.hidden) void syncExternalChanges() })
if (typeof IntersectionObserver === 'function') {
  new IntersectionObserver(entries => {
    if (entries.some(e => e.isIntersecting)) void syncExternalChanges()
  }).observe(document.documentElement)
}

// D-127, R-103. Temporary unsaved draft scratchpad for Shiye Notes & Manuscripts.
let scratchEpoch = 0, scratchSavedEpoch = 0, scratchTimer = 0, scratchInFlight = null
const scratchConflicts = []
let scratchRestoring = false
let scratchStarting = true

function buildScratchPayload() {
  if (!hasDirty()) return null
  return {
    kind: 'shiye.v1',
    viewMode,
    bookSubTab,
    bookId: selectedBookId,
    bookName: bookNameDirty ? bookNameInput.value : null,
    baseBookName: bookNameDirty ? currentBook()?.name : null,
    note: (noteDirty && activeNote && activeNote.kind !== 'highlight') ? {
      id: activeNote.id,
      isNew: !!activeNote.isNew,
      baseDigest: activeNote.digest || null,
      title: activeNote.title,
      body: activeNote.body
    } : null,
    highlight: (highlightNoteDirty && activeNote && activeNote.kind === 'highlight') ? {
      id: activeNote.id,
      baseDigest: activeNote.digest || null,
      userNote: activeNote.userNote ?? ''
    } : null,
    manuscriptId: selectedManuscriptId,
    manuscript: (manuscriptDirty && activeManuscript) ? {
      id: activeManuscript.id,
      baseDigest: activeManuscript.digest || null,
      title: activeManuscript.title,
      author: activeManuscript.author,
      summary: activeManuscript.summary,
      coverColor: activeManuscript.coverColor
    } : null,
    volume: (volumeDirty && activeVolume) ? {
      id: activeVolume.id,
      baseDigest: activeVolume.digest || null,
      changedElsewhere: !!activeVolume.changedElsewhere,
      sourceVolumeId: activeVolume.sourceVolumeId,
      title: activeVolume.title,
      paragraphs: activeVolume.paragraphs.map(p => ({
        id: p.id,
        isNew: !!p.isNew,
        text: p.text,
        originOp: p.originOp || 'edit',
        sourceIds: p.sourceIds || [],
        userEdited: !!p.userEdited,
        provenance: p.provenance || null
      }))
    } : null
  }
}

function markScratchDirty() {
  if (scratchRestoring || window.Longe.checking || !window.Longe.draft) return
  scratchEpoch++
  window.Longe.draft.setDirty?.(hasDirty())
  if (discardBtn) discardBtn.hidden = busy || !hasDirty()
  clearTimeout(scratchTimer)
  if (!window.Longe.signal.aborted) scratchTimer = setTimeout(flushScratchNow, 400)
}

// A-188. Saving or discarding the editor must not erase an unresolved earlier draft.
function clearScratch() {
  markScratchDirty()
  return flushScratchNow()
}

function flushScratchNow() {
  clearTimeout(scratchTimer)
  return scratchInFlight ||= persistScratch().finally(() => { scratchInFlight = null })
}

async function persistScratch() {
  if (scratchStarting && scratchEpoch) await scratchReady
  while (scratchSavedEpoch !== scratchEpoch) {
    const ep = scratchEpoch, data = buildScratchPayload()
    try {
      if (window.Longe.signal.aborted) throw new Error('DENIED')
      if (scratchConflicts.length) await window.Longe.draft.write({ kind: 'shiye.v1', ...data, conflicts: scratchConflicts })
      else if (data) await window.Longe.draft.write(data)
      else await window.Longe.draft.clear()
      scratchSavedEpoch = ep
    } catch (err) {
      if (ep === scratchEpoch) return { saved: false, hasUnsaved: !!data, reason: err?.message || 'UNAVAILABLE' }
    }
  }
  window.Longe.draft?.setDirty?.(false)
  return { saved: true, hasUnsaved: hasDirty() }
}

function scratchCopyText(d) {
  const parts = []
  if (d.bookName) parts.push(d.bookName)
  if (d.note) parts.push([d.note.title, d.note.body].filter(Boolean).join('\n\n'))
  if (d.highlight) parts.push(d.highlight.userNote)
  if (d.manuscript) parts.push([d.manuscript.title, d.manuscript.author, d.manuscript.summary].filter(Boolean).join('\n'))
  if (d.volume) parts.push([d.volume.title, ...(d.volume.paragraphs || []).map(p => p.text)].filter(Boolean).join('\n\n'))
  return parts.filter(Boolean).join('\n\n')
}

function applyShiyeScratch(d) {
  scratchRestoring = true
  try {
    if (d.viewMode === 'manuscripts') {
      if (d.manuscript && activeManuscript && activeManuscript.id === d.manuscript.id) {
        activeManuscript.title = d.manuscript.title ?? activeManuscript.title
        activeManuscript.author = d.manuscript.author ?? activeManuscript.author
        activeManuscript.summary = d.manuscript.summary ?? activeManuscript.summary
        activeManuscript.coverColor = d.manuscript.coverColor ?? activeManuscript.coverColor
        manuscriptDirty = true
      }
      if (d.volume && activeVolume && activeVolume.id === d.volume.id && Array.isArray(d.volume.paragraphs)) {
        activeVolume.title = d.volume.title ?? activeVolume.title
        activeVolume.changedElsewhere = !!d.volume.changedElsewhere
        activeVolume.sourceVolumeId = d.volume.sourceVolumeId
        activeVolume.paragraphs = d.volume.paragraphs.map(p => ({
          id: p.id || ('p_draft_' + Date.now() + '_' + (++draftSeq)),
          isNew: !!p.isNew,
          text: typeof p.text === 'string' ? p.text : '',
          originOp: p.originOp || 'edit',
          sourceIds: Array.isArray(p.sourceIds) ? p.sourceIds : [],
          userEdited: !!p.userEdited,
          provenance: p.provenance || Prov.HUMAN,
          baseProvenance: p.provenance || Prov.HUMAN,
          originalText: p.text
        }))
        volumeDirty = true
      }
    } else {
      if (typeof d.bookName === 'string' && selectedBookId === d.bookId) {
        bookNameInput.value = d.bookName
        bookNameDirty = true
      }
      if (d.note && selectedBookId === d.bookId) {
        if (d.note.isNew) {
          bookSubTab = 'notes'
          activeNote = { id: d.note.id || ('draft_' + Date.now()), kind: 'note', title: d.note.title ?? '新笔记', body: d.note.body || '', updatedAt: '', isNew: true }
          selectedNoteId = activeNote.id
          noteDirty = true
        } else if (activeNote && activeNote.kind !== 'highlight' && activeNote.id === d.note.id) {
          activeNote.title = d.note.title ?? activeNote.title
          activeNote.body = d.note.body ?? activeNote.body
          noteDirty = true
        }
      }
      if (d.highlight && activeNote && activeNote.kind === 'highlight' && activeNote.id === d.highlight.id) {
        activeNote.userNote = d.highlight.userNote ?? ''
        // renderEditor deliberately leaves dirty textareas untouched, so fill this one now.
        highlightUserNote.value = activeNote.userNote
        highlightNoteDirty = true
      }
    }
    if (hasDirty()) {
      setStatus('已恢复未保存修改', 'dirty')
      render()
    }
  } finally {
    scratchRestoring = false
  }
}

// A-189. selectBook/selectManuscript normally fall back to the first item. That fallback
// must never become a destination for another item's unsaved words.
async function openScratchTarget(d) {
  if (d.viewMode === 'manuscripts') {
    if (!manuscripts.some(m => m.id === d.manuscriptId)) return false
    viewMode = 'manuscripts'
    await selectManuscript(d.manuscriptId, d.volume?.id || null)
    return viewMode === d.viewMode && activeManuscript?.id === d.manuscriptId &&
      (!d.volume || activeVolume?.id === d.volume.id)
  }
  if (!books.some(b => b.id === d.bookId)) return false
  viewMode = 'books'
  bookSubTab = d.bookSubTab === 'highlights' ? 'highlights' : 'notes'
  const id = d.note && !d.note.isNew ? d.note.id : d.highlight?.id
  await selectBook(d.bookId, id)
  return viewMode === 'books' && selectedBookId === d.bookId && (!id || activeNote?.id === id)
}

function showShiyeScratchConflict() {
  const d = scratchConflicts[0]
  draftConflictBanner.replaceChildren()
  draftConflictBanner.hidden = !d
  if (!d) return
  const msg = document.createElement('p')
  msg.className = 'migrateCopy'
  msg.textContent = '原来的内容已变更。草稿还在，你可以恢复或复制。'
  const acts = document.createElement('div')
  acts.className = 'migrateActions'
  const restoreBtn = document.createElement('button')
  restoreBtn.type = 'button'
  restoreBtn.className = 'primary'
  restoreBtn.textContent = '恢复到编辑区'
  restoreBtn.onclick = async () => {
    if (busy || hasDirty()) return setStatus('请先保存或放弃正在编辑的内容。', 'error')
    const found = await openScratchTarget(d)
    if (busy || hasDirty() || window.Longe.signal.aborted || scratchConflicts[0] !== d) return
    if (!found) return setStatus('找不到原来的条目，请复制草稿。', 'error')
    scratchConflicts.shift()
    showShiyeScratchConflict()
    // As with a concurrent edit during save, keep both versions of a note or volume.
    if (d.note && !d.note.isNew && d.note.baseDigest !== activeNote.digest) {
      d.note = { ...d.note, id: 'draft_' + Date.now(), isNew: true }
    }
    if (d.volume && d.volume.baseDigest !== activeVolume.digest) d.volume.changedElsewhere = true
    applyShiyeScratch(d)
    markScratchDirty()
  }
  const copyBtn = document.createElement('button')
  copyBtn.type = 'button'
  copyBtn.textContent = '复制草稿'
  copyBtn.onclick = async () => {
    const text = scratchCopyText(d)
    try { await navigator.clipboard.writeText(text); copyBtn.textContent = '已复制草稿' }
    catch {
      const field = draftConflictBanner.querySelector('textarea') || document.createElement('textarea')
      field.readOnly = true
      field.setAttribute('aria-label', '草稿内容')
      field.value = text
      draftConflictBanner.append(field)
      field.select()
      setStatus('已选中草稿，请手动复制。')
    }
  }
  const dropBtn = document.createElement('button')
  dropBtn.type = 'button'
  dropBtn.textContent = '放弃修改'
  dropBtn.onclick = async () => {
    if (scratchConflicts[0] !== d) return
    scratchConflicts.shift()
    if (!(await clearScratch()).saved) {
      scratchConflicts.unshift(d)
      return setStatus('草稿还没清除，请稍后再试。', 'error')
    }
    showShiyeScratchConflict()
    setStatus('已放弃未保存修改')
  }
  acts.append(restoreBtn, copyBtn, dropBtn)
  draftConflictBanner.replaceChildren(msg, acts)
}

async function restoreScratch() {
  if (window.Longe.checking || window.Longe.signal.aborted || !window.Longe.draft) return
  const seq = loadSeq
  let saved
  try { saved = await window.Longe.draft.read() } catch { return }
  if (!saved?.exists || typeof saved.payload !== 'string' || window.Longe.signal.aborted) return
  let d
  try { d = JSON.parse(saved.payload) } catch { return }
  if (d?.kind !== 'shiye.v1') return
  if (Array.isArray(d.conflicts)) scratchConflicts.push(...d.conflicts)
  delete d.conflicts
  if (d.viewMode) {
    const opened = !scratchEpoch && seq === loadSeq && !hasDirty() && !busy && await openScratchTarget(d)
    if (window.Longe.signal.aborted) return
    const changed = !opened || hasDirty() || busy ||
      (d.baseBookName != null && d.baseBookName !== currentBook()?.name) ||
      (d.note && !d.note.isNew && d.note.baseDigest !== activeNote?.digest) ||
      (d.highlight && d.highlight.baseDigest !== activeNote?.digest) ||
      (d.manuscript && d.manuscript.baseDigest !== activeManuscript?.digest) ||
      (d.volume && d.volume.baseDigest !== activeVolume?.digest)
    if (changed) scratchConflicts.push(d)
    else applyShiyeScratch(d)
  }
  showShiyeScratchConflict()
}

if (discardBtn) {
  discardBtn.onclick = async () => {
    if (busy || !hasDirty()) return
    const keepBook = selectedBookId
    const keepNote = activeNote?.isNew ? null : selectedNoteId
    const keepMs = selectedManuscriptId
    const keepVol = selectedVolumeId
    const before = [bookNameDirty, noteDirty, highlightNoteDirty, manuscriptDirty, volumeDirty]
    bookNameDirty = noteDirty = highlightNoteDirty = manuscriptDirty = volumeDirty = false
    const cleared = await clearScratch()
    if (hasDirty()) return
    if (!cleared.saved) {
      ;[bookNameDirty, noteDirty, highlightNoteDirty, manuscriptDirty, volumeDirty] = before
      return setStatus('草稿还没清除，请稍后再试。', 'error')
    }
    await reloadAll(keepBook, keepNote, keepMs, keepVol)
    if (!hasDirty()) setStatus('已放弃未保存修改')
  }
}

window.Longe.draft?.onFlush(flushScratchNow)
window.Longe.ready()
// R-38: a copy on trial has no worker to ask; worker trial runs separately on the Host.
const scratchReady = window.Longe.checking ? Promise.resolve() : reloadAll().then(restoreScratch)
  .finally(() => { scratchStarting = false })
