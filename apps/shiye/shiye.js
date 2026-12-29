// M15-5 (#332), M15-11 / M15-12 / M15-14 (#339 Part 1), Shiye R-1, R-2, R-9, R-16, R-17, R-18.
// Bundled Shiye Notes & Manuscripts page backed by Longe.Shiye.Worker.
// Every page <-> worker round-trip stays within 64 KiB UTF-8 JSON; long notes & volumes stream in chunks.
// Opening a book or manuscript NEVER starts any model task and NEVER sends any network request.
const CHUNK_BUDGET = 36 * 1024
const Prov = globalThis.ShiyeProvenance

const el = id => document.getElementById(id)
const statusEl = el('status')
const saveBtn = el('saveBtn')
const openMigrateBtn = el('openMigrateBtn')
const migrateBanner = el('migrateBanner')
const migrateNowBtn = el('migrateNowBtn')
const dismissMigrateBtn = el('dismissMigrateBtn')
const tabBooks = el('tabBooks')
const tabManuscripts = el('tabManuscripts')
const booksTabCount = el('booksTabCount')
const manuscriptsTabCount = el('manuscriptsTabCount')
const middlePaneTitle = el('middlePaneTitle')
const bookListEl = el('bookList')
const manuscriptListEl = el('manuscriptList')
const noteListEl = el('noteList')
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

const manuscriptBar = el('manuscriptBar')
const manuscriptMetaRow = el('manuscriptMetaRow')
const msCoverDot = el('msCoverDot')
const msTitleInput = el('msTitleInput')
const msAuthorInput = el('msAuthorInput')
const msSummaryInput = el('msSummaryInput')
const msCoverPicker = el('msCoverPicker')
const msIdTag = el('msIdTag')
const msPublishedTag = el('msPublishedTag')
const deleteManuscriptBtn = el('deleteManuscriptBtn')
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
let revision = 0
let books = []
let notes = []
let selectedBookId = null
let selectedNoteId = null
let activeNote = null // { id, title, body, updatedAt, digest, isNew }
let bookNameDirty = false
let noteDirty = false

let manuscripts = []
let volumes = []
let selectedManuscriptId = null
let selectedVolumeId = null
let activeManuscript = null // { id, title, author, summary, coverColor, sourceBookId, hasLastPublished, lastPublishedVersion }
let activeVolume = null // { id, title, updatedAt, digest, paragraphs: [...] }
let manuscriptDirty = false
let volumeDirty = false
let draftSeq = 0
let armedDelete = null

let busy = false
let migrationDismissed = false
let legacyAvailable = false
let loadSeq = 0

const refusals = {
  stale: '内容刚在别处存过，请再试一次。',
  corrupted: '私有目录索引或数据文件损坏，未覆盖原文件。请先到应用管理导出数据。',
  not_found: '找不到目标笔记本、书稿或条目。',
  bad_id: '编号格式无效。',
  bad_color: '不支持的封面配色。',
  bad_index: '分卷排序位置无效。',
  bad_source_key: '来源书目键格式应为 <提供方应用身份>/<容器编号>。',
  duplicate_source_key: '另一本笔记本已关联该来源书目键，请先解除原关联。',
  paragraph_too_large: '单段文字超过 44 KiB，请拆段后再保存。',
  bad_chunk: '分段保存校验失败，请重试。',
  incomplete: '正文未传完整，已取消保存。',
  busy: '正在进行的保存过多，请稍后再试。'
}
const hostErrors = {
  PROVIDER_STOPPED: '拾页后台程序暂不可用，请到应用管理检查或重试。',
  STORAGE_PAUSED: '本机存储已暂停写入，未保存。请先清理空间并重新检查。',
  PROVIDER_FAILED: '后台程序未完成答复，请重试。',
  OFFLINE: '与宿主的连接已断开。'
}
const explain = err => err?.refused ? (refusals[err.message] || err.detail || '操作未完成。') : (hostErrors[err?.message] || '操作失败，请重试。')

function setStatus(text, tone = '') {
  statusEl.textContent = text
  statusEl.className = 'status' + (tone ? ' ' + tone : '')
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

const currentBook = () => books.find(b => b.id === selectedBookId) || null
const currentManuscript = () => manuscripts.find(m => m.id === selectedManuscriptId) || null
const hasDirty = () => bookNameDirty || noteDirty || manuscriptDirty || volumeDirty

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

  middlePaneTitle.textContent = isBooks ? '笔记' : '分卷'
  newNoteBtn.hidden = !isBooks
  newVolumeBtn.hidden = isBooks
  noteListEl.hidden = !isBooks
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
    sub.textContent = (nameCounts.get(b.name) > 1 ? '同名 #' : '#') + shortId(b.id) + sourceBadge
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
    const sub = document.createElement('span')
    sub.className = 'rowSub'
    sub.textContent = n.id === activeNote?.id && activeNote.isNew ? '未保存草稿' : '#' + shortId(n.id)
    btn.append(top, sub)
    btn.onclick = () => goToNote(n.id)
    noteListEl.append(btn)
  }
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
    copyBookToManuscriptBtn.disabled = busy
    deleteNoteBtn.disabled = !activeNote || busy
  } else {
    rebindSourceForm.hidden = true
  }
  if (!book || !activeNote) {
    editorBody.hidden = true
    emptyEditor.hidden = false
    emptyMessage.textContent = book ? '点击「新建」在这本笔记本中写入笔记。' : '新建或选择一本笔记本开始写作。'
    return
  }
  emptyEditor.hidden = true
  editorBody.hidden = false
  noteIdTag.textContent = activeNote.isNew ? '保存后分配编号' : activeNote.id
  noteChars.textContent = `${activeNote.body.length.toLocaleString('zh-CN')} 字`
  noteUpdated.textContent = activeNote.updatedAt
    ? new Date(activeNote.updatedAt).toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
    : ''
  if (document.activeElement !== noteTitle) noteTitle.value = activeNote.title
  if (document.activeElement !== noteBody) noteBody.value = activeNote.body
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
    deleteManuscriptBtn.disabled = busy
    renderCoverPicker(ms.coverColor)
  }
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
  renderNotes()
  renderEditor()
  renderManuscripts()
  renderVolumes()
  renderManuscriptEditor()
  saveBtn.disabled = busy || !hasDirty()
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
      revision = part.revision
      notes = list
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
    return { id: meta.id, title: meta.title || '', body, updatedAt: meta.updatedAt || '', digest: meta.digest, isNew: false }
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
        title: ms.title || '',
        author: ms.author || '',
        summary: ms.summary || '',
        coverColor: ms.coverColor || 'qingliu',
        sourceBookId: ms.sourceBookId || null,
        hasLastPublished: !!ms.hasLastPublished,
        lastPublishedVersion: ms.lastPublishedVersion || null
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

