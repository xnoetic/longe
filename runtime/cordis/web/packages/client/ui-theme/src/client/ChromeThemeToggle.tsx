/**
 * 公共 chrome 的明暗切换条目（#1035）：宿主 `shell.chrome` 是 list，主题能力以
 * 追加式条目贡献一枚跟随当前配色方案的切换按钮——读 `ctx.theme` 快照（经
 * `theme/change` 事件的可观察源），写只经 `ThemeRuntime.setTheme`（唯一偏好写
 * 入口）。不替换宿主 chrome、不写第二份偏好。
 */
import { IconDarkOutlineMedium, IconLightOutlineMedium } from '@longe/client-ui-primitives'
import type { HostObservable, InjectFace, PropsLocale, PropsRuntime } from '@longe/client-ui-slots'
import type { ThemePreference, ThemeSnapshot } from './index.ts'
import css from './ChromeThemeToggle.module.css'

/** Injected business face: the preference write plus the live theme snapshot. */
export interface ChromeThemeToggleInjected {
  /** Switch the theme preference (the only preference write entry). */
  setTheme: (id: ThemePreference) => void
  /** The `theme/change` event as an observable source. */
  hooks: { theme: HostObservable<ThemeSnapshot> }
}

/** Full component props: runtime share + locale seat + injected face. */
export type ChromeThemeToggleProps =
  PropsRuntime<'shell.chrome'> & PropsLocale<'settings.theme'>
  & Pick<InjectFace<ChromeThemeToggleInjected>, 'useTheme' | 'setTheme'>

/**
 * Render the chrome appearance toggle: icon follows the resolved active scheme,
 * clicking flips light↔dark through the preference write entry.
 * @param props - composed slot props.
 * @returns the toggle button.
 */
export function ChromeThemeToggle({ t, useTheme, setTheme }: ChromeThemeToggleProps) {
  const snapshot = useTheme(value => value)
  const dark = snapshot.active.colorScheme === 'dark'
  const next: ThemePreference = dark ? 'light' : 'dark'
  const label = dark ? t('chrome.toLight') : t('chrome.toDark')
  return (
    <button
      type="button"
      className={css.toggle}
      aria-label={label}
      title={label}
      data-longe-theme-toggle={next}
      aria-pressed={dark}
      onClick={() => { setTheme(next) }}
    >
      {dark ? <IconLightOutlineMedium /> : <IconDarkOutlineMedium />}
    </button>
  )
}
