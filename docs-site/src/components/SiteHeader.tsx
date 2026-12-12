import { useEffect, useRef } from 'react'
import { Link, NavLink, useLocation } from 'react-router'
import { collectionOrder, collections } from '@/lib/content'
import { site } from '@/lib/site'
import { SearchDialog } from '@/components/SearchDialog'
import { ThemeToggle } from '@/components/ThemeToggle'
import { useScrolled } from '@/hooks/use-scrolled'
import { cn } from '@/lib/utils'

export function SiteHeader() {
  const location = useLocation()
  const activeCollection = location.pathname.split('/')[1]
  const scrolled = useScrolled(6)
  const navRef = useRef<HTMLElement>(null)
  const pillRef = useRef<HTMLSpanElement>(null)

  // 当前集合的底色胶囊：平滑滑动到当前项（transform/width 过渡）
  useEffect(() => {
    const nav = navRef.current
    const pill = pillRef.current
    if (!nav || !pill) return

    const apply = () => {
      const active = nav.querySelector<HTMLElement>('[data-active="true"]')
      if (!active) {
        pill.style.opacity = '0'
        return
      }
      pill.style.opacity = '1'
      pill.style.width = `${active.offsetWidth}px`
      pill.style.transform = `translateX(${active.offsetLeft}px)`
    }

    const frame = requestAnimationFrame(apply)
    const observer = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(apply) : null
    observer?.observe(nav)
    window.addEventListener('resize', apply)
    void document.fonts?.ready.then(apply).catch(() => undefined)
    return () => {
      cancelAnimationFrame(frame)
      observer?.disconnect()
      window.removeEventListener('resize', apply)
    }
  }, [activeCollection])

  return (
    <header
      className={cn(
        'dg-header sticky top-0 z-40 border-b bg-background/95 backdrop-blur supports-[backdrop-filter]:bg-background/80',
        scrolled &&
          'border-border/80 bg-background/90 shadow-[0_1px_2px_rgba(15,23,42,0.06),0_8px_24px_-20px_rgba(15,23,42,0.4)] dark:shadow-[0_1px_2px_rgba(0,0,0,0.55),0_8px_24px_-20px_rgba(0,0,0,0.9)]',
      )}
    >
      <div className="mx-auto flex h-14 max-w-7xl items-center gap-3 px-4 lg:gap-6 lg:px-8">
        <Link to="/" className="flex shrink-0 items-center gap-2 font-semibold tracking-tight">
          <span className="inline-flex h-7 w-7 items-center justify-center rounded-md bg-primary text-sm font-bold text-primary-foreground">
            {site.mark}
          </span>
          <span className="hidden sm:inline">{site.name}</span>
        </Link>

        <nav
          ref={navRef}
          className="relative flex min-w-0 items-center gap-0.5 overflow-x-auto text-sm sm:gap-1"
        >
          <span ref={pillRef} className="dg-nav-pill" aria-hidden="true" />
          {collectionOrder.map((id) => (
            <NavLink
              key={id}
              to={`/${id}`}
              data-active={activeCollection === id}
              className={({ isActive }) =>
                cn(
                  'relative z-10 shrink-0 rounded-md px-2.5 py-1.5 transition-colors duration-200 hover:text-accent-foreground sm:px-3',
                  isActive ? 'font-medium text-accent-foreground' : 'text-muted-foreground',
                )
              }
            >
              {collections[id].title}
            </NavLink>
          ))}
        </nav>

        <div className="ml-auto flex shrink-0 items-center gap-2">
          <ThemeToggle />
          <SearchDialog />
        </div>
      </div>
    </header>
  )
}

export function SiteFooter() {
  return (
    <footer className="border-t py-8 text-center text-sm text-muted-foreground">
      <p>{site.name}</p>
      {site.footer && <p className="mt-1">{site.footer}</p>}
    </footer>
  )
}
