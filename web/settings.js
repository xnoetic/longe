// D-67. Cindy-inspired full-screen Settings page in the trusted Host document.
// Organizes general, appearance & layout, model providers, usage & quota, terminal,
// shortcuts, application management, built-in help, and runtime/about into one searchable hub
// without ever unmounting active application iframes or running terminals.
import { closePopup, confirmSheet, node, picker, searchBox, switcher } from './controls.js'
import { handleEmbeddedEscape, isEmbeddedHelpOpen, mountEmbeddedHelp, syncHelpPractice, unmountEmbeddedHelp } from './help.js'
import { mountCentre } from './models.js'
import { openUsage } from './usage.js'
import { mountAgentAccess } from './agent-access.js'
import { extractReferencedUris } from './references.js'
import { LEVELS, RESUMED, cause, checkedAt, detailedSize, explain, size } from './storage.js'

const mac = /Mac|iPhone|iPad/.test(navigator.platform)
const MOD = mac ? '⌘' : 'Ctrl'
const ALT = mac ? '⌥' : 'Alt'
const SHIFT = mac ? '⇧' : 'Shift'

const TABS = [
  { id: 'general', label: '通用', icon: 'settings', group: 0 },
  { id: 'appearance', label: '外观与布局', icon: 'palette', group: 0 },
  { id: 'providers', label: '模型提供方', icon: 'models', group: 1, wide: true, fill: true },
  { id: 'web', label: '搜索与取页', icon: 'search', group: 1 },
  { id: 'usage', label: '用量与额度', icon: 'usage', group: 1, wide: true, fill: true },
  { id: 'terminal', label: '终端', icon: 'terminal', group: 1 },
  { id: 'shortcuts', label: '快捷键', icon: 'keyboard', group: 1 },
  { id: 'agent-access', label: 'Agent 权限', icon: 'shield', group: 2, wide: true, fill: true },
  { id: 'apps', label: '应用管理', icon: 'apps', group: 2 },
  { id: 'accounts', label: '账户', icon: 'account', group: 2 },
  { id: 'help', label: '帮助与教程', icon: 'help', group: 2, wide: true, fill: true, flush: true },
  { id: 'about', label: '运行状态与关于', icon: 'info', group: 2 }
]

const TAB_MAP = Object.fromEntries(TABS.map(t => [t.id, t]))

const SEARCH_CATALOG = [
  { id: 'send-shortcut', tab: 'general', title: '发送消息快捷键', section: '消息与输入', keywords: 'enter send 换行 发送 快捷键 回车 ⌘' },
  { id: 'rail-grouping', tab: 'general', title: '会话分组方式', section: '会话列表', keywords: '项目 项目树 单列表 分组 侧栏' },
  { id: 'rail-sorting', tab: 'general', title: '会话排序方式', section: '会话列表', keywords: '排序 最近更新 创建时间 手动 拖动' },
  { id: 'rail-archive', tab: 'general', title: '已归档会话显示', section: '会话列表', keywords: '归档 隐藏 显示 筛选' },
  { id: 'session-tags', tab: 'general', title: '会话标签管理', section: '会话标签', keywords: '标签 分组 会话组 首选 tag group 排序 重命名 删除' },
  { id: 'guard-repeated-call', tab: 'general', title: '同调用同结果退化守卫阈值', section: '高级设置 · 回合退化守卫', keywords: '高级 退化 守卫 空转 重复调用 20 loop guard repeated' },
  { id: 'guard-reasoning-span', tab: 'general', title: '推理逐字复读跨度阈值', section: '高级设置 · 回合退化守卫', keywords: '高级 退化 守卫 推理 复读 4000 reasoning loop' },
  { id: 'guard-runaway-args', tab: 'general', title: '工具参数失控尾部窗口', section: '高级设置 · 回合退化守卫', keywords: '高级 退化 守卫 参数 失控 重复 16384 runaway args' },
  { id: 'stream-idle-timeout', tab: 'general', title: '流式基础静默超时（秒）', section: '高级设置 · 流式静默看门狗', keywords: '高级 流式 静默 看门狗 超时 60 推理 240 stream idle watchdog timeout' },
  { id: 'stream-absolute-timeout', tab: 'general', title: '单次流式后备上限（分钟）', section: '高级设置 · 流式静默看门狗', keywords: '高级 流式 后备 上限 60 分钟 长回答 stream absolute timeout' },
  { id: 'theme-mode', tab: 'appearance', title: '主题模式（浅色 / 深色 / 跟随系统）', section: '主题模式', keywords: '深色 浅色 暗黑 夜间 日间 跟随系统 宣纸清琉 月夜青墨 dark light system theme' },
  { id: 'show-landscape', tab: 'appearance', title: '二十四节气画景', section: '二十四节气画景', keywords: '节气 山水 背景 壁纸 画景 转盘 wallpaper season' },
  { id: 'show-solar-term-name', tab: 'appearance', title: '显示节气名称', section: '二十四节气画景', keywords: '左上角 二十四节气 节气名称 转盘 solar term' },
  { id: 'solar-dial', tab: 'appearance', title: '打开节气转盘', section: '二十四节气画景', keywords: '节气 转盘 预览 演示' },
  { id: 'desk-style', tab: 'appearance', title: '案头的样式', section: '案头', keywords: '案头 样式 临水 釉色 desk' },
  { id: 'desk-hints', tab: 'appearance', title: '常做的事，提醒我留下来', section: '案头', keywords: '案头 提醒 常做 重复 留下 应用' },
  { id: 'chat-width', tab: 'appearance', title: '对话内容宽度', section: '工作区布局', keywords: '宽屏 标准 栏宽 居中 阅读 宽度 chat width' },
  { id: 'nav-position', tab: 'appearance', title: '项目与会话栏位置', section: '工作区布局', keywords: '侧栏 左侧 右侧 停靠 导航' },
  { id: 'side-position', tab: 'appearance', title: '并排栏位置', section: '工作区布局', keywords: '并排 并排栏 辅助栏 左侧 右侧 停靠' },
  { id: 'toggle-pages', tab: 'appearance', title: '显示顶栏页面标签', section: '工作区布局', keywords: '标签 页签 顶栏 tabs' },
  { id: 'focus-mode', tab: 'appearance', title: '专注模式（只看主区）', section: '工作区布局', keywords: '专注 只看主区 隐藏侧栏 focus' },
  { id: 'reset-layout', tab: 'appearance', title: '重置布局', section: '工作区布局', keywords: '重置 恢复默认 布局 宽度 reset' },
  { id: 'tab-providers', tab: 'providers', title: '模型提供方与智能路由', section: '模型提供方', keywords: '模型 提供方 密钥 api key openai anthropic deepseek 路由 provider model' },
  { id: 'tab-web', tab: 'web', title: '搜索服务与联网授权', section: '搜索与取页', keywords: '网站 联网 授权 密钥 搜索 取页 web' },
  { id: 'tab-usage', tab: 'usage', title: '用量与额度总览', section: '用量与额度', keywords: '用量 额度 限额 余额 提醒 耗尽 账号 巡检 usage quota' },
  { id: 'terminal-shell', tab: 'terminal', title: '默认 Shell', section: '终端环境', keywords: '终端 shell zsh bash fish 命令行' },
  { id: 'terminal-font-size', tab: 'terminal', title: '终端字号', section: '终端环境', keywords: '终端 字号 字体 大小 font size' },
  { id: 'terminal-history', tab: 'terminal', title: '历史命令补全', section: '行内自动补全', keywords: '终端 自动补全 历史 命令' },
  { id: 'terminal-completion', tab: 'terminal', title: '命令与路径补全', section: '行内自动补全', keywords: '终端 自动补全 路径 文件名' },
  { id: 'terminal-model-assist', tab: 'terminal', title: '模型智能补全', section: '行内自动补全', keywords: '终端 模型 补全 ai 建议' },
  { id: 'tab-shortcuts', tab: 'shortcuts', title: '键盘快捷键速查', section: '快捷键', keywords: '快捷键 键盘 按键 组合键 shortcut keymap' },
  { id: 'tab-agent-access', tab: 'agent-access', title: 'Agent 应用访问权限与流向', section: 'Agent 权限', keywords: 'agent 权限 访问 白板 拾页 日历 仅本机 默认读取 开关 关闭未用 permission access whiteboard' },
  { id: 'tab-apps', tab: 'apps', title: '应用管理与签名包', section: '应用管理', keywords: '应用 管理 安装 卸载 停用 启用 重装 导出 打包 随附 app package pack' },
  { id: 'tab-accounts', tab: 'accounts', title: '远端账户与授权', section: '账户', keywords: '账户 切换账户 添加账户 移除 登录 授权 退出 撤权 身份提供方 issuer clientId account oauth' },
  { id: 'wirings', tab: 'apps', title: '应用之间的接线', section: '应用管理', keywords: '接线 接口 提供方 使用方 撤回 更换 接替 确认 wiring' },
  { id: 'app-loopback', tab: 'apps', title: '本机地址', section: '应用管理', keywords: '联网 回环 loopback localhost 127.0.0.1 假服务 network' },
  { id: 'remote-access', tab: 'apps', title: '个人远端接入', section: '应用管理', keywords: '远端 远程 隧道 配对 吊销 紧急断开 relay remote' },
  { id: 'help-cover', tab: 'help', helpTopic: 'cover', title: '帮助与教程简介', section: '帮助与教程', keywords: '帮助 教程 文档 说明书 指南 help tutorial manual' },
  { id: 'help-start', tab: 'help', helpTopic: 'start', title: '第一次使用 Longe', section: '帮助与教程', keywords: '入门 新手 安装 签名包 添加应用 start' },
  { id: 'help-agent', tab: 'help', helpTopic: 'agent', title: '使用 Longe Agent 工作台', section: '帮助与教程', keywords: '工作台 agent 权限 上下文 附件 技能' },
  { id: 'help-lesson', tab: 'help', helpTopic: 'lesson', title: '会议室练习与工作台实操', section: '帮助与教程', keywords: '教程 练习 会议室 语义设计 实操 间隔 lesson practice tutorial' },
  { id: 'update-auto-check', tab: 'about', title: '自动检查更新', section: '软件更新', keywords: '更新 自动检查 sparkle 版本 update' },
  { id: 'update-auto-download', tab: 'about', title: '自动后台下载', section: '软件更新', keywords: '更新 自动下载 后台下载 sparkle update' },
  { id: 'about-host', tab: 'about', title: '关于 Longe Host', section: '关于', keywords: '版本 修订 关于 宿主 version about' },
  { id: 'storage', tab: 'about', title: '存储健康', section: '存储健康', keywords: '磁盘 硬盘 空间 存储 已满 写满 暂停 重新检查 disk storage' },
  { id: 'storage-cleanup', tab: 'about', title: '存储清理与体检', section: '存储清理与体检', keywords: '清理 磁盘 空间 产物 缓存 释放 体检 自动回收 cleanup audit artifacts' },
  { id: 'rearview', tab: 'about', title: '倒后镜诊断快照', section: '倒后镜诊断快照', keywords: '倒后镜 足迹 诊断 导出 快照 排查 rearview freeze' },
  { id: 'about-runtime', tab: 'about', title: '运行状态与宿主服务', section: '运行状态', keywords: '运行状态 宿主 服务 插件 实例 刷新 健康 命令执行环境 命令解释器 搜索路径 health runtime shell PATH' }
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
  if (cls === 'icon') b.title = label
  else b.append(node('span', label))
  b.onclick = onclick
  return b
}

// Bring `parent` to exactly `children`. Those already in it, in the same order, are never taken out: even
// a brief absence costs an element its keyboard focus, caret, scroll and an unfinished IME composition.
function arrange(parent, children) {
  for (const old of [...parent.childNodes]) if (!children.includes(old)) old.remove()
  let at = parent.firstChild
  for (const child of children) {
    if (child === at) at = at.nextSibling
    else parent.insertBefore(child, at)
  }
}

// Esc that only puts the candidates away, Enter that only commits the letters. WebKit may already have
// ended the composition when it reports such a key, which then still carries keyCode 229.
const forInputMethod = e => e.isComposing || e.keyCode === 229

