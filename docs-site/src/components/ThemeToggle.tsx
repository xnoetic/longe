import { Monitor, Moon, Sun } from 'lucide-react'
import { useTheme } from '@/hooks/use-theme'
import type { ThemeMode } from '@/lib/theme'
import { cn } from '@/lib/utils'

const OPTIONS: { mode: ThemeMode; label: string; Icon: typeof Sun }[] = [
  { mode: 'system', label: '跟随系统', Icon: Monitor },
  { mode: 'light', label: '浅色', Icon: Sun },
  { mode: 'dark', label: '深色', Icon: Moon },
]

/**
 * 三档主题切换（跟随系统 / 浅色 / 深色）。
 *
 * 用按钮组而不是单选组：键盘 Tab 到按钮、空格/回车切换，`aria-pressed` 表达当前档，
 * 旁边一段 sr-only 的 live 文本播报切换结果。
 */
export function ThemeToggle() {
  const { mode, resolved, setMode } = useTheme()
  const current = OPTIONS.find((option) => option.mode === mode) ?? OPTIONS[0]
  const resolvedLabel = resolved === 'dark' ? '深色' : '浅色'

  return (
    <div className="flex shrink-0 items-center gap-1">
      <div role="group" aria-label="主题" className="dg-theme-toggle">
        {OPTIONS.map(({ mode: value, label, Icon }) => {
          const active = mode === value
          return (
            <button
              key={value}
              type="button"
              onClick={() => setMode(value)}
              className={cn('dg-theme-btn', active && 'is-active')}
              aria-pressed={active}
              aria-label={`${label}主题`}
              title={label}
            >
              <Icon aria-hidden="true" />
            </button>
          )
        })}
      </div>
      <span className="sr-only" aria-live="polite">
        当前主题：{current.label}，实际显示{resolvedLabel}
      </span>
    </div>
  )
}