async function refreshOutside(bookId = selectedBookId, noteId = selectedNoteId) {
  if (!busy && !hasDirty()) return reloadAll(bookId, noteId)
  const open = selectedBookId
  try {
    await fetchBooks()
    await fetchManuscripts()
    if (open && open === selectedBookId && books.some(b => b.id === open)) await fetchBookNotes(open)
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
  const known = selectedBookId === reference.id && (!reference.itemId || notes.some(n => n.id === reference.itemId))
  if (!known) return setStatus('找不到这条笔记，它可能已被删除', 'error')
  if (!reference.span || activeNote?.id !== reference.itemId) return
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
  rebindSourceForm.hidden = true
  notes = []
  render()
  if (!bookId) return
  try {
    await fetchBookNotes(bookId)
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    const targetNote = (preferNoteId && notes.some(n => n.id === preferNoteId)) ? preferNoteId : (notes[0]?.id || null)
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
  setStatus('正在读取笔记…')
  render()
  try {
    const loaded = await fetchNoteBody(selectedBookId, noteId)
    if (seq !== loadSeq || window.Longe.signal.aborted) return
    if (hasDirty() && activeNote) { selectedNoteId = activeNote.id; render(); return }
    activeNote = loaded
    setStatus('已保存', 'ok')
    render()
  } catch (err) {
    if (seq !== loadSeq) return
    selectedNoteId = activeNote?.id ?? null
    setStatus(explain(err), 'error')
    render()
  }
}

async function selectManuscript(manuscriptId, preferVolumeId = null) {
  const seq = ++loadSeq
  selectedManuscriptId = manuscriptId
  selectedVolumeId = null
  activeManuscript = null
  activeVolume = null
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
  setStatus('正在加载…')
  try {
    await fetchBooks()
    await fetchManuscripts()
    if (seq !== loadSeq || window.Longe.signal.aborted) return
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
    activeNote = null
    notes = []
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
    if (noteDirty && activeNote && selectedBookId) {
      const { title: typedTitle, body } = activeNote
      const saved = await sendNote(activeNote, typedTitle.slice(0, 120) || '无标题', body)
      const typedOn = activeNote.title !== typedTitle || activeNote.body !== body
      activeNote = { id: saved.id, title: typedOn ? activeNote.title : saved.title, body: activeNote.body,
        updatedAt: saved.updatedAt, digest: saved.digest, isNew: false }
      selectedNoteId = saved.id
      noteDirty = typedOn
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
      renderParagraphList(caret)
    }
    if (hasDirty()) setStatus('有修改未保存', 'dirty')
    else setStatus('已保存', 'ok')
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
}

msAuthorInput.oninput = () => {
  if (!activeManuscript) return
  activeManuscript.author = msAuthorInput.value.slice(0, 64)
  manuscriptDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
}

msSummaryInput.oninput = () => {
  if (!activeManuscript) return
  activeManuscript.summary = msSummaryInput.value.slice(0, 1000)
  manuscriptDirty = true
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
}

volumeTitleInput.oninput = () => {
  if (!activeVolume) return
  activeVolume.title = volumeTitleInput.value.slice(0, 120)
  volumeDirty = true
  setStatus('有修改未保存', 'dirty')
  renderVolumes()
  saveBtn.disabled = busy
}

newNoteBtn.onclick = async () => {
  if (!currentBook() || !await settled()) return
  const draftId = 'draft_' + Date.now()
  activeNote = { id: draftId, title: '新笔记', body: '', updatedAt: '', isNew: true }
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
  saveBtn.disabled = busy
}

noteBody.oninput = () => {
  if (!activeNote) return
  activeNote.body = noteBody.value
  noteDirty = true
  noteChars.textContent = `${activeNote.body.length.toLocaleString('zh-CN')} 字`
  setStatus('有修改未保存', 'dirty')
  saveBtn.disabled = busy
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

window.addEventListener('longe:workspace', ({ detail }) => {
  if (detail?.preferences?.theme) document.documentElement.dataset.theme = detail.preferences.theme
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
    refreshOutside(match ? match[1] : selectedBookId, match ? match[2] : selectedNoteId)
  }
  if (detail?.reference?.kind === 'note') openPointer(detail.reference)
})

window.Longe.signal.addEventListener('abort', () => {
  for (const elNode of document.querySelectorAll('button, input, textarea')) elNode.disabled = true
  setStatus('应用已停止或版本已变化', 'error')
})

async function syncExternalChanges() {
  if (busy || hasDirty() || window.Longe.checking || window.Longe.signal.aborted) return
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

window.Longe.ready()
// R-38: a copy on trial has no worker to ask; worker trial runs separately on the Host.
if (!window.Longe.checking) reloadAll()
