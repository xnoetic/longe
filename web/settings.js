// D-67. Cindy-inspired full-screen Settings page in the trusted Host document.
// Organizes general, appearance & layout, model providers, usage & quota, terminal,
// shortcuts, application management, built-in help, and runtime/about into one searchable hub
// without ever unmounting active application iframes or running terminals.
import { closePopup, node, picker, searchBox, switcher } from './controls.js'
import { handleEmbeddedEscape, isEmbeddedHelpOpen, mountEmbeddedHelp, syncHelpPractice, unmountEmbeddedHelp } from './help.js'
import { mountCentre } from './models.js'
import { openUsage } from './usage.js'
import { LEVELS, RESUMED, cause, checkedAt, detailedSize, explain, size } from './storage.js'

const mac = /Mac|iPhone|iPad/.test(navigator.platform)
const MOD = mac ? '⌘' : 'Ctrl'
const ALT = mac ? '⌥' : 'Alt'
const SHIFT = mac ? '⇧' : 'Shift'

const TABS = [
  { id: 'general', label: '通用', icon: 'settings', group: 0 },
  { id: 'appearance', label: '外观与布局', icon: 'palette', group: 0 },
  { id: 'providers', label: '模型提供方', icon: 'models', group: 1, wide: true, fill: true },
  { id: 'usage', label: '用量与额度', icon: 'usage', group: 1, wide: true, fill: true },
  { id: 'terminal', label: '终端', icon: 'terminal', group: 1 },
  { id: 'shortcuts', label: '快捷键', icon: 'keyboard', group: 1 },
  { id: 'apps', label: '应用管理', icon: 'apps', group: 2 },
  { id: 'help', label: '帮助与教程', icon: 'help', group: 2, wide: true, fill: true, flush: true },
  { id: 'about', label: '运行状态与关于', icon: 'info', group: 2 }
]

const TAB_MAP = Object.fromEntries(TABS.map(t => [t.id, t]))

const SEARCH_CATALOG = [
  { id: 'send-shortcut', tab: 'general', title: '发送消息快捷键', section: '消息与输入', keywords: 'enter send 换行 发送 快捷键 回车 ⌘' },
  { id: 'rail-grouping', tab: 'general', title: '会话分组方式', section: '会话列表', keywords: '项目 项目树 单列表 分组 侧栏' },
  { id: 'rail-sorting', tab: 'general', title: '会话排序方式', section: '会话列表', keywords: '排序 最近更新 创建时间 手动 拖动' },
  { id: 'rail-archive', tab: 'general', title: '已归档会话显示', section: '会话列表', keywords: '归档 隐藏 显示 筛选' },
  { id: 'guard-repeated-call', tab: 'general', title: '同调用同结果退化守卫阈值', section: '高级设置 · 回合退化守卫', keywords: '高级 退化 守卫 空转 重复调用 20 loop guard repeated' },
  { id: 'guard-reasoning-span', tab: 'general', title: '推理逐字复读跨度阈值', section: '高级设置 · 回合退化守卫', keywords: '高级 退化 守卫 推理 复读 4000 reasoning loop' },
  { id: 'guard-runaway-args', tab: 'general', title: '工具参数失控尾部窗口', section: '高级设置 · 回合退化守卫', keywords: '高级 退化 守卫 参数 失控 重复 16384 runaway args' },
  { id: 'stream-idle-timeout', tab: 'general', title: '流式基础静默超时（秒）', section: '高级设置 · 流式静默看门狗', keywords: '高级 流式 静默 看门狗 超时 60 推理 240 stream idle watchdog timeout' },
  { id: 'stream-absolute-timeout', tab: 'general', title: '单次流式后备上限（分钟）', section: '高级设置 · 流式静默看门狗', keywords: '高级 流式 后备 上限 60 分钟 长回答 stream absolute timeout' },
  { id: 'theme-mode', tab: 'appearance', title: '主题模式（浅色 / 深色 / 跟随系统）', section: '主题模式', keywords: '深色 浅色 暗黑 夜间 日间 跟随系统 宣纸清琉 月夜青墨 dark light system theme' },
  { id: 'show-landscape', tab: 'appearance', title: '二十四节气画景', section: '二十四节气画景', keywords: '节气 山水 背景 壁纸 画景 转盘 wallpaper season' },
  { id: 'show-solar-term-name', tab: 'appearance', title: '显示节气名称', section: '二十四节气画景', keywords: '左上角 二十四节气 节气名称 转盘 solar term' },
  { id: 'solar-dial', tab: 'appearance', title: '打开节气转盘', section: '二十四节气画景', keywords: '节气 转盘 预览 演示' },
  { id: 'desk-style', tab: 'appearance', title: '案头的样式', section: '案头', keywords: '案头 样式 漆案 水面 笺纸 青石 竹简 desk' },
  { id: 'desk-hints', tab: 'appearance', title: '常做的事，提醒我留下来', section: '案头', keywords: '案头 提醒 常做 重复 留下 应用' },
  { id: 'chat-width', tab: 'appearance', title: '对话内容宽度', section: '工作区布局', keywords: '宽屏 标准 栏宽 居中 阅读 宽度 chat width' },
  { id: 'nav-position', tab: 'appearance', title: '项目与会话栏位置', section: '工作区布局', keywords: '侧栏 左侧 右侧 停靠 导航' },
  { id: 'side-position', tab: 'appearance', title: '辅助栏位置', section: '工作区布局', keywords: '辅助栏 并排 左侧 右侧 停靠' },
  { id: 'toggle-pages', tab: 'appearance', title: '显示顶栏页面标签', section: '工作区布局', keywords: '标签 页签 顶栏 tabs' },
  { id: 'focus-mode', tab: 'appearance', title: '专注模式（只看主区）', section: '工作区布局', keywords: '专注 只看主区 隐藏侧栏 focus' },
  { id: 'reset-layout', tab: 'appearance', title: '重置布局', section: '工作区布局', keywords: '重置 恢复默认 布局 宽度 reset' },
  { id: 'tab-providers', tab: 'providers', title: '模型提供方与智能路由', section: '模型提供方', keywords: '模型 提供方 密钥 api key openai anthropic deepseek 路由 provider model' },
  { id: 'tab-usage', tab: 'usage', title: '用量与额度总览', section: '用量与额度', keywords: '用量 额度 限额 余额 提醒 耗尽 账号 巡检 usage quota' },
  { id: 'terminal-shell', tab: 'terminal', title: '默认 Shell', section: '终端环境', keywords: '终端 shell zsh bash fish 命令行' },
  { id: 'terminal-font-size', tab: 'terminal', title: '终端字号', section: '终端环境', keywords: '终端 字号 字体 大小 font size' },
  { id: 'terminal-history', tab: 'terminal', title: '历史命令补全', section: '行内自动补全', keywords: '终端 自动补全 历史 命令' },
  { id: 'terminal-completion', tab: 'terminal', title: '命令与路径补全', section: '行内自动补全', keywords: '终端 自动补全 路径 文件名' },
  { id: 'terminal-model-assist', tab: 'terminal', title: '模型智能补全', section: '行内自动补全', keywords: '终端 模型 补全 ai 建议' },
  { id: 'tab-shortcuts', tab: 'shortcuts', title: '键盘快捷键速查', section: '快捷键', keywords: '快捷键 键盘 按键 组合键 shortcut keymap' },
  { id: 'tab-apps', tab: 'apps', title: '应用管理与签名包', section: '应用管理', keywords: '应用 管理 安装 卸载 停用 启用 重装 导出 随附 app package' },
  { id: 'wirings', tab: 'apps', title: '应用之间的接线', section: '应用管理', keywords: '接线 接口 提供方 使用方 撤回 更换 接替 确认 wiring' },
  { id: 'developer-mode', tab: 'apps', title: '开发者模式', section: '应用管理', keywords: '开发者 开发者模式 打包 本机开发者 试验接口 developer pack' },
  { id: 'help-cover', tab: 'help', helpTopic: 'cover', title: '帮助与教程简介', section: '帮助与教程', keywords: '帮助 教程 文档 说明书 指南 help tutorial manual' },
  { id: 'help-start', tab: 'help', helpTopic: 'start', title: '第一次使用 Longe', section: '帮助与教程', keywords: '入门 新手 安装 签名包 添加应用 start' },
  { id: 'help-agent', tab: 'help', helpTopic: 'agent', title: '使用 Longe Agent 工作台', section: '帮助与教程', keywords: '工作台 agent 权限 上下文 附件 技能' },
  { id: 'help-lesson', tab: 'help', helpTopic: 'lesson', title: '会议室练习与工作台实操', section: '帮助与教程', keywords: '教程 练习 会议室 语义设计 实操 间隔 lesson practice tutorial' },
  { id: 'about-host', tab: 'about', title: '关于 Longe Host', section: '关于', keywords: '版本 修订 关于 宿主 version about' },
  { id: 'storage', tab: 'about', title: '存储健康', section: '存储健康', keywords: '磁盘 硬盘 空间 存储 已满 写满 暂停 重新检查 disk storage' },
  { id: 'storage-cleanup', tab: 'about', title: '存储清理与体检', section: '存储清理与体检', keywords: '清理 磁盘 空间 产物 缓存 释放 体检 自动回收 cleanup audit artifacts' },
  { id: 'rearview', tab: 'about', title: '倒后镜诊断快照', section: '倒后镜诊断快照', keywords: '倒后镜 足迹 诊断 导出 快照 排查 rearview freeze' },
  { id: 'about-runtime', tab: 'about', title: '运行状态与宿主服务', section: '运行状态', keywords: '运行状态 宿主 服务 插件 实例 刷新 健康 health runtime' }
]

const HOST_SERVICES = {
  DirectoryService: '应用运行记录',
  ILifecycleSupervisor: '生命周期监督',
  IBoundaryStateRegistry: '边界状态',
  RenderedComposition: '运行配置'
}

const APP_LABELS = {
  active: '已启用',
  disabled: '已停用',
  removed: '已卸载',
  fresh: '待安装',
  repair: '需修复',
  diagnostics: '只读'
}

function svgUse(name) {
  const ns = 'http://www.w3.org/2000/svg'
  const svg = document.createElementNS(ns, 'svg')
  svg.setAttribute('aria-hidden', 'true')
  const use = document.createElementNS(ns, 'use')
  use.setAttribute('href', '#i-' + name)
  svg.append(use)
  return svg
}

function segmented(label, options, value, onChange, idPrefix = '') {
  const wrap = node('div', null, 'spSeg')
  wrap.setAttribute('role', 'group')
  wrap.setAttribute('aria-label', label)
  if (idPrefix) wrap.id = idPrefix
  for (const opt of options) {
    const b = node('button', null)
    b.type = 'button'
    if (opt.id) b.id = opt.id
    if (opt.dataDock) b.dataset.dock = opt.dataDock
    if (opt.icon) b.append(svgUse(opt.icon))
    b.append(node('span', opt.label))
    b.setAttribute('aria-pressed', String(opt.value === value))
    if (opt.ariaLabel) b.setAttribute('aria-label', opt.ariaLabel)
    b.disabled = !!opt.disabled
    b.onclick = () => {
      if (opt.value === value || b.disabled) return
      onChange(opt.value)
    }
    wrap.append(b)
  }
  return wrap
}

function row({ id, title, hint, control, wrap = false, kv = false, compact = false }) {
  const cls = 'spRow' + (wrap ? ' spWrap' : '') + (kv ? ' spKv' : '') + (compact ? ' spCompact' : '')
  const el = node('div', null, cls)
  if (id) el.dataset.settingId = id
  const text = node('div', null, 'spRowText')
  text.append(node('span', title, 'spRowTitle'))
  if (hint) text.append(node('span', hint, 'spRowHint'))
  el.append(text)
  if (control) {
    const box = node('div', null, 'spRowControl')
    if (Array.isArray(control)) box.append(...control)
    else box.append(control)
    el.append(box)
  }
  return el
}

function section(title, content, { desc = '', action = null, count = null } = {}) {
  const sec = node('section', null, 'spSection')
  if (title || action) {
    const head = node('div', null, 'spSectionHead')
    if (title) {
      if (count !== null && count !== undefined) {
        const g = node('div', null, 'spSectionHeadTitle')
        g.append(node('h3', title), node('span', String(count), 'spCountBadge'))
        head.append(g)
      } else {
        head.append(node('h3', title))
      }
    }
    if (action) head.append(action)
    sec.append(head)
  }
  if (desc) sec.append(node('p', desc, 'spSectionDesc'))
  if (Array.isArray(content)) sec.append(...content)
  else sec.append(content)
  return sec
}

function card(...items) {
  const c = node('div', null, 'spCard')
  c.append(...items.filter(Boolean))
  return c
}

function pageHeader(title, desc, actions = []) {
  const head = node('header', null, 'spPageHeader')
  const group = node('div', null, 'spPageTitleGroup')
  group.append(node('h2', title))
  if (desc) group.append(node('p', desc))
  head.append(group)
  if (actions.length) {
    const box = node('div', null, 'spHeaderActions')
    box.append(...actions)
    head.append(box)
  }
  return head
}

function actionBtn(label, onclick, cls = 'secondary', glyph = null, id = null) {
  const b = node('button', null, cls)
  b.type = 'button'
  if (id) b.id = id
  if (glyph) b.append(svgUse(glyph))
  b.append(node('span', label))
  b.onclick = onclick
  return b
}

function themeThumbnail(mode) {
  const frame = node('span', null, 'spThemePreview')
  frame.setAttribute('aria-hidden', 'true')
  const makeHalf = cls => {
    const half = node('span', null, 'spThemeHalf ' + cls)
    const rail = node('span', null, 'spMiniRail')
    rail.append(node('span', null, 'spMiniDot'), node('span', null, 'spMiniLine l1'), node('span', null, 'spMiniLine l2'))
    const box = node('span', null, 'spMiniBox')
    box.append(node('span', null, 'spMiniSend'))
    half.append(rail, box)
    return half
  }
  if (mode === 'system') frame.append(makeHalf('splitLight'), makeHalf('splitDark'))
  else frame.append(makeHalf(mode))
  return frame
}

