// D-42, S-45 to S-49, R-23. Otty-inspired user terminals embedded inside the trusted Project Right Sidebar.
// This module lives exclusively in the trusted Host document: no sandboxed application frame can reach the
// panel, its stream or the window credential, and none of its text enters a conversation.
// Program output (including OSC 7 cwd & OSC 133 command markers) is strictly display-only.
import { backdropClose, commandMenu, picker, switcher } from './controls.js'

const messages = {
  NO_FOLDER: '未能定位终端目录，请重试。',
  NO_SHELL: '没有找到可用的 shell。',
  TERMINAL_LIMIT: '终端数量已达上限，请先关闭不用的标签。已退出的也计入数量。',
  TERMINAL_FAILED: '终端没能启动，请稍后重试。',
  TERMINAL_GONE: '这个终端已经关闭。',
  TERMINAL_ENDED: '这个 shell 已经退出。',
  TERMINAL_READONLY: '另一个窗口正在使用这个终端。',
  TERMINAL_WINDOW: '连接刚刚中断，请重试。',
  INPUT_FULL: '命令还没有读取之前的输入，这次键入没有送达。',
  OFFLINE: '与宿主失去连接，刚才的键入可能没有送达。',
  UNAUTHORIZED: '连接已结束，请从桌面重新打开。',
  STALE: '目的地已改变，请重新核对。',
  NO_ROUTE: '这个模型不能用于终端补全。',
  NO_CREDENTIAL: '请先为这个提供方保存密钥。',
  BAD_PATH: '请选择普通文件夹。'
}
const issues = {
  REVOKED: '提供方、凭据或工作台已改变，模型补全已关闭。请重新确认。',
  TIMEOUT: '上次请求超时。',
  AUTH: '凭据验证失败。',
  FORBIDDEN: '账户无权使用此服务或模型。',
  RATE_LIMIT: '服务限流。',
  SERVER: '模型服务暂不可用。',
  TRANSPORT: '无法连接到服务。',
  TRUNCATED: '回复过长，已丢弃。',
  MODEL: '没有找到这个模型。'
}
const explain = code => messages[code] || issues[code] || '这次操作未能确认，请重试。'

// Harmonized with DESIGN.md: Light (宣纸清琉 H=85) & Dark (月夜青墨 H=240).
const palettes = {
  light: {
    background: '#faf8f5', foreground: '#1a1813', cursor: '#a22626', cursorAccent: '#faf8f5',
    selectionBackground: 'rgba(162, 38, 38, 0.16)',
    black: '#1a1813', red: '#a22626', green: '#14693d', yellow: '#8a5100',
    blue: '#26538d', magenta: '#7a3b7e', cyan: '#19626b', white: '#5b5852',
    brightBlack: '#78746c', brightRed: '#c23b2b', brightGreen: '#1e7d4b', brightYellow: '#9e6208',
    brightBlue: '#3366a8', brightMagenta: '#924b97', brightCyan: '#227680', brightWhite: '#2b2924'
  },
  dark: {
    background: '#0c1116', foreground: '#e5eaee', cursor: '#f38d84', cursorAccent: '#0c1116',
    selectionBackground: 'rgba(243, 141, 132, 0.24)',
    black: '#1c242c', red: '#f38d84', green: '#77cd97', yellow: '#e8b966',
    blue: '#7eb2f0', magenta: '#cca0e0', cyan: '#74c6d0', white: '#cfd6dc',
    brightBlack: '#737c82', brightRed: '#f7a49c', brightGreen: '#90d8aa', brightYellow: '#f0ca84',
    brightBlue: '#9bc4f5', brightMagenta: '#dbb9eb', brightCyan: '#92d6de', brightWhite: '#f4f7fa'
  }
}

