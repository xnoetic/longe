import { site } from './site'

/** 主题模式：跟随系统 / 强制浅色 / 强制深色。 */
export type ThemeMode = 'system' | 'light' | 'dark'

export type ResolvedTheme = 'light' | 'dark'

/** 与 index.html 内联脚本里的键名保持一致。 */
export const THEME_STORAGE_KEY = 'docs-theme'

/** 浏览器外框颜色（theme-color）：取自 site.config.json，index.html 的内联脚本用同一组值。 */
export const THEME_COLOR: Record<ResolvedTheme, string> = site.themeColor

const SWITCHING_CLASS = 'theme-switching'
const SWITCHING_MS = 220
let switchingTimer: number | undefined

export function isThemeMode(value: unknown): value is ThemeMode {
  return value === 'system' || value === 'light' || value === 'dark'
}

export function readStoredTheme(): ThemeMode {
  try {
    const stored = localStorage.getItem(THEME_STORAGE_KEY)
    if (isThemeMode(stored)) return stored
  } catch {
    /* 隐私模式或禁用存储时按系统处理 */
  }
  return 'system'
}

export function storeTheme(mode: ThemeMode): void {
  try {
    localStorage.setItem(THEME_STORAGE_KEY, mode)
  } catch {
    /* 存不了就只在本次会话生效 */
  }
}

export function prefersDark(): boolean {
  return window.matchMedia('(prefers-color-scheme: dark)').matches
}

export function resolveTheme(mode: ThemeMode, systemIsDark: boolean): ResolvedTheme {
  if (mode === 'system') return systemIsDark ? 'dark' : 'light'
  return mode
}

/**
 * 把主题落到 DOM：`html.dark` 类、`color-scheme`（原生控件与滚动条）、`theme-color`。
 *
 * 切换那一瞬间先给 `<html>` 加 `theme-switching`，暂时关掉全站过渡，
 * 避免整页颜色缓慢渐变；下一帧之后再恢复。
 */
export function applyTheme(
  mode: ThemeMode,
  resolved: ResolvedTheme,
  disableTransitions = false,
): void {
  const root = document.documentElement

  if (disableTransitions) {
    root.classList.add(SWITCHING_CLASS)
    window.clearTimeout(switchingTimer)
    switchingTimer = window.setTimeout(() => root.classList.remove(SWITCHING_CLASS), SWITCHING_MS)
  }

  root.classList.toggle('dark', resolved === 'dark')
  root.style.colorScheme = resolved
  root.dataset.theme = mode
  document.getElementById('site-theme-color')?.setAttribute('content', THEME_COLOR[resolved])
}