export function createSettingsPage(ctx) {
  const root = document.getElementById('settingsPage')
  const layoutEl = document.getElementById('layout')
  const narrowMedia = matchMedia('(max-width: 760px)')

  // Explicit page lifecycle ('closed' | 'open') and heavy mount slot ('none' | 'providers' | 'usage' | 'help').
  let isOpen = false
  let activeTab = 'general'
  let triggerEl = null
  let mobileNavOpen = false
  let appsFilter = 'installed'
  let appsSearch = ''
  let appsNotice = ''
  let appsNoticeBad = false
  const appsNoticeEl = node('p', '', 'spAppsNotice')
  appsNoticeEl.id = 'settingsAppsNotice'
  appsNoticeEl.setAttribute('role', 'status')
  const paintAppsNotice = () => {
    appsNoticeEl.textContent = appsNotice
    appsNoticeEl.className = 'spAppsNotice' + (appsNoticeBad ? ' bad' : '')
    appsNoticeEl.setAttribute('role', appsNoticeBad ? 'alert' : 'status')
    appsNoticeEl.hidden = !appsNotice
  }
  paintAppsNotice()
  let prefMessage = ''
  let prefMessageBad = false
  let savingPref = false
  let advancedOpen = false
  let advancedNotice = ''
  let advancedNoticeBad = false
  let highlightTimer = 0
  let jumpRaf = 0

  // Embedded heavy panels & cached data
  let providersHandle = null
  let providersLeaseKey = ''
  let pendingModelsSession = null // { resolve, focus } when opened from composer authority picker
  let usageHandle = null
  let usageLeaseKey = ''
  let terminalConfig = null
  let terminalLoading = false
  let terminalPending = 0
  let terminalQueue = Promise.resolve()
  let terminalEpoch = 0
  let terminalError = ''
  // Explicit /health/ready fetch phase ('idle' | 'loading' | 'loaded' | 'failed') prevents infinite retries.
  let healthInfo = null
  let healthPhase = 'idle'
  let runtimeReloading = false
  let usageSummary = null

  // Build static Cindy-style shell inside #settingsPage
  const sidebar = node('aside', null, 'spSidebar')
  sidebar.setAttribute('aria-label', '设置导航')

  const sidebarHead = node('div', null, 'spSidebarHead')
  const backBtn = node('button', null, 'icon')
  backBtn.type = 'button'
  backBtn.id = 'settingsBack'
  backBtn.setAttribute('aria-label', '返回')
  backBtn.title = '返回 (Esc)'
  backBtn.append(svgUse('back'))
  backBtn.onclick = e => close(e.detail === 0)

  const heading = node('h1', '设置')
  heading.id = 'settingsHeading'
  heading.tabIndex = -1
  // S-19, D-81. The full-screen page covers the 横栏, so it carries the developer-mode words itself,
  // beside its own title, at every width and in every category, and with the 横栏 shows and hides.
  const developerBadge = node('span', '开发者模式', 'modeBadge')
  developerBadge.id = 'settingsDeveloper'
  const syncDeveloperBadge = () => { developerBadge.hidden = !ctx.developerState().enabled }
  syncDeveloperBadge()

  const mobileNavBtn = node('button', null, 'spMobileNavBtn')
  mobileNavBtn.type = 'button'
  mobileNavBtn.setAttribute('aria-expanded', 'false')
  const mobileNavLabel = node('span', '设置 · 通用')
  mobileNavBtn.append(mobileNavLabel, svgUse('chevron-down'))
  mobileNavBtn.onclick = () => {
    mobileNavOpen = !mobileNavOpen
    syncMobileNav()
  }

  const mobileSearchBtn = node('button', null, 'icon spMobileSearchBtn')
  mobileSearchBtn.type = 'button'
  mobileSearchBtn.id = 'settingsMobileSearchBtn'
  mobileSearchBtn.setAttribute('aria-label', '搜索设置')
  mobileSearchBtn.title = '搜索设置'
  mobileSearchBtn.append(svgUse('search'))
  mobileSearchBtn.onclick = () => {
    mobileNavOpen = true
    syncMobileNav()
    searchWidget.item.focus({ preventScroll: true })
  }

  sidebarHead.append(backBtn, heading, developerBadge, mobileNavBtn, mobileSearchBtn)

  const sidebarBody = node('div', null, 'spSidebarBody')

  // Search box (Cindy SettingsSearchBox)
  const searchWrap = node('div', null, 'spSearchWrap')
  const searchResults = node('div', null, 'spSearchResults')
  searchResults.id = 'settingsSearchResults'
  searchResults.setAttribute('role', 'listbox')
  searchResults.setAttribute('aria-label', '设置搜索结果')
  searchResults.hidden = true

  let searchQuery = ''
  let searchMatches = []
  let searchIndex = 0

  const searchWidget = searchBox('搜索设置', term => {
    searchQuery = term
    searchIndex = 0
    renderSearchResults()
  })
  searchWidget.item.id = 'settingsSearch'
  searchWidget.item.setAttribute('role', 'combobox')
  searchWidget.item.setAttribute('aria-expanded', 'false')
  searchWidget.item.setAttribute('aria-autocomplete', 'list')
  searchWidget.item.setAttribute('aria-controls', searchResults.id)
  searchWidget.item.addEventListener('keydown', e => {
    if (e.isComposing) return
    if (!searchQuery) return
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      if (searchMatches.length) {
        searchIndex = (searchIndex + 1) % searchMatches.length
        paintSearchSelection()
      }
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      if (searchMatches.length) {
        searchIndex = (searchIndex - 1 + searchMatches.length) % searchMatches.length
        paintSearchSelection()
      }
    } else if (e.key === 'Enter' && searchMatches[searchIndex]) {
      e.preventDefault()
      jumpToSearchResult(searchMatches[searchIndex])
    } else if (e.key === 'Escape') {
      e.preventDefault()
      e.stopPropagation()
      clearSearch()
    }
  })
  searchWrap.append(searchWidget.box, searchResults)

  function clearSearch() {
    searchQuery = ''
    searchWidget.item.value = ''
    const clearBtn = searchWidget.box.querySelector('.uiIcon')
    if (clearBtn) clearBtn.hidden = true
    searchMatches = []
    searchIndex = 0
    searchResults.hidden = true
    searchWidget.item.setAttribute('aria-expanded', 'false')
    searchWidget.item.removeAttribute('aria-activedescendant')
  }

  function paintSearchSelection() {
    const items = [...searchResults.querySelectorAll('.spSearchItem')]
    items.forEach((btn, i) => {
      const selected = i === searchIndex
      btn.setAttribute('aria-selected', String(selected))
      if (selected) {
        searchWidget.item.setAttribute('aria-activedescendant', btn.id)
        btn.scrollIntoView({ block: 'nearest' })
      }
    })
  }

  function renderSearchResults() {
    if (!searchQuery) {
      searchResults.hidden = true
      searchWidget.item.setAttribute('aria-expanded', 'false')
      searchWidget.item.removeAttribute('aria-activedescendant')
      return
    }
    const tokens = searchQuery.split(/\s+/).filter(Boolean)
    searchMatches = SEARCH_CATALOG.filter(entry => {
      const tabLabel = TAB_MAP[entry.tab]?.label || ''
      const haystack = (entry.title + ' ' + entry.section + ' ' + tabLabel + ' ' + entry.keywords).toLocaleLowerCase()
      return tokens.every(tok => haystack.includes(tok))
    })
    searchResults.replaceChildren()
    if (!searchMatches.length) {
      searchResults.append(node('div', '没有匹配的设置项', 'spSearchEmpty'))
    } else {
      searchMatches.forEach((entry, i) => {
        const btn = node('button', null, 'spSearchItem')
        btn.type = 'button'
        btn.id = 'sp-search-item-' + entry.id
        btn.setAttribute('role', 'option')
        btn.setAttribute('aria-selected', String(i === searchIndex))
        const tabLabel = TAB_MAP[entry.tab]?.label || ''
        const meta = entry.section === tabLabel ? tabLabel : tabLabel + ' · ' + entry.section
        btn.append(node('span', entry.title), node('span', meta, 'spSearchMeta'))
        btn.onpointermove = () => {
          if (searchIndex !== i) {
            searchIndex = i
            paintSearchSelection()
          }
        }
        btn.onclick = () => jumpToSearchResult(entry)
        searchResults.append(btn)
      })
    }
    searchResults.hidden = false
    searchWidget.item.setAttribute('aria-expanded', 'true')
    if (searchMatches.length) paintSearchSelection()
  }

  function cancelPendingHighlight() {
    clearTimeout(highlightTimer)
    highlightTimer = 0
    cancelAnimationFrame(jumpRaf)
    jumpRaf = 0
  }

  function jumpToSearchResult(entry) {
    clearSearch()
    mobileNavOpen = false
    syncMobileNav()
    if (entry.tab === 'help') {
      selectTab('help', { helpTopic: entry.helpTopic || 'cover', focusHelp: true })
      return
    }
    selectTab(entry.tab)
    cancelPendingHighlight()
    jumpRaf = requestAnimationFrame(() => {
      jumpRaf = 0
      if (!isOpen || activeTab !== entry.tab) return
      const target = contentEl.querySelector(`[data-setting-id="${CSS.escape(entry.id)}"]`)
      if (!target) return
      const fold = target.closest('details')
      if (fold) {
        fold.open = true
        if (fold.classList.contains('spAdvancedFold')) advancedOpen = true
      }
      target.scrollIntoView({ block: 'center', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' })
      target.classList.add('spHighlight')
      clearTimeout(highlightTimer)
      highlightTimer = setTimeout(() => {
        highlightTimer = 0
        target.classList.remove('spHighlight')
      }, 1400)
      target.tabIndex = -1
      target.focus({ preventScroll: true })
    })
  }

  // Sidebar Nav List
  const nav = node('nav', null, 'spNav')
  nav.setAttribute('role', 'tablist')
  nav.setAttribute('aria-orientation', 'vertical')
  nav.setAttribute('aria-label', '设置分类')

  const navButtons = new Map()
  const navDots = new Map()
  let prevGroup = 0
  for (const tab of TABS) {
    if (tab.group !== prevGroup) {
      nav.append(node('hr', null, 'spNavDivider'))
      prevGroup = tab.group
    }
    const btn = node('button', null, 'spNavItem')
    btn.type = 'button'
    btn.id = 'settingsTab-' + tab.id
    btn.dataset.tab = tab.id
    btn.setAttribute('role', 'tab')
    btn.setAttribute('aria-selected', String(tab.id === activeTab))
    btn.append(svgUse(tab.icon), node('span', tab.label))
    if (tab.id === 'usage' || tab.id === 'apps' || tab.id === 'about') {
      const dot = node('span', null, 'spNavDot')
      dot.hidden = true
      dot.setAttribute('aria-hidden', 'true')
      btn.append(dot)
      navDots.set(tab.id, dot)
    }
    btn.onclick = () => {
      mobileNavOpen = false
      syncMobileNav()
      selectTab(tab.id, tab.id === 'help' ? { focusHelp: true } : {})
    }
    navButtons.set(tab.id, btn)
    nav.append(btn)
  }

  nav.addEventListener('keydown', e => {
    const keys = ['ArrowDown', 'ArrowUp', 'Home', 'End']
    if (!keys.includes(e.key)) return
    const items = [...navButtons.values()]
    const idx = items.indexOf(document.activeElement)
    if (idx < 0) return
    e.preventDefault()
    const nextIdx = e.key === 'Home' ? 0
      : e.key === 'End' ? items.length - 1
      : (idx + items.length + (e.key === 'ArrowDown' ? 1 : -1)) % items.length
    items[nextIdx].focus()
    selectTab(items[nextIdx].dataset.tab)
  })

  sidebarBody.append(searchWrap, nav)
  sidebar.append(sidebarHead, sidebarBody)

  // Right Content Area
  const mainEl = node('div', null, 'spMain')
  const contentEl = node('div', null, 'spContent')
  contentEl.setAttribute('role', 'tabpanel')
  mainEl.append(contentEl)

  root.replaceChildren(sidebar, mainEl)

  function syncMobileNav() {
    const compact = narrowMedia.matches
    sidebarBody.hidden = compact && !mobileNavOpen
    mobileNavBtn.setAttribute('aria-expanded', String(mobileNavOpen))
    mobileNavLabel.textContent = '设置 · ' + (TAB_MAP[activeTab]?.label || '')
  }
  narrowMedia.addEventListener('change', syncMobileNav)

  function updateNavBadges() {
    const uDot = navDots.get('usage')
    if (uDot) {
      const exhausted = usageSummary?.exhausted || 0
      const alerts = usageSummary?.alerts || 0
      const critical = usageSummary?.critical || 0
      if (exhausted > 0 || critical > 0) {
        uDot.className = 'spNavDot bad'
        uDot.hidden = false
      } else if (alerts > 0) {
        uDot.className = 'spNavDot warn'
        uDot.hidden = false
      } else {
        uDot.hidden = true
      }
    }
    const aDot = navDots.get('apps')
    if (aDot) {
      const pending = ctx.hasPendingApps?.()
      aDot.className = 'spNavDot warn'
      aDot.hidden = !pending
    }
    const aboutDot = navDots.get('about')
    if (aboutDot) {
      const overCap = !!storageOverview?.artifactsOverSoftCap
      aboutDot.className = 'spNavDot warn'
      aboutDot.hidden = !overCap
    }
  }

  function unmountHeavyTabs(keepTab = null) {
    if (keepTab !== 'providers' && providersHandle) {
      const h = providersHandle
      providersHandle = null
      providersLeaseKey = ''
      h.close(true)
    }
    if (keepTab !== 'usage' && usageHandle) {
      const h = usageHandle
      usageHandle = null
      usageLeaseKey = ''
      h.close()
    }
    if (keepTab !== 'help' && isEmbeddedHelpOpen()) {
      unmountEmbeddedHelp()
    }
  }

  function selectTab(tabId, { focusProvider = null, helpTopic = null, helpGap = null, focusHelp = false } = {}) {
    const next = TAB_MAP[tabId] ? tabId : 'general'
    const changed = activeTab !== next
    if (changed) cancelPendingHighlight()
    activeTab = next
    if (healthPhase === 'failed') healthPhase = 'idle'
    for (const [id, btn] of navButtons) {
      btn.setAttribute('aria-selected', String(id === activeTab))
    }
    contentEl.setAttribute('aria-labelledby', 'settingsTab-' + activeTab)
    const meta = TAB_MAP[activeTab]
    contentEl.className = 'spContent' + (meta.wide ? ' spWide' : '') + (meta.fill ? ' spFill' : '') + (meta.flush ? ' spFlush' : '')
    mainEl.classList.toggle('spLockedScroll', !!meta.fill)
    syncMobileNav()
    unmountHeavyTabs(activeTab)
    if (changed) {
      mainEl.scrollTop = 0
      if (activeTab !== 'apps') { appsNotice = ''; appsNoticeBad = false; paintAppsNotice() }
      if (activeTab === 'about') { storageOverviewPhase = 'idle'; rearviewSummaryPhase = 'idle' }
    }
    renderActiveTab({ focusProvider, helpTopic, helpGap, focusHelp, resetScroll: changed })
  }

  let queuedPatch = null
  let queuedNote = ''
  let queuedResolvers = []
  function savePref(patch, okNote = '') {
    if (savingPref) {
      queuedPatch = { ...(queuedPatch || {}), ...patch }
      if (okNote) queuedNote = okNote
      ctx.optimisticPreferences?.(queuedPatch)
      return new Promise(resolve => queuedResolvers.push(resolve))
    }
    return flushPref(patch, okNote, [])
  }
  async function flushPref(patch, okNote, resolvers) {
    savingPref = true
    prefMessage = ''
    prefMessageBad = false
    let ok = false
    try {
      await ctx.savePreferences(patch)
      ok = true
      prefMessage = okNote
      prefMessageBad = false
      if (queuedPatch) ctx.optimisticPreferences?.(queuedPatch)
    } catch {
      prefMessage = '设置可能已变化，已重新核对，请再试一次。'
      prefMessageBad = true
      await ctx.reloadPreferences?.()
    } finally {
      savingPref = false
      for (const resolve of resolvers) resolve(ok)
      if (isOpen && ['general', 'appearance', 'terminal'].includes(activeTab)) renderActiveTab()
      else if (isOpen && activeTab === 'about') paintStorageCleanup()
      if (queuedPatch) {
        const nextPatch = queuedPatch
        const nextNote = queuedNote
        const nextResolvers = queuedResolvers
        queuedPatch = null
        queuedNote = ''
        queuedResolvers = []
        flushPref(nextPatch, nextNote, nextResolvers)
      }
    }
    return ok
  }

  // ---- Tab Renderers -------------------------------------------------------------------------

  function renderGeneral() {
    const prefs = ctx.getPreferences()
    const railView = ctx.getRailView()
    const hasWb = !!ctx.homePage()

    // 1. Composer & Input (Cindy ComposerSendShortcutSection)
    const sendControl = segmented('发送消息快捷键', [
      { value: 'enter', label: 'Enter' },
      { value: 'mod-enter', label: MOD + ' + Enter' }
    ], prefs.sendShortcut || 'enter', next => {
      savePref({ sendShortcut: next })
    }, 'sendShortcutControl')

    const sendHint = prefs.sendShortcut === 'mod-enter'
      ? `按 ${MOD} + Enter 发送消息，直接按 Enter 换行。`
      : `按 Enter 发送消息，按 ${SHIFT} + Enter 换行。`

    const inputCard = card(
      row({ id: 'send-shortcut', title: '发送消息快捷键', hint: sendHint, control: sendControl, wrap: true })
    )
    if (prefMessage) {
      const note = node('p', prefMessage, 'spStatusNote' + (prefMessageBad ? ' bad' : ''))
      note.id = 'preferenceStatus'
      note.setAttribute('role', 'status')
      inputCard.append(note)
    }
    const inputSection = section('消息与输入', inputCard)

    // 2. Session Rail preferences (backed by Host /api/rail)
    const groupingCtrl = segmented('会话分组方式', [
      { value: 'project', label: '按项目' },
      { value: 'tree', label: '按项目树' },
      { value: 'single', label: '单列表' }
    ], railView.grouping, v => ctx.setRailView('grouping', v), 'railGroupingControl')

    const sortingCtrl = segmented('会话排序方式', [
      { value: 'updated', label: '最近更新' },
      { value: 'created', label: '最近创建' },
      { value: 'manual', label: '手动排序' }
    ], railView.sorting, v => ctx.setRailView('sorting', v), 'railSortingControl')

    const archiveCtrl = segmented('归档会话显示', [
      { value: 'hide', label: '隐藏已归档' },
      { value: 'all', label: '包含已归档' },
      { value: 'only', label: '仅看已归档' }
    ], railView.archive, v => ctx.setRailView('archive', v), 'railArchiveControl')

    const railSection = section('会话列表', card(
      row({ id: 'rail-grouping', title: '分组方式', hint: '控制左栏如何归拢项目与会话，与左栏视图选项实时同步。', control: groupingCtrl, wrap: true }),
      row({ id: 'rail-sorting', title: '排序方式', hint: '选择按时间排列，或切换到手动拖动排序。', control: sortingCtrl, wrap: true }),
      row({ id: 'rail-archive', title: '已归档会话', hint: hasWb ? '随时在左栏隐藏或找回已归档的历史会话。' : '打开工作台后按此偏好展示左栏会话列表。', control: archiveCtrl, wrap: true })
    ))

    // 3. D-83 / #153. Explicitly owner-authorized user-level instruction directory.
    const instrControls = node('div', null, 'spHeaderActions')
    instrControls.append(actionBtn(prefs.userInstructionsDir ? '更换目录…' : '选择目录…', async () => {
      try {
        const picked = await ctx.pickInstructionsFolder?.()
        if (picked?.folder) await savePref({ userInstructionsDir: picked.folder }, '已保存用户级指令目录，下一轮任务生效。')
      } catch (e) {
        if (e?.code !== 'CANCELLED') {
          prefMessage = '无法设置该目录，请选择本机自有普通文件夹。'
          prefMessageBad = true
          if (isOpen && activeTab === 'general') renderActiveTab()
        }
      }
    }, 'secondary', null, 'pickUserInstructionsDir'))
    if (prefs.userInstructionsDir) {
      instrControls.append(actionBtn('清除', () => {
        savePref({ clearUserInstructionsDir: true }, '已清除用户级指令目录。')
      }, 'secondary', null, 'clearUserInstructionsDir'))
    }
    const instrHint = prefs.userInstructionsDir
      ? `当前已授权：${prefs.userInstructionsDir}（仅读取其中的 AGENTS.md / CLAUDE.md，上限 64 KiB，不扫描未授权目录）。`
      : '未配置。仅在显式选择并授权后，才自动随项目级指令一起钉固；绝不自动扫描环境变量或 ~/.claude / ~/.agents。'
    const instrSection = section('指令与规范', card(
      row({ id: 'user-instructions-dir', title: '用户级指令目录', hint: instrHint, control: instrControls, wrap: true })
    ))

    // 4. D-108 (#273, #274). Advanced settings: turn degeneration guards (raise-only, never disableable) + stream watchdog.
    const GUARD_DEFAULTS = {
      repeatedCallThreshold: 20,
      reasoningLoopMinSpan: 4000,
      runawayArgsWindow: 16384,
      streamIdleTimeoutSeconds: 60,
      streamAbsoluteTimeoutMinutes: 60
    }
    const curRepeated = Math.max(GUARD_DEFAULTS.repeatedCallThreshold, Number(prefs.repeatedCallThreshold) || GUARD_DEFAULTS.repeatedCallThreshold)
    const curReasoning = Math.max(GUARD_DEFAULTS.reasoningLoopMinSpan, Number(prefs.reasoningLoopMinSpan) || GUARD_DEFAULTS.reasoningLoopMinSpan)
    const curRunaway = Math.max(GUARD_DEFAULTS.runawayArgsWindow, Number(prefs.runawayArgsWindow) || GUARD_DEFAULTS.runawayArgsWindow)
    const curIdle = Number(prefs.streamIdleTimeoutSeconds) || GUARD_DEFAULTS.streamIdleTimeoutSeconds
    const curAbsolute = Number(prefs.streamAbsoluteTimeoutMinutes) || GUARD_DEFAULTS.streamAbsoluteTimeoutMinutes
    const keepaliveSecs = Math.max(10, Math.min(Math.max(10, curIdle - 5), Math.floor(curIdle / 2)))

    function numField({ id, label, value, min, max, step = 1, unit, floorOnly = false, onCommit }) {
      const wrap = node('div', null, 'spNumField')
      const input = node('input', null, 'uiInput spNumInput')
      input.type = 'number'
      input.id = id
      input.inputMode = 'numeric'
      input.min = String(min)
      input.max = String(max)
      input.step = String(step)
      input.value = String(value)
      input.setAttribute('aria-label', label)
      const commit = () => {
        const raw = Number(input.value.trim())
        if (!Number.isInteger(raw)) {
          input.value = String(value)
          advancedNotice = `${label}须填写整数。`
          advancedNoticeBad = true
          if (isOpen && activeTab === 'general') renderActiveTab()
          return
        }
        if (raw < min || raw > max) {
          input.value = String(value)
          advancedNotice = floorOnly
            ? `${label}不可低于默认值 ${min}（最大 ${max}），且不可关闭。`
            : `${label}须在 ${min} 至 ${max} ${unit}之间。`
          advancedNoticeBad = true
          if (isOpen && activeTab === 'general') renderActiveTab()
          return
        }
        if (raw === value) return
        advancedNotice = ''
        advancedNoticeBad = false
        onCommit(raw)
      }
      input.addEventListener('change', commit)
      input.addEventListener('keydown', e => {
        if (e.key === 'Enter' && !e.isComposing) {
          e.preventDefault()
          input.blur()
        }
      })
      wrap.append(input, node('span', unit, 'spNumUnit'))
      return wrap
    }

    const atGuardDefaults =
      curRepeated === GUARD_DEFAULTS.repeatedCallThreshold &&
      curReasoning === GUARD_DEFAULTS.reasoningLoopMinSpan &&
      curRunaway === GUARD_DEFAULTS.runawayArgsWindow &&
      curIdle === GUARD_DEFAULTS.streamIdleTimeoutSeconds &&
      curAbsolute === GUARD_DEFAULTS.streamAbsoluteTimeoutMinutes

    const resetAdvBtn = actionBtn('恢复默认', () => {
      advancedNotice = ''
      advancedNoticeBad = false
      savePref({ ...GUARD_DEFAULTS }, '已恢复高级设置的默认阈值。')
    }, 'secondary', null, 'resetAdvancedGuards')
    resetAdvBtn.disabled = atGuardDefaults

    const advFold = node('details', null, 'spAdvancedFold')
    advFold.id = 'advancedSettingsFold'
    advFold.open = advancedOpen
    advFold.addEventListener('toggle', () => { advancedOpen = advFold.open })

    const advSummary = node('summary', null, 'spAdvancedSummary')
    const advSumText = node('div', null, 'spRowText')
    advSumText.append(
      node('span', '高级设置', 'spRowTitle'),
      node('span', '回合退化守卫（仅可调高、不可关闭）与流式静默看门狗', 'spRowHint')
    )
    advSummary.append(advSumText, svgUse('chevron-down'))

    const advBody = node('div', null, 'spAdvancedBody')
    advBody.append(
      node('div', '回合退化守卫（不可关闭，仅允许调高；完全访问下同样生效）', 'spAdvSubhead'),
      row({
        id: 'guard-repeated-call',
        title: '同调用同结果次数阈值',
        hint: `默认 ${GUARD_DEFAULTS.repeatedCallThreshold} 次（下限 20，上限 200，不可关闭）。连续以相同参数调用同一工具并得到相同结果时停下。`,
        control: numField({
          id: 'guardRepeatedCallInput',
          label: '同调用同结果次数阈值',
          value: curRepeated,
          min: GUARD_DEFAULTS.repeatedCallThreshold,
          max: 200,
          step: 1,
          unit: '次',
          floorOnly: true,
          onCommit: v => savePref({ repeatedCallThreshold: Math.max(GUARD_DEFAULTS.repeatedCallThreshold, v) }, '已保存同调用同结果阈值。')
        })
      }),
      row({
        id: 'guard-reasoning-span',
        title: '推理逐字复读最小跨度',
        hint: `默认 ${GUARD_DEFAULTS.reasoningLoopMinSpan} 字符（下限 4000，上限 32000，不可关闭）。仅认尾部逐字重复且至少 4 遍，换说法不误伤。`,
        control: numField({
          id: 'guardReasoningSpanInput',
          label: '推理逐字复读最小跨度',
          value: curReasoning,
          min: GUARD_DEFAULTS.reasoningLoopMinSpan,
          max: 32000,
          step: 500,
          unit: '字符',
          floorOnly: true,
          onCommit: v => savePref({ reasoningLoopMinSpan: Math.max(GUARD_DEFAULTS.reasoningLoopMinSpan, v) }, '已保存推理复读跨度阈值。')
        })
      }),
      row({
        id: 'guard-runaway-args',
        title: '工具参数失控尾部窗口',
        hint: `默认 ${GUARD_DEFAULTS.runawayArgsWindow} 字符（16 KiB，下限 16384，上限 131072，不可关闭）。尾部完全由长度 ≤256 字符单元重复构成时取消流。`,
        control: numField({
          id: 'guardRunawayArgsInput',
          label: '工具参数失控尾部窗口',
          value: curRunaway,
          min: GUARD_DEFAULTS.runawayArgsWindow,
          max: 131072,
          step: 1024,
          unit: '字符',
          floorOnly: true,
          onCommit: v => savePref({ runawayArgsWindow: Math.max(GUARD_DEFAULTS.runawayArgsWindow, v) }, '已保存参数失控窗口阈值。')
        })
      }),
      node('div', '流式静默看门狗', 'spAdvSubhead'),
      row({
        id: 'stream-idle-timeout',
        title: '基础分片静默阈值',
        hint: `默认 60 秒（安全范围 15–600 秒）。开启推理自动 4 倍（当前 ${curIdle * 4} 秒）；见过保活后全静默按 ${keepaliveSecs} 秒判死连接。`,
        control: numField({
          id: 'streamIdleTimeoutInput',
          label: '基础分片静默阈值',
          value: curIdle,
          min: 15,
          max: 600,
          step: 5,
          unit: '秒',
          onCommit: v => savePref({ streamIdleTimeoutSeconds: v }, '已保存流式基础静默阈值。')
        })
      }),
      row({
        id: 'stream-absolute-timeout',
        title: '单次流式后备上限',
        hint: '默认 60 分钟（安全范围 15–240 分钟）。持续收到数据分片的长回答在上限内不会被掐断。',
        control: numField({
          id: 'streamAbsoluteTimeoutInput',
          label: '单次流式后备上限',
          value: curAbsolute,
          min: 15,
          max: 240,
          step: 5,
          unit: '分钟',
          onCommit: v => savePref({ streamAbsoluteTimeoutMinutes: v }, '已保存单次流式后备上限。')
        })
      })
    )
    if (advancedNotice) {
      const note = node('p', advancedNotice, 'spStatusNote' + (advancedNoticeBad ? ' bad' : ''))
      note.id = 'advancedSettingsNotice'
      note.setAttribute('role', advancedNoticeBad ? 'alert' : 'status')
      advBody.append(note)
    }
    const advFoot = node('div', null, 'spAdvFoot')
    advFoot.append(
      node('span', '以上守卫不可关闭，改动自下一轮请求立即生效。', 'spRowHint'),
      resetAdvBtn
    )
    advBody.append(advFoot)
    advFold.append(advSummary, advBody)
    const advSection = section('高级设置', card(advFold))

    contentEl.replaceChildren(
      pageHeader('通用', '调整消息输入、会话列表、用户级指令与高级护栏偏好。所有改动立即保存到本机配置。'),
      inputSection,
      railSection,
      instrSection,
      advSection
    )
  }

  function renderAppearance() {
    const prefs = ctx.getPreferences()
    const layout = ctx.getLayoutState()
    const term = ctx.currentSolarTerm()

    // 1. Visual Theme Mode Cards (flat 3-column grid, no nested card-in-card)
    const themeGrid = node('div', null, 'spThemeGrid')
    themeGrid.id = 'themeMode'
    themeGrid.dataset.settingId = 'theme-mode'
    themeGrid.setAttribute('role', 'radiogroup')
    themeGrid.setAttribute('aria-label', '外观模式')

    const modes = [
      { value: 'light', id: 'themeLight', label: '浅色', sub: '宣纸清琉' },
      { value: 'dark', id: 'themeDark', label: '深色', sub: '月夜青墨' },
      { value: 'system', id: 'themeSystem', label: '跟随系统', sub: '自动匹配日夜' }
    ]
    const currentMode = prefs.themeMode || 'light'
    for (const m of modes) {
      const btn = node('button', null, 'spThemeCard')
      btn.type = 'button'
      btn.id = m.id
      btn.dataset.themeChoice = m.value
      btn.setAttribute('role', 'radio')
      btn.setAttribute('aria-checked', String(currentMode === m.value))
      btn.setAttribute('aria-pressed', String(currentMode === m.value))
      const meta = node('div', null, 'spThemeMeta')
      meta.append(node('b', m.label), node('small', m.sub))
      btn.append(themeThumbnail(m.value), meta)
      btn.onclick = () => {
        if (currentMode === m.value) return
        ctx.setThemeMode(m.value)
        savePref({ themeMode: m.value })
      }
      themeGrid.append(btn)
    }
    const themeSection = section('主题模式', themeGrid)

    // 2. 24 Solar Terms Shanshui Landscape & Left-rail Solar Term Name (Longe signature)
    const landscapeSwitch = switcher('显示二十四节气画景', prefs.showLandscape !== false, next => {
      ctx.setShowLandscape(next)
      savePref({ showLandscape: next })
    })
    landscapeSwitch.id = 'showLandscape'

    const solarNameOn = prefs.showSolarTermName !== false
    const solarNameSwitch = switcher('显示节气名称', solarNameOn, next => {
      ctx.setShowSolarTermName(next)
      savePref({ showSolarTermName: next })
    })
    solarNameSwitch.id = 'showSolarTermName'

    const termPill = node('span', null, 'spTermBadge')
    termPill.append(node('span', null, 'spTermDot'), node('span', `${term.name} · ${term.range}`))
    const dialBtn = actionBtn('打开节气转盘', () => {
      close()
      requestAnimationFrame(() => ctx.openSolarDial())
    }, 'secondary', null, 'openSolarDialBtn')
    dialBtn.disabled = !ctx.homePage() || prefs.showLandscape === false || !solarNameOn

    const dialHint = !solarNameOn
      ? '已关闭节气名称，节气转盘入口同时停用。'
      : prefs.showLandscape === false
        ? '已关闭节气山水画景，重新开启后可预览节气转盘。'
        : '演示切换任意节气画景，退出转盘后自动回到当天节气。'

    const landscapeSection = section('二十四节气画景', card(
      row({
        id: 'show-landscape',
        title: '显示节气山水画景',
        hint: '在工作台新会话与项目栏留白处渲染随日历与昼夜变化的宋画远山；关闭后切换为纯净素底。',
        control: landscapeSwitch
      }),
      row({
        id: 'show-solar-term-name',
        title: '显示节气名称',
        hint: '在左上角显示今天的节气，点击可打开节气转盘；关闭后隐藏名称且无法呼出节气转盘。',
        control: solarNameSwitch
      }),
      row({
        id: 'solar-dial',
        title: '当前节气预览',
        hint: dialHint,
        control: [termPill, dialBtn],
        wrap: true
      })
    ))

    // 3. Workspace & Chat Layout (reorganized from top-right #settings + Cindy ChatLayoutSettings)
    const widthCtrl = segmented('对话内容宽度', [
      { value: 'standard', label: '标准' },
      { value: 'wide', label: '宽屏' }
    ], prefs.chatWidth || 'standard', next => {
      savePref({ chatWidth: next })
    }, 'chatWidthControl')

    const navPosCtrl = segmented('项目与会话栏位置', [
      { value: 'left', label: '左侧', icon: 'left', dataDock: 'left', ariaLabel: '将项目与会话放在左侧' },
      { value: 'right', label: '右侧', icon: 'right', dataDock: 'right', ariaLabel: '将项目与会话放在右侧' }
    ], layout.nav, v => ctx.setDock('nav', v), 'navPosition')

    const sidePosCtrl = segmented('辅助栏位置', [
      { value: 'left', label: '左侧', icon: 'left', dataDock: 'left', ariaLabel: '将辅助栏放在左侧' },
      { value: 'right', label: '右侧', icon: 'right', dataDock: 'right', ariaLabel: '将辅助栏放在右侧' }
    ], layout.side, v => ctx.setDock('side', v), 'sidePosition')

    const tabsSwitch = switcher('显示顶栏页面标签', !!layout.tabs, next => ctx.setTabs(next))
    tabsSwitch.id = 'togglePages'
    tabsSwitch.setAttribute('aria-pressed', String(!!layout.tabs))

    const focusBtn = actionBtn(layout.focus ? '退出专注模式' : '只看主区', () => {
      const next = !layout.focus
      close(false)
      ctx.setFocus(next)
    }, 'secondary', 'focus', 'focusMode')

    const canReset = !layout.isDefault || prefs.chatWidth === 'wide' || prefs.showLandscape === false
    const resetBtn = actionBtn('重置布局', () => {
      ctx.resetLayout()
      if (prefs.chatWidth !== 'standard' || prefs.showLandscape === false) {
        ctx.setShowLandscape(true)
        savePref({ chatWidth: 'standard', showLandscape: true })
      } else {
        renderActiveTab()
      }
    }, 'secondary', null, 'resetLayout')
    resetBtn.disabled = !canReset

    const layoutRows = [
      row({
        id: 'chat-width',
        title: '对话内容宽度',
        hint: '在宽屏显示器上展开更宽的对话与代码阅读区域。',
        control: widthCtrl,
        wrap: true
      }),
      row({
        id: 'nav-position',
        title: '项目与会话栏位置',
        hint: layout.overlay ? '当前窗口较窄，项目与会话栏以抽屉形式呼出。' : '选择项目与会话栏停靠在窗口左侧或右侧。',
        control: navPosCtrl,
        wrap: true
      })
    ]
    if (layout.sideAvailable || !layout.stack) {
      layoutRows.push(row({
        id: 'side-position',
        title: '辅助栏位置',
        hint: layout.stack ? '窄屏时，辅助栏在主区下方。' : '并排打开另一应用时，辅助栏停靠的位置。',
        control: sidePosCtrl,
        wrap: true
      }))
    }
    layoutRows.push(
      row({
        id: 'toggle-pages',
        title: '显示顶栏页面标签',
        hint: '在窗口顶栏展示已打开的应用标签，关闭后仍可从页面列表切换。',
        control: tabsSwitch
      }),
      row({
        id: 'focus-mode',
        title: '专注模式（只看主区）',
        hint: '隐藏顶栏与侧栏，仅保留当前工作主区；随时按 Esc 或右上按钮退出。',
        control: focusBtn
      }),
      row({
        id: 'reset-layout',
        title: '恢复默认布局',
        hint: '还原侧栏停靠方向、拖动宽度、页面标签与阅读宽度设置。',
        control: resetBtn
      })
    )

    const layoutSection = section('工作区布局', card(...layoutRows))
    // R-46. The same choice as the button at the right end of the desk.
    const deskSection = section('案头', card(row({
      id: 'desk-style',
      title: '案头的样式',
      hint: '只换样子，上面的应用和 Agent 不动。深浅色跟着上面的主题走。',
      control: ctx.deskStylePicker(),
      wrap: true
    }), row({
      id: 'desk-hints',
      title: '常做的事，提醒我留下来',
      hint: '同一件事做过三次还没留下时，案头上提一句，问你要不要做成一款应用。只在本机按会话标题数，不另外交给谁。',
      control: (() => {
        const sw = switcher('常做的事，提醒我留下来', prefs.deskHints !== false, next => savePref({ deskHints: next }))
        sw.id = 'deskHintsSwitch'
        return sw
      })()
    })))

    contentEl.replaceChildren(
      pageHeader('外观与布局', '管理主题色板、二十四节气山水画景与窗口面板排列。'),
      themeSection,
      landscapeSection,
      deskSection,
      layoutSection
    )
  }

  function renderProviders({ focusProvider = null } = {}) {
    const bridge = ctx.getModelsBridge()
    if (!bridge) {
      unmountHeavyTabs(null)
      const box = node('div', null, 'spEmptyState')
      const iconBox = node('div', null, 'spEmptyIcon')
      iconBox.append(svgUse('models'))
      const acts = node('div', null, 'spEmptyActions')
      if (ctx.canOpenWorkbench()) {
        acts.append(actionBtn('打开 Agent 工作台', () => {
          close()
          ctx.openWorkbench()
        }, 'primary'))
      }
      acts.append(actionBtn('查看应用管理', () => selectTab('apps'), 'secondary'))
      box.append(
        iconBox,
        node('h3', '打开 Agent 工作台后管理模型提供方'),
        node('p', '模型提供方与智能路由随 Agent 工作台提供，凭据保存在本机安全存储中。先启动工作台即可在此统一添加和排序来源。'),
        acts
      )
      contentEl.replaceChildren(
        pageHeader('模型提供方', '管理模型来源、密钥连接与智能路由策略。'),
        box
      )
      return
    }
    const key = bridge.leaseKey
    if (providersHandle && providersLeaseKey === key) {
      if (focusProvider) providersHandle.focusRoute(focusProvider)
      return
    }
    unmountHeavyTabs(null)
    contentEl.replaceChildren()
    providersLeaseKey = key
    providersHandle = mountCentre({
      container: contentEl,
      call: bridge.call,
      explain: bridge.explain,
      focus: focusProvider,
      onChanged: () => ctx.onModelsChanged?.()
    })
  }

  function renderUsage() {
    const bridge = ctx.getUsageBridge()
    if (!bridge) {
      unmountHeavyTabs(null)
      const box = node('div', null, 'spEmptyState')
      const iconBox = node('div', null, 'spEmptyIcon')
      iconBox.append(svgUse('usage'))
      const acts = node('div', null, 'spEmptyActions')
      if (ctx.canOpenWorkbench()) {
        acts.append(actionBtn('打开 Agent 工作台', () => {
          close()
          ctx.openWorkbench()
        }, 'primary'))
      }
      acts.append(actionBtn('查看应用管理', () => selectTab('apps'), 'secondary'))
      box.append(
        iconBox,
        node('h3', '打开 Agent 工作台后查看用量与额度'),
        node('p', '用量与额度由运行中的 Agent 工作台安全查询，并在首次打开后惰性巡检，不会在冷启动时发出网络请求。'),
        acts
      )
      contentEl.replaceChildren(
        pageHeader('用量与额度', '查看 13 家平台的配额窗口、重置倒计时与余额告警。'),
        box
      )
      return
    }
    const key = bridge.leaseKey
    if (usageHandle && usageLeaseKey === key) return
    unmountHeavyTabs(null)
    contentEl.replaceChildren()
    usageLeaseKey = key
    ctx.activateUsagePolling?.()
    usageHandle = openUsage({
      container: contentEl,
      call: bridge.call,
      openModels: () => selectTab('providers'),
      onSummary: snap => {
        ctx.onUsageSummary?.(snap)
      }
    })
  }

  // Terminal settings are written one after another. A second change waits for its turn instead of being
  // dropped, and the page is drawn again once the last one has settled.
  function changeTerminal(job, problem) {
    terminalPending++
    terminalQueue = terminalQueue.then(async () => {
      const epoch = ++terminalEpoch
      try {
        const next = await job()
        if (epoch === terminalEpoch && terminalConfig) {
          terminalConfig = { ...terminalConfig, ...next }
          terminalError = ''
        }
      } catch {
        if (problem && epoch === terminalEpoch) terminalError = problem
      } finally {
        if (--terminalPending === 0 && isOpen && activeTab === 'terminal') {
          const from = document.activeElement?.closest('[data-setting-id]')?.dataset.settingId
          renderTerminal()
          if (from && document.activeElement === document.body)
            contentEl.querySelector(`[data-setting-id="${from}"] :is(button,input,select)`)?.focus({ preventScroll: true })
        }
      }
    })
  }

  function renderTerminal() {
    const prefs = ctx.getPreferences()
    const termApi = ctx.getTerminalBridge()
    if (!terminalConfig && !terminalLoading && !terminalError) {
      terminalLoading = true
      const epoch = ++terminalEpoch
      termApi.readConfig().then(data => {
        if (epoch !== terminalEpoch) return
        terminalConfig = data
        terminalLoading = false
        if (isOpen && activeTab === 'terminal') renderTerminal()
      }).catch(() => {
        if (epoch !== terminalEpoch) return
        terminalError = '暂时无法读取终端配置，请稍后重试。'
        terminalLoading = false
        if (isOpen && activeTab === 'terminal') renderTerminal()
      })
    }

    // 1. Default Shell & Font Size
    let shellControl
    if (terminalLoading && !terminalConfig) {
      shellControl = node('span', '正在读取…', 'spInfoValue muted')
    } else if (terminalConfig?.shells?.length) {
      const options = [
        { value: '', label: '系统默认 (' + (terminalConfig.shells[0]?.name || 'shell') + ')' },
        ...terminalConfig.shells.map(s => ({ value: s.path, label: s.name, hint: s.path }))
      ]
      shellControl = picker('默认 Shell', options, {
        value: terminalConfig.shell || '',
        width: '210px',
        align: 'end',
        onchange: next => changeTerminal(async () => {
          const res = await termApi.setShell(next || null)
          return { shell: res.shell, shells: res.shells }
        }, '未能保存默认 Shell，请重试。')
      })
      shellControl.id = 'terminalDefaultShell'
    } else {
      shellControl = node('span', '未检测到可用 Shell', 'spInfoValue muted')
    }

    const fontSizes = [12, 13, 14, 15, 16]
    const fontControl = segmented('终端字号', fontSizes.map(n => ({
      value: n,
      label: String(n)
    })), prefs.terminalFontSize || 13, next => {
      ctx.setTerminalFontSize(next)
      savePref({ terminalFontSize: next })
    }, 'terminalFontSizeControl')

    const previewWrap = node('div', null, 'spTermPreview')
    const sample = node('div', '~/workspace $ git status --short\nM  web/settings.js', 'spTermSample')
    sample.style.fontSize = (prefs.terminalFontSize || 13) + 'px'
    previewWrap.append(sample)

    const envCard = card(
      row({
        id: 'terminal-shell',
        title: '默认 Shell',
        hint: '新建项目终端标签时优先启动的 Shell，改动立即对新终端生效。',
        control: shellControl,
        wrap: true
      }),
      row({
        id: 'terminal-font-size',
        title: '终端字号（px）',
        hint: '调整终端等宽字体大小，已打开的终端标签即时生效。',
        control: fontControl,
        wrap: true
      }),
      previewWrap
    )
    if (terminalError) {
      const err = node('p', terminalError, 'spStatusNote bad')
      err.setAttribute('role', 'alert')
      envCard.append(err)
    }

    // 2. Inline Autocomplete (synced live with Host /api/terminal/sources & /api/terminal/model)
    const assist = terminalConfig?.assist
    const histSwitch = switcher('历史命令补全', assist ? !!assist.history : true, next => changeTerminal(
      async () => ({ assist: await termApi.setSources({ history: next }) }), '未能更新自动补全设置。'))
    histSwitch.disabled = !assist

    const compSwitch = switcher('命令与路径补全', assist ? !!assist.completion : true, next => changeTerminal(
      async () => ({ assist: await termApi.setSources({ completion: next }) }), '未能更新自动补全设置。'))
    compSwitch.disabled = !assist

    const modelOn = !!assist?.label
    const modelBtn = modelOn
      ? actionBtn('关闭模型补全', () => changeTerminal(
        async () => ({ assist: await termApi.disableModel() }), '未能关闭模型补全。'), 'secondary')
      : actionBtn('开启…', e => {
        const from = e.currentTarget
        changeTerminal(async () => {
          await termApi.configureModel(from)
          return termApi.readConfig()
        })
      }, 'secondary')
    modelBtn.disabled = !assist || (!modelOn && !ctx.homePage())

    const modelHint = modelOn
      ? `已开启（${assist.label}）· 发往 ${assist.destination}`
      : '默认关闭。开启前须经宿主受信确认目的地；仅发送正在输入的当前行，不发送输出或历史。'

    const assistSection = section('行内自动补全', card(
      row({ id: 'terminal-history', title: '历史命令', hint: '根据以前运行过的命令给出灰字建议（→ 接受整条，' + (mac ? '⌥ + →' : 'Ctrl + →') + ' 接受一个词）。', control: histSwitch }),
      row({ id: 'terminal-completion', title: '命令与路径', hint: '在后台补全本机命令、参数与文件名，不阻塞键入。', control: compSwitch }),
      row({ id: 'terminal-model-assist', title: '模型智能补全', hint: modelHint, control: modelBtn, wrap: true })
    ), { desc: '自动补全设置对所有项目终端标签生效，改动从下一个提示符起生效。' })

    const refreshBtn = actionBtn('重新检测 Shell', () => {
      changeTerminal(() => {
        terminalConfig = null
        terminalLoading = false
        terminalError = ''
      })
    }, 'secondary', 'refresh')

    contentEl.replaceChildren(
      pageHeader('终端', '配置项目右侧栏终端的默认 Shell、显示字号与行内自动补全。', [refreshBtn]),
      section('终端环境', envCard),
      assistSection
    )
  }

  function renderShortcuts() {
    const prefs = ctx.getPreferences()
    const sendMod = prefs.sendShortcut === 'mod-enter'
    const keyRow = (label, keys, hint = '') => {
      const kwrap = node('div', null, 'spKeys')
      for (const k of keys) kwrap.append(node('kbd', k, 'spKbd'))
      return row({ title: label, hint, control: kwrap, compact: !hint })
    }

    const globalSec = section('全局与设置', card(
      keyRow('打开或关闭设置', [MOD, ',']),
      keyRow('关闭设置、弹窗或浮层', ['Esc'])
    ))

    const sessionSec = section('会话与项目', card(
      keyRow('新建会话', [MOD, ALT, 'N']),
      keyRow('搜索会话', [MOD, ALT, 'K']),
      keyRow('添加项目', [MOD, ALT, 'O']),
      keyRow('重命名当前会话', [MOD, ALT, 'G']),
      keyRow('分叉当前会话', [MOD, SHIFT, 'F']),
      keyRow('归档当前会话', [MOD, ALT, 'A']),
      keyRow('在工作台内查看快捷键', [MOD, '/'])
    ))

    const composerSec = section('消息输入', card(
      keyRow('发送消息', sendMod ? [MOD, 'Enter'] : ['Enter'], '可在「通用 → 发送消息快捷键」中切换'),
      keyRow('插入换行', sendMod ? ['Enter'] : [SHIFT, 'Enter']),
      keyRow('停止当前任务', ['Esc', 'Esc']),
      keyRow('调用技能与指令面板', ['/']),
      keyRow('引用项目文件或同项目对话', ['@'])
    ))

    const termSec = section('终端与项目右侧栏', card(
      keyRow('打开或切换项目终端', ['Ctrl', '`']),
      keyRow('终端内查找', mac ? ['⌘', 'F'] : ['Ctrl', 'Shift', 'F']),
      keyRow('跳到上一条 / 下一条命令块', ['Ctrl', 'Shift', '↑ / ↓']),
      keyRow('接受整条补全建议', ['→']),
      keyRow('按词接受补全建议', [mac ? 'Option' : 'Ctrl', '→'])
    ))

    const goGeneral = actionBtn('修改发送快捷键', () => selectTab('general'), 'secondary')
    const box = node('div')
    box.dataset.settingId = 'tab-shortcuts'
    contentEl.replaceChildren(
      pageHeader('快捷键', '工作台、会话导航与项目终端的键盘操作一览。', [goGeneral]),
      globalSec,
      sessionSec,
      composerSec,
      termSec
    )
  }

  function renderApps() {
    const snap = ctx.getSnapshot()
    const apps = snap?.applications || []
    const removed = apps.filter(a => a.installation.state === 'removed').length
    if (!removed) appsFilter = 'installed'
    const unavailable = ctx.isUnavailable()

    const openMainBtn = actionBtn('在主界面查看', () => {
      close()
      ctx.openLibrary()
    }, 'secondary', null, 'settingsOpenLibrary')

    const headerActions = [openMainBtn]
    if (ctx.canInstallBundled()) {
      headerActions.push(actionBtn(snap?.home?.action === 'prepare' ? '打开工作台' : '随附应用', () => {
        ctx.openBundled()
      }, 'secondary', null, 'settingsBundledApp'))
    }
    if (snap?.view !== 'diagnostics') {
      headerActions.push(actionBtn('添加应用', () => {
        ctx.choosePackage()
      }, 'primary', 'plus', 'settingsAddApp'))
    }

    const head = pageHeader('应用管理', '查看、打开、安装、恢复或导出本机已签名应用，与顶栏「应用管理」实时同步。', headerActions)

    paintAppsNotice()
    const blocks = [head, appsNoticeEl]
    const s = ctx.getStorage()
    if (s?.admissionPaused) {
      const note = node('div', null, 'spStorageNote')
      note.setAttribute('role', 'status')
      note.append(svgUse('alert'), node('p', explain(s) + '现在不能安装、更新、启用、停用、卸载或恢复应用，导出照常。'),
        actionBtn('查看详情', () => open('about', { focusSetting: 'storage' }), 'secondary'))
      blocks.push(note)
      for (const b of headerActions.slice(1)) b.disabled = true
    }
    // S-19, S-23 (R-22, R-24). The mode's mark in words and 「打包」 beside it, as in the main 应用管理.
    if (ctx.developerState().enabled) {
      const strip = node('div', null, 'spDevStrip')
      const packBtn = actionBtn('打包', () => ctx.packFolder(), 'secondary')
      if (s?.admissionPaused) packBtn.disabled = true
      strip.append(node('span', '开发者模式', 'modeBadge'), packBtn)
      blocks.push(strip)
    }

    if (!apps.length) {
      const empty = node('div', null, 'spEmptyState')
      const ic = node('div', null, 'spEmptyIcon')
      ic.append(svgUse('apps'))
      const acts = node('div', null, 'spEmptyActions')
      if (snap?.view !== 'diagnostics') acts.append(actionBtn('添加应用', () => ctx.choosePackage(), 'primary', 'plus'))
      if (ctx.canInstallBundled()) acts.append(actionBtn(snap?.home?.action === 'prepare' ? '打开工作台' : '随附应用', () => ctx.openBundled(), 'secondary'))
      empty.append(
        ic,
        node('h3', snap?.home?.action === 'prepare' ? 'Agent 工作台随 Longe 提供' : '还没有安装应用'),
        node('p', '选择本机 .longe 签名包，核对发布者与权限后即可安装运行。'),
        acts
      )
      if (s?.admissionPaused) for (const b of acts.children) b.disabled = true
      blocks.push(empty, developerSection())
      contentEl.replaceChildren(...blocks)
      return
    }

    // Filter tabs (when removed apps exist) or clean section header + count badge
    const needFilter = removed > 0 || apps.length >= 5
    if (needFilter) {
      const toolbar = node('div', null, 'spAppsToolbar')
      const tabsBox = node('div', null, 'spAppsTabs')
      const tabsDef = [['installed', '已安装', apps.length - removed], ['removed', '已卸载', removed]]
      for (const [val, label, total] of tabsDef.filter(t => t[0] === 'installed' || t[2])) {
        const b = node('button', `${label}  ${total}`)
        b.type = 'button'
        b.setAttribute('aria-pressed', String(val === appsFilter))
        b.onclick = () => { appsFilter = val; renderApps() }
        tabsBox.append(b)
      }
      toolbar.append(tabsBox)

      if (apps.length >= 5) {
        const find = searchBox('搜索应用', term => { appsSearch = term; renderApps() })
        find.item.id = 'settingsAppsSearch'
        find.item.value = appsSearch
        const clearBtn = find.box.querySelector('.uiIcon')
        if (clearBtn) clearBtn.hidden = !appsSearch
        toolbar.append(find.box)
      } else {
        appsSearch = ''
      }
      blocks.push(toolbar)
    } else {
      appsSearch = ''
    }

    const filtered = apps.filter(app =>
      (app.installation.state === 'removed') === (appsFilter === 'removed') &&
      (!appsSearch || (app.id + ' ' + app.name).toLocaleLowerCase().includes(appsSearch))
    )

    let listBlock
    if (!filtered.length) {
      listBlock = card(row({ title: appsSearch ? '没有匹配的应用' : '当前分类下没有应用' }))
    } else {
      const rows = filtered.map(app => {
        const st = app.installation
        const rowEl = node('article', null, 'spAppRow')
        const glyph = ctx.glyph(app)
        const meta = node('div', null, 'spAppMeta')
        const caption = st.state === 'removed'
          ? (!st.data.readable ? '无法读取已保存的内容' : ctx.canExportApp(app) ? '已保存的内容仍在本机' : '尚无内容')
          : [st.publisher, st.version].filter(Boolean).join(' · ')
        // T-32, T-37. The same marks beside the name as on the main list.
        const name = node('div', null, 'spAppName')
        name.append(node('b', app.name), ...ctx.appMarks(app))
        meta.append(name, node('small', caption))

        const waiting = ctx.isWaiting(app)
        const active = ctx.isActiveEntry(app)
        const statusText = waiting ? '待核对' : unavailable ? '待刷新' : app.problem ? '启动失败'
          : active ? '运行中' : (APP_LABELS[st.state] || st.state)
        const statusTone = unavailable ? '' : waiting ? 'warn' : active ? 'ok' : (st.diagnostic || app.problem ? 'bad' : '')
        const pill = node('span', statusText, 'spPill ' + statusTone)

        const actions = node('div', null, 'spAppActions')
        if (st.state === 'removed' && ctx.canExportApp(app)) {
          actions.append(actionBtn('导出数据', () => ctx.exportApp(app), 'secondary'))
        }
        if (waiting) {
          actions.append(ctx.pendingActionButton(app))
        } else if (active) {
          actions.append(actionBtn('打开', () => { close(); ctx.openApp(app) }, 'secondary'))
        } else if (ctx.offeredAction(app, 'enable')) {
          actions.append(actionBtn('启用', () => ctx.confirmAppAction(app, ctx.offeredAction(app, 'enable')), 'secondary'))
        } else if (ctx.refusedAction(app, 'enable')) {
          // R-13, R-17. Refused before any confirmation: the button says why instead.
          actions.append(actionBtn('启用', () => ctx.explainAppOffer(app, ctx.refusedAction(app, 'enable')), 'secondary'))
        } else if (st.state === 'removed') {
          const again = actionBtn('重装', () => ctx.choosePackage(app.key), 'secondary')
          again.disabled = !!ctx.getStorage()?.admissionPaused
          actions.append(again)
        } else {
          actions.append(actionBtn('查看', () => ctx.showAppDetail(app), 'secondary'))
        }

        const more = node('button', null, 'icon')
        more.type = 'button'
        more.append(svgUse('more'))
        more.setAttribute('aria-label', '管理' + app.name)
        more.onclick = () => ctx.showAppDetail(app)
        actions.append(more)

        rowEl.append(glyph, meta, pill, actions)
        return rowEl
      })
      listBlock = card(...rows)
      listBlock.dataset.settingId = 'tab-apps'
    }
    blocks.push(needFilter ? listBlock : section('已安装', listBlock, { count: apps.length - removed }), ...wiringSection(), developerSection())

    const activeSearch = document.activeElement?.id === 'settingsAppsSearch'
      ? { from: document.activeElement.selectionStart, to: document.activeElement.selectionEnd }
      : null
    contentEl.replaceChildren(...blocks)
    if (activeSearch) {
      const input = contentEl.querySelector('#settingsAppsSearch')
      input?.focus({ preventScroll: true })
      if (input && activeSearch.from != null) input.setSelectionRange(activeSearch.from, activeSearch.to)
    }
  }

  // S-28 to S-38. The same wirings and decisions as the main 应用管理.
  function wiringSection() {
    const content = ctx.wiringContent({ leave: () => close() })
    if (!content.length) return []
    const body = card(...content)
    body.classList.add('spWirings')
    body.dataset.settingId = 'wirings'
    return [section('接线', body, { desc: '哪款应用用哪款应用的接口。在这里确认过，才能互相调用。' })]
  }

  // S-19, R-22. The owner's switch for developer mode. It opens the same trusted dialogs as the
  // main 应用管理; the switch itself never flips until the Host has switched.
  function developerSection() {
    const mode = ctx.developerState()
    const toggle = node('button', null, 'uiSwitch')
    toggle.type = 'button'
    toggle.setAttribute('role', 'switch')
    toggle.setAttribute('aria-checked', String(mode.enabled))
    toggle.setAttribute('aria-label', '开发者模式')
    toggle.append(node('span'))
    toggle.disabled = ctx.isBusy() || !!ctx.getStorage()?.admissionPaused
    toggle.onclick = () => ctx.toggleDeveloper()
    return section('', card(row({ id: 'developer-mode', title: '开发者模式', hint: ctx.developerHint(), control: toggle })))
  }

  function helpPracticeBridge() {
    return {
      canStart: !!ctx.homePage() || !!ctx.canOpenWorkbench?.(),
      sessions: ctx.getTutorialSessions?.() || [],
      start: async opts => {
        close(false)
        await ctx.startWorkbenchPractice?.(opts)
      }
    }
  }

  function renderHelp({ helpTopic = null, helpGap = null, focusHelp = false } = {}) {
    if (isEmbeddedHelpOpen() && contentEl.contains(document.getElementById('helpReader')) && !helpTopic && helpGap == null) {
      syncHelpPractice(helpPracticeBridge())
      return
    }
    contentEl.replaceChildren()
    mountEmbeddedHelp(contentEl, {
      topic: helpTopic || 'cover',
      gap: helpGap,
      focusContent: !!focusHelp,
      practice: helpPracticeBridge()
    })
  }

  // S-26, S-27. The same snapshot as the workbench and the library. Opening the page reads nothing new,
  // so the time shown is the time of the Host's own reading.
  let storageChecking = false, storageMessage = ''
  function storageSection() {
    const s = ctx.getStorage()
    const check = actionBtn(storageChecking ? '正在检查…' : '重新检查', () => {
      if (storageChecking) return
      storageChecking = true
      storageMessage = ''
      paintStorage()
      ctx.recheckStorage().then(
        next => {
          storageMessage = next.admissionPaused ? '检查没有通过，仍保持暂停。' + cause(next) + '。' :
            next.status === 'unknown' ? '仍无法确认。' + cause(next) + '。' :
            storageMessage || '检查完成，' + LEVELS[next.status].label + '。'
        },
        () => { storageMessage = '暂时连不上 Longe，没有检查。' }
      ).finally(() => { storageChecking = false; paintStorage() })
    }, 'secondary', 'refresh', 'settingsStorageCheck')
    // A disabled button drops the keyboard focus, so a running check only says that it is busy.
    check.disabled = ctx.isUnavailable()
    if (storageChecking) check.setAttribute('aria-disabled', 'true')

    const rows = []
    if (!s) rows.push(row({ title: '正在读取存储状态…' }))
    else {
      const level = LEVELS[s.status]
      const pill = node('span', null, 'spPill spStorageState ' + level.tone)
      pill.append(svgUse(level.icon), node('span', level.label))
      const why = cause(s)
      rows.push(
        row({ id: 'storage-state', title: '状态', hint: explain(s), control: pill }),
        row({ title: '可用空间', kv: true, control: node('span', Number.isFinite(s.freeBytes) && Number.isFinite(s.totalBytes)
          ? `${size(s.freeBytes)}，共 ${size(s.totalBytes)}` : '未知', 'spInfoValue') }),
        row({ title: '最近检查', kv: true, control: node('span', checkedAt(s), 'spInfoValue') }),
        row({ title: '新工作', kv: true, control: node('span', s.admissionPaused ? '已暂停'
          : s.automaticPaused ? '可以发送，自动重试已停' : '照常进行', 'spInfoValue') })
      )
      if (why) rows.push(row({ title: '原因', kv: true, control: node('span', why, 'spInfoValue') }))
    }
    const status = node('p', storageMessage, 'spSectionDesc spStorageMessage')
    status.setAttribute('role', 'status')
    const sec = section('存储健康', [card(...rows), status], { action: check })
    sec.dataset.settingId = 'storage'
    return sec
  }
  function paintStorage() {
    if (!isOpen || activeTab !== 'about') return
    const old = contentEl.querySelector('[data-setting-id="storage"]')
    if (!old) return
    const focused = old.contains(document.activeElement)
    const next = storageSection()
    // Keep the live region itself, or a screen reader never hears the result.
    const said = old.querySelector('.spStorageMessage'), say = next.querySelector('.spStorageMessage').textContent
    next.querySelector('.spStorageMessage').replaceWith(said)
    old.replaceChildren(...next.childNodes)
    if (said.textContent !== say) said.textContent = say
    if (focused) old.querySelector('#settingsStorageCheck').focus({ preventScroll: true })
  }

  // D-86 (#160). Host-trusted 4-layer storage overview, scan/clean, default-off auto-cleanup preview, and audit.
  let storageOverview = null, storageOverviewPhase = 'idle', storageOverviewEpoch = 0
  let storageScope = 'expired', storageScan = null, storageScanning = false, storageConfirming = false, storageCleaning = false, storageArchOpen = false
  let storageScanEpoch = 0
  let storageCleanSel = { safe: true, artifacts: true, practice: true, archived: new Set() }
  let storageCleanMessage = '', storageCleanError = false
  let autoPreviewData = null, autoPreviewLoading = false, autoPreviewPendingEnable = false, autoPreviewError = '', autoPreviewEpoch = 0
  let storageAuditData = null, storageAuditing = false, storageAuditEpoch = 0
  let activeConfirmClose = null

  function refreshStorageOverview(force = false) {
    if (!ctx.getStorageOverview) return
    if (!force && (storageOverviewPhase === 'loading' || storageOverviewPhase === 'loaded')) return
    storageOverviewPhase = 'loading'
    const epoch = ++storageOverviewEpoch
    ctx.getStorageOverview().then(
      data => {
        if (epoch !== storageOverviewEpoch) return
        storageOverview = data
        storageOverviewPhase = 'loaded'
        updateNavBadges()
        paintStorageCleanup()
      },
      () => {
        if (epoch === storageOverviewEpoch) storageOverviewPhase = 'idle'
      }
    )
  }

  let scanningScope = ''
  function runStorageScan(scope = storageScope) {
    // Another scope chosen during a scan starts over with it. The older answer is dropped by its epoch.
    if ((storageScanning && scope === scanningScope) || storageConfirming || storageCleaning || !ctx.scanStorage) return
    storageScope = scanningScope = scope
    storageScanning = true
    storageCleanError = false
    const epoch = ++storageScanEpoch
    paintStorageCleanup()
    ctx.scanStorage({ artifactScope: scope, retentionDays: 14, autoPreview: false }).then(
      data => {
        if (epoch !== storageScanEpoch) return
        storageScan = data
        storageCleanSel = {
          safe: data.safeResiduals.count > 0,
          artifacts: data.artifacts.count > 0,
          practice: data.practice.count > 0,
          archived: new Set()
        }
        storageCleanMessage = data.totalCandidateBytes === 0 && data.archivedAttachments.length === 0
          ? '扫描完成，当前没有可清理的冗余文件。' : ''
      },
      () => {
        if (epoch !== storageScanEpoch) return
        storageCleanError = true
        storageCleanMessage = '暂时无法扫描本机存储，请稍后重试。'
      }
    ).finally(() => {
      if (epoch === storageScanEpoch) {
        storageScanning = false
        paintStorageCleanup()
      }
    })
  }

  function selectedCleanupBytes() {
    if (!storageScan) return 0
    let total = 0
    if (storageCleanSel.safe) total += storageScan.safeResiduals.bytes
    if (storageCleanSel.artifacts) total += storageScan.artifacts.bytes
    if (storageCleanSel.practice) total += storageScan.practice.bytes
    for (const a of storageScan.archivedAttachments) {
      if (storageCleanSel.archived.has(a.id)) total += a.sizeBytes
    }
    return total
  }

  function selectedCleanupCount() {
    if (!storageScan) return 0
    let count = 0
    if (storageCleanSel.safe) count += storageScan.safeResiduals.count
    if (storageCleanSel.artifacts) count += storageScan.artifacts.count
    if (storageCleanSel.practice) count += storageScan.practice.count
    count += storageCleanSel.archived.size
    return count
  }

  function confirmDestructiveAttachments(count, bytes) {
    return new Promise(resolve => {
      const dlg = document.createElement('dialog')
      dlg.className = 'spConfirmDialog'
      const h = node('h3', '确认删除已归档附件正文')
      const p = node('p', `即将永久删除 ${count} 个已归档会话的附件正文（共 ${detailedSize(bytes)}）。删除后内容不可恢复，会话文字与附件引用将保留并显示「内容已删除」。`)
      const foot = node('div', null, 'spConfirmFoot')
      const cancel = node('button', '取消', 'secondary')
      cancel.type = 'button'
      const confirm = node('button', '确认删除附件正文', 'primary')
      confirm.type = 'button'
      let settled = false
      const done = val => {
        if (settled) return
        settled = true
        if (activeConfirmClose === cancelConfirm) activeConfirmClose = null
        if (dlg.open) dlg.close()
        dlg.remove()
        resolve(val)
      }
      const cancelConfirm = () => done(false)
      activeConfirmClose = cancelConfirm
      cancel.onclick = cancelConfirm
      confirm.onclick = () => done(true)
      dlg.addEventListener('cancel', e => { e.preventDefault(); done(false) })
      dlg.addEventListener('close', cancelConfirm)
      dlg.addEventListener('click', e => { if (e.target === dlg) done(false) })
      foot.append(cancel, confirm)
      dlg.append(h, p, foot)
      document.body.append(dlg)
      dlg.showModal()
      // D-39 / #160: destructive confirmation keeps initial focus on Cancel.
      cancel.focus({ preventScroll: true })
    })
  }

  // The button that was pressed is drawn anew, so keyboard focus would fall back to the page.
  function focusCleanup(id) {
    if (isOpen && activeTab === 'about' && document.activeElement === document.body)
      contentEl.querySelector('#' + id)?.focus({ preventScroll: true })
  }

  async function executeStorageClean() {
    if (storageCleaning || storageConfirming || !storageScan || !ctx.cleanStorage) return
    const scanSnapshot = storageScan
    const selSnapshot = {
      safe: storageCleanSel.safe,
      artifacts: storageCleanSel.artifacts,
      practice: storageCleanSel.practice,
      archivedIds: [...storageCleanSel.archived]
    }
    if (selectedCleanupCount() === 0) return
    let confirmDestructive = false
    if (selSnapshot.archivedIds.length > 0) {
      const archBytes = scanSnapshot.archivedAttachments
        .filter(a => storageCleanSel.archived.has(a.id))
        .reduce((sum, a) => sum + a.sizeBytes, 0)
      storageConfirming = true
      paintStorageCleanup()
      try {
        confirmDestructive = await confirmDestructiveAttachments(selSnapshot.archivedIds.length, archBytes)
      } finally {
        storageConfirming = false
      }
      if (!confirmDestructive || !isOpen) {
        paintStorageCleanup()
        focusCleanup('settingsStorageClean')
        return
      }
    }
    storageCleaning = true
    storageCleanError = false
    paintStorageCleanup()
    try {
      const res = await ctx.cleanStorage({
        scanId: scanSnapshot.scanId,
        generation: scanSnapshot.generation,
        includeSafeResiduals: selSnapshot.safe,
        includeArtifacts: selSnapshot.artifacts,
        includePractice: selSnapshot.practice,
        archivedAttachmentIds: selSnapshot.archivedIds,
        confirmDestructive
      })
      storageOverview = res.overview
      storageOverviewPhase = 'loaded'
      storageScan = null
      storageCleanSel = { safe: true, artifacts: true, practice: true, archived: new Set() }
      storageCleanMessage = res.message
      updateNavBadges()
    } catch (err) {
      storageCleanError = true
      storageCleanMessage = err?.code === 'STALE'
        ? '扫描结果已过期，请重新扫描后再清理。'
        : err?.code === 'STORAGE_PAUSED'
          ? '暂停保护期间无法删除已归档附件正文，请先清理产物与残留并重新检查。'
          : '清理未能完成，请重试。'
    } finally {
      storageCleaning = false
      paintStorageCleanup()
      focusCleanup('settingsStorageScan')
    }
  }

  function runAutoPreview(pendingEnable = false) {
    if (autoPreviewLoading || !ctx.scanStorage) return
    autoPreviewLoading = true
    autoPreviewPendingEnable = autoPreviewPendingEnable || pendingEnable
    autoPreviewError = ''
    const epoch = ++autoPreviewEpoch
    paintStorageCleanup()
    ctx.scanStorage({ artifactScope: 'expired', retentionDays: 30, autoPreview: true }).then(
      data => {
        if (epoch !== autoPreviewEpoch) return
        autoPreviewData = data
      },
      () => {
        if (epoch !== autoPreviewEpoch) return
        autoPreviewData = null
        autoPreviewPendingEnable = false
        autoPreviewError = '暂时无法预览自动回收清单。'
      }
    ).finally(() => {
      if (epoch === autoPreviewEpoch) {
        autoPreviewLoading = false
        paintStorageCleanup()
      }
    })
  }

  function runStorageAudit() {
    if (storageAuditing || !ctx.auditStorage) return
    storageAuditing = true
    const epoch = ++storageAuditEpoch
    paintStorageCleanup()
    ctx.auditStorage().then(
      data => { if (epoch === storageAuditEpoch) storageAuditData = data },
      () => { if (epoch === storageAuditEpoch) storageAuditData = { healthy: false, issuesCount: 1, summary: '暂时无法完成存储体检，请重试。' } }
    ).finally(() => {
      if (epoch === storageAuditEpoch) {
        storageAuditing = false
        paintStorageCleanup()
      }
    })
  }

  function storageCleanupSection() {
    const s = ctx.getStorage()
    const paused = !!s?.admissionPaused
    const ov = storageOverview
    const prefs = ctx.getPreferences()
    const autoOn = !!(prefs?.autoCleanupArtifacts ?? ov?.autoCleanupEnabled)
    const scanLocked = storageCleaning || storageConfirming

    const scanBtn = actionBtn(storageScanning ? '正在扫描…' : '扫描可清理项', () => runStorageScan(storageScope),
      'secondary', 'refresh', 'settingsStorageScan')
    scanBtn.disabled = ctx.isUnavailable() || scanLocked
    if (storageScanning) scanBtn.setAttribute('aria-disabled', 'true')

    const blocks = []

    // 1. Overview breakdown (no flicker, tabular-nums)
    const breakdownText = ov
      ? `受控产物 ${detailedSize(ov.artifactsBytes)} · 附件 ${detailedSize(ov.attachmentsBytes)} · 练习副本 ${detailedSize(ov.practiceBytes)} · 会话与回执 ${detailedSize(ov.sessionsAndReceiptsBytes)} · 倒后镜足迹 ${detailedSize(ov.rearviewBytes || 0)}`
      : '正在统计 Longe 本机档案占用…'
    const totalControl = node('div', null, 'spCleanupOverviewVal')
    totalControl.append(node('span', ov ? detailedSize(ov.totalBytes) : '—', 'spInfoValue spNums'))
    if (ov?.artifactsOverSoftCap) {
      totalControl.append(node('span', '产物已达 1 GB 提醒线', 'spPill warn'))
    }
    blocks.push(row({
      title: 'Longe 占用',
      hint: breakdownText,
      control: totalControl
    }))
    if (ov?.lastCleanup) {
      const lc = ov.lastCleanup
      const when = new Date(lc.at).toLocaleString('zh-CN')
      blocks.push(row({
        title: '最近一次清理',
        kv: true,
        control: node('span', `${when} · 已释放 ${detailedSize(lc.freedBytes)}`, 'spInfoValue spNums')
      }))
    }

    // 2. Manual scan & 4-layer selection block
    const cleanBlock = node('div', null, 'spCleanupBlock')
    const scopeRow = node('div', null, 'spCleanupBar')
    const scopeSeg = segmented('产物清理范围', [
      { value: 'expired', label: '超过 14 天', disabled: scanLocked },
      { value: 'archived_or_revoked', label: '已归档 / 撤权', disabled: scanLocked },
      { value: 'all_inactive', label: '全部非活跃', disabled: scanLocked }
    ], storageScope, next => {
      if (scanLocked) return
      storageScope = next
      if (storageScan || storageScanning) runStorageScan(next)
      else paintStorageCleanup()
    }, 'settingsStorageScope')
    scopeRow.append(node('span', '产物筛选范围', 'spCleanupLabel'), scopeSeg)
    cleanBlock.append(scopeRow)

    if (storageScan) {
      const list = node('div', null, 'spCleanupList')
      const makeCheck = (checked, disabled, title, meta, onChange) => {
        const lab = node('label', null, 'spCleanupItem' + (disabled ? ' isDisabled' : ''))
        const cb = document.createElement('input')
        cb.type = 'checkbox'
        cb.checked = checked
        cb.disabled = disabled
        cb.onchange = () => { onChange(cb.checked); paintStorageCleanup() }
        const txt = node('span', title, 'spCleanupTitle')
        const sz = node('span', meta, 'spCleanupMeta spNums')
        lab.append(cb, txt, sz)
        return lab
      }
      const sc = storageScan
      list.append(
        makeCheck(storageCleanSel.safe, sc.safeResiduals.count === 0,
          '安全残留与孤儿文件（孤儿产物、24 小时临时残留、72 小时无主草稿附件）',
          `${sc.safeResiduals.count} 项 · ${detailedSize(sc.safeResiduals.bytes)}`,
          v => { storageCleanSel.safe = v }),
        makeCheck(storageCleanSel.artifacts, sc.artifacts.count === 0,
          '可回收的命令与材料产物（保留会话日志与摘要，再次读取提示已清理释放）',
          `${sc.artifacts.count} 项 · ${detailedSize(sc.artifacts.bytes)}`,
          v => { storageCleanSel.artifacts = v }),
        makeCheck(storageCleanSel.practice, sc.practice.count === 0,
          '已删除会话遗留的离线练习副本',
          `${sc.practice.count} 项 · ${detailedSize(sc.practice.bytes)}`,
          v => { storageCleanSel.practice = v })
      )

      // Layer 3: Archived session attachments (default unchecked; disabled during STORAGE_PAUSED)
      const archWrap = node('details', null, 'spCleanupArchived')
      archWrap.open = storageArchOpen
      archWrap.ontoggle = () => { storageArchOpen = archWrap.open }
      const archSum = node('summary', null, 'spCleanupArchivedHead')
      archSum.append(
        node('span', `已归档会话的附件正文（默认不选，删除后不可恢复）`),
        node('span', `${sc.archivedAttachments.length} 项 · ${detailedSize(sc.archivedAttachmentsBytes)}`, 'spCleanupMeta spNums')
      )
      archWrap.append(archSum)
      if (paused) {
        archWrap.append(node('p', '暂停保护期间请先清理上方产物与残留并点击「重新检查」，恢复后再删除附件正文。', 'spCleanupHint'))
      } else if (sc.archivedAttachments.length === 0) {
        archWrap.append(node('p', '当前没有可单独清理的已归档附件正文。', 'spCleanupHint'))
      } else {
        const archList = node('div', null, 'spCleanupArchList')
        for (const att of sc.archivedAttachments) {
          archList.append(makeCheck(storageCleanSel.archived.has(att.id), false,
            `${att.name}（${att.sessionTitle || '已归档会话'}）`,
            detailedSize(att.sizeBytes),
            v => { if (v) storageCleanSel.archived.add(att.id); else storageCleanSel.archived.delete(att.id) }))
        }
        archWrap.append(archList)
      }
      list.append(archWrap)

      if (sc.protectedCount > 0) {
        const forkNote = sc.protectedForkAttachmentCount > 0
          ? `（含 ${sc.protectedForkAttachmentCount} 项被未归档活跃分支共享的归档附件）` : ''
        list.append(node('p', `另有 ${sc.protectedCount} 项位于未发草稿、运行中任务或活跃分支中${forkNote}，已自动保护不动。`, 'spCleanupHint'))
      }

      const selBytes = selectedCleanupBytes()
      const selCount = selectedCleanupCount()
      const actions = node('div', null, 'spCleanupActions')
      const cancelBtn = node('button', '取消', 'secondary')
      cancelBtn.type = 'button'
      cancelBtn.disabled = scanLocked
      cancelBtn.onclick = () => { if (!scanLocked) { storageScan = null; paintStorageCleanup() } }
      const execBtn = node('button', storageCleaning ? '正在清理…' : `清理已选 ${selCount > 0 ? detailedSize(selBytes) : ''}`.trim(), 'primary')
      execBtn.type = 'button'
      execBtn.id = 'settingsStorageClean'
      execBtn.disabled = scanLocked || selCount === 0
      execBtn.onclick = () => executeStorageClean()
      actions.append(cancelBtn, execBtn)
      cleanBlock.append(list, actions)
    } else {
      cleanBlock.append(node('p', '先扫描报数、看清大小再确认；绝不触碰会话原始日志、发布回执、凭据配置、应用包与用户项目目录。', 'spCleanupHint'))
    }

    if (storageCleanMessage) {
      const msgRow = node('div', null, 'spCleanupStatusRow')
      const msgP = node('p', storageCleanMessage, 'spCleanupStatus' + (storageCleanError ? ' bad' : ''))
      msgP.setAttribute('role', 'status')
      msgRow.append(msgP)
      if (paused && !storageCleanError) {
        const recheckNow = node('button', '立即重新检查', 'primary')
        recheckNow.type = 'button'
        recheckNow.onclick = () => contentEl.querySelector('#settingsStorageCheck')?.click()
        msgRow.append(recheckNow)
      }
      cleanBlock.append(msgRow)
    }
    blocks.push(cleanBlock)

    // 3. Default-off automatic cleanup rule + mandatory preview (D-86 Candidate B)
    const autoControls = node('div', null, 'spCleanupAutoControls')
    const previewBtn = node('button', autoPreviewLoading ? '预览中…' : '预览将清理项', 'secondary')
    previewBtn.type = 'button'
    previewBtn.id = 'settingsAutoCleanPreview'
    previewBtn.disabled = ctx.isUnavailable() || autoPreviewLoading
    previewBtn.onclick = () => runAutoPreview(false)
    const autoSw = switcher('自动回收过期产物', autoOn, next => {
      if (next) {
        runAutoPreview(true)
      } else {
        autoPreviewPendingEnable = false
        autoPreviewData = null
        autoPreviewError = ''
        savePref({ autoCleanupArtifacts: false }, '已关闭自动回收过期产物').then(ok => {
          if (!ok) return
          storageCleanError = false
          storageCleanMessage = '已关闭自动回收过期产物。'
          refreshStorageOverview(true)
          paintStorageCleanup()
        })
      }
    })
    autoSw.id = 'settingsAutoCleanToggle'
    autoSw.disabled = ctx.isUnavailable() || paused
    autoControls.append(previewBtn, autoSw)
    blocks.push(row({
      title: '自动回收过期产物（默认关闭）',
      hint: paused
        ? '暂停保护期间无法修改设置，恢复后可开关。'
        : '仅自动清理超 30 天或超 1 GB 软上限的非活跃受控产物及安全残留，绝不触碰附件、会话与回执。',
      control: autoControls
    }))
    if (autoPreviewError) {
      const errP = node('p', autoPreviewError, 'spCleanupStatus bad')
      errP.setAttribute('role', 'alert')
      blocks.push(errP)
    }
    if (autoPreviewData) {
      const box = node('div', null, 'spAutoPreviewBox')
      const cnt = autoPreviewData.safeResiduals.count + autoPreviewData.artifacts.count
      const bytes = autoPreviewData.safeResiduals.bytes + autoPreviewData.artifacts.bytes
      box.append(node('p', cnt === 0
        ? '预览结果：当前没有命中自动回收条件（超 30 天或超 1 GB 软上限）的非活跃产物或残留。'
        : `预览结果：当前将清理 ${cnt} 项（约 ${detailedSize(bytes)}，其中残留 ${autoPreviewData.safeResiduals.count} 项、产物 ${autoPreviewData.artifacts.count} 项），绝不触碰附件、会话与回执。`, 'spCleanupHint'))
      const rowBtns = node('div', null, 'spCleanupActions')
      const hideBtn = node('button', '关闭预览', 'secondary')
      hideBtn.type = 'button'
      hideBtn.onclick = () => { autoPreviewData = null; autoPreviewPendingEnable = false; autoPreviewError = ''; paintStorageCleanup() }
      rowBtns.append(hideBtn)
      if (autoPreviewPendingEnable && !autoOn && !paused) {
        const enableBtn = node('button', '确认开启自动回收', 'primary')
        enableBtn.type = 'button'
        enableBtn.id = 'settingsAutoCleanConfirm'
        enableBtn.onclick = async () => {
          autoPreviewPendingEnable = false
          autoPreviewData = null
          const ok = await savePref({ autoCleanupArtifacts: true }, '已开启自动回收过期产物')
          if (!ok) return
          storageCleanError = false
          storageCleanMessage = '已开启自动回收过期产物（仅清理超 30 天或超 1 GB 软上限的非活跃产物及安全残留）。'
          refreshStorageOverview(true)
          paintStorageCleanup()
        }
        rowBtns.append(enableBtn)
      }
      box.append(rowBtns)
      blocks.push(box)
    }

    // 4. Read-only storage audit
    const auditBtn = node('button', storageAuditing ? '体检中…' : '开始体检', 'secondary')
    auditBtn.type = 'button'
    auditBtn.id = 'settingsStorageAudit'
    auditBtn.disabled = ctx.isUnavailable() || storageAuditing
    auditBtn.onclick = () => runStorageAudit()
    blocks.push(row({
      title: '存储体检（只检查，不删除）',
      hint: storageAuditData ? storageAuditData.summary : '核对受控产物索引、附件引用与临时残留是否账实一致，仅报告计数不删除文件。',
      control: auditBtn
    }))

    const sec = section('存储清理与体检', card(...blocks), { action: scanBtn })
    sec.dataset.settingId = 'storage-cleanup'
    return sec
  }

  function paintStorageCleanup() {
    if (!isOpen || activeTab !== 'about') return
    const old = contentEl.querySelector('[data-setting-id="storage-cleanup"]')
    if (!old) return
    const next = storageCleanupSection()
    old.replaceChildren(...next.childNodes)
  }

  // R-54, R-55 (#225). Shared 4-column plain-text freeze exporter for D-67 settings "运行状态与关于".
  // Preview and downloaded file use the exact same bytes (no sessionId/operationId, minute timestamps only).
  let rearviewSummary = null, rearviewSummaryPhase = 'idle', rearviewSummaryEpoch = 0
  let rearviewEpoch = 0, rearviewSnapshot = null, rearviewLoading = false, rearviewMessage = '', rearviewError = false

  function refreshRearviewSummary(force = false) {
    if (!ctx.getRearviewSummary) return
    if (!force && (rearviewSummaryPhase === 'loading' || rearviewSummaryPhase === 'loaded')) return
    rearviewSummaryPhase = 'loading'
    if (force) paintRearview()
    const epoch = ++rearviewSummaryEpoch
    ctx.getRearviewSummary().then(
      data => {
        if (epoch !== rearviewSummaryEpoch) return
        rearviewSummary = data
        rearviewSummaryPhase = 'loaded'
        paintRearview()
      },
      () => {
        if (epoch !== rearviewSummaryEpoch) return
        rearviewSummaryPhase = 'failed'
        rearviewSummary = null
        paintRearview()
      }
    )
  }

  async function loadRearviewFreeze(downloadAfter) {
    if (rearviewLoading || !ctx.getRearviewFreeze) return
    if (downloadAfter && !rearviewSnapshot?.lines) return
    const epoch = ++rearviewEpoch
    rearviewLoading = true
    rearviewError = false
    paintRearview()
    try {
      // Freeze once. A new event between review and download needs a new preview.
      const snap = downloadAfter ? rearviewSnapshot : await ctx.getRearviewFreeze()
      if (epoch !== rearviewEpoch) return
      if (typeof snap?.text !== 'string' || !Number.isSafeInteger(snap.lines) || snap.lines < 0 ||
          new TextEncoder().encode(snap.text).length !== snap.bytes) throw new Error('invalid snapshot')
      rearviewSnapshot = snap
      if (snap.lines === 0) {
        rearviewMessage = '当前还没有可导出的系统足迹。'
      } else {
        if (downloadAfter) {
          const blob = new Blob([snap.text], { type: 'text/plain;charset=utf-8' })
          const url = URL.createObjectURL(blob)
          const a = document.createElement('a')
          a.href = url
          a.download = 'longe-rearview-freeze.txt'
          document.body.append(a)
          a.click()
          a.remove()
          setTimeout(() => URL.revokeObjectURL(url), 1000)
          rearviewMessage = `已开始下载预览中的 ${snap.lines} 条足迹（${detailedSize(snap.bytes)}）。`
        } else {
          rearviewMessage = `已载入冻结快照（${snap.lines} 条 · ${detailedSize(snap.bytes)}）。`
        }
      }
    } catch {
      if (epoch !== rearviewEpoch) return
      rearviewError = true
      if (!downloadAfter) {
        rearviewSnapshot = null
      }
      rearviewMessage = downloadAfter ? '下载没有开始，请重试。' : '暂时无法读取诊断快照，请重新预览。'
    } finally {
      if (epoch === rearviewEpoch) {
        rearviewLoading = false
        paintRearview()
      }
    }
  }

  function rearviewStats() {
    const sum = rearviewSummary
    const paused = !!sum?.paused || !!ctx.getStorage()?.admissionPaused
    const rows = [
      row({
        title: '记录范围与隐私',
        hint: '只在本机记录处理步骤和结果，不会自动上传。✓ 表示完成，? 表示结果未知，! 表示失败。'
      }),
      row({
        title: '账本占用',
        kv: true,
        control: node('span', sum
          ? `${detailedSize(sum.totalBytes)} / ${detailedSize(sum.capBytes)}`
          : '—', 'spInfoValue spNums')
      }),
      row({
        title: '足迹计数',
        kv: true,
        control: node('span', sum
          ? `共 ${sum.entryCount + sum.openCount} 条（✓ ${sum.okCount} · ? ${sum.unknownCount} · ! ${sum.failedCount}）`
          : rearviewSummaryPhase === 'failed' ? '统计读取失败，请刷新' : '正在读取…', 'spInfoValue spNums')
      })
    ]
    if (paused) {
      rows.push(row({
        title: '写入状态',
        hint: '存储处于暂停保护或磁盘写入受限状态，倒后镜已静默停写；预览与导出仍照常可用。',
        control: node('span', '已静默停写', 'spPill warn')
      }))
    }

    return rows
  }

  function rearviewSection() {
    const refreshBtn = actionBtn('刷新统计', () => refreshRearviewSummary(true), 'secondary', 'refresh', 'settingsRearviewRefresh')
    const actions = node('div', null, 'spRearviewActions')
    actions.append(
      actionBtn('预览诊断快照', () => loadRearviewFreeze(false), 'secondary', null, 'settingsRearviewPreview'),
      actionBtn('导出诊断快照', () => loadRearviewFreeze(true), 'primary', null, 'settingsRearviewExport')
    )
    const foot = node('div', null, 'spRearviewFoot')
    foot.append(
      node('p', '先预览再导出。文件仅含时间（UTC，精确到分钟）、足迹编号、处理步骤和结果，不含会话或操作编号。', 'spCleanupHint'),
      actions
    )
    const msg = node('p', null, 'spSectionDesc spRearviewMessage')
    msg.setAttribute('role', 'status')
    const sec = section('倒后镜诊断快照', [card(foot), msg], { action: refreshBtn })
    sec.dataset.settingId = 'rearview'
    updateRearview(sec)
    return sec
  }

  // Statistics can arrive while a user is scrolling, selecting text or tabbing through controls.
  // Keep the controls, preview and live status mounted across those updates.
  function updateRearview(sec) {
    const unavailable = ctx.isUnavailable()
    const refresh = sec.querySelector('#settingsRearviewRefresh')
    refresh.disabled = unavailable || rearviewSummaryPhase === 'loading'
    refresh.setAttribute('aria-busy', String(rearviewSummaryPhase === 'loading'))
    const foot = sec.querySelector('.spRearviewFoot')
    for (const old of sec.querySelectorAll('.spCard > .spRow')) old.remove()
    foot.before(...rearviewStats())
    const preview = sec.querySelector('#settingsRearviewPreview')
    preview.textContent = rearviewLoading ? '读取中…' : '预览诊断快照'
    preview.disabled = unavailable
    preview.setAttribute('aria-busy', String(rearviewLoading))
    preview.setAttribute('aria-disabled', String(unavailable || rearviewLoading))
    sec.querySelector('#settingsRearviewExport').disabled = unavailable || rearviewLoading || !rearviewSnapshot?.lines
    const pre = sec.querySelector('#settingsRearviewText')
    if (!rearviewSnapshot) pre?.remove()
    else if (pre?.snapshot !== rearviewSnapshot) {
      const next = node('pre', rearviewSnapshot.lines ? rearviewSnapshot.text : '当前还没有可导出的系统足迹。', 'spRearviewPreview')
      next.id = 'settingsRearviewText'
      next.tabIndex = 0
      next.setAttribute('aria-label', '冻结快照公开四列预览')
      next.snapshot = rearviewSnapshot
      if (pre) pre.replaceWith(next)
      else foot.after(next)
    }
    const msg = sec.querySelector('.spRearviewMessage')
    msg.classList.toggle('bad', rearviewError)
    if (msg.textContent !== rearviewMessage) msg.textContent = rearviewMessage
  }

  function paintRearview() {
    if (!isOpen || activeTab !== 'about') return
    const sec = contentEl.querySelector('[data-setting-id="rearview"]')
    if (sec) updateRearview(sec)
  }

  function renderAbout() {
    refreshStorageOverview()
    refreshRearviewSummary()
    const snap = ctx.getSnapshot()
    const unavailable = ctx.isUnavailable()
    const r = snap?.runtime

    if (healthPhase === 'idle') {
      healthPhase = 'loading'
      fetch('/health/ready', { cache: 'no-store', credentials: 'omit' })
        .then(res => res.ok ? res.json() : null)
        .then(data => {
          healthInfo = data
          healthPhase = data ? 'loaded' : 'failed'
          if (isOpen && activeTab === 'about') renderAbout()
        })
        .catch(() => { healthPhase = 'failed' })
    }

    const headBlock = node('div', null, 'spAboutHead')
    headBlock.dataset.settingId = 'about-host'
    const mark = svgUse('longe')
    mark.setAttribute('viewBox', '0 0 24 24')
    mark.setAttribute('class', 'drawing spAboutMark')
    mark.setAttribute('shape-rendering', 'crispEdges')
    const meta = node('div', null, 'spAboutMeta')
    const revShort = healthInfo?.revision && healthInfo.revision !== 'unversioned'
      ? healthInfo.revision.slice(0, 10) : '本地构建'
    meta.append(
      node('h3', 'Longe Host'),
      node('p', `版本 ${healthInfo?.version || '1.0.0'} · 修订 ${revShort}`)
    )
    const connPill = node('span', unavailable ? '未连接' : r?.ready ? '已连接' : '未就绪',
      'spPill ' + (unavailable ? 'bad' : r?.ready ? 'ok' : 'warn'))
    headBlock.append(mark, meta, connPill)

    const aboutCard = card(
      headBlock,
      row({
        title: '运行环境',
        kv: true,
        control: node('span', healthInfo?.environment === 'development' ? '本机调试版（回环隔离）' : (healthInfo?.environment || '本机'), 'spInfoValue')
      }),
      row({
        title: '实例标识',
        kv: true,
        control: node('span', healthInfo?.instance ? healthInfo.instance.slice(0, 12) : '—', 'spInfoValue mono')
      })
    )

    // Live Runtime section (synced with Host snapshot)
    const refreshBtn = actionBtn(runtimeReloading ? '刷新中…' : '刷新运行状态', () => {
      if (runtimeReloading) return
      runtimeReloading = true
      healthPhase = 'idle'
      refreshStorageOverview(true)
      renderAbout()
      Promise.resolve(ctx.refreshState()).finally(() => {
        runtimeReloading = false
        if (isOpen && activeTab === 'about') renderAbout()
      })
    }, 'secondary', 'refresh', 'settingsReloadRuntime')
    refreshBtn.disabled = runtimeReloading

    const runtimeRows = []
    if (r) {
      runtimeRows.push(
        row({
          id: 'about-runtime',
          title: '宿主状态',
          kv: true,
          control: node('span', unavailable ? '上次记录（未连接）' : r.ready ? '运行中' : '未就绪', 'spInfoValue')
        }),
        row({
          title: '运行中的应用',
          kv: true,
          control: node('span', `${r.applications.length} 个`, 'spInfoValue')
        }),
        row({
          title: '插件实例',
          kv: true,
          control: node('span', `${r.active} 个活跃，${r.pending} 个等待，${r.failed} 个失败`, 'spInfoValue')
        })
      )
      for (const entry of r.applications) {
        const app = snap.applications.find(a => a.key === entry.key)
        runtimeRows.push(row({
          title: app?.name || '应用',
          hint: '当前生效运行作用域',
          control: node('span', '第 ' + entry.generation + ' 代', 'spPill ok')
        }))
      }
    } else {
      runtimeRows.push(row({ title: '正在读取宿主运行状态…' }))
    }

    const blocks = [
      pageHeader('运行状态与关于', '查看 Longe Host 版本信息、实时运行作用域与宿主服务。', [refreshBtn]),
      section('关于 Longe', aboutCard),
      section('运行概览', card(...runtimeRows)),
      storageSection(),
      storageCleanupSection(),
      rearviewSection()
    ]

    if (r?.services?.length) {
      const svcRows = r.services.map(name => {
        const el = row({
          title: HOST_SERVICES[name] || '其他服务',
          kv: true,
          control: node('span', '已注册', 'spInfoValue')
        })
        el.title = name
        return el
      })
      blocks.push(section('宿主服务', card(...svcRows), { desc: '以下宿主服务随本机进程就绪并隔离提供。' }))
    }

    contentEl.replaceChildren(...blocks)
  }

  function renderActiveTab(opts = {}) {
    if (!isOpen) return
    const keepScroll = !opts.resetScroll
    const prevTop = keepScroll ? mainEl.scrollTop : 0
    const activeEl = document.activeElement
    const focusKey = activeEl && contentEl.contains(activeEl)
      ? (activeEl.id ? '#' + CSS.escape(activeEl.id)
        : activeEl.dataset?.deskStyle ? `[data-desk-style="${CSS.escape(activeEl.dataset.deskStyle)}"]`
        : activeEl.dataset?.dock ? `[data-dock="${CSS.escape(activeEl.dataset.dock)}"]`
        : null)
      : null
    const focusHostId = activeEl && contentEl.contains(activeEl)
      ? activeEl.closest('[data-setting-id]')?.dataset.settingId || null
      : null
    const wireFocus = activeEl && contentEl.contains(activeEl) && activeEl.dataset?.wire
      ? { row: activeEl.closest('[data-row]')?.dataset.row || null, word: activeEl.dataset.wire }
      : null
    switch (activeTab) {
      case 'general': renderGeneral(); break
      case 'appearance': renderAppearance(); break
      case 'providers': renderProviders(opts); break
      case 'usage': renderUsage(); break
      case 'terminal': renderTerminal(); break
      case 'shortcuts': renderShortcuts(); break
      case 'apps': renderApps(); break
      case 'help': renderHelp(opts); break
      case 'about': renderAbout(); break
    }
    if (keepScroll && activeTab !== 'providers' && activeTab !== 'usage' && activeTab !== 'help') {
      mainEl.scrollTop = prevTop
      if (wireFocus) {
        const box = contentEl.querySelector('.spWirings')
        const line = [...(box?.querySelectorAll('[data-row]') ?? [])].find(item => item.dataset.row === wireFocus.row)
        const target = [...(line?.querySelectorAll('[data-wire]') ?? [])].find(b => b.dataset.wire === wireFocus.word) ??
          line?.querySelector('[data-wire]')
        if (target && !target.disabled) target.focus({ preventScroll: true })
      } else if (focusKey) {
        const scope = focusHostId ? contentEl.querySelector(`[data-setting-id="${CSS.escape(focusHostId)}"]`) || contentEl : contentEl
        const target = scope.querySelector(focusKey)
        if (target && !target.disabled) target.focus({ preventScroll: true })
      }
    }
  }

  // ---- Open / Close & Global Keyboard --------------------------------------------------------

  function open(tab = 'general', { trigger = null, focusProvider = null, modelsSession = null, helpTopic = null, helpGap = null, focusHelp = false, focusSetting = null, autoScanStorage = false } = {}) {
    if (ctx.isEnded()) return
    for (const menu of document.querySelectorAll(':popover-open')) {
      try { menu.hidePopover() } catch {}
    }
    closePopup()
    if (!isOpen) {
      triggerEl = trigger || document.activeElement
      isOpen = true
      root.hidden = false
      layoutEl.inert = true
    } else if (trigger) {
      triggerEl = trigger
    }
    if (modelsSession) {
      pendingModelsSession = modelsSession
    }
    mobileNavOpen = false
    storageMessage = ''
    appsNotice = ''
    appsNoticeBad = false
    paintAppsNotice()
    prefMessage = ''
    prefMessageBad = false
    if (tab === 'about') { storageOverviewPhase = 'idle'; rearviewSummaryPhase = 'idle' }
    if (ctx.getPreferences().revision < 0) ctx.reloadPreferences?.()
    selectTab(tab, { focusProvider, helpTopic, helpGap, focusHelp: focusHelp || tab === 'help' })
    updateNavBadges()
    if (tab !== 'providers' && tab !== 'usage' && tab !== 'help') {
      heading.focus({ preventScroll: true })
    }
    if (focusSetting) contentEl.querySelector(`[data-setting-id="${focusSetting}"]`)?.scrollIntoView({ block: 'start' })
    if (autoScanStorage && tab === 'about') runStorageScan(storageScope)
    ctx.onOpenChange?.(true, activeTab)
  }

  function close(restoreFocus = true) {
    if (!isOpen) return
    isOpen = false
    rearviewEpoch++
    rearviewSummaryEpoch++
    rearviewSummaryPhase = 'idle'
    rearviewSummary = rearviewSnapshot = null
    rearviewLoading = rearviewError = false
    rearviewMessage = ''
    contentEl.querySelector('#settingsRearviewText')?.remove()
    appsNotice = ''
    appsNoticeBad = false
    paintAppsNotice()
    cancelPendingHighlight()
    activeConfirmClose?.()
    clearSearch()
    closePopup()
    unmountHeavyTabs(null)
    root.hidden = true
    layoutEl.inert = false
    const session = pendingModelsSession
    pendingModelsSession = null
    if (session) session.resolve(true)
    ctx.onOpenChange?.(false, activeTab)
    if (restoreFocus) {
      const trigger = triggerEl
      triggerEl = null
      const visible = item => item?.isConnected && item.getClientRects().length ? item : null
      const restore = () => {
        const target = visible(trigger) || visible(document.getElementById('openSettings')) || visible(document.getElementById('toggleNav'))
        target?.focus({ preventScroll: true })
        return !!target && document.activeElement === target
      }
      // A window that just narrowed hides the rail before the layout shows its disclosure button.
      // Try once more after that layout pass, unless focus has moved on by then.
      if (!restore()) requestAnimationFrame(() => {
        const now = document.activeElement
        if (!isOpen && (!now || now === document.body || root.contains(now))) restore()
      })
    } else {
      triggerEl = null
    }
  }

  // Open embedded Model Providers from authority picker and resolve when closed/dismissed.
  function openModelsAuthority({ focus = null, register }) {
    return new Promise(resolve => {
      let settled = false
      const finish = value => {
        if (settled) return
        settled = true
        register?.(null)
        resolve(value)
      }
      register?.(() => {
        if (pendingModelsSession?.resolve === finish) {
          pendingModelsSession = null
          if (isOpen && activeTab === 'providers') unmountHeavyTabs(null)
          finish(false)
          if (isOpen && activeTab === 'providers') renderProviders()
        }
      })
      open('providers', { focusProvider: focus, modelsSession: { resolve: finish, focus } })
    })
  }

  // Global keyboard handler: Cmd+, / Ctrl+, toggles settings; Esc closes settings when top layer is clear
  document.addEventListener('keydown', e => {
    if (layoutEl.classList.contains('detachedWindow')) return
    const mod = mac ? e.metaKey && !e.ctrlKey : e.ctrlKey && !e.metaKey
    if (mod && !e.altKey && !e.shiftKey && e.code === 'Comma' && !e.repeat && !e.isComposing) {
      if (document.querySelector('dialog[open]:not(.embeddedHelp)')) return
      e.preventDefault()
      if (isOpen) close()
      else open('general')
      return
    }
    if (!isOpen) return
    if (e.key === 'Escape' && !e.defaultPrevented) {
      if (document.querySelector('dialog[open]:not(.embeddedHelp), :popover-open, .uiPopup')) return
      if (searchQuery) {
        e.preventDefault()
        clearSearch()
        searchWidget.item.focus({ preventScroll: true })
        return
      }
      if (activeTab === 'help' && handleEmbeddedEscape()) {
        e.preventDefault()
        return
      }
      e.preventDefault()
      close()
    }
  })

  // Close search dropdown when clicking outside search wrap
  root.addEventListener('pointerdown', e => {
    if (!searchResults.hidden && !searchWrap.contains(e.target)) {
      searchResults.hidden = true
      searchWidget.item.setAttribute('aria-expanded', 'false')
      searchWidget.item.removeAttribute('aria-activedescendant')
    }
  })

  return {
    open,
    close,
    openModelsAuthority,
    get openState() { return isOpen },
    get activeTab() { return activeTab },
    setAppsNotice(text = '', bad = false) {
      if (!isOpen || activeTab !== 'apps') return
      appsNotice = text || ''
      appsNoticeBad = !!bad
      paintAppsNotice()
    },
    setUsageSummary(summary) {
      usageSummary = summary
      updateNavBadges()
    },
    reloadUsage() {
      usageHandle?.reload?.()
    },
    sync({ reason = '', resumed = false } = {}) {
      updateNavBadges()
      syncDeveloperBadge()
      if (!isOpen) return
      if (reason === 'storage') {
        if (resumed) storageMessage = RESUMED
        if (activeTab === 'about') { paintStorage(); paintStorageCleanup() }
        else if (activeTab === 'apps') renderActiveTab()
        return
      }
      if (activeTab === 'providers') {
        const bridge = ctx.getModelsBridge()
        if (!bridge || bridge.leaseKey !== providersLeaseKey) renderProviders()
        return
      }
      if (activeTab === 'usage') {
        const bridge = ctx.getUsageBridge()
        if (!bridge || bridge.leaseKey !== usageLeaseKey) renderUsage()
        return
      }
      if (activeTab === 'help') {
        syncHelpPractice(helpPracticeBridge())
        return
      }
      if (reason === 'preferences' && ['general', 'appearance', 'terminal', 'shortcuts'].includes(activeTab)) {
        renderActiveTab()
      } else if (reason === 'layout' && activeTab === 'appearance') {
        renderActiveTab()
      } else if (reason === 'rail' && activeTab === 'general') {
        renderActiveTab()
      } else if (reason === 'state' && ['apps', 'about'].includes(activeTab)) {
        renderActiveTab()
      }
    }
  }
}