const limits = { cols: 500, rows: 200 }
const MAX_BLOCKS = 400
const READING = 1.45 // Row height for command output.
const mac = /Mac/.test(navigator.platform)
const base64 = bytes => {
  let text = ''
  for (let i = 0; i < bytes.length; i += 8192) text += String.fromCharCode(...bytes.subarray(i, i + 8192))
  return btoa(text)
}
const bytesOf = text => Uint8Array.from(atob(text), c => c.charCodeAt(0))
const folderName = path => !path ? '~' : path === '/' ? '/' : path.split('/').filter(Boolean).at(-1) || '/'
// What a program prints may try to look like something else: no control or direction-changing characters.
const plain = text => String(text || '').replace(/[\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/g, ' ').trim()
const sanitizeText = text => plain(text).slice(0, 240)

/** R-23. The line the shell itself reported, exactly as typed, or null. Only such a line may be run again. */
function reportedLine(payload, mark) {
  const at = payload.indexOf(';')
  if (!mark || payload.slice(0, at) !== mark) return null
  try {
    const line = decodeURIComponent(payload.slice(at + 1))
    return line.trim() && !/[\x00-\x08\x0b-\x1f\x7f-\x9f]/.test(line) ? line : null
  } catch { return null }
}

function formatDuration(ms) {
  if (ms == null || !Number.isFinite(ms) || ms < 0) return ''
  if (ms < 1000) return Math.round(ms) + ' ms'
  const sec = ms / 1000
  if (sec < 60) return (Number.isInteger(sec) || sec >= 10 ? Math.floor(sec) : sec.toFixed(1)) + ' s'
  const m = Math.floor(sec / 60), s = Math.floor(sec % 60)
  return m + ' m ' + String(s).padStart(2, '0') + ' s'
}

function parseOsc7(data) {
  if (typeof data !== 'string') return null
  const stripped = data.replace(/^file:\/\/[^/]*/i, '')
  if (!stripped.startsWith('/')) return null
  try { return plain(decodeURIComponent(stripped)) }
  catch { return plain(stripped) }
}

function shortCwd(cwd, root, home) {
  if (!cwd) return '~'
  if (root && cwd === root) return folderName(root)
  if (root && cwd.startsWith(root + '/')) return folderName(root) + '/' + cwd.slice(root.length + 1)
  if (home && cwd === home) return '~'
  if (home && cwd.startsWith(home + '/')) return '~/' + cwd.slice(home.length + 1)
  return cwd
}

export function createTerminals({ container, api, stream, context, linkProject, node, button, icon, namedIcon, onTabsChange, onCreated }) {
  const root = node('div', null, 'ottyTerminal')
  const badge = node('div', null, 'modelBadge'), badgeText = node('span')
  badge.setAttribute('role', 'status')
  badge.hidden = true
  badge.append(badgeText, button('关闭', () => model({ action: 'disable' })))

  const status = node('div', null, 'terminalStatus')
  status.setAttribute('role', 'status')
  status.hidden = true

  const stage = node('div', null, 'ottyStage')
  const screens = node('div', null, 'terminalScreens')

  // Otty 30px sticky header overlay
  const sticky = node('div', null, 'ottySticky')
  sticky.hidden = true
  const stickyDot = node('span', null, 'ottyStickyDot')
  const stickyCmd = node('span', null, 'ottyStickyCmd')
  const stickyLines = node('span', null, 'ottyStickyLines')
  const stickyExit = node('span', null, 'ottyStickyExit')
  const stickyDur = node('span', null, 'ottyStickyDur')
  const stickyJump = namedIcon('chevron-up', '回到命令开头', () => jumpToSticky())
  const stickyMore = namedIcon('more', '命令块操作', () => openStickyMenu())
  sticky.append(stickyDot, stickyCmd, stickyLines, stickyExit, stickyDur, stickyJump, stickyMore)
  sticky.addEventListener('wheel', e => {
    const view = views.get(selected)
    if (!view || !e.deltaY) return
    const step = e.deltaMode === 1 ? e.deltaY : e.deltaY / Math.max(1, view.box.clientHeight / view.term.rows)
    view.term.scrollLines(Math.trunc(step) || Math.sign(step))
  }, { passive: true })

  // Otty inline search bar
  const searchBar = node('div', null, 'ottySearch')
  searchBar.hidden = true
  const searchInput = node('input')
  searchInput.type = 'text'
  searchInput.placeholder = '在终端中查找…'
  searchInput.setAttribute('aria-label', '在终端中查找')
  searchInput.autocomplete = 'off'
  searchInput.spellcheck = false
  const searchCount = node('span', '', 'ottySearchCount')
  const searchCase = button('Aa', () => { caseSensitive = !caseSensitive; searchCase.setAttribute('aria-pressed', String(caseSensitive)); runSearch(0) })
  searchCase.title = '区分大小写'
  searchCase.setAttribute('aria-pressed', 'false')
  const searchPrev = namedIcon('chevron-up', '上一个匹配', () => stepSearch(-1))
  const searchNext = namedIcon('chevron-down', '下一个匹配', () => stepSearch(1))
  const searchClose = namedIcon('close', '关闭查找', () => toggleSearch(false))
  searchBar.append(searchInput, searchCount, searchCase, searchPrev, searchNext, searchClose)
  stage.append(sticky, searchBar, screens)

  // Otty 30px bottom status bar (div avoids shell.css dialog footer margin/wrap rules)
  const bar = node('div', null, 'ottyStatusBar')
  const barLeft = node('div', null, 'ottyBarLeft')
  const barRight = node('div', null, 'ottyBarRight')
  const targetDot = node('span', null, 'ottyTargetDot')
  targetDot.setAttribute('aria-hidden', 'true')
  const shellBtn = button(null, () => openShellMenu(), 'ottyShellBtn')
  shellBtn.setAttribute('aria-haspopup', 'menu')
  shellBtn.title = '选择 shell 新建终端'
  const shellLabel = node('span', 'zsh')
  shellBtn.append(shellLabel, icon('chevron-down'))
  const cwdEl = node('span', '~', 'ottyCwd')
  const linkBtn = button('关联项目目录', () => linkProject?.(), 'ottyLinkBtn')
  linkBtn.hidden = true
  barLeft.append(targetDot, shellBtn, cwdEl, linkBtn)

  const blockNav = node('div', null, 'ottyBlockNav')
  blockNav.hidden = true
  const blockCount = node('span', null, 'ottyBlockCount'), blockAt = node('span')
  blockCount.append(node('span', '命令', 'ottyBlockWord'), blockAt)
  const prevBlockBtn = namedIcon('chevron-up', '上一条命令 (Ctrl+Shift+↑)', () => stepBlock(-1))
  prevBlockBtn.className = 'ottyBarBtn'
  const nextBlockBtn = namedIcon('chevron-down', '下一条命令 (Ctrl+Shift+↓)', () => stepBlock(1))
  nextBlockBtn.className = 'ottyBarBtn'
  blockNav.append(blockCount, prevBlockBtn, nextBlockBtn)

  const outcomeBtn = button(null, () => openLastBlockMenu(), 'ottyOutcome')
  outcomeBtn.hidden = true
  outcomeBtn.title = '最近命令块操作'

  const searchBtn = namedIcon('search', '查找 (' + (mac ? '⌘F' : 'Ctrl+Shift+F') + ')', () => toggleSearch(searchBar.hidden))
  searchBtn.className = 'ottyBarBtn'
  const clearBtn = namedIcon('clear', '清屏', () => clearActive())
  clearBtn.className = 'ottyBarBtn'
  const assistButton = button(null, () => {}, 'ottyAssistBtn')
  assistButton.setAttribute('popovertarget', 'terminalAssist')
  assistButton.append(icon('sparkle'), node('span', '自动补全'))
  // Narrow panels keep only the icon.
  assistButton.title = '自动补全'
  assistButton.setAttribute('aria-label', '自动补全')

  barRight.append(blockNav, outcomeBtn, searchBtn, clearBtn, assistButton)
  bar.append(barLeft, barRight)

  // Popover inside panel so dark theme cascades automatically
  const panel = node('div')
  panel.id = 'terminalAssist'
  panel.popover = 'auto'
  panel.setAttribute('role', 'dialog')
  panel.setAttribute('aria-label', '自动补全')

  root.append(badge, status, stage, bar, panel)
  container.replaceChildren(root)

  // Runtime state: explicit streamPhase ('idle' | 'loading' | 'connecting' | 'connected' | 'reconnecting' | 'ended')
  // and consentState ('idle' | 'offering' | 'open').
  const views = new Map()
  const claiming = new Set()
  const readyWaiters = new Set()
  const viewWaiters = new Map()
  let streamPhase = 'idle', activeReader = null, reconnectTimer = 0
  let consentState = 'idle', assistQueue = Promise.resolve()
  let client, selected, available = false, told = false, readyPromise = null
  let info, assist, notice = '', dark = false, fontSize = 13, libraries, retry = 0, checking = false, again = false
  let tickTimer = null, stickyBlock = null, stickyRaf = 0
  let searchMatches = [], searchIndex = -1, caseSensitive = false
  const isEnded = () => streamPhase === 'ended'
  const isFollowing = () => streamPhase !== 'idle' && streamPhase !== 'ended'

  function wakeReadyWaiters() {
    for (const fn of [...readyWaiters]) fn()
    readyWaiters.clear()
  }
  function wakeViewWaiters(id) {
    const set = viewWaiters.get(id)
    if (!set) return
    viewWaiters.delete(id)
    for (const fn of [...set]) fn()
  }
  function clearViewBlocks(view) {
    for (const b of view.blocks) {
      try { b.deco?.dispose() } catch {}
      try { b.promptMarker?.dispose() } catch {}
      try { b.outputMarker?.dispose() } catch {}
      try { b.endMarker?.dispose() } catch {}
    }
    view.blocks = []
    view.activeBlock = null
    view.lastFinishedBlock = null
    view.selectedBlockId = null
    try { view.lastPromptMarker?.dispose() } catch {}
    view.lastPromptMarker = null
    view.pendingLine = null
  }
  function disposeView(id, view) {
    view.disposed = true
    clearTimeout(view.resizing)
    view.resizing = 0
    view.queue = []
    claiming.delete(id)
    clearViewBlocks(view)
    view.term.dispose()
    view.box.remove()
    views.delete(id)
    if (selected === id) {
      selected = undefined
      stickyBlock = null
      sticky.hidden = true
      searchMatches = []
      searchIndex = -1
      searchCount.textContent = ''
    }
  }

  const say = text => { notice = text || ''; render() }
  const fail = e => say(explain(e?.code))

  const load = () => libraries ??= (async () => {
    if (!document.querySelector('link[href="/vendor/xterm/xterm.css"]')) {
      const sheet = document.createElement('link')
      sheet.rel = 'stylesheet'
      sheet.href = '/vendor/xterm/xterm.css'
      await new Promise(done => { sheet.onload = sheet.onerror = done; document.head.append(sheet) })
    }
    const [{ Terminal }, { FitAddon }] = await Promise.all([
      import('/vendor/xterm/xterm.mjs'),
      import('/vendor/xterm/addon-fit.mjs')
    ])
    return { Terminal, FitAddon }
  })().catch(e => { libraries = undefined; throw e })

  const theme = () => ({ ...palettes[dark ? 'dark' : 'light'] })

  function ensureTicker() {
    const anyRunning = !isEnded() && [...views.values()].some(v => v.activeBlock && v.info.state === 'running')
    if (anyRunning && !tickTimer) {
      tickTimer = setInterval(() => {
        const view = views.get(selected)
        if (view) { renderSticky(view); renderBar(view) }
      }, 500)
    } else if (!anyRunning && tickTimer) {
      clearInterval(tickTimer)
      tickTimer = null
    }
  }

  function emitTabs() {
    onTabsChange?.([...views.values()].map(v => v.info))
  }

  // One NDJSON stream carries every terminal in this Host process.
  async function follow() {
    if (streamPhase !== 'idle') return
    streamPhase = 'loading'
    let Terminal, FitAddon
    try {
      ({ Terminal, FitAddon } = await load())
    } catch {
      if (streamPhase === 'loading') streamPhase = 'idle'
      wakeReadyWaiters()
      return
    }
    if (isEnded()) { wakeReadyWaiters(); return }
    try {
      while (!isEnded()) {
        streamPhase = 'connecting'
        try {
          const response = await stream('terminal/follow')
          if (isEnded()) break
          if (response.status === 401) { streamPhase = 'ended'; break }
          if (!response.ok) throw Error()
          streamPhase = 'connected'
          const reader = response.body.pipeThrough(new TextDecoderStream()).getReader()
          activeReader = reader
          let rest = ''
          try {
            for (;;) {
              const { done, value } = await reader.read()
              if (done || isEnded()) break
              const lines = (rest + value).split('\n')
              rest = lines.pop()
              for (const line of lines) {
                if (isEnded()) break
                await accept(JSON.parse(line), Terminal, FitAddon)
              }
            }
          } finally {
            if (activeReader === reader) activeReader = null
            reader.cancel().catch(() => {})
          }
        } catch { /* Stream closed; reconnect with backoff without replaying input. */ }
        client = undefined
        told = false
        claiming.clear()
        render()
        if (isEnded()) break
        streamPhase = 'reconnecting'
        await new Promise(done => {
          reconnectTimer = setTimeout(() => { reconnectTimer = 0; done() }, Math.min(5000, 400 * 2 ** retry++))
        })
      }
    } finally {
      if (!isEnded()) streamPhase = 'idle'
      wakeReadyWaiters()
      for (const id of [...viewWaiters.keys()]) wakeViewWaiters(id)
      ensureTicker()
      render()
    }
  }

  async function accept(frame, Terminal, FitAddon) {
    if (isEnded()) return
    if (frame.kind === 'hello') {
      client = frame.client
      retry = 0
      told = false
      for (const view of views.values()) view.queue = []
    } else if (frame.kind === 'state') {
      assist = frame.assist
      const live = new Set(frame.terminals.map(t => t.id))
      for (const [id, view] of [...views]) if (!live.has(id)) {
        disposeView(id, view)
      }
      for (const item of frame.terminals) {
        if (!views.has(item.id)) create(item, Terminal, FitAddon)
        const view = views.get(item.id)
        view.info = item
        view.term.options.disableStdin = item.control !== client
        if (item.state === 'exited' && view.activeBlock) {
          finishBlock(view, item.exitCode)
        }
        wakeViewWaiters(item.id)
      }
      told = true
      wakeReadyWaiters()
      emitTabs()
      ensureTicker()
      settle()
      render()
    } else if (frame.kind === 'data') {
      const view = views.get(frame.id)
      if (!view || view.disposed) return
      const resetGen = frame.reset ? ++view.resetGen : view.resetGen
      if (frame.reset) {
        clearViewBlocks(view)
        view.term.reset()
        view.term.resize(frame.cols, frame.rows)
        view.replaying = frame.replay
        if (view.id === selected) {
          searchMatches = []
          searchIndex = -1
          searchCount.textContent = ''
        }
      }
      view.waiting += 1
      const written = new Promise(done => view.term.write(bytesOf(frame.data), () => {
        view.waiting -= 1
        if (view.disposed) { done(); return }
        if (frame.reset && resetGen === view.resetGen) {
          view.replaying = false
          fit(view)
        }
        if (view.id === selected) scheduleSticky()
        done()
      }))
      if (view.waiting > 16) await written
    }
  }

  function extractPromptCommand(term, promptMarker) {
    try {
      const lineIdx = promptMarker?.line ?? (term.buffer.active.baseY + term.buffer.active.cursorY)
      const raw = term.buffer.active.getLine(lineIdx)?.translateToString(true) || ''
      const stripped = raw.replace(/^.*?[$%#>❯➜]\s*/, '').trim()
      return sanitizeText(stripped)
    } catch { return '' }
  }

  function startBlock(view) {
    // Some shells send their own markers beside ours. One command is one block.
    if (view.activeBlock) {
      if (!view.activeBlock.line && view.pendingLine) Object.assign(view.activeBlock, { line: view.pendingLine, cmd: sanitizeText(view.pendingLine) })
      view.pendingLine = null
      return
    }
    const { term } = view
    const promptMarker = (view.lastPromptMarker && !view.lastPromptMarker.isDisposed)
      ? view.lastPromptMarker
      : term.registerMarker(0)
    const outputMarker = term.registerMarker(0)
    const line = view.pendingLine
    const cmd = line ? sanitizeText(line) : extractPromptCommand(term, promptMarker) || '命令'
    view.pendingLine = null
    let deco = null
    try {
      if (promptMarker && !promptMarker.isDisposed && typeof term.registerDecoration === 'function') {
        deco = term.registerDecoration({ marker: promptMarker, width: 1 })
        if (deco) {
          deco.onRender(el => {
            el.classList.add('ottyGutterMark')
            el.dataset.status = block.status
            block.decoEl = el
          })
        }
      }
    } catch { /* decoration optional */ }
    const block = {
      id: ++view.blockSeq,
      cmd,
      line, // Null unless the shell reported it. Never run or copy the label instead.
      cwd: view.cwd,
      promptMarker,
      outputMarker,
      endMarker: null,
      endColumn: 0,
      // A replay shows what ran before. When it ran is not known, so no duration is shown.
      startedAt: view.replaying ? null : Date.now(),
      finishedAt: null,
      durationMs: null,
      status: 'running',
      exitCode: null,
      deco,
      decoEl: null
    }
    view.blocks.push(block)
    while (view.blocks.length > MAX_BLOCKS) {
      const dropped = view.blocks.shift()
      try { dropped.deco?.dispose() } catch {}
      try { dropped.promptMarker?.dispose() } catch {}
      try { dropped.outputMarker?.dispose() } catch {}
      try { dropped.endMarker?.dispose() } catch {}
    }
    view.activeBlock = block
    ensureTicker()
    emitTabs()
    render()
  }

  function finishBlock(view, exitCode) {
    const block = view.activeBlock
    if (block) {
      block.exitCode = Number.isInteger(exitCode) ? exitCode : null
      block.status = block.exitCode === null ? 'ended' : block.exitCode === 0 ? 'success' : 'failed'
      block.finishedAt = Date.now()
      block.durationMs = block.startedAt === null || view.replaying ? null : Math.max(0, block.finishedAt - block.startedAt)
      try {
        block.endMarker = view.term.registerMarker(0)
        block.endColumn = view.term.buffer.active.cursorX
      } catch {}
      if (block.decoEl) block.decoEl.dataset.status = block.status
      view.lastFinishedBlock = block
      view.activeBlock = null
    }
    ensureTicker()
    emitTabs()
    render()
  }

  function create(item, Terminal, FitAddon) {
    const term = new Terminal({
      fontFamily: 'ui-monospace,SFMono-Regular,Menlo,Consolas,"DejaVu Sans Mono","Liberation Mono","Noto Sans Mono","PingFang SC","Microsoft YaHei","Noto Sans CJK SC",monospace',
      fontSize,
      lineHeight: READING,
      cursorBlink: !matchMedia('(prefers-reduced-motion: reduce)').matches,
      scrollback: 5000,
      minimumContrastRatio: 4.5,
      allowProposedApi: true, // Decorations: the outcome mark beside each command.
      cols: item.cols,
      rows: item.rows,
      theme: theme(),
      // R-23 / S-49: printed links never navigate anywhere.
      linkHandler: { activate() {} }
    })
    const addon = new FitAddon(), box = node('div', null, 'terminalScreen')
    term.loadAddon(addon)
    box.hidden = true
    screens.append(box)
    const view = {
      id: item.id, info: item, term, addon, box,
      queue: [], waiting: 0, replaying: false, disposed: false, resetGen: 0, resizing: 0,
      cwd: item.folder,
      blockSeq: 0, blocks: [], activeBlock: null, lastFinishedBlock: null,
      selectedBlockId: null, lastPromptMarker: null, pendingLine: null
    }
    views.set(item.id, view)
    term.open(box)
    // Frames drawn by full-screen programs only join at the natural row height.
    term.buffer.onBufferChange(({ type: kind }) => requestAnimationFrame(() => {
      if (views.get(view.id) !== view) return
      term.options.lineHeight = kind === 'alternate' ? 1 : READING
      fit(view)
    }))
    term.textarea.setAttribute('aria-label', '终端 ' + tabLabel(view) + '，按 Control 加反引号切换')
    const send = bytes => { if (!view.replaying && view.info.control === client) type(view, bytes) }
    term.onData(text => send(new TextEncoder().encode(text)))
    term.onBinary(text => send(Uint8Array.from(text, c => c.charCodeAt(0))))

    // OSC 7: live working directory (display-only, R-23).
    term.parser.registerOscHandler(7, data => {
      const next = parseOsc7(data)
      if (next && next !== view.cwd) {
        view.cwd = next
        emitTabs()
        if (view.id === selected) renderBar(view)
      }
      return true
    })

    // OSC 133: prompt & command block boundaries (display-only, R-23).
    term.parser.registerOscHandler(133, data => {
      const sep = data.indexOf(';')
      const mark = sep < 0 ? data : data.slice(0, sep)
      const payload = sep < 0 ? '' : data.slice(sep + 1)
      if (mark === 'A') {
        // A new prompt without a reported end, for example after an inner shell was left.
        if (view.activeBlock) finishBlock(view, null)
        try { view.lastPromptMarker = term.registerMarker(0) } catch {}
      } else if (mark === 'L') {
        view.pendingLine = reportedLine(payload, view.info.mark)
      } else if (mark === 'C') {
        startBlock(view)
      } else if (mark === 'D') {
        finishBlock(view, parseInt(payload, 10))
      }
      return true
    })

    term.onScroll(() => { if (view.id === selected) scheduleSticky() })

    // Right-click Otty context menu
    box.addEventListener('contextmenu', e => {
      e.preventDefault()
      openPaneContextMenu(view, e)
    })

    term.attachCustomKeyEventHandler(event => {
      if (event.ctrlKey && !event.metaKey && !event.altKey && event.code === 'Backquote') return false
      if (event.type === 'keydown') {
        // ⌘F on macOS, Ctrl+Shift+F elsewhere: plain Ctrl+F belongs to the shell and to programs such as vim.
        if ((mac ? event.metaKey && !event.ctrlKey && !event.shiftKey : event.ctrlKey && event.shiftKey && !event.metaKey) && !event.altKey && event.code === 'KeyF') {
          event.preventDefault()
          toggleSearch(true)
          return false
        }
        // Ctrl+Shift+ArrowUp / ArrowDown: Otty command block navigation
        if (event.ctrlKey && event.shiftKey && !event.altKey && (event.code === 'ArrowUp' || event.code === 'ArrowDown')) {
          event.preventDefault()
          stepBlock(event.code === 'ArrowUp' ? -1 : 1)
          return false
        }
        if (!mac && event.ctrlKey && event.shiftKey && !event.altKey && event.code === 'KeyC') {
          if (term.hasSelection()) {
            event.preventDefault()
            navigator.clipboard.writeText(term.getSelection()).catch(() => {})
          }
          return false
        }
      }
      return !(!mac && event.ctrlKey && event.shiftKey && event.code === 'KeyV')
    })
  }

  function blockAtClientY(view, clientY) {
    const rowsEl = view.box.querySelector('.xterm-rows')
    if (!rowsEl || !view.blocks.length) return null
    const r = rowsEl.getBoundingClientRect()
    const rowCount = view.term.rows || 24
    const rowOffset = Math.max(0, Math.min(rowCount - 1, Math.floor((clientY - r.top) / Math.max(1, r.height / rowCount))))
    const absLine = view.term.buffer.active.viewportY + rowOffset
    for (let i = view.blocks.length - 1; i >= 0; i--) {
      const b = view.blocks[i]
      const start = b.promptMarker?.line ?? -1
      const end = b.endMarker && !b.endMarker.isDisposed ? b.endMarker.line - 1 : (view.term.buffer.active.baseY + view.term.buffer.active.cursorY)
      if (start >= 0 && absLine >= start && absLine <= Math.max(start, end)) return b
    }
    return null
  }

  function readBlockOutput(view, block) {
    const buf = view.term.buffer.active
    const start = Math.max(0, (block.outputMarker?.line ?? block.promptMarker?.line ?? 0))
    const finished = block.endMarker && !block.endMarker.isDisposed
    const end = Math.min(buf.length - 1, finished ? block.endMarker.line : buf.baseY + buf.cursorY)
    const lines = []
    for (let y = start; y <= end; y++) {
      const line = buf.getLine(y)
      // The next prompt is drawn where the output ended. Only what came before that point is output.
      if (!line || (finished && y === end && !block.endColumn)) continue
      const text = finished && y === end ? line.translateToString(true, 0, block.endColumn) : line.translateToString(true)
      if (line.isWrapped && lines.length) lines[lines.length - 1] += text
      else lines.push(text)
    }
    while (lines.length && !lines.at(-1).trim()) lines.pop()
    return lines.join('\n')
  }

  function copyUserText(text) {
    if (!text) return
    navigator.clipboard.writeText(text).catch(() => {})
  }

  // R-23. Typing again what the shell reported, whole. The first two keys (end of line, then delete to
  // the start) clear a half-typed line, which would otherwise become part of the command.
  const canRun = (view, block) => !!block?.line && view.info.control === client && view.info.state === 'running' && !view.activeBlock
  function rerunBlock(view, block) {
    if (!view || !canRun(view, block)) return
    const keys = text => type(view, new TextEncoder().encode(text))
    keys('\x05\x15')
    view.term.paste(block.line)
    keys('\r')
    view.term.scrollToBottom()
    view.term.focus()
  }

  const ownWorkspace = () => ({ workspace: context?.()?.workspace || null })
  function blockRows(view, block) {
    const rows = []
    if (block.line) rows.push(['复制命令', () => copyUserText(block.line)])
    rows.push(['复制输出', () => copyUserText(readBlockOutput(view, block))])
    if (canRun(view, block)) rows.push(['重新运行', () => rerunBlock(view, block)])
    if (block.promptMarker && !block.promptMarker.isDisposed) {
      rows.push(['跳到命令开头', () => { view.term.scrollToLine(block.promptMarker.line); view.term.focus() }])
    }
    return rows
  }

  function openPaneContextMenu(view, event) {
    const block = blockAtClientY(view, event.clientY)
    const anchor = node('span')
    anchor.style.cssText = `position:fixed;left:${event.clientX}px;top:${event.clientY}px;width:1px;height:1px;pointer-events:none`
    document.body.append(anchor)
    const rows = []
    if (view.term.hasSelection()) {
      rows.push(['复制选中内容', () => copyUserText(view.term.getSelection())])
    }
    rows.push(['粘贴', async () => {
      try {
        const text = await navigator.clipboard.readText()
        // Through the emulator, so that several pasted lines wait for Enter as they do with the keyboard.
        if (text && view.info.control === client && view.info.state === 'running') {
          view.term.paste(text)
          view.term.focus()
        }
      } catch { /* clipboard unavailable */ }
    }])
    if (block) {
      rows.push(null, ...blockRows(view, block))
    }
    rows.push(null)
    rows.push(['查找…', () => toggleSearch(true)])
    rows.push(['清屏', () => clearActive()])
    rows.push(['新建终端', () => open(ownWorkspace())])
    commandMenu(anchor, rows, 'start')
    setTimeout(() => anchor.remove(), 0)
  }

  function openBlockActions(trigger, view, block) {
    if (!view || !block) return
    commandMenu(trigger, blockRows(view, block), 'end')
  }

  function jumpToSticky() {
    const view = views.get(selected)
    if (!view || !stickyBlock?.promptMarker || stickyBlock.promptMarker.isDisposed) return
    view.term.scrollToLine(stickyBlock.promptMarker.line)
    view.term.focus()
    scheduleSticky()
  }

  function openStickyMenu() {
    openBlockActions(stickyMore, views.get(selected), stickyBlock)
  }

  function openLastBlockMenu() {
    const view = views.get(selected)
    openBlockActions(outcomeBtn, view, view?.activeBlock || view?.lastFinishedBlock)
  }

  function openShellMenu() {
    const shells = info?.shells || []
    if (!shells.length) return
    commandMenu(shellBtn, shells.map(s => [
      s.name + (s.path === (info?.shell || shells[0]?.path) ? '（默认）' : ''),
      () => open({ shell: s.path, ...ownWorkspace() })
    ]), 'start')
  }

  function stepBlock(delta) {
    const view = views.get(selected)
    if (!view || !view.blocks.length) return
    const list = view.blocks.filter(b => b.promptMarker && !b.promptMarker.isDisposed)
    if (!list.length) return
    const idx = list.findIndex(b => b.id === view.selectedBlockId)
    let nextIdx
    if (idx < 0) nextIdx = delta < 0 ? list.length - 1 : 0
    else nextIdx = Math.max(0, Math.min(list.length - 1, idx + delta))
    const target = list[nextIdx]
    view.selectedBlockId = target.id
    view.term.scrollToLine(Math.max(0, target.promptMarker.line))
    renderBar(view)
    scheduleSticky()
  }

  function clearActive() {
    const view = views.get(selected)
    if (!view) return
    const running = view.activeBlock
    view.term.clear()
    for (const block of view.blocks) if (block !== running) block.deco?.dispose()
    view.blocks = running ? [running] : []
    view.lastFinishedBlock = null
    view.selectedBlockId = null
    if (running) {
      // The command goes on. Its lines above are gone, so what follows starts here.
      running.promptMarker = running.outputMarker = view.term.registerMarker(0)
    } else {
      view.lastPromptMarker = view.term.registerMarker(0)
      // Ask the shell to draw its prompt again. Never type into a program that is running.
      if (view.info.control === client && view.info.state === 'running') type(view, new Uint8Array([12]))
    }
    renderSticky(view)
    renderBar(view)
    view.term.focus()
  }

  // Otty inline search over xterm buffer
  function toggleSearch(show) {
    searchBar.hidden = !show
    if (show) {
      searchInput.focus()
      searchInput.select()
      if (searchInput.value) runSearch(0)
    } else {
      searchMatches = []
      searchIndex = -1
      searchCount.textContent = ''
      views.get(selected)?.term.clearSelection()
      views.get(selected)?.term.focus()
    }
  }
  // Wide characters take two columns, so a position in the text is not a column on the screen.
  function columnsOf(line) {
    const at = []
    for (let x = 0; x < line.length; x++) {
      const cell = line.getCell(x)
      if (!cell || !cell.getWidth()) continue
      for (let n = cell.getChars().length || 1; n > 0; n--) at.push(x)
      at.next = x + cell.getWidth()
    }
    return at
  }
  function runSearch(dir = 0, from = -1) {
    const view = views.get(selected)
    const raw = searchInput.value
    searchMatches = []
    searchIndex = -1
    if (!view || !raw) {
      searchCount.textContent = ''
      view?.term.clearSelection()
      return
    }
    // Folding one character at a time keeps the text as long as it was.
    const fold = text => caseSensitive ? text : text.replace(/\p{Lu}/gu, c => { const low = c.toLowerCase(); return low.length === c.length ? low : c })
    const needle = fold(raw)
    const buf = view.term.buffer.active
    for (let y = 0; y < buf.length; y++) {
      const line = buf.getLine(y), hay = fold(line?.translateToString(true) || '')
      let at = 0, columns
      while ((at = hay.indexOf(needle, at)) >= 0) {
        columns ??= columnsOf(line)
        const first = columns[at] ?? at, last = columns[at + needle.length] ?? columns.next ?? at + needle.length
        searchMatches.push({ line: y, col: first, len: Math.max(1, last - first) })
        at += needle.length
        if (searchMatches.length >= 2000) break
      }
      if (searchMatches.length >= 2000) break
    }
    if (!searchMatches.length) {
      searchCount.textContent = '0 / 0'
      view.term.clearSelection()
      return
    }
    searchIndex = from < 0 ? (dir < 0 ? searchMatches.length - 1 : 0)
      : (from + dir + searchMatches.length) % searchMatches.length
    focusSearchHit()
  }
  // Output may have arrived since the last look, so every step reads the screen again.
  const stepSearch = delta => runSearch(delta, searchIndex)
  function focusSearchHit() {
    const view = views.get(selected), hit = searchMatches[searchIndex]
    if (!view || !hit) return
    view.term.scrollToLine(Math.max(0, hit.line - Math.floor(view.term.rows / 3)))
    view.term.select(hit.col, hit.line, hit.len)
    searchCount.textContent = (searchIndex + 1) + ' / ' + searchMatches.length
  }
  searchInput.oninput = () => runSearch(0)
  searchInput.onkeydown = e => {
    if (e.isComposing) return
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); toggleSearch(false) }
    else if (e.key === 'Enter') { e.preventDefault(); stepSearch(e.shiftKey ? -1 : 1) }
  }

  function scheduleSticky() {
    if (stickyRaf) return
    stickyRaf = requestAnimationFrame(() => {
      stickyRaf = 0
      renderSticky(views.get(selected))
    })
  }

  function renderSticky(view) {
    if (!view || view.box.hidden || view.term.buffer.active.type === 'alternate' || !view.blocks.length) {
      stickyBlock = null
      sticky.hidden = true
      return
    }
    const buf = view.term.buffer.active
    const viewportY = buf.viewportY
    let candidate = null
    for (let i = view.blocks.length - 1; i >= 0; i--) {
      const b = view.blocks[i]
      if (!b.promptMarker || b.promptMarker.isDisposed) continue
      const start = b.promptMarker.line
      const end = b.endMarker && !b.endMarker.isDisposed ? b.endMarker.line - 1 : (buf.baseY + buf.cursorY)
      if (start < viewportY && end >= viewportY) {
        candidate = b
        break
      }
    }
    if (!candidate) {
      stickyBlock = null
      sticky.hidden = true
      return
    }
    stickyBlock = candidate
    sticky.hidden = false
    stickyDot.dataset.status = candidate.status
    stickyCmd.textContent = candidate.cmd
    stickyCmd.title = candidate.cmd
    const above = Math.max(1, viewportY - candidate.promptMarker.line)
    stickyLines.textContent = above + ' 行在上方'
    if (candidate.status === 'failed' && candidate.exitCode != null) {
      stickyExit.hidden = false
      stickyExit.textContent = 'exit ' + candidate.exitCode
    } else {
      stickyExit.hidden = true
    }
    stickyDur.textContent = formatDuration(elapsedOf(candidate))
  }

  // A running command shows its time from the first full second, in step with the half-second redraw.
  function elapsedOf(block) {
    if (block.status !== 'running') return block.durationMs
    const ms = block.startedAt === null ? 0 : Date.now() - block.startedAt
    return ms < 1000 ? null : Math.floor(ms / 1000) * 1000
  }

  function renderBar(view) {
    const ctx = context?.()
    if (!view) {
      targetDot.dataset.state = 'exited'
      shellLabel.textContent = info?.shells?.[0]?.name || 'shell'
      cwdEl.textContent = '~'
      cwdEl.title = ''
      linkBtn.hidden = true
      blockNav.hidden = true
      outcomeBtn.hidden = true
      return
    }
    const exited = view.info.state !== 'running'
    const ro = !exited && view.info.control && view.info.control !== client
    targetDot.dataset.state = exited ? (view.info.exitCode ? 'failed' : 'exited') : ro ? 'readonly' : 'running'
    shellLabel.textContent = view.info.shell
    const cwdText = shortCwd(view.cwd || view.info.folder, view.info.fallbackHome ? null : view.info.folder, info?.home)
    cwdEl.textContent = cwdText
    cwdEl.title = view.cwd || view.info.folder || ''
    linkBtn.hidden = !(view.info.fallbackHome && ctx?.bound && !ctx?.folderKnown)

    const validBlocks = view.blocks.filter(b => b.promptMarker && !b.promptMarker.isDisposed)
    blockNav.hidden = !validBlocks.length
    if (validBlocks.length) {
      const idx = validBlocks.findIndex(b => b.id === view.selectedBlockId)
      blockAt.textContent = (idx >= 0 ? idx + 1 : validBlocks.length) + '/' + validBlocks.length
    }
    const latest = view.activeBlock || view.lastFinishedBlock
    if (latest) {
      outcomeBtn.hidden = false
      outcomeBtn.dataset.status = latest.status
      const label = { running: '运行中', failed: '✕ exit ' + latest.exitCode, success: '✓', ended: '已结束' }[latest.status]
      outcomeBtn.textContent = [label, latest.status === 'failed' ? '' : formatDuration(elapsedOf(latest))].filter(Boolean).join(' ')
    } else {
      outcomeBtn.hidden = true
    }
    assistButton.dataset.model = assist?.label ? 'on' : 'off'
  }

  // Serialized keystroke transport keeps key order deterministic.
  async function type(view, bytes) {
    if (view.disposed || isEnded()) return
    for (let i = 0; i < bytes.length; i += 32768) view.queue.push(bytes.subarray(i, i + 32768))
    if (view.sending) return
    view.sending = true
    try {
      while (view.queue.length && client && !view.disposed && !isEnded()) {
        let size = 0, count = 0
        while (count < view.queue.length && size + view.queue[count].length <= 32768) size += view.queue[count++].length
        const data = new Uint8Array(size)
        let at = 0
        for (const part of view.queue.splice(0, count)) { data.set(part, at); at += part.length }
        await api('terminal/input', { client, id: view.id, data: base64(data) })
        if (notice) say('')
      }
    } catch (e) {
      view.queue = []
      if (!view.disposed && !isEnded()) fail(e)
    } finally { view.sending = false }
  }

  function fit(view) {
    if (!view || view.disposed || view.box.hidden || !view.box.clientWidth || !view.box.clientHeight || view.replaying) return
    const { info: meta, term } = view
    if (meta.control !== client || meta.state !== 'running') {
      if (term.cols !== meta.cols || term.rows !== meta.rows) term.resize(meta.cols, meta.rows)
      return
    }
    const size = view.addon.proposeDimensions()
    if (!size || !size.cols || !size.rows) return
    const cols = Math.max(2, Math.min(size.cols, limits.cols)), rows = Math.max(1, Math.min(size.rows, limits.rows))
    if (term.cols !== cols || term.rows !== rows) term.resize(cols, rows)
    if (meta.cols === cols && meta.rows === rows) return
    clearTimeout(view.resizing)
    view.resizing = setTimeout(() => {
      view.resizing = 0
      if (!view.disposed && !isEnded() && view.info.control === client && client) {
        api('terminal/resize', { client, id: view.id, cols, rows }).catch(() => {})
      }
    }, 60)
  }

  function settle() {
    if (isEnded()) return
    const view = views.get(selected)
    if (!view) return
    fit(view)
    if (!container.hidden && client && !document.hidden && view.info.state === 'running' && !view.info.control && !claiming.has(view.id)) {
      claim(view, false)
    }
  }
  const claim = (view, force) => {
    if (!client || isEnded() || view.disposed) return Promise.resolve()
    if (!force && claiming.has(view.id)) return Promise.resolve()
    claiming.add(view.id)
    return api('terminal/claim', { client, id: view.id, force })
      .catch(fail)
      .finally(() => claiming.delete(view.id))
  }

  function select(id, focus = true) {
    // Every change of any terminal selects the current one again. Only a real change ends a search.
    if (selected !== id && !searchBar.hidden) toggleSearch(false)
    selected = id
    for (const view of views.values()) view.box.hidden = view.id !== id
    render()
    settle()
    const target = views.get(id)
    if (focus && target) target.term.focus()
  }

  function waitUntilReady(timeoutMs = 5000) {
    if (told && client) return Promise.resolve()
    if (isEnded()) return Promise.resolve()
    return new Promise(resolve => {
      let timer = 0
      const finish = () => {
        clearTimeout(timer)
        readyWaiters.delete(finish)
        resolve()
      }
      readyWaiters.add(finish)
      timer = setTimeout(finish, timeoutMs)
    })
  }

  function waitForView(id, timeoutMs = 2000) {
    if (views.has(id) || isEnded()) return Promise.resolve()
    return new Promise(resolve => {
      let timer = 0
      const finish = () => {
        clearTimeout(timer)
        const set = viewWaiters.get(id)
        if (set) {
          set.delete(finish)
          if (!set.size) viewWaiters.delete(id)
        }
        resolve()
      }
      let set = viewWaiters.get(id)
      if (!set) { set = new Set(); viewWaiters.set(id, set) }
      set.add(finish)
      timer = setTimeout(finish, timeoutMs)
    })
  }

  async function ready() {
    if (told && client) return
    if (isEnded()) throw { code: 'UNAUTHORIZED' }
    if (readyPromise) return readyPromise
    readyPromise = (async () => {
      await load()
      info = await api('terminal')
      assist = info.assist
      const ctx = context?.()
      if (ctx?.lease) {
        await api('terminal/model', { action: 'resume', key: ctx.lease.key, generation: ctx.lease.generation, token: ctx.lease.token })
          .then(value => { assist = value }).catch(() => {})
      }
      follow()
      await waitUntilReady(5000)
      if (!client) throw { code: isEnded() ? 'UNAUTHORIZED' : 'OFFLINE' }
    })().finally(() => { readyPromise = null })
    return readyPromise
  }

  const guess = () => ({
    cols: Math.max(20, Math.min(limits.cols, Math.floor((Math.max(300, container.clientWidth) - 24) / 7.83))),
    rows: Math.max(8, Math.min(limits.rows, Math.floor((Math.max(240, container.clientHeight) - 64) / 18.85)))
  })

  // D-42: Always open directly in current project root (or user home ~ when unbound) — NEVER prompt for a folder!
  async function open(options = {}) {
    notice = ''
    try {
      if (!client) await ready()
      const ctx = context?.()
      const project = options.folder ? null : (ctx?.lease ? { ...ctx.lease, session: ctx.session || '' } : null)
      const workspace = options.workspace !== undefined ? options.workspace : (ctx?.workspace || null)
      const created = await api('terminal/open', {
        client,
        shell: options.shell || null,
        folder: options.folder || null,
        project,
        workspace,
        ...guess()
      })
      if (options.shell && info) info.shell = options.shell
      await waitForView(created.id, 2000)
      // The panel decides whether this project is still the one on screen.
      if (views.has(created.id)) onCreated?.(created)
      return created
    } catch (e) {
      fail(e)
      return null
    }
  }

  async function close(id) {
    try { await api('terminal/close', { id }) }
    catch (e) { if (e.code !== 'TERMINAL_GONE') fail(e) }
  }

  function tabLabel(view) {
    const base = view.info.fallbackHome ? '~ · ' + view.info.shell : folderName(view.info.folder) + ' · ' + view.info.shell
    const siblings = [...views.values()].filter(v => (v.info.workspace || '') === (view.info.workspace || '') &&
      (v.info.fallbackHome ? '~ · ' + v.info.shell : folderName(v.info.folder) + ' · ' + v.info.shell) === base)
    return siblings.length > 1 ? base + ' ' + (siblings.indexOf(view) + 1) : base
  }

  function dotStateOf(view) {
    if (view.info.state !== 'running') return view.info.exitCode ? 'failed' : 'exited'
    if (view.info.control && view.info.control !== client) return 'readonly'
    return 'running'
  }

  function render() {
    const view = views.get(selected)
    const on = !!assist?.label
    badge.hidden = !on
    badgeText.textContent = on ? '模型补全发往 ' + assist.destination : ''
    badgeText.title = badgeText.textContent

    const parts = []
    if (isEnded()) parts.push(node('span', messages.UNAUTHORIZED))
    else if (isFollowing() && !client) parts.push(node('span', '连接中断，正在重连。屏幕是断开前的内容。'))
    else if (view?.info.state === 'exited') {
      parts.push(
        node('span', 'shell 已退出，退出码 ' + (view.info.exitCode ?? '未知') + '。'),
        button('重启终端', () => open({ workspace: view.info.workspace || null }), 'secondary')
      )
    } else if (view && view.info.control && view.info.control !== client) {
      parts.push(
        node('span', '另一个窗口正在使用，这里只能看。'),
        button('接管输入', () => claim(view, true), 'secondary')
      )
    }
    if (notice) parts.push(node('span', notice, 'terminalProblem'))
    const text = parts.map(p => p.textContent).join('|')
    if (status.dataset.text !== text) {
      status.dataset.text = text
      status.replaceChildren(...parts)
      queueMicrotask(() => fit(views.get(selected)))
    }
    status.hidden = !parts.length
    renderSticky(view)
    renderBar(view)
    renderAssist()
  }

  // S-47, S-48. Custom controls.js switches (zero native checkbox / select).
  function assistRow(text, hint, checked, onchange) {
    const line = node('div', null, 'assistRow')
    const words = node('span', null, 'assistWords')
    words.append(node('b', text), node('small', hint))
    const sw = switcher(text, checked, onchange)
    line.append(words, sw)
    return line
  }

  let assistDrawn = ''
  function enqueueSources(next) {
    const run = async () => {
      const base = assist || { history: true, completion: true }
      const value = await api('terminal/sources', { history: base.history, completion: base.completion, ...next })
      assist = value
      assistDrawn = ''
      render()
      return value
    }
    const op = assistQueue.then(run, run)
    assistQueue = op.catch(() => {})
    return op
  }
  function renderAssist() {
    if (!assist || assistDrawn === JSON.stringify(assist)) return
    assistDrawn = JSON.stringify(assist)
    const save = next => enqueueSources(next).catch(fail)
    const remote = node('div', null, 'assistModel'), on = !!assist.label
    remote.append(
      node('b', '模型补全'),
      node('small', on ? '已开启。发往 ' + assist.destination : '已关闭。本机没有建议时，把正在输入的这一行发给你选的模型。')
    )
    if (assist.issue) remote.append(node('small', issues[assist.issue] || '上次请求没有结果。', 'assistIssue'))
    remote.append(on
      ? button('关闭模型补全', () => model({ action: 'disable' }), 'secondary')
      : button('开启…', () => { panel.hidePopover(); return consent() }, 'secondary'))
    panel.replaceChildren(
      node('h2', '自动补全'),
      assistRow('历史', '以前运行过的命令', assist.history, value => save({ history: value })),
      assistRow('命令与路径', '本机的命令、参数和文件名', assist.completion, value => save({ completion: value })),
      remote,
      node('p', '→ 接受整条，' + (mac ? 'Option+→' : 'Ctrl+→') + ' 接受一个词。灰字只在 zsh 里出现，bash 和 fish 用 Ctrl+G 取一次模型补全。改动从下一个提示符起生效。')
    )
  }

  const model = body => api('terminal/model', body).then(value => {
    if (value.history !== undefined) { assist = value; render() }
    return value
  }).catch(e => { fail(e); throw e })

  async function recheck() {
    again = true
    if (checking) return
    checking = true
    try {
      while (again && !isEnded() && assist?.label) {
        again = false
        try {
          const value = await api('terminal/model', { action: 'check' })
          if (value.history !== undefined) { assist = value; render() }
        } catch { /* silent background recheck */ }
      }
    } finally {
      checking = false
    }
  }

  // R-10. Trusted model consent sheet using custom controls.js picker.
  async function consent(returnFocus = null) {
    if (consentState !== 'idle' || isEnded()) return false
    const ctx = context?.()
    if (!ctx?.lease) { say('请先打开 Agent 工作台。'); return false }
    consentState = 'offering'
    const lease = { key: ctx.lease.key, generation: ctx.lease.generation, token: ctx.lease.token }
    let offer
    try { offer = await model({ action: 'offer', ...lease }) }
    catch { consentState = 'idle'; return false }
    if (isEnded()) { consentState = 'idle'; return false }
    consentState = 'open'
    return new Promise(resolveConsent => {
    const sheet = node('dialog', null, 'ownerSheet'), body = node('div', null, 'ownerBody'), foot = node('div', null, 'ownerActions')
    const title = node('h2', '开启模型补全'), barHead = node('div', null, 'ownerRow ownerBar'), problem = node('p', null, 'ownerProblem')
    title.id = 'suggestHeading'
    sheet.setAttribute('aria-labelledby', title.id)
    problem.hidden = true
    problem.setAttribute('role', 'alert')
    let left = false
    const leave = (changed = false) => {
      if (left) return
      left = true
      consentState = 'idle'
      if (sheet.open) sheet.close()
      sheet.remove()
      if (returnFocus && document.contains(returnFocus)) {
        try { returnFocus.focus({ preventScroll: true }) } catch {}
      } else {
        views.get(selected)?.term.focus()
      }
      resolveConsent(changed)
    }
    const cancel = button('取消', () => leave(false), 'secondary')
    barHead.append(title)
    foot.append(cancel)
    sheet.oncancel = event => { event.preventDefault(); leave(false) }
    sheet.addEventListener('close', () => leave(false))
    backdropClose(sheet, () => leave(false))
    if (!offer.models.length) {
      body.append(node('p', '还没有可用的模型。请先在「设置 → 模型提供方」里添加提供方并保存密钥。'))
    } else {
      const box = node('div', null, 'ownerField')
      box.append(node('span', '用于补全的模型'))
      const options = offer.models.map(item => ({
        value: item.id,
        label: item.label + (item.key === 'missing' ? '（未保存密钥）' : ''),
        hint: item.destination
      }))
      const chosen = () => offer.models.find(m => m.id === selectModel.value) || offer.models[0]
      const where = node('div', null, 'ownerItem'), address = node('strong')
      where.append(node('span', '发往'), address)
      const selectModel = picker('用于补全的模型', options, {
        value: offer.models.some(m => m.id === offer.default) ? offer.default : offer.models[0].id,
        onchange: () => { address.textContent = chosen().destination }
      })
      box.append(selectModel)
      address.textContent = chosen().destination
      const agree = button('确认开启', () => {}, 'primary')
      agree.onclick = async event => {
        if (!event.isTrusted) return
        agree.disabled = true
        try {
          const value = await api('terminal/model', { action: 'enable', ...lease, model: chosen().id, destination: chosen().destination })
          assist = value
          render()
          leave(true)
        } catch (e) {
          problem.textContent = explain(e.code)
          problem.hidden = false
          agree.disabled = false
        }
      }
      body.append(
        box, where,
        node('p', '历史、命令和路径都没有建议时，你停下键入，正在输入的这一行就会发送。发送后无法收回。'),
        node('p', '这一行里如果写着密码或密钥，也会一起发送。终端的输出、目录和历史不发送，命令要求输入密码时不发送。'),
        node('p', '对所有终端标签生效，与会话的模型授权无关。确认后一直开启，重启 Longe 也不变。你关闭它，或者提供方、密钥、工作台有改动时才停止。')
      )
      foot.append(agree)
    }
    sheet.append(barHead, body, problem, foot)
    document.body.append(sheet)
    sheet.showModal()
    cancel.focus()
    })
  }

  new ResizeObserver(() => fit(views.get(selected))).observe(screens)
  document.addEventListener('visibilitychange', settle)
  addEventListener('focus', settle)

  return {
    open,
    select,
    close,
    ensureFollowed() {
      if (isEnded() || !available) return Promise.resolve()
      if (told && client) return Promise.resolve()
      return ready().catch(() => {})
    },
    renewStream() {
      // R-68: cancel the current NDJSON reader so the follow loop reconnects immediately with the renewed token.
      retry = 0
      if (isEnded() || !activeReader) return
      activeReader.cancel().catch(() => {})
    },
    get activeId() { return selected },
    refit() {
      fit(views.get(selected))
    },
    setFontSize(next) {
      const clamped = Math.max(12, Math.min(16, Math.round(Number(next) || 13)))
      if (fontSize === clamped) return
      fontSize = clamped
      requestAnimationFrame(() => {
        for (const view of views.values()) {
          view.term.options.fontSize = fontSize
          fit(view)
        }
      })
    },
    async readConfig() {
      const latest = await api('terminal')
      info = latest
      assist = latest.assist
      assistDrawn = ''
      render()
      return latest
    },
    async setShell(shellPath) {
      const result = await api('terminal/shell', { shell: shellPath || null })
      if (info) info = { ...info, shell: result.shell, shells: result.shells }
      return result
    },
    setSources(next) { return enqueueSources(next) },
    configureModel(returnFocus = null) { return consent(returnFocus) },
    disableModel() { return model({ action: 'disable' }) },
    list(workspaceKey) {
      return [...views.values()]
        .filter(v => workspaceKey === undefined || (v.info.workspace || null) === (workspaceKey || null))
        .map(v => ({
          id: v.id,
          workspace: v.info.workspace || null,
          label: tabLabel(v),
          fullTitle: (v.cwd || v.info.folder) + ' · ' + v.info.shell + (v.info.state === 'exited' ? ' · 已退出 ' + (v.info.exitCode ?? '—') : ''),
          dotState: dotStateOf(v),
          info: v.info
        }))
    },
    sync({ usable, connected, isDark, stopped }) {
      available = usable
      if (stopped && !isEnded()) {
        streamPhase = 'ended'
        clearTimeout(reconnectTimer)
        reconnectTimer = 0
        clearInterval(tickTimer)
        tickTimer = null
        cancelAnimationFrame(stickyRaf)
        stickyRaf = 0
        claiming.clear()
        activeReader?.cancel().catch(() => {})
        activeReader = null
        wakeReadyWaiters()
        for (const id of [...viewWaiters.keys()]) wakeViewWaiters(id)
      }
      if (dark !== isDark) {
        dark = isDark
        requestAnimationFrame(() => { for (const view of views.values()) view.term.options.theme = theme() })
      }
      render()
      if (connected && !isEnded()) recheck()
    }
  }
}