function tagNameBox(label, commitBtn) {
  const input = node('input', null, 'spTagInput')
  input.type = 'text'
  input.maxLength = 24
  input.setAttribute('aria-label', label)
  input.onkeydown = e => {
    if (e.key !== 'Enter' || forInputMethod(e)) return
    // The default Enter action would also activate the newly focused confirmation button.
    e.preventDefault()
    if (!e.repeat && input.value.trim() && !commitBtn.disabled) commitBtn.click()
  }
  return input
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
  let accountsNotice = ''
  let accountsNoticeTone = ''
  let accountsNoticeUrl = ''
  let accountsPollTimer = 0
  let accountsCountdownTimer = 0
  let accountsActiveLogins = new Map() // loginId -> { appKey, slotId }
  let accountsPollSnapshots = new Map() // loginId -> last observed state fingerprint
  let accountsExpandedPerms = new Set() // `${appId}:${slotId}`
  let accountsDeviceFeedback = new Map() // loginId -> { copied, statusText, statusTone, copyTimer }
  let accountsBusy = false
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
  let orgTagMessage = ''
  let orgTagMessageBad = false
  let orgTagBusy = false
  let confirmingDeleteTagId = ''
  let highlightTimer = 0
  let jumpRaf = 0

  // Embedded heavy panels & cached data
  let providersHandle = null
  let providersLeaseKey = ''
  let pendingModelsSession = null // { resolve, focus } when opened from composer authority picker
  let usageHandle = null
  let usageLeaseKey = ''
  let agentAccessHandle = null
  let activeModuleView = null
  let moduleViewEpoch = 0
  let renderedProvidersModKey = ''
  let renderedUsageModKey = ''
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
  let commandInfo = null, commandPending = false
  const expandedPaths = new Set()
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

  sidebarHead.append(backBtn, heading, mobileNavBtn, mobileSearchBtn)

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
    contentEl.querySelector('.spHighlight')?.classList.remove('spHighlight')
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
      if (fold) fold.open = true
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

  function closeActiveModuleView() {
    moduleViewEpoch++
    const current = activeModuleView
    activeModuleView = null
    if (current?.viewId) ctx.closeModuleView?.(current.viewId)
  }

  function unmountHeavyTabs(keepTab = null) {
    if (keepTab !== 'providers' && providersHandle) {
      const h = providersHandle
      providersHandle = null
      providersLeaseKey = ''
      renderedProvidersModKey = ''
      h.close(true)
    }
    if (keepTab !== 'usage' && usageHandle) {
      const h = usageHandle
      usageHandle = null
      usageLeaseKey = ''
      renderedUsageModKey = ''
      h.close()
    }
    if (keepTab !== 'agent-access' && agentAccessHandle) {
      const h = agentAccessHandle
      agentAccessHandle = null
      h.close()
    }
    if (activeModuleView && (keepTab !== (activeModuleView.kind === 'models' ? 'providers' : 'usage'))) {
      closeActiveModuleView()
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
      if (activeTab === 'accounts') ctx.readAccounts?.().catch(() => {})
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
      prefMessage = '设置保存未确认，请核对后重试。'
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
        // All queued choices were made against the same, now unconfirmed base.
        if (ok) flushPref(nextPatch, nextNote, nextResolvers)
        else for (const resolve of nextResolvers) resolve(false)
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

    // 4. D-106 / #261. Global custom session tags management (create, rename, reorder, delete).
    paintSessionTags()

    arrange(contentEl, [
      pageHeader('通用', '调整消息输入、会话列表、会话标签、用户级指令与高级护栏偏好。所有改动立即保存到本机配置。'),
      inputSection,
      railSection,
      tagsSection,
      instrSection,
      updateAdvanced(prefs)
    ])
  }

  // D-108. Keep the fields mounted: replacing the next input while the previous save finishes
  // would blur it, commit a partial number and interrupt keyboard navigation.
  const updateAdvanced = createAdvancedSettings()
  function createAdvancedSettings() {
    const GUARD_DEFAULTS = {
      repeatedCallThreshold: 20,
      reasoningLoopMinSpan: 4000,
      runawayArgsWindow: 16384,
      streamIdleTimeoutSeconds: 60,
      streamAbsoluteTimeoutMinutes: 60
    }
    const fields = new Map()
    const note = node('p', null, 'spStatusNote bad')
    note.id = 'advancedSettingsNotice'
    note.setAttribute('role', 'alert')
    function showError(message) {
      note.textContent = message
      note.hidden = !message
    }
    showError('')

    function numField({ id, label, key, min, max, step = 1, unit, floorOnly = false, saved }) {
      const wrap = node('div', null, 'spNumField')
      const input = node('input', null, 'uiInput spNumInput')
      input.type = 'text'
      input.id = id
      input.inputMode = 'numeric'
      input.pattern = '[0-9]*'
      input.autocomplete = 'off'
      input.setAttribute('role', 'spinbutton')
      input.setAttribute('aria-label', label)
      input.setAttribute('aria-valuemin', String(min))
      input.setAttribute('aria-valuemax', String(max))
      let value, dirty = false
      function display(number) {
        input.value = String(number)
        input.setAttribute('aria-valuenow', String(number))
      }
      fields.set(key, next => {
        value = floorOnly ? Math.max(min, next) : next
        if (!dirty) display(value)
        return value
      })
      input.addEventListener('input', () => { dirty = true })
      input.addEventListener('blur', () => {
        if (!dirty) return
        dirty = false
        const text = input.value.trim()
        const raw = /^\d+$/.test(text) ? Number(text) : NaN
        if (!Number.isInteger(raw) || raw < min || raw > max) {
          display(value)
          showError(!Number.isInteger(raw) ? `${label}须填写整数。` : floorOnly
            ? `${label}不可低于默认值 ${min}（最大 ${max}），且不可关闭。`
            : `${label}须在 ${min} 至 ${max} ${unit}之间。`)
          return
        }
        showError('')
        display(raw)
        if (raw !== value) savePref({ [key]: raw }, saved)
      })
      input.addEventListener('keydown', e => {
        if (e.key === 'Enter' && !e.isComposing) {
          e.preventDefault()
          input.blur()
        } else if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && !e.isComposing) {
          e.preventDefault()
          const cur = /^\d+$/.test(input.value.trim()) ? Number(input.value.trim()) : value
          const next = Math.max(min, Math.min(max, cur + (e.key === 'ArrowUp' ? step : -step)))
          display(next)
          dirty = true
        }
      })
      wrap.append(input, node('span', unit, 'spNumUnit'))
      return wrap
    }

    const resetAdvBtn = actionBtn('恢复默认', () => {
      showError('')
      savePref({ ...GUARD_DEFAULTS }, '已恢复高级设置的默认阈值。')
    }, 'secondary', null, 'resetAdvancedGuards')

    const advFold = node('details', null, 'spAdvancedFold')
    advFold.id = 'advancedSettingsFold'

    const advSummary = node('summary', null, 'spAdvancedSummary')
    const advSumText = node('div', null, 'spRowText')
    advSumText.append(
      node('span', '高级设置', 'spRowTitle'),
      node('span', '回合退化守卫与流式静默看门狗', 'spRowHint')
    )
    advSummary.append(advSumText)

    const advBody = node('div', null, 'spAdvancedBody')
    advBody.append(
      node('div', '回合退化守卫（不可关闭，仅允许调高；完全访问下同样生效）', 'spAdvSubhead'),
      row({
        id: 'guard-repeated-call',
        title: '同调用同结果次数阈值',
        hint: `默认 ${GUARD_DEFAULTS.repeatedCallThreshold} 次（20–200 次）。连续以相同参数调用同一工具并得到相同结果时停下。`,
        control: numField({
          id: 'guardRepeatedCallInput',
          label: '同调用同结果次数阈值',
          key: 'repeatedCallThreshold',
          min: GUARD_DEFAULTS.repeatedCallThreshold,
          max: 200,
          step: 1,
          unit: '次',
          floorOnly: true,
          saved: '已保存同调用同结果阈值。'
        })
      }),
      row({
        id: 'guard-reasoning-span',
        title: '推理逐字复读最小跨度',
        hint: `默认 ${GUARD_DEFAULTS.reasoningLoopMinSpan} 字符（4000–32000 字符）。仅认尾部逐字重复且至少 4 遍，换说法不误伤。`,
        control: numField({
          id: 'guardReasoningSpanInput',
          label: '推理逐字复读最小跨度',
          key: 'reasoningLoopMinSpan',
          min: GUARD_DEFAULTS.reasoningLoopMinSpan,
          max: 32000,
          step: 500,
          unit: '字符',
          floorOnly: true,
          saved: '已保存推理复读跨度阈值。'
        })
      }),
      row({
        id: 'guard-runaway-args',
        title: '工具参数失控尾部窗口',
        hint: `默认 ${GUARD_DEFAULTS.runawayArgsWindow} 字符（16384–131072 字符）。尾部完全由长度 ≤256 字符单元重复构成时取消流。`,
        control: numField({
          id: 'guardRunawayArgsInput',
          label: '工具参数失控尾部窗口',
          key: 'runawayArgsWindow',
          min: GUARD_DEFAULTS.runawayArgsWindow,
          max: 131072,
          step: 1024,
          unit: '字符',
          floorOnly: true,
          saved: '已保存参数失控窗口阈值。'
        })
      }),
      node('div', '流式静默看门狗', 'spAdvSubhead'),
      row({
        id: 'stream-idle-timeout',
        title: '基础分片静默阈值',
        hint: '默认 60 秒。',
        control: numField({
          id: 'streamIdleTimeoutInput',
          label: '基础分片静默阈值',
          key: 'streamIdleTimeoutSeconds',
          min: 15,
          max: 600,
          step: 5,
          unit: '秒',
          saved: '已保存流式基础静默阈值。'
        })
      }),
      row({
        id: 'stream-absolute-timeout',
        title: '单次流式后备上限',
        hint: '默认 60 分钟（安全范围 15–240 分钟）。持续收到数据分片的长回答在上限内不会被掐断。',
        control: numField({
          id: 'streamAbsoluteTimeoutInput',
          label: '单次流式后备上限',
          key: 'streamAbsoluteTimeoutMinutes',
          min: 15,
          max: 240,
          step: 5,
          unit: '分钟',
          saved: '已保存单次流式后备上限。'
        })
      })
    )
    const idleHint = advBody.querySelector('[data-setting-id="stream-idle-timeout"] .spRowHint')
    advBody.append(note)
    const advFoot = node('div', null, 'spAdvFoot')
    advFoot.append(
      node('span', '修改将在下一轮请求生效。', 'spRowHint'),
      resetAdvBtn
    )
    advBody.append(advFoot)
    advFold.append(advSummary, advBody)
    const advSection = section('', card(advFold))

    return prefs => {
      const values = {}
      for (const [key, sync] of fields) {
        const value = Number(prefs[key]) || GUARD_DEFAULTS[key]
        values[key] = sync(value)
      }
      resetAdvBtn.disabled = Object.keys(values).every(key => values[key] === GUARD_DEFAULTS[key])
      const idle = values.streamIdleTimeoutSeconds
      const keepalive = Math.max(10, Math.min(idle - 5, Math.floor(idle / 2)))
      idleHint.textContent = `默认 60 秒（安全范围 15–600 秒）。开启推理自动 4 倍（当前 ${idle * 4} 秒）；见过保活后全静默按 ${keepalive} 秒判死连接。`
      return advSection
    }
  }

  // D-106. The shell redraws this page whenever anything refreshes. The tag section and its two name
  // boxes are made once and stay in the page while the rest is rebuilt around them, so a half-typed
  // name and the caret in it outlive every refresh.
  const tagsCard = card()
  tagsCard.dataset.settingId = 'session-tags'
  const tagsSection = section('会话标签', tagsCard, {
    desc: '给同一件事里不同执行者的会话打上阶段或角色标签；拆散会话组后标签保留。',
    count: 0
  })
  const newTagBtn = actionBtn('新建标签', null, 'secondary', 'plus', 'addSessionTagBtn')
  const newTagInput = tagNameBox('新建会话标签名称', newTagBtn)
  newTagInput.id = 'newSessionTagInput'
  newTagInput.placeholder = '输入新标签名（1–24 字）'
  const newTagRow = node('div', null, 'spTagAddRow')
  newTagRow.append(newTagInput, newTagBtn)
  let renaming = null

  function startRenaming(tag) {
    const saveBtn = actionBtn('保存', null, 'primary')
    const cancelBtn = actionBtn('取消', () => { renaming = null; paintSessionTags() }, 'secondary')
    const input = tagNameBox('重命名标签', saveBtn)
    input.value = tag.name
    input.addEventListener('keydown', e => {
      if (e.key === 'Escape' && !forInputMethod(e)) { e.stopPropagation(); cancelBtn.click() }
    })
    const box = node('div', null, 'spTagEditBar')
    box.append(input, saveBtn, cancelBtn)
    const item = node('div', null, 'spRow spTagRow')
    item.dataset.tagId = tag.id
    const notice = node('p', null, 'spRowHint')
    notice.id = 'tagRenameNotice'
    notice.setAttribute('role', 'status')
    notice.hidden = true
    input.setAttribute('aria-describedby', notice.id)
    item.append(box, notice)
    renaming = { id: tag.id, name: tag.name, item, input, saveBtn, cancelBtn, notice }
    orgTagMessage = ''
    confirmingDeleteTagId = ''
    paintSessionTags()
    input.focus()
    input.select()
  }

  function paintSessionTags() {
    const orgState = ctx.getOrganizationState?.()
    const orgBridge = ctx.getOrganizationBridge?.()
    tagsSection.querySelector('.spCountBadge').textContent = String(orgState?.tags?.length ?? 0)
    if (!orgBridge || !orgState) {
      return arrange(tagsCard, [row({
        title: '自定义会话标签',
        hint: '打开 Agent 工作台后，可在这里创建、重命名、调序或删除全局会话标签。'
      })])
    }
    if (orgState.organizationBroken) {
      return arrange(tagsCard, [row({
        title: '自定义会话标签（只读）',
        hint: '会话组与标签元数据损坏，已切为只读展示，暂不能增删改标签。'
      })])
    }

    const tags = orgState.tags || []
    const sessions = orgState.sessions || []
    const usageCount = tagId => sessions.filter(s => !s.tutorial && Array.isArray(s.tagIds) && s.tagIds.includes(tagId)).length

    if (renaming && !tags.some(t => t.id === renaming.id)) renaming = null
    const runOrgMutation = async (payload, okMsg, input = null) => {
      if (orgTagBusy) return
      orgTagBusy = true
      orgTagMessage = ''
      orgTagMessageBad = false
      // Lock only the submitted draft. A disabled input drops focus, and a late refocus steals it.
      if (input) {
        input.focus({ preventScroll: true })
        input.readOnly = true
      }
      paintSessionTags()
      try {
        // Confirm the version the user saw. An intervening window must cause a fresh review.
        await orgBridge.call({ expectedOrgRevision: orgState.orgRevision ?? 0, ...payload })
        orgTagMessage = okMsg
        orgTagMessageBad = false
        // Only a name that was used leaves its box.
        if (input === newTagInput) input.value = ''
        if (input === renaming?.input) renaming = null
        confirmingDeleteTagId = ''
        ctx.onOrganizationChanged?.()
      } catch (e) {
        const code = e?.code || ''
        orgTagMessage = code === 'DUPLICATE_NAME' || code === 'CONFLICT'
          ? '已存在同名标签（忽略大小写），请换一个名称。'
          : code === 'LIMIT'
            ? '全局标签已达 64 枚上限。'
            : code === 'STORAGE_PAUSED'
              ? '本机存储空间不足，已暂停写入。'
              : code === 'STALE'
                ? '其他窗口更新了标签列表，请核对后再试。'
                : '未能保存标签变更，请核对输入后再试。'
        orgTagMessageBad = true
        ctx.onOrganizationChanged?.()
      } finally {
        if (input) input.readOnly = false
        orgTagBusy = false
        if (isOpen && activeTab === 'general') paintSessionTags()
      }
    }

    const full = tags.length >= 64
    // Reaching the limit in another window must not interrupt a composition in progress.
    newTagInput.disabled = full && !newTagInput.value && document.activeElement !== newTagInput
    newTagBtn.disabled = orgTagBusy || full
    newTagBtn.onclick = () => {
      const clean = newTagInput.value.trim()
      if (!clean) return
      runOrgMutation({ action: 'createTag', name: clean }, `已新建标签「${clean}」。`, newTagInput)
    }
    const items = [newTagRow]
    if (full) items.push(node('p', '已有 64 枚标签，删除一枚后可继续新建。', 'spStatusNote'))

    if (!tags.length) {
      const suggest = node('div', null, 'spTagSuggest')
      suggest.append(node('span', '常用建议：', 'spRowHint'))
      for (const word of ['设计', '实现', 'Review', '验证']) {
        const chip = actionBtn('+ ' + word, () => {
          runOrgMutation({ action: 'createTag', name: word }, `已新建标签「${word}」。`)
        }, 'secondary spTagSuggestBtn')
        chip.disabled = orgTagBusy
        suggest.append(chip)
      }
      items.push(suggest)
    } else {
      for (let i = 0; i < tags.length; i++) {
        const t = tags[i]
        if (renaming?.id === t.id) {
          const { input, item, saveBtn, cancelBtn, notice } = renaming
          if (renaming.name !== t.name) {
            renaming.name = t.name
            notice.textContent = `另一扇窗口已改为「${t.name}」。你的输入已保留。`
            notice.hidden = false
          }
          saveBtn.disabled = orgTagBusy
          cancelBtn.disabled = input.readOnly
          saveBtn.onclick = async () => {
            const clean = input.value.trim()
            if (!clean) return
            if (!notice.hidden) {
              input.focus({ preventScroll: true })
              const confirmed = await confirmSheet('标签名已更改', `要把「${t.name}」改为「${clean}」吗？`, '确认保存', false)
              // This click confirms only the name shown in the dialog. The Host also checks the
              // revision captured by this handler, including changes this window hasn't seen yet.
              if (!confirmed || !isOpen || !input.isConnected || renaming?.input !== input || renaming.name !== t.name) return
            }
            runOrgMutation({ action: 'renameTag', tagId: t.id, name: clean }, `已将标签重命名为「${clean}」。`, input)
          }
          items.push(item)
        } else {
          const used = usageCount(t.id)
          const item = node('div', null, 'spRow spTagRow')
          item.dataset.tagId = t.id
          const text = node('div', null, 'spRowText')
          text.append(node('span', t.name, 'spRowTitle'), node('span', used ? `已用于 ${used} 条会话` : '尚未贴在会话上', 'spRowHint'))
          const controls = node('div', null, 'spRowControl spTagActions')
          const upBtn = actionBtn('上移', () => {
            const ids = tags.map(x => x.id)
            ;[ids[i - 1], ids[i]] = [ids[i], ids[i - 1]]
            runOrgMutation({ action: 'reorderTags', tagIds: ids }, '已调整标签顺序。')
          }, 'icon', 'chevron-up')
          upBtn.setAttribute('aria-label', `上移标签「${t.name}」`)
          upBtn.disabled = orgTagBusy || i === 0

          const downBtn = actionBtn('下移', () => {
            const ids = tags.map(x => x.id)
            ;[ids[i], ids[i + 1]] = [ids[i + 1], ids[i]]
            runOrgMutation({ action: 'reorderTags', tagIds: ids }, '已调整标签顺序。')
          }, 'icon', 'chevron-down')
          downBtn.setAttribute('aria-label', `下移标签「${t.name}」`)
          downBtn.disabled = orgTagBusy || i === tags.length - 1

          const renameBtn = actionBtn('重命名', () => startRenaming(t), 'secondary')
          renameBtn.disabled = orgTagBusy || !!renaming

          controls.append(upBtn, downBtn, renameBtn)
          if (confirmingDeleteTagId === t.id) {
            const confirmBtn = actionBtn(`确认删除${used ? `（${used} 条受影响）` : ''}`, () => {
              runOrgMutation({ action: 'deleteTag', tagId: t.id }, `已删除标签「${t.name}」。`)
            }, 'danger')
            confirmBtn.disabled = orgTagBusy
            const cancelDel = actionBtn('取消', () => { confirmingDeleteTagId = ''; paintSessionTags() }, 'secondary')
            controls.append(confirmBtn, cancelDel)
          } else {
            const delBtn = actionBtn('删除', () => {
              confirmingDeleteTagId = t.id
              paintSessionTags()
            }, 'secondary')
            delBtn.disabled = orgTagBusy
            controls.append(delBtn)
          }
          item.append(text, controls)
          items.push(item)
        }
      }
    }

    if (orgTagMessage) {
      const note = node('p', orgTagMessage, 'spStatusNote' + (orgTagMessageBad ? ' bad' : ''))
      note.setAttribute('role', 'status')
      items.push(note)
    }
    arrange(tagsCard, items)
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

    const sidePosCtrl = segmented('并排栏位置', [
      { value: 'left', label: '左侧', icon: 'left', dataDock: 'left', ariaLabel: '将并排栏放在左侧' },
      { value: 'right', label: '右侧', icon: 'right', dataDock: 'right', ariaLabel: '将并排栏放在右侧' }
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
        title: '并排栏位置',
        hint: layout.stack ? '窄屏时，并排栏在主区下方。' : '并排打开另一应用时，并排栏停靠的位置。',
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
      hint: '两种随时换，上面的应用和 Agent 不动。深浅色跟着上面的主题走。',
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

  function moduleKeyOf(mod) {
    if (!mod) return ''
    return [mod.status, mod.own ? 'own' : 'ext', mod.provider?.key || '', mod.idle?.key || '', mod.consentSerial ?? '', mod.moduleEpoch ?? 0].join(':')
  }

  function makeFallbackBanner(kind, mod) {
    const label = kind === 'models' ? '模型配置' : '用量与额度'
    const banner = node('div', null, 'spModuleBanner')
    const copy = node('div', null, 'spModuleBannerCopy')
    const extra = kind === 'models' ? ' 请回到会话重新选择模型。' : ''
    copy.append(
      node('strong', '已自动回到工作台自带的「' + label + '」'),
      node('p', '接替应用「' + mod.idle.name + '」已停用或需修复。原有设置与密钥仍保存在工作台。' + extra)
    )
    banner.append(copy, actionBtn('管理接线', () => selectTab('apps'), 'secondary'))
    return banner
  }

  function renderModuleReplacement(kind, mod) {
    const tabId = kind === 'models' ? 'providers' : 'usage'
    const label = kind === 'models' ? '模型配置' : '用量与额度'
    const pageTitle = kind === 'models' ? '模型提供方' : '用量与额度'
    const modKey = moduleKeyOf(mod)
    if (activeModuleView?.kind === kind && activeModuleView.modKey === modKey) return
    unmountHeavyTabs(null)
    if (kind === 'models') renderedProvidersModKey = modKey
    else renderedUsageModKey = modKey

    const banner = node('div', null, 'spModuleBanner')
    const copy = node('div', null, 'spModuleBannerCopy')
    const providerName = mod.provider?.name || '接替应用'
    copy.append(
      node('strong', '「' + label + '」当前由「' + providerName + '」接替'),
      node('p', '原有设置与密钥仅保存在工作台。停用或卸载接替应用后，自动换回自带界面。')
    )
    const actions = node('div', null, 'spModuleBannerActions')
    if (mod.status === 'stopped' && mod.provider?.key) {
      actions.append(actionBtn('打开接替应用', () => {
        close()
        ctx.openAppByKey?.(mod.provider.key)
      }, 'secondary'))
    }
    actions.append(actionBtn('管理接线', () => selectTab('apps'), 'secondary'))
    banner.append(copy, actions)

    const slot = node('div', null, 'spModuleSlot')
    slot.dataset.moduleSlot = kind
    slot.dataset.moduleStatus = mod.status

    if (mod.status !== 'replaced' || !mod.provider?.key || !ctx.openModuleView) {
      const box = node('div', null, 'spEmptyState')
      const iconBox = node('div', null, 'spEmptyIcon')
      iconBox.append(svgUse(kind === 'models' ? 'models' : 'usage'))
      box.append(
        iconBox,
        node('h3', mod.status === 'reconfirm' ? '接线正在等待重新确认' : '接替应用「' + providerName + '」当前未打开'),
        node('p', mod.status === 'reconfirm'
          ? '请在「应用管理」中核对并重新确认接线，或换回工作台自带模块。'
          : '打开「' + providerName + '」页面即可显示其界面，也可随时在「应用管理」换回工作台自带。')
      )
      slot.replaceChildren(box)
      contentEl.replaceChildren(pageHeader(pageTitle), banner, slot)
      return
    }

    const loading = node('p', '正在加载接替应用视图…', 'spInfoValue muted')
    slot.replaceChildren(loading)
    contentEl.replaceChildren(pageHeader(pageTitle), banner, slot)

    const turn = ++moduleViewEpoch
    ctx.openModuleView({
      kind,
      providerKey: mod.provider.key,
      hostAppKey: mod.hostAppKey,
      consentSerial: mod.consentSerial
    }).then(opened => {
      if (turn !== moduleViewEpoch || !isOpen || activeTab !== tabId) {
        if (opened?.viewId) ctx.closeModuleView?.(opened.viewId)
        return
      }
      activeModuleView = { viewId: opened.viewId, kind, modKey }
      const frame = document.createElement('iframe')
      frame.className = 'spModuleFrame'
      frame.title = providerName + ' · ' + label
      // D-71 point 8, R-93. Strictly opaque sandbox without allow-same-origin, Host API, or secrets.
      frame.setAttribute('sandbox', 'allow-scripts')
      frame.setAttribute('referrerpolicy', 'no-referrer')
      frame.dataset.moduleViewId = opened.viewId
      frame.dataset.moduleProvider = mod.provider.packageId || mod.provider.key
      frame.srcdoc = opened.html
      slot.replaceChildren(frame)
    }).catch(error => {
      if (turn !== moduleViewEpoch || !isOpen || activeTab !== tabId) return
      const errBox = node('div', null, 'spEmptyState')
      errBox.append(
        node('h3', '暂时无法打开接替视图'),
        node('p', error?.code === 'UNAVAILABLE'
          ? '该应用当前打开的活动视图已达上限（每应用配额 8 个），请先关闭多余视图。'
          : '接替应用视图未就绪，可在「应用管理」查看状态或换回工作台自带。')
      )
      slot.replaceChildren(errBox)
    })
  }

  function renderProviders({ focusProvider = null } = {}) {
    const mod = ctx.getWorkbenchModule?.('models')
    if (mod && !mod.own) return renderModuleReplacement('models', mod)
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
        ...(mod?.status === 'fallback' && mod.idle ? [makeFallbackBanner('models', mod)] : []),
        box
      )
      return
    }
    const key = bridge.leaseKey
    const modKey = moduleKeyOf(mod)
    if (providersHandle && providersLeaseKey === key && renderedProvidersModKey === modKey) {
      if (focusProvider) providersHandle.focusRoute(focusProvider)
      return
    }
    unmountHeavyTabs(null)
    contentEl.replaceChildren()
    providersLeaseKey = key
    renderedProvidersModKey = modKey
    if (mod?.status === 'fallback' && mod.idle) {
      contentEl.append(makeFallbackBanner('models', mod))
    }
    const host = node('div', null, 'spModuleBuiltinHost')
    contentEl.append(host)
    providersHandle = mountCentre({
      container: host,
      call: bridge.call,
      explain: bridge.explain,
      focus: focusProvider,
      onChanged: () => ctx.onModelsChanged?.()
    })
  }

  // S-13, R-5. The trusted Host owns the credential field and revocation controls. No iframe receives either.
  let webLease = ''
  function renderWebSettings() {
    const bridge = ctx.getModelsBridge()
    webLease = bridge?.leaseKey || ''
    const reload = () => renderWebSettings()
    const title = pageHeader('搜索与取页', '搜索词会发给你配置的服务，取页会直接访问目标网站。计划模式不提供这两项工具。', [
      actionBtn('刷新', reload, 'secondary', 'refresh', 'webRefresh')
    ])
    const host = node('div', null, 'spWebSettings')
    contentEl.replaceChildren(title, host)
    if (!bridge) {
      const open = ctx.canOpenWorkbench() && actionBtn('打开 Agent 工作台', () => { close(); ctx.openWorkbench() })
      host.append(card(row({ title: '打开 Agent 工作台后配置搜索服务', control: open })))
      return
    }
    const current = () => isOpen && activeTab === 'web' && host.isConnected && bridge.leaseKey === ctx.getModelsBridge()?.leaseKey
    const message = node('p', '正在读取设置…', 'spSectionDesc')
    message.setAttribute('role', 'status')
    host.append(message)
    const explain = err => err.code === 'STALE' ? '设置已改变，请刷新后重试。'
      : err.code === 'BAD_INPUT' ? '请输入公开的 HTTPS 服务地址和有效密钥。地址中不能带查询参数。'
      : bridge.explain(err)
    function show(data, notice = '') {
      if (!current()) return
      const endpoint = node('input', null, 'spTagInput')
      endpoint.type = 'url'
      endpoint.autocomplete = 'off'
      endpoint.id = 'webEndpoint'
      endpoint.setAttribute('aria-label', '搜索服务地址')
      endpoint.placeholder = 'HTTPS 搜索接口地址'
      endpoint.maxLength = 4096
      endpoint.value = data.endpoint || ''
      const secret = node('input', null, 'spTagInput')
      secret.type = 'password'
      secret.id = 'webCredential'
      secret.setAttribute('aria-label', '搜索服务密钥')
      secret.autocomplete = 'new-password'
      secret.maxLength = 4096
      secret.placeholder = data.configured ? '密钥已保存，修改时请重新输入' : '输入密钥'
      const save = actionBtn('保存', () => change('save', { endpoint: endpoint.value.trim(), secret: secret.value }), 'primary', null, 'webSave')
      const clear = actionBtn('清除服务和密钥', () => change('clear'), 'secondary', null, 'webClear')
      function validate() { save.disabled = !data.available || !endpoint.value.trim() || !secret.value }
      endpoint.oninput = secret.oninput = validate
      endpoint.disabled = secret.disabled = !data.available
      validate()
      const error = node('span', data.available ? notice : '本机安全存储不可用，暂时无法配置。', 'spRowHint')
      error.setAttribute('role', 'status')
      const buttons = node('div', null, 'spRowControl')
      if (data.endpoint) buttons.append(clear)
      buttons.append(save)
      const config = card(
        row({ title: '服务地址', control: endpoint }),
        row({ title: '密钥', control: secret }),
        row({ title: data.configured ? '已配置' : data.endpoint ? '密钥不可用，请重新保存' : '未配置', control: buttons, wrap: true })
      )
      config.lastChild.firstChild.append(error)
      const grants = (data.grants || []).map(g => row({
        title: g.title,
        hint: g.perCall ? '已读取项目内容，每次联网都要批准' : '已允许本会话联网',
        control: actionBtn('撤回授权', () => change('revoke', { session: g.session, permission: g.permission }))
      }))
      if (!grants.length) grants.push(row({ title: '还没有授权的会话' }))
      host.replaceChildren(
        section('搜索服务', config, { desc: '使用兼容 Brave Search API 的接口。密钥仅存入本机安全存储。更改或清除服务将撤回现有授权。' }),
        section('联网授权', card(...grants), { desc: '首次使用时按会话确认。读过项目文件后，每次发送前都会显示查询词或网址，请逐次核对。' })
      )
      async function change(action, args = {}) {
        if (!current()) return
        secret.value = ''
        for (const item of host.querySelectorAll('button, input')) item.disabled = true
        error.textContent = '正在处理…'
        try {
          const next = await bridge.call('webSettingsChange', { action, revision: data.revision, ...args })
          show(next, action === 'save' ? '已保存' : action === 'clear' ? '已清除服务和密钥' : '已撤回授权')
        } catch (err) {
          if (!current()) return
          error.textContent = explain(err)
          for (const item of host.querySelectorAll('button, input')) item.disabled = false
          validate()
        }
      }
    }
    bridge.call('webSettings').then(data => show(data), err => { if (current()) message.textContent = explain(err) })
  }

  function renderUsage() {
    const mod = ctx.getWorkbenchModule?.('usage')
    if (mod && !mod.own) return renderModuleReplacement('usage', mod)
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
        ...(mod?.status === 'fallback' && mod.idle ? [makeFallbackBanner('usage', mod)] : []),
        box
      )
      return
    }
    const key = bridge.leaseKey
    const modKey = moduleKeyOf(mod)
    if (usageHandle && usageLeaseKey === key && renderedUsageModKey === modKey) return
    unmountHeavyTabs(null)
    contentEl.replaceChildren()
    usageLeaseKey = key
    renderedUsageModKey = modKey
    if (mod?.status === 'fallback' && mod.idle) {
      contentEl.append(makeFallbackBanner('usage', mod))
    }
    const host = node('div', null, 'spModuleBuiltinHost')
    contentEl.append(host)
    ctx.activateUsagePolling?.()
    usageHandle = openUsage({
      container: host,
      call: bridge.call,
      openModels: () => selectTab('providers'),
      onSummary: snap => {
        ctx.onUsageSummary?.(snap)
      }
    })
  }

  function renderAgentAccess() {
    if (agentAccessHandle) return
    unmountHeavyTabs(null)
    contentEl.replaceChildren()
    const host = node('div', null, 'spModuleBuiltinHost')
    contentEl.append(host)
    agentAccessHandle = mountAgentAccess({
      container: host,
      getSnapshot: days => ctx.getAgentAccess(days),
      setMode: body => ctx.setAgentAccessMode(body),
      setContainer: body => ctx.setAgentContainerAccess(body),
      turnOffUnused: body => ctx.turnOffUnusedAgentAccess(body),
      onChanged: () => ctx.onAgentAccessChanged?.(),
      openApps: () => selectTab('apps')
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

    const lockNote = node('p', '终端暂不开放接替，始终使用工作台自带的终端。', 'spModuleLockNote')

    contentEl.replaceChildren(
      pageHeader('终端', '配置项目右侧栏终端的默认 Shell、显示字号与行内自动补全。', [refreshBtn]),
      lockNote,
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

  const loopbackSection = createLoopbackSection()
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

    const openAccessBtn = actionBtn('Agent 权限', () => {
      selectTab('agent-access')
    }, 'secondary', 'shield', 'settingsOpenAgentAccess')

    const headerActions = [openAccessBtn, openMainBtn]
    // S-19, R-24. Use the same trusted folder picker and preview as the main window.
    if (ctx.packable() && snap?.view !== 'diagnostics') {
      const pack = actionBtn('打包', () => ctx.packFolder(), 'secondary', null, 'settingsPack')
      pack.disabled = ctx.isBusy()
      headerActions.push(pack)
    }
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

    const head = pageHeader('应用管理', '查看、打开、安装、恢复或导出本机已签名应用。', headerActions)

    paintAppsNotice()
    const blocks = [head, appsNoticeEl]
    const addresses = loopbackSection()
    const s = ctx.getStorage()
    if (s?.admissionPaused) {
      const note = node('div', null, 'spStorageNote')
      note.setAttribute('role', 'status')
      note.append(svgUse('alert'), node('p', explain(s) + '现在不能安装、更新、启用、停用、卸载或恢复应用，导出照常。'),
        actionBtn('查看详情', () => open('about', { focusSetting: 'storage' }), 'secondary'))
      blocks.push(note)
      for (const b of headerActions.slice(1)) b.disabled = true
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
      blocks.push(empty, addresses, ...(ctx.remoteSection ? [ctx.remoteSection({ section, card, row })].flat().filter(Boolean) : []))
      arrange(contentEl, blocks)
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
    blocks.push(needFilter ? listBlock : section('已安装', listBlock, { count: apps.length - removed }), ...wiringSection(), addresses, ...(ctx.remoteSection ? [ctx.remoteSection({ section, card, row })].flat().filter(Boolean) : []))

    const activeSearch = document.activeElement?.id === 'settingsAppsSearch'
      ? { from: document.activeElement.selectionStart, to: document.activeElement.selectionEnd }
      : null
    arrange(contentEl, blocks)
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

  // R-77, R-81. These addresses are per-profile and apply only to locally packed apps.
  function createLoopbackSection() {
    let pending = false, shown = null
    const controls = node('div', null, 'spLoopbackBox')
    const input = node('input', null, 'spLoopbackInput mono')
    input.type = 'text'
    input.placeholder = 'http://127.0.0.1:80'
    input.setAttribute('aria-label', '本机地址')
    const problem = node('p', null, 'warning')
    problem.setAttribute('role', 'alert')
    problem.hidden = true
    function syncDisabled() {
      const disabled = pending || ctx.isBusy() || !ctx.packable() || !!ctx.getStorage()?.admissionPaused
      for (const control of controls.querySelectorAll('input,button')) control.disabled = disabled
    }
    async function update(origin, allowed) {
      if (pending || addBtn.disabled) return
      if (!origin) {
        input.focus()
        return
      }
      problem.hidden = true
      pending = true
      syncDisabled()
      try {
        await ctx.setLoopbackOrigin(origin, allowed)
        if (allowed) input.value = ''
      } catch (err) {
        problem.textContent = err?.code === 'BAD_INPUT'
          ? '请填写完整的本机地址和端口，例如 ' + input.placeholder + '。最多允许 32 个地址。'
          : err?.message || '未能更改本机地址，请核对地址和端口后重试。'
        problem.hidden = false
      } finally {
        pending = false
        syncDisabled()
        if (document.activeElement === document.body) input.focus({ preventScroll: true })
      }
    }
    const addBtn = actionBtn('允许', () => update(input.value.trim(), true), 'secondary')
    input.onkeydown = e => {
      if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addBtn.click() }
    }
    const form = node('div', null, 'spLoopbackForm')
    form.append(input, addBtn)
    controls.append(form, problem)
    const panel = section('', card(row({
      id: 'app-loopback', title: '本机地址',
      hint: '只有本机打包的应用能访问这里逐个允许的地址。移除后，正在发往该地址的请求会取消。',
      control: controls, wrap: true
    })))
    // A-122. Refresh the list around the edit, including while the Host is answering.
    const list = node('ul', null, 'relations')
    return () => {
      const origins = ctx.loopbackState().origins
      if (shown !== origins) {
        shown = origins
        list.replaceChildren(...origins.map(origin => {
          const li = node('li', null, 'relation')
          const remove = actionBtn('移除', () => update(origin, false), 'secondary')
          remove.setAttribute('aria-label', '移除 ' + origin)
          li.append(node('span', origin, 'mono'), remove)
          return li
        }))
        if (origins.length) controls.append(list)
        else list.remove()
      }
      syncDisabled()
      return panel
    }
  }

  // R-83..R-86, D-118, D-119, R-112. Trusted 「账户」 page grouped by (issuer, clientId).
  // Shows clientId beside issuer ONLY when the same issuer has more than one clientId (D-119 #3).
  function setAccountsNotice(text, tone = '', url = '') {
    accountsNotice = text || ''
    accountsNoticeTone = tone || ''
    accountsNoticeUrl = url || ''
  }

  function clearAccountsDeviceFeedback() {
    for (const fb of accountsDeviceFeedback.values()) {
      if (fb.copyTimer) clearTimeout(fb.copyTimer)
    }
    accountsDeviceFeedback.clear()
  }

  function formatDeviceCountdown(expiresAt, slowedDown, intervalSec) {
    if (!expiresAt) return '等待授权…'
    const remSec = Math.max(0, Math.ceil((Date.parse(expiresAt) - Date.now()) / 1000))
    const mins = Math.floor(remSec / 60)
    const secs = String(remSec % 60).padStart(2, '0')
    const base = remSec > 0 ? `剩余 ${mins} 分 ${secs} 秒` : '即将过期'
    return slowedDown ? `${base} · 已放慢轮询（每 ${intervalSec || 10} 秒）` : base
  }

  function refreshDeviceCountdownsInPlace() {
    if (!isOpen || activeTab !== 'accounts') return
    const pending = ctx.accountsState?.()?.pendingLogins || []
    let hasDevice = false
    for (const p of pending) {
      if (p.phase !== 'pending' || p.authFlow !== 'github_device_code') continue
      hasDevice = true
      const el = contentEl.querySelector(`[data-device-countdown="${CSS.escape(p.loginId)}"]`)
      if (el) el.textContent = formatDeviceCountdown(p.expiresAt, p.slowedDown, p.intervalSec)
    }
    if (!hasDevice && accountsCountdownTimer) {
      clearInterval(accountsCountdownTimer)
      accountsCountdownTimer = 0
    }
  }

  function ensureAccountsCountdownTimer() {
    const pending = ctx.accountsState?.()?.pendingLogins || []
    const hasDevice = pending.some(p => p.phase === 'pending' && p.authFlow === 'github_device_code')
    if (!hasDevice) {
      if (accountsCountdownTimer) {
        clearInterval(accountsCountdownTimer)
        accountsCountdownTimer = 0
      }
      return
    }
    if (!accountsCountdownTimer) {
      accountsCountdownTimer = setInterval(refreshDeviceCountdownsInPlace, 1000)
    }
  }

  function stopAccountsPolling() {
    if (accountsPollTimer) {
      clearInterval(accountsPollTimer)
      accountsPollTimer = 0
    }
    if (accountsCountdownTimer) {
      clearInterval(accountsCountdownTimer)
      accountsCountdownTimer = 0
    }
    accountsPollSnapshots.clear()
  }

  function ensureAccountsPolling() {
    const state = ctx.accountsState?.()
    const pending = state?.pendingLogins || []
    for (const p of pending) {
      if (p.phase === 'pending') {
        accountsActiveLogins.set(p.loginId, { appKey: p.appKey, slotId: p.slotId })
        if (!accountsPollSnapshots.has(p.loginId)) {
          accountsPollSnapshots.set(p.loginId, `${p.phase}|${p.slowedDown ? 1 : 0}|${p.intervalSec || ''}|${p.userCode || ''}`)
        }
      }
    }
    ensureAccountsCountdownTimer()
    if (!accountsActiveLogins.size) {
      stopAccountsPolling()
      return
    }
    if (accountsPollTimer) return
    accountsPollTimer = setInterval(async () => {
      if (ctx.isEnded()) { stopAccountsPolling(); return }
      let anyTerminal = false
      let anyUpdated = false
      for (const loginId of [...accountsActiveLogins.keys()]) {
        try {
          const st = await ctx.pollAccountLogin(loginId)
          if (st.phase !== 'pending') {
            accountsActiveLogins.delete(loginId)
            accountsPollSnapshots.delete(loginId)
            const fb = accountsDeviceFeedback.get(loginId)
            if (fb?.copyTimer) clearTimeout(fb.copyTimer)
            accountsDeviceFeedback.delete(loginId)
            anyTerminal = true
            if (st.phase === 'completed') {
              setAccountsNotice('已完成账户授权。', 'ok')
              ctx.notifyPagesAccountChanged?.()
            } else if (st.phase === 'cancelled') {
              setAccountsNotice('已取消本次登录授权。')
            } else if (st.phase === 'timeout') {
              setAccountsNotice(ctx.message?.('ACCOUNT_LOGIN_TIMEOUT') || '登录等待已超时，请重新发起。', 'bad')
            } else {
              setAccountsNotice(ctx.message?.(st.errorCode || 'ACCOUNT_LOGIN_FAILED') || '登录未完成，请重试。', 'bad')
            }
          } else {
            const sig = `${st.phase}|${st.slowedDown ? 1 : 0}|${st.intervalSec || ''}|${st.userCode || ''}`
            if (accountsPollSnapshots.get(loginId) !== sig) {
              accountsPollSnapshots.set(loginId, sig)
              anyUpdated = true
            }
          }
        } catch {
          accountsActiveLogins.delete(loginId)
          accountsPollSnapshots.delete(loginId)
          anyTerminal = true
        }
      }
      if (!accountsActiveLogins.size) stopAccountsPolling()
      if (anyTerminal || anyUpdated) {
        await ctx.readAccounts?.().catch(() => {})
        if (isOpen && activeTab === 'accounts') renderAccounts()
      }
    }, 500)
  }

  function buildConsentChips(items, extraClass = '') {
    const wrap = node('div', null, 'spConsentChips')
    for (const item of items || []) {
      wrap.append(node('span', item, 'spConsentChip mono' + (extraClass ? ' ' + extraClass : '')))
    }
    return wrap
  }

  async function openAccountConsentModal(appKey, slotId, chooseAccount = false) {
    if (accountsBusy || ctx.isEnded()) return
    accountsBusy = true
    setAccountsNotice('')
    try {
      const preview = await ctx.previewAccountConsent(appKey, slotId, chooseAccount)
      const isDeviceFlow = preview.authFlow === 'github_device_code'
      const installedApps = ctx.getState?.()?.applications || []

      const root = node('div', null, 'spConsentModal')
      root.dataset.consentFlow = isDeviceFlow ? 'github_device_code' : 'oidc_pkce'
      root.dataset.consentBorrow = preview.borrowingExistingLogin ? '1' : '0'

      // 1. Unified Subject Card: requesting app + account/login context
      const subjectCard = node('section', null, 'spConsentSubject')
      const appRow = node('div', null, 'spConsentApp')
      if (ctx.glyph) {
        const matched = installedApps.find(a => a.key === appKey || a.id === preview.appId)
        const glyphArg = matched || {
          key: /^[0-9a-f]{2}/i.test(appKey || '') ? appKey : '00',
          id: preview.appId,
          name: preview.appName || '?'
        }
        const gEl = ctx.glyph(glyphArg)
        gEl.classList.add('spConsentGlyph')
        appRow.append(gEl)
      }
      const appMeta = node('div', null, 'spConsentAppMeta')
      const appLine = node('div', null, 'spConsentAppLine')
      appLine.append(
        node('b', preview.appName, 'spConsentAppName'),
        node('span', preview.appId, 'spConsentPkg mono')
      )
      appMeta.append(
        appLine,
        node('span', `发布者 ${preview.publisher}`, 'spConsentPub')
      )
      appRow.append(appMeta)
      subjectCard.append(appRow)

      if (preview.borrowingExistingLogin) {
        const acctStrip = node('div', null, 'spConsentAccount isBorrow')
        const borrowHead = node('div', null, 'spConsentBorrowHead')
        const borrowLabel = node('span', null, 'spConsentBorrowLabel')
        borrowLabel.append(svgUse('check-circle'), node('strong', '将使用已登录的账户'))
        borrowHead.append(borrowLabel)
        if (preview.accountDisplayName || preview.accountSubject) {
          const chip = node('span', null, 'spConsentAcctChip')
          if (preview.accountDisplayName) {
            chip.append(node('span', preview.accountDisplayName, 'spConsentAcctName'))
          }
          if (preview.accountSubject && preview.accountSubject !== preview.accountDisplayName) {
            chip.append(node('span', preview.accountSubject, 'spConsentAcctSub mono'))
          }
          borrowHead.append(chip)
        }
        acctStrip.append(borrowHead)
        const borrowHintText = preview.needsBrowserConsent
          ? (isDeviceFlow
            ? '需生成 8 位验证码并在 GitHub 完成补充确认；访问令牌由宿主代为注入，应用无法读取主凭据。'
            : '需在系统浏览器免密补充同意新增受众或范围；访问令牌由宿主代为注入，应用无法读取主凭据。')
          : '访问令牌由宿主代为注入，应用无法读取主凭据。'
        acctStrip.append(node('p', borrowHintText, 'spConsentAcctHint'))
        subjectCard.append(acctStrip)
      } else {
        const acctStrip = node('div', null, 'spConsentAccount isFresh')
        acctStrip.append(
          svgUse('shield'),
          node('p', isDeviceFlow
            ? (chooseAccount
              ? '确认后将生成 8 位一次性验证码。在 GitHub 登录新账户后自动切换，原账户留在本机。'
              : '确认后将生成 8 位一次性验证码，复制到 GitHub 完成授权；登录凭据由系统安全存储保管。')
            : (chooseAccount
              ? '确认后将在系统浏览器中选择账户，登录成功后切换，原账户留在本机；取消时保留当前账户。'
              : '确认后将在系统浏览器中选择账户；登录凭据由系统安全存储保管。'), 'spConsentAcctHint')
        )
        subjectCard.append(acctStrip)
      }
      root.append(subjectCard)

      // 2. Connection Target Facts (compact 2x2 hairline grid)
      const facts = node('div', null, 'spConsentFacts')
      const factItems = [
        ['身份提供方', preview.issuer],
        ['受众地址', preview.audience],
        ['槽位与目的地', `${preview.slotId} → ${preview.destination}`],
        ['客户端标识', preview.clientId]
      ]
      for (const [label, value] of factItems) {
        const cell = node('div', null, 'spConsentFact')
        cell.append(
          node('span', label, 'spConsentFactLabel'),
          node('span', value, 'spConsentFactVal mono')
        )
        facts.append(cell)
      }
      root.append(facts)

      // 3. Permissions Matrix + quiet integrated footnote
      const permsCard = node('section', null, 'spConsentPerms')
      const permsHead = node('div', null, 'spConsentPermsHead')
      const scopeList = preview.scopes || []
      const pathList = preview.paths || []
      const methodList = preview.methods || []
      permsHead.append(
        node('span', isDeviceFlow ? 'Longe 内开放范围' : '申请权限范围', 'spConsentPermsTitle'),
        node('span', `${scopeList.length} 项许可 · ${pathList.length} 条路径 · ${methodList.join(' / ')}`, 'spConsentPermsStat')
      )
      permsCard.append(permsHead)

      const permList = node('dl', null, 'spConsentPermRows')
      const permRows = [
        [isDeviceFlow ? 'Longe 内许可' : '申请范围', buildConsentChips(scopeList)],
        ['允许路径', buildConsentChips(pathList)],
        ['允许方法', buildConsentChips(methodList, 'isMethod')]
      ]
      for (const [k, v] of permRows) {
        const dd = node('dd')
        dd.append(v)
        permList.append(node('dt', k), dd)
      }
      permsCard.append(permList)

      if (preview.scopesNotice) {
        const foot = node('div', null, 'spConsentFootnote')
        foot.append(svgUse('info'), node('p', preview.scopesNotice))
        permsCard.append(foot)
      }
      root.append(permsCard)

      const body = [root]
      const confirmText = !preview.borrowingExistingLogin
        ? (isDeviceFlow ? '获取 GitHub 验证码' : '确认并打开浏览器登录')
        : preview.needsBrowserConsent
          ? (isDeviceFlow ? '获取 GitHub 验证码' : '确认并打开浏览器补充同意')
          : '确认授权使用'
      const cancelBtn = actionBtn('取消', () => ctx.closeModal?.(), 'secondary')
      const okBtn = actionBtn(confirmText, async () => {
        ctx.closeModal?.()
        try {
          const started = await ctx.connectAccount(appKey, slotId, chooseAccount)
          if (started.phase === 'completed') {
            setAccountsNotice(`已授权「${preview.appName}」使用该账户槽位。`, 'ok')
          } else if (started.loginId) {
            accountsActiveLogins.set(started.loginId, { appKey, slotId })
            accountsPollSnapshots.set(
              started.loginId,
              `${started.phase || 'pending'}|0|${started.intervalSec || ''}|${started.userCode || ''}`
            )
            if (started.authFlow === 'github_device_code') {
              // Dedicated Device Flow verification panel appears right below the app row; avoid duplicate top banner.
              setAccountsNotice('')
            } else {
              setAccountsNotice(preview.borrowingExistingLogin
                ? '已在系统浏览器打开增量同意页面，请在浏览器中完成确认。'
                : '已在系统浏览器打开登录页面，请在浏览器中完成登录。')
            }
            ensureAccountsPolling()
          }
        } catch (err) {
          setAccountsNotice(ctx.message?.(err?.code || 'ACCOUNT_LOGIN_FAILED') || '无法发起登录授权。', 'bad')
        }
        if (isOpen && activeTab === 'accounts') renderAccounts()
      }, 'primary', null, 'confirmAccountConsent')
      ctx.modal?.(`授权「${preview.appName}」使用账户`, body, [cancelBtn, okBtn])
    } catch (err) {
      setAccountsNotice(ctx.message?.(err?.code || 'BAD_INPUT') || '无法加载账户授权预检。', 'bad')
      if (isOpen && activeTab === 'accounts') renderAccounts()
    } finally {
      accountsBusy = false
    }
  }

  // S-81. Only the trusted settings page sees saved account labels. The host validates a saved
  // refresh credential before it changes selection, leaving the current account intact on failure.
  function openAccountSelector(group) {
    const apps = group.apps || []
    const body = []
    const list = node('div', null, 'spAccountChoices')
    for (const saved of group.savedAccounts || []) {
      const info = node('div', null, 'spAccountAppInfo')
      info.append(node('b', saved.displayName || saved.subject || '已保存账户'))
      if (saved.subject && saved.displayName) info.append(node('small', saved.subject, 'mono'))
      const actions = node('div', null, 'spAppActions')
      if (saved.current) actions.append(node('span', '当前账户', 'spPill ok'))
      else {
        const use = actionBtn('切换', async () => {
          if (accountsBusy) return
          accountsBusy = true
          ctx.closeModal?.()
          setAccountsNotice('正在确认账户…')
          if (isOpen && activeTab === 'accounts') renderAccounts()
          try {
            await ctx.connectAccount(apps[0].appKey, apps[0].slotId, false, saved.id)
            setAccountsNotice('已切换账户。', 'ok')
          } catch (err) {
            await ctx.readAccounts?.().catch(() => {})
            setAccountsNotice(err?.code === 'ACCOUNT_SIGNIN_REQUIRED'
              ? '该账户的登录已失效，请重新添加。' : '未能切换账户，请检查网络后重试。', 'bad')
          } finally {
            accountsBusy = false
            if (isOpen && activeTab === 'accounts') renderAccounts()
          }
        }, 'primary')
        use.dataset.accountUse = saved.id
        use.disabled = !apps.length
        const remove = actionBtn('移除', () => {
          ctx.closeModal?.()
          confirmSignOutGroup(group, saved)
        }, 'secondary')
        remove.dataset.accountForget = saved.id
        actions.append(use, remove)
      }
      const entry = node('div', null, 'spAccountChoiceRow')
      entry.append(info, actions)
      list.append(entry)
    }
    body.push(list)
    const add = app => {
      ctx.closeModal?.()
      void openAccountConsentModal(app.appKey, app.slotId, true)
    }
    const buttons = [actionBtn('取消', () => ctx.closeModal?.(), 'secondary')]
    if (apps.length === 1) {
      buttons.push(actionBtn('添加账户', () => add(apps[0]), 'primary', null, 'addSavedAccount'))
    } else if (apps.length > 1) {
      body.push(node('p', '添加账户时，选择要授权的应用。', 'note'))
      const choices = node('div', null, 'spAppActions')
      for (const app of apps) {
        const button = actionBtn('添加账户 · ' + app.appName + ' · ' + app.slotId, () => add(app), 'secondary')
        button.dataset.accountAdd = app.appId + ':' + app.slotId
        choices.append(button)
      }
      body.push(choices)
    }
    ctx.modal?.('切换账户', body, buttons)
  }

  async function confirmSignOutGroup(group, saved = group.savedAccounts?.find(account => account.current)) {
    const removing = saved && !saved.current
    const label = [saved?.displayName, saved?.subject].filter(Boolean).join(' · ') || group.issuer
    const body = [node('p', '将从本机移除「' + label + '」的登录凭据、本地分区缓存和应用授权，不影响其他账户。')]
    const draftInfo = await ctx.getGitHubDraftCount?.(group.issuer, group.clientId, saved?.id).catch(() => null)
    if (draftInfo && draftInfo.draftCount > 0) {
      body.push(node('p', `该账户本地还有 ${draftInfo.draftCount} 份未发出的 GitHub 草稿，退出后将随分区缓存一并清除。`, 'note'))
    }
    const cancelBtn = actionBtn('取消', () => ctx.closeModal?.(), 'secondary')
    const okBtn = actionBtn(removing ? '确认移除' : '确认退出登录', async () => {
      ctx.closeModal?.()
      try {
        const res = await ctx.signOutAccount(group.issuer, group.clientId, saved?.id)
        if (res.remoteRevoked) {
          setAccountsNotice('已从本机移除「' + label + '」。', 'ok')
        } else if (res.revokeUrl) {
          setAccountsNotice(res.remoteNote || '已清除本机凭据，GitHub 需手动撤销远端授权。', '', res.revokeUrl)
        } else {
          setAccountsNotice(res.remoteNote || '已清除本机凭据，远端未确认退出。')
        }
      } catch (err) {
        setAccountsNotice(ctx.message?.(err?.code || 'UNAVAILABLE') || '退出登录失败。', 'bad')
      }
      if (isOpen && activeTab === 'accounts') renderAccounts()
    }, 'danger', null, 'confirmAccountSignOut')
    ctx.modal?.(removing ? '移除账户？' : '退出远端账户？', body, [cancelBtn, okBtn])
  }

  function accountProviderDisplay(issuer) {
    if (issuer === 'https://github.com') return { title: 'GitHub', origin: issuer }
    return { title: '', origin: issuer }
  }

  function accountHostLabel(urlStr) {
    try { return new URL(urlStr).host || urlStr } catch { return urlStr || '' }
  }

  function buildPermChips(items) {
    const wrap = node('div', null, 'spPermChips')
    for (const item of items || []) wrap.append(node('span', item, 'spPermChip mono'))
    return wrap
  }

  function renderAccountNotice() {
    if (!accountsNotice) return null
    const toneClass = accountsNoticeTone === 'bad' ? ' bad' : accountsNoticeTone === 'ok' ? ' ok' : ''
    const box = node('div', null, 'spAccountNotice' + toneClass)
    box.id = 'settingsAccountsNotice'
    box.setAttribute('role', accountsNoticeTone === 'bad' ? 'alert' : 'status')
    const iconName = accountsNoticeTone === 'bad' ? 'alert' : accountsNoticeTone === 'ok' ? 'check-circle' : 'info'
    box.append(svgUse(iconName))
    const body = node('div', null, 'spAccountNoticeBody')
    body.append(node('p', accountsNotice))
    if (accountsNoticeUrl) {
      const linkLine = node('div', null, 'spAccountNoticeLink')
      linkLine.append(node('span', '撤销授权页：'), node('span', accountsNoticeUrl, 'mono'))
      const copyUrlBtn = node('button', null, 'spAccountInlineCopy')
      copyUrlBtn.type = 'button'
      copyUrlBtn.append(svgUse('copy'), node('span', '复制链接'))
      copyUrlBtn.onclick = async () => {
        try {
          await navigator.clipboard?.writeText(accountsNoticeUrl)
          copyUrlBtn.replaceChildren(svgUse('done'), node('span', '已复制'))
          copyUrlBtn.classList.add('copied')
        } catch {}
      }
      linkLine.append(copyUrlBtn)
      body.append(linkLine)
    }
    const dismiss = node('button', null, 'spAccountNoticeClose')
    dismiss.type = 'button'
    dismiss.setAttribute('aria-label', '关闭提示')
    dismiss.append(svgUse('close'))
    dismiss.onclick = () => {
      setAccountsNotice('')
      if (isOpen && activeTab === 'accounts') renderAccounts()
    }
    box.append(body, dismiss)
    return box
  }

  function renderAccounts() {
    const state = ctx.accountsState?.() || { readable: true, vaultAvailable: true, groups: [], pendingLogins: [] }
    ensureAccountsPolling()
    const unavailable = ctx.isUnavailable() || !!ctx.getStorage()?.admissionPaused
    const installedApps = ctx.getState?.()?.applications || []

    const refreshBtn = actionBtn('刷新', () => {
      ctx.readAccounts?.().catch(() => {})
    }, 'secondary', 'refresh', 'settingsAccountsRefresh')
    const head = pageHeader('账户', '切换账户、管理应用授权。登录凭据由系统安全存储保管。', [refreshBtn])
    const blocks = [head]

    const noticeEl = renderAccountNotice()
    if (noticeEl) blocks.push(noticeEl)

    if (!state.readable) {
      blocks.push(card(row({ title: '账户账本只读', hint: '本地账户授权账本无法读取，已切换为只读保护。' })))
    }
    if (!state.vaultAvailable) {
      blocks.push(card(row({ title: '系统安全存储不可用', hint: '当前环境无法访问系统安全凭据库，无法保存或读取远端账户主刷新令牌。' })))
    }

    const groups = state.groups || []
    if (!groups.length) {
      const empty = node('div', null, 'spEmptyState')
      empty.dataset.settingId = 'tab-accounts'
      const ic = node('div', null, 'spEmptyIcon')
      ic.append(svgUse('account'))
      empty.append(
        ic,
        node('h3', '暂无远端账户槽位'),
        node('p', '安装声明了远端账户槽位的应用后，将在这里按身份提供方分组管理登录与撤权。')
      )
      blocks.push(empty)
      arrange(contentEl, blocks)
      return
    }

    const listEl = node('div', null, 'spAccountList')
    listEl.dataset.settingId = 'tab-accounts'

    for (const g of groups) {
      const groupCard = node('section', null, 'spCard spAccountGroup')
      groupCard.dataset.accountIssuer = g.issuer
      groupCard.dataset.accountClientId = g.clientId
      const isBuiltInGitHub = g.issuer === 'https://github.com'

      const gHead = node('div', null, 'spAccountHead')
      const gTitle = node('div', null, 'spAccountTitle')
      const provider = accountProviderDisplay(g.issuer)
      if (provider.title) {
        gTitle.append(
          node('span', provider.title, 'spAccountProviderName'),
          node('span', provider.origin, 'mono spAccountIssuer')
        )
      } else {
        gTitle.append(node('span', g.issuer, 'mono spAccountIssuer spAccountIssuerPrimary'))
      }
      if (g.showClientId) {
        gTitle.append(node('span', 'clientId: ' + g.clientId, 'tag spAccountClientTag'))
      }
      gTitle.append(node('span', g.signedIn ? '已登录' : '未登录', 'spPill ' + (g.signedIn ? 'ok' : '')))

      const gActions = node('div', null, 'spAppActions')
      if (g.savedAccounts?.length) {
        const select = actionBtn('切换账户', () => openAccountSelector(g), 'secondary')
        select.dataset.accountSwitch = g.issuer + '|' + g.clientId
        select.disabled = unavailable || accountsBusy || !state.readable || !state.vaultAvailable ||
          (state.pendingLogins || []).some(p => p.phase === 'pending' && p.issuer === g.issuer && p.clientId === g.clientId)
        gActions.append(select)
      }
      if (g.signedIn) {
        const signOutBtn = actionBtn('退出登录', () => confirmSignOutGroup(g), 'secondary')
        signOutBtn.dataset.accountSignout = g.issuer + '|' + g.clientId
        signOutBtn.disabled = unavailable
        gActions.append(signOutBtn)
      }
      gHead.append(gTitle, gActions)
      groupCard.append(gHead)

      if (g.signedIn) {
        const metaStrip = node('div', null, 'spAccountMeta')
        const acctName = g.displayName || g.subject
        if (acctName) {
          const idItem = node('span', null, 'spAccountMetaItem')
          idItem.append(node('span', '当前账户', 'spAccountMetaLabel'), node('span', acctName, 'spAccountMetaVal'))
          if (g.displayName && g.subject && g.subject !== g.displayName) {
            idItem.append(node('span', g.subject, 'mono spAccountMetaSub'))
          }
          metaStrip.append(idItem)
        }
        if (g.approvedAudiences?.length) {
          const audItem = node('span', null, 'spAccountMetaItem')
          audItem.append(
            node('span', '受众', 'spAccountMetaLabel'),
            node('span', g.approvedAudiences.join('、'), 'mono spAccountMetaSub')
          )
          metaStrip.append(audItem)
        }
        if (metaStrip.childNodes.length) groupCard.append(metaStrip)
      }

      const appList = node('div', null, 'spAccountApps')
      if (!g.apps?.length) {
        appList.append(row({ title: '暂无已安装应用使用此账户', hint: '可点击右上角「退出登录」清除主凭据。' }))
      } else {
        const slotCounts = new Map()
        for (const a of g.apps) slotCounts.set(a.appId, (slotCounts.get(a.appId) || 0) + 1)

        for (const app of g.apps) {
          const appRow = node('div', null, 'spAccountAppRow')
          appRow.dataset.accountApp = app.appId
          appRow.dataset.accountSlot = app.slotId

          const pendingLogin = (state.pendingLogins || []).find(p =>
            p.phase === 'pending' && p.appKey === app.appKey && p.slotId === app.slotId)
          const isDevicePending = !!(pendingLogin && pendingLogin.authFlow === 'github_device_code' && pendingLogin.userCode)

          const topBar = node('div', null, 'spAccountAppTop')
          const lead = node('div', null, 'spAccountAppLead')
          if (ctx.glyph) {
            const matched = installedApps.find(a => a.key === app.appKey || a.id === app.appId)
            const glyphArg = matched || {
              key: /^[0-9a-f]{2}/i.test(app.appKey || '') ? app.appKey : '00',
              id: app.appId,
              name: app.appName || '?'
            }
            const gEl = ctx.glyph(glyphArg)
            gEl.classList.add('spAccountAppGlyph')
            lead.append(gEl)
          }

          const info = node('div', null, 'spAccountAppInfo')
          const nameLine = node('div', null, 'spAppName')
          nameLine.append(node('b', app.appName))
          if ((slotCounts.get(app.appId) || 0) > 1) {
            nameLine.append(node('span', app.slotId, 'tag'))
          }
          const statusLabel = app.consented && g.signedIn && !app.needsIncrementalConsent ? '已授权'
            : app.consented && g.signedIn && app.needsIncrementalConsent ? '待补充同意'
            : isDevicePending ? '等待验证'
            : '未授权'
          const statusTone = statusLabel === '已授权' ? 'ok'
            : (statusLabel === '待补充同意' || statusLabel === '等待验证') ? 'warn'
            : ''
          nameLine.append(node('span', statusLabel, 'spPill ' + statusTone))

          const permKey = `${app.appId}:${app.slotId}`
          const expanded = accountsExpandedPerms.has(permKey)
          const subLine = node('div', null, 'spAccountAppSub')
          const summaryParts = [
            app.publisher ? `发布者 ${app.publisher}` : '',
            app.audience ? accountHostLabel(app.audience) : ''
          ].filter(Boolean)
          subLine.append(node('span', summaryParts.join(' · ')))

          const permsToggle = node('button', null, 'spAccountPermsToggle')
          permsToggle.type = 'button'
          permsToggle.setAttribute('aria-expanded', String(expanded))
          permsToggle.dataset.accountPermsToggle = permKey
          permsToggle.append(node('span', '权限明细'), svgUse('chevron-down'))
          subLine.append(permsToggle)

          info.append(nameLine, subLine)
          lead.append(info)

          const acts = node('div', null, 'spAppActions')
          if (pendingLogin) {
            if (!isDevicePending) {
              acts.append(node('span', '等待浏览器授权…', 'spAccountWaiting'))
              const cancelBtn = actionBtn('取消', async () => {
                await ctx.cancelAccountLogin(pendingLogin.loginId)
                accountsActiveLogins.delete(pendingLogin.loginId)
                accountsPollSnapshots.delete(pendingLogin.loginId)
                if (isOpen && activeTab === 'accounts') renderAccounts()
              }, 'secondary')
              cancelBtn.dataset.accountCancel = pendingLogin.loginId
              acts.append(cancelBtn)
            }
          } else {
            if (!app.consented || !g.signedIn || app.needsIncrementalConsent) {
              const btnLabel = !g.signedIn ? '登录并授权'
                : app.needsIncrementalConsent ? '补充同意'
                : '授权使用'
              const connectBtn = actionBtn(btnLabel, () => openAccountConsentModal(app.appKey, app.slotId), 'primary')
              connectBtn.dataset.accountConnect = app.appId + ':' + app.slotId
              connectBtn.disabled = unavailable || !state.vaultAvailable || !state.readable
              acts.append(connectBtn)
            }
            if (app.consented) {
              const revokeBtn = actionBtn('收回授权', async () => {
                try {
                  await ctx.revokeAppAccount(app.appKey, app.slotId)
                  setAccountsNotice(`已收回「${app.appName}」的账户授权，不影响同账户下其他应用。`, 'ok')
                } catch (err) {
                  setAccountsNotice(ctx.message?.(err?.code || 'UNAVAILABLE') || '收回授权失败。', 'bad')
                }
                if (isOpen && activeTab === 'accounts') renderAccounts()
              }, 'secondary')
              revokeBtn.dataset.accountRevoke = app.appId + ':' + app.slotId
              revokeBtn.disabled = unavailable || !state.readable
              acts.append(revokeBtn)
            }
          }

          topBar.append(lead)
          if (acts.childNodes.length) topBar.append(acts)
          appRow.append(topBar)

          const permsPanel = node('div', null, 'spAccountPerms')
          permsPanel.hidden = !expanded
          permsPanel.dataset.accountPermsPanel = permKey
          const dl = node('dl', null, 'spAccountPermsGrid')
          const permRows = [
            ['槽位', node('span', app.slotId, 'mono')],
            ['受众', node('span', app.audience, 'mono')],
            [isBuiltInGitHub ? 'Longe 内许可' : '许可范围', buildPermChips(app.scopes)],
            ['允许路径', buildPermChips(app.paths)],
            ['允许方法', buildPermChips(app.methods)]
          ]
          for (const [label, valEl] of permRows) {
            const dd = node('dd')
            dd.append(valEl)
            dl.append(node('dt', label), dd)
          }
          permsPanel.append(dl)
          permsToggle.onclick = () => {
            const nowOpen = !accountsExpandedPerms.has(permKey)
            if (nowOpen) accountsExpandedPerms.add(permKey)
            else accountsExpandedPerms.delete(permKey)
            permsToggle.setAttribute('aria-expanded', String(nowOpen))
            permsPanel.hidden = !nowOpen
          }

          if (isDevicePending) {
            const fb = accountsDeviceFeedback.get(pendingLogin.loginId) || { copied: false, statusText: '', statusTone: '' }
            const panel = node('div', null, 'spDevicePanel spDeviceFlowBox')
            panel.dataset.deviceLoginId = pendingLogin.loginId

            const dHead = node('div', null, 'spDeviceHead')
            dHead.append(node('span', '在 GitHub 输入以下一次性验证码', 'spDevicePrompt'))
            const timerEl = node(
              'span',
              formatDeviceCountdown(pendingLogin.expiresAt, pendingLogin.slowedDown, pendingLogin.intervalSec),
              'spDeviceTimer spAccountWaiting'
            )
            timerEl.dataset.deviceCountdown = pendingLogin.loginId
            dHead.append(timerEl)

            const dMain = node('div', null, 'spDeviceMain')
            const codeWell = node('div', null, 'spDeviceCodeWell')
            const codeEl = node('code', pendingLogin.userCode, 'spDeviceUserCode mono')
            codeEl.dataset.deviceUserCode = pendingLogin.userCode

            const statusEl = node('span', fb.statusText || '', 'spDeviceStatus' + (fb.statusTone ? ' ' + fb.statusTone : ''))
            statusEl.dataset.deviceStatus = pendingLogin.loginId
            statusEl.hidden = !fb.statusText

            const copyBtn = node('button', null, 'spDeviceCopyBtn' + (fb.copied ? ' copied' : ''))
            copyBtn.type = 'button'
            copyBtn.dataset.deviceCopy = pendingLogin.loginId
            const paintCopyBtn = copied => {
              copyBtn.classList.toggle('copied', copied)
              copyBtn.replaceChildren(svgUse(copied ? 'done' : 'copy'), node('span', copied ? '已复制' : '复制'))
            }
            paintCopyBtn(!!fb.copied)

            const markDeviceFeedback = ({ copied = false, statusText = '', statusTone = '' }) => {
              const prev = accountsDeviceFeedback.get(pendingLogin.loginId)
              if (prev?.copyTimer) clearTimeout(prev.copyTimer)
              const entry = { copied, statusText, statusTone, copyTimer: 0 }
              if (copied) {
                entry.copyTimer = setTimeout(() => {
                  const cur = accountsDeviceFeedback.get(pendingLogin.loginId)
                  if (!cur) return
                  cur.copied = false
                  cur.copyTimer = 0
                  if (copyBtn.isConnected) paintCopyBtn(false)
                }, 2200)
              }
              accountsDeviceFeedback.set(pendingLogin.loginId, entry)
              if (copyBtn.isConnected) paintCopyBtn(copied)
              if (statusEl.isConnected) {
                statusEl.textContent = statusText
                statusEl.className = 'spDeviceStatus' + (statusTone ? ' ' + statusTone : '')
                statusEl.hidden = !statusText
              }
            }

            const copyCodeSilently = async () => {
              try {
                if (navigator.clipboard?.writeText) {
                  await navigator.clipboard.writeText(pendingLogin.userCode)
                  return true
                }
              } catch {}
              return false
            }

            copyBtn.onclick = async () => {
              const ok = await copyCodeSilently()
              if (ok) {
                markDeviceFeedback({ copied: true, statusText: '已复制验证码，请切到 GitHub 粘贴。', statusTone: 'ok' })
              } else {
                markDeviceFeedback({ copied: false, statusText: '未能写入剪贴板，请直接选中上方验证码复制。', statusTone: 'bad' })
              }
            }

            codeWell.append(codeEl, copyBtn)

            const dActions = node('div', null, 'spDeviceActions')
            const openBtn = actionBtn('复制验证码并打开 GitHub', async () => {
              const copied = await copyCodeSilently()
              markDeviceFeedback({
                copied,
                statusText: copied ? '已复制验证码，正在打开 GitHub…' : '正在打开 GitHub，请复制上方验证码输入…',
                statusTone: copied ? 'ok' : ''
              })
              try {
                await ctx.openAccountLoginBrowser?.(pendingLogin.loginId)
                markDeviceFeedback({
                  copied,
                  statusText: copied ? '已复制验证码并打开 GitHub，在浏览器粘贴即可完成授权。' : '已打开 GitHub，请复制上方验证码输入。',
                  statusTone: 'ok'
                })
              } catch (err) {
                markDeviceFeedback({
                  copied,
                  statusText: ctx.message?.(err?.code || 'ACCOUNT_LOGIN_FAILED') || '无法打开系统浏览器，请手动访问下方地址。',
                  statusTone: 'bad'
                })
              }
            }, 'primary')
            openBtn.dataset.deviceOpen = pendingLogin.loginId

            const cancelBtn = actionBtn('取消', async () => {
              await ctx.cancelAccountLogin(pendingLogin.loginId)
              accountsActiveLogins.delete(pendingLogin.loginId)
              accountsPollSnapshots.delete(pendingLogin.loginId)
              const prev = accountsDeviceFeedback.get(pendingLogin.loginId)
              if (prev?.copyTimer) clearTimeout(prev.copyTimer)
              accountsDeviceFeedback.delete(pendingLogin.loginId)
              if (isOpen && activeTab === 'accounts') renderAccounts()
            }, 'secondary')
            cancelBtn.dataset.accountCancel = pendingLogin.loginId

            dActions.append(openBtn, cancelBtn)
            dMain.append(codeWell, dActions)

            const dFoot = node('div', null, 'spDeviceFoot')
            const uriHint = node('span', null, 'spDeviceUri')
            uriHint.append(
              node('span', '验证页 '),
              node('span', pendingLogin.verificationUri || 'https://github.com/login/device', 'mono'),
              node('span', ' · 授权完成后自动更新')
            )
            dFoot.append(uriHint, statusEl)

            panel.append(dHead, dMain, dFoot)
            appRow.append(panel)
          }

          appRow.append(permsPanel)

          appList.append(appRow)
        }
      }
      groupCard.append(appList)
      listEl.append(groupCard)
    }

    blocks.push(listEl)
    arrange(contentEl, blocks)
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
  let storageCleanSel = { safe: true, artifacts: true, practice: true, archived: new Set(), worktrees: new Set() }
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
          archived: new Set(),
          worktrees: new Set()
        }
        const wtEligibleCount = data.worktreesEligibleCount ?? 0
        storageCleanMessage = data.totalCandidateBytes === 0 && data.archivedAttachments.length === 0 && wtEligibleCount === 0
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
    for (const w of (storageScan.worktrees || [])) {
      if (w.eligible && storageCleanSel.worktrees.has(w.workspaceId)) total += w.sizeBytes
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
    count += storageCleanSel.worktrees.size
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
      archivedIds: [...storageCleanSel.archived],
      worktreeWorkspaceIds: [...storageCleanSel.worktrees]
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
        confirmDestructive,
        worktreeWorkspaceIds: selSnapshot.worktreeWorkspaceIds
      })
      storageOverview = res.overview
      storageOverviewPhase = 'loaded'
      storageScan = null
      storageCleanSel = { safe: true, artifacts: true, practice: true, archived: new Set(), worktrees: new Set() }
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
      ? `受控产物 ${detailedSize(ov.artifactsBytes)} · 附件 ${detailedSize(ov.attachmentsBytes)} · 练习副本 ${detailedSize(ov.practiceBytes)} · 会话与回执 ${detailedSize(ov.sessionsAndReceiptsBytes)} · 倒后镜足迹 ${detailedSize(ov.rearviewBytes || 0)}` +
        (ov.worktreesCount > 0 ? ` · 托管工作树 ${detailedSize(ov.worktreesBytes || 0)}` : '')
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

      // R-55 (#230): Archived Longe-managed Git worktrees (default unchecked, non-forced, branch preserved).
      const wtAll = sc.worktrees || []
      if (wtAll.length > 0) {
        const wtEligible = wtAll.filter(w => w.eligible)
        const wtProtected = wtAll.filter(w => !w.eligible && w.reason !== 'AlreadyCleaned')
        const wtWrap = node('details', null, 'spCleanupArchived')
        wtWrap.open = true
        const wtSum = node('summary', null, 'spCleanupArchivedHead')
        wtSum.append(
          node('span', '已归档的托管工作树（保留分支，绝不强制删除脏改动）'),
          node('span', `${wtEligible.length} 项可清理 · ${detailedSize(sc.worktreesEligibleBytes || 0)}`, 'spCleanupMeta spNums')
        )
        wtWrap.append(wtSum)
        if (wtEligible.length === 0) {
          wtWrap.append(node('p', '当前没有满足五重保守准入条件的可清理托管工作树。', 'spCleanupHint'))
        } else {
          const wtList = node('div', null, 'spCleanupArchList')
          for (const wt of wtEligible) {
            wtList.append(makeCheck(storageCleanSel.worktrees.has(wt.workspaceId), false,
              `分支 ${wt.branchName || '（未命名）'} · ${wt.worktreePath}`,
              detailedSize(wt.sizeBytes),
              v => { if (v) storageCleanSel.worktrees.add(wt.workspaceId); else storageCleanSel.worktrees.delete(wt.workspaceId) }))
          }
          wtWrap.append(wtList)
        }
        if (wtProtected.length > 0) {
          wtWrap.append(node('p', `另有 ${wtProtected.length} 个托管工作树未满足五重准入条件（活跃会话、静默期未满、分离头指针或终端/工具占用），已自动保护跳过。`, 'spCleanupHint'))
        }
        list.append(wtWrap)
      }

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

    // 3b. Default-off managed worktree auto-cleanup switch (R-55, #230)
    const wtAutoOn = !!(prefs?.autoCleanupWorktrees ?? ov?.autoCleanupWorktrees)
    const wtQuiet = prefs?.worktreeQuietMinutes ?? ov?.worktreeQuietMinutes ?? 60
    const wtAutoSw = switcher('自动清理已归档的托管工作树', wtAutoOn, next => {
      savePref({ autoCleanupWorktrees: next }, next ? '已开启托管工作树自动清理' : '已关闭托管工作树自动清理').then(ok => {
        if (!ok) return
        storageCleanError = false
        storageCleanMessage = next
          ? '已开启托管工作树自动清理（五重保守准入、非强制移除、保留分支与会话日志）。'
          : '已关闭托管工作树自动清理（不再后台扫描工作树）。'
        refreshStorageOverview(true)
        paintStorageCleanup()
      })
    })
    wtAutoSw.id = 'settingsAutoCleanWorktreesToggle'
    wtAutoSw.disabled = ctx.isUnavailable() || paused
    blocks.push(row({
      title: '自动清理已归档的托管工作树（默认关闭）',
      hint: paused
        ? '暂停保护期间无法修改设置；仍可在上方手动勾选清理托管工作树释放空间。'
        : `关闭时零后台扫描。开启后仅清理满足五重准入（托管登记、全部归档空闲、静默满 ${wtQuiet} 分钟、非分离头指针、无终端/工具占用）且干净的工作树，绝不加 --force 或删除分支。`,
      control: wtAutoSw
    }))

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

  // The frozen preview is not an authorization. Resolve one explicitly selected ID
  // against the current lease before offering a pointer. Never write into a draft.
  function trailReference(snapshot) {
    const panel = node('div', null, 'spTrailReference')
    const field = node('input')
    field.autocomplete = 'off'
    field.spellcheck = false
    field.placeholder = '足迹编号'
    field.setAttribute('aria-label', '要引用的足迹编号')
    const text = snapshot.text.trimEnd()
    field.value = text.slice(text.lastIndexOf('\n') + 1).split('\t')[1] || ''
    const output = node('input')
    output.setAttribute('aria-label', '可复制的足迹引用')
    output.readOnly = true
    output.hidden = true
    output.onfocus = () => output.select()
    const hint = node('p', '填入快照中的足迹编号。生成后可复制到其他项目的会话中。', 'spCleanupHint')
    hint.setAttribute('role', 'status')
    let serial = 0
    function reset() {
      serial++
      output.hidden = true
      output.value = ''
      resolve.textContent = '生成引用'
      resolve.setAttribute('aria-busy', 'false')
      resolve.setAttribute('aria-disabled', 'false')
    }
    const resolve = actionBtn('生成引用', async () => {
      if (resolve.getAttribute('aria-disabled') === 'true' || snapshot !== rearviewSnapshot || rearviewLoading) return
      reset()
      const id = field.value.trim()
      if (!/^[a-f0-9]{12,32}$/.test(id) || !snapshot.text.includes('\t' + id + '\t')) {
        hint.textContent = '请填写这份快照中的足迹编号。'
        field.focus()
        return
      }
      const attempt = serial
      const uri = 'longe://rearview/' + id
      const token = '@[足迹](' + uri + ')'
      resolve.textContent = '核对中…'
      resolve.setAttribute('aria-busy', 'true')
      resolve.setAttribute('aria-disabled', 'true')
      hint.textContent = '正在按当前会话核对足迹…'
      let card = null
      try { card = await ctx.resolveTrail(uri) } catch { /* Do not disclose the provider or the object. */ }
      if (attempt !== serial || !panel.isConnected || !isOpen || rearviewSnapshot !== snapshot) return
      reset()
      if (!card?.publicOnly || card.status !== 'card' || card.kind !== 'rearview' ||
          card.publicFields?.id !== id || extractReferencedUris(token)[0] !== uri) {
        hint.textContent = '无法生成引用。请打开可用的工作台会话，重新预览后再试。'
        return
      }
      hint.textContent = '已生成。复制到会话并发送时，只引用公开四列。'
      output.value = token
      output.hidden = false
      if (document.activeElement === resolve || document.activeElement === field) output.focus()
    }, 'secondary', null, 'settingsTrailResolve')
    field.oninput = () => { reset(); hint.textContent = '只填写当前快照里的足迹编号。' }
    field.onkeydown = e => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); resolve.click() } }
    panel.append(field, resolve, output, hint)
    return panel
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
    let pointer = sec.querySelector('.spTrailReference')
    if (!rearviewSnapshot?.lines || pointer?.snapshot !== rearviewSnapshot) {
      pointer?.remove()
      if (rearviewSnapshot?.lines) {
        pointer = trailReference(rearviewSnapshot)
        pointer.snapshot = rearviewSnapshot
        sec.querySelector('#settingsRearviewText').after(pointer)
      }
    }
    const resolve = sec.querySelector('#settingsTrailResolve')
    if (resolve) resolve.disabled = unavailable || rearviewLoading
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
    if (!commandInfo && !commandPending && !unavailable && ctx.getCommandEnvironment) {
      commandPending = true
      ctx.getCommandEnvironment().then(info => { commandInfo = info })
        .catch(() => { commandInfo = { problem: '命令环境暂时不可用，请刷新运行状态。' } })
        .finally(() => {
          commandPending = false
          if (isOpen && activeTab === 'about') renderAbout()
        })
    }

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
    mark.setAttribute('viewBox', '0 0 36 36')
    mark.setAttribute('class', 'drawing spAboutMark')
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
      commandInfo = null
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

    const mounted = contentEl.querySelector(':scope > [data-setting-id="rearview"]')
    const prefs = ctx.getPreferences()
    const autoCheckOn = prefs.autoCheckUpdates !== false
    const autoDownloadOn = prefs.autoDownloadUpdates !== false
    const syncUpdatePrefs = next => {
      window.dispatchEvent(new CustomEvent('longe:shell-request', {
        detail: {
          capability: 'update',
          action: 'setPreferences',
          payload: {
            autoCheckUpdates: next.autoCheckUpdates ?? autoCheckOn,
            autoDownloadUpdates: next.autoDownloadUpdates ?? autoDownloadOn
          }
        }
      }))
    }
    const autoCheckSwitch = switcher('自动检查更新', autoCheckOn, next => {
      savePref({ autoCheckUpdates: next })
      syncUpdatePrefs({ autoCheckUpdates: next })
    })
    autoCheckSwitch.id = 'autoCheckUpdates'
    const autoDownloadSwitch = switcher('自动后台下载', autoDownloadOn, next => {
      savePref({ autoDownloadUpdates: next })
      syncUpdatePrefs({ autoDownloadUpdates: next })
    })
    autoDownloadSwitch.id = 'autoDownloadUpdates'
    const updateCard = card(
      row({
        id: 'update-auto-check',
        title: '自动检查更新',
        hint: '这个版本还没有接上更新源，不会自动检查。这里先存下你的选择，接上后生效。',
        control: autoCheckSwitch
      }),
      row({
        id: 'update-auto-download',
        title: '自动后台下载',
        hint: '同上，接上更新源后生效。下载后等退出时安装，会影响已装应用的更新先请你确认。',
        control: autoDownloadSwitch
      })
    )

    const blocks = [
      pageHeader('运行状态与关于', '查看 Longe Host 版本信息、软件更新、实时运行作用域与宿主服务。', [refreshBtn]),
      section('关于 Longe', aboutCard),
      section('软件更新', updateCard),
      section('运行概览', card(...runtimeRows)),
      section('命令执行环境', card(
        row({ id: 'command-shell', title: '命令解释器', hint: commandInfo?.problem,
          control: node('span', commandInfo?.shell || (commandInfo ? '不可用' : unavailable ? '未连接' : '正在读取…'), 'spInfoValue') }),
        ...[['inherited','宿主搜索路径'],['added','Longe 补充的路径']].map(([key,title]) => {
          const names = commandInfo?.[key]
          const paths = node('details', null, 'spCommandPaths')
          const summary = node('summary', title)
          summary.append(node('span', names ? names.length + ' 个目录' : '—', 'spInfoValue'))
          paths.append(summary)
          for (const path of names || []) paths.append(node('code', path))
          paths.open = expandedPaths.has(key)
          paths.ontoggle = () => {
            if (!paths.isConnected) return
            if (paths.open) expandedPaths.add(key)
            else expandedPaths.delete(key)
          }
          return paths
        })
      )),
      storageSection(),
      storageCleanupSection(),
      mounted || rearviewSection()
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

    // Health checks, a bundled worker starting and a manual runtime refresh can
    // all finish while the owner is reviewing a frozen snapshot, which stays in place.
    arrange(contentEl, blocks)
    if (mounted) updateRearview(mounted)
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
      case 'web': renderWebSettings(); break
      case 'usage': renderUsage(); break
      case 'terminal': renderTerminal(); break
      case 'shortcuts': renderShortcuts(); break
      case 'agent-access': renderAgentAccess(); break
      case 'apps': renderApps(); break
      case 'accounts': renderAccounts(); break
      case 'help': renderHelp(opts); break
      case 'about': renderAbout(); break
    }
    if (keepScroll && activeTab !== 'providers' && activeTab !== 'usage' && activeTab !== 'help' && activeTab !== 'agent-access') {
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
    setAccountsNotice('')
    clearAccountsDeviceFeedback()
    stopAccountsPolling()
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
    contentEl.querySelector('.spTrailReference')?.remove()
    appsNotice = ''
    appsNoticeBad = false
    paintAppsNotice()
    setAccountsNotice('')
    clearAccountsDeviceFeedback()
    stopAccountsPolling()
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
    if (e.key === 'Escape' && !e.defaultPrevented && !forInputMethod(e)) {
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
      if (!isOpen) return
      if (reason === 'storage') {
        if (resumed) storageMessage = RESUMED
        if (activeTab === 'about') { paintStorage(); paintStorageCleanup() }
        else if (activeTab === 'apps') renderActiveTab()
        return
      }
      if (activeTab === 'providers') {
        const bridge = ctx.getModelsBridge()
        const modKey = moduleKeyOf(ctx.getWorkbenchModule?.('models'))
        if (!bridge || bridge.leaseKey !== providersLeaseKey || modKey !== renderedProvidersModKey) renderProviders()
        return
      }
      if (activeTab === 'web') {
        if ((ctx.getModelsBridge()?.leaseKey || '') !== webLease) renderWebSettings()
        return
      }
      if (activeTab === 'usage') {
        const bridge = ctx.getUsageBridge()
        const modKey = moduleKeyOf(ctx.getWorkbenchModule?.('usage'))
        if (!bridge || bridge.leaseKey !== usageLeaseKey || modKey !== renderedUsageModKey) renderUsage()
        return
      }
      if (activeTab === 'help') {
        syncHelpPractice(helpPracticeBridge())
        return
      }
      if (activeTab === 'general' && reason === 'sessions') {
        paintSessionTags()
        return
      }
      if (reason === 'preferences' && ['general', 'appearance', 'terminal', 'shortcuts'].includes(activeTab)) {
        renderActiveTab()
      } else if (reason === 'layout' && activeTab === 'appearance') {
        renderActiveTab()
      } else if (reason === 'rail' && activeTab === 'general') {
        renderActiveTab()
      } else if (reason === 'state' && ['apps', 'accounts', 'about'].includes(activeTab)) {
        renderActiveTab()
      } else if (reason === 'state' && activeTab === 'agent-access') {
        agentAccessHandle?.reload?.()
      } else if (reason === 'accounts' && activeTab === 'accounts') {
        renderActiveTab()
      }
    }
  }
}
