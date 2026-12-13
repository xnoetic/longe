import { useCallback, useEffect, useRef, useState } from 'react'
import {
  applyTheme,
  isThemeMode,
  prefersDark,
  readStoredTheme,
  resolveTheme,
  storeTheme,
  THEME_STORAGE_KEY,
  type ThemeMode,
} from '@/lib/theme'

/**
 * 主题状态：偏好（system / light / dark）持久化在 localStorage，
 * 解析结果落在 `<html>` 的 `dark` 类上。
 *
 * 首帧由 index.html 的内联脚本先落好，这里只负责跟随与切换，不会再闪一次。
 */
export function useTheme() {
  const [mode, setModeState] = useState<ThemeMode>(readStoredTheme)
  const [systemIsDark, setSystemIsDark] = useState(prefersDark)
  const resolved = resolveTheme(mode, systemIsDark)
  const applied = useRef(false)

  // 系统偏好实时跟随
  useEffect(() => {
    const query = window.matchMedia('(prefers-color-scheme: dark)')
    const onChange = (event: MediaQueryListEvent) => setSystemIsDark(event.matches)
    query.addEventListener('change', onChange)
    return () => query.removeEventListener('change', onChange)
  }, [])

  // 多标签页同步
  useEffect(() => {
    const onStorage = (event: StorageEvent) => {
      if (event.key !== THEME_STORAGE_KEY) return
      setModeState(isThemeMode(event.newValue) ? event.newValue : 'system')
    }
    window.addEventListener('storage', onStorage)
    return () => window.removeEventListener('storage', onStorage)
  }, [])

  useEffect(() => {
    // 首次挂载不动画（内联脚本已落盘）；之后的跟随切换也关过渡
    applyTheme(mode, resolved, applied.current)
    applied.current = true
  }, [mode, resolved])

  const setMode = useCallback((next: ThemeMode) => {
    storeTheme(next)
    setModeState(next)
    // 点击立即落盘，不等 React 重渲染，避免出现一帧旧配色
    applyTheme(next, resolveTheme(next, prefersDark()), true)
  }, [])

  return { mode, resolved, setMode }
}
