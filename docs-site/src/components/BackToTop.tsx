import { ArrowUp } from 'lucide-react'
import { useScrolled } from '@/hooks/use-scrolled'
import { cn } from '@/lib/utils'

/** 返回顶部：滚过一屏后淡入，点击平滑回顶。 */
export function BackToTop() {
  const visible = useScrolled(720)

  return (
    <button
      type="button"
      aria-label="返回顶部"
      title="返回顶部"
      onClick={() => {
        const reduce = window.matchMedia('(prefers-reduced-motion: reduce)').matches
        window.scrollTo({ top: 0, behavior: reduce ? 'auto' : 'smooth' })
      }}
      className={cn('dg-back-to-top', visible && 'is-visible')}
      tabIndex={visible ? 0 : -1}
      aria-hidden={!visible}
    >
      <ArrowUp className="h-4 w-4" />
    </button>
  )
}
