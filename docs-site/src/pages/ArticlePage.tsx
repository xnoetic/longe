import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useNavigate, useParams } from 'react-router'
import { ArrowLeft, ArrowRight, Menu, X } from 'lucide-react'
import {
  collectionOrder,
  collections,
  getArticle,
  getCachedArticleBody,
  groupArticles,
  isCollection,
  listArticles,
  loadArticleBody,
  type CollectionId,
} from '@/lib/content'
import { renderMarkdown } from '@/lib/markdown'
import { site } from '@/lib/site'
import { cn } from '@/lib/utils'
import { ScrollArea } from '@/components/ui/scroll-area'
import { Badge } from '@/components/ui/badge'
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
  SheetTrigger,
} from '@/components/ui/sheet'
import { Dialog, DialogContent, DialogDescription, DialogTitle } from '@/components/ui/dialog'
import { ProseSkeleton } from '@/components/PageSkeleton'
import { useActiveHeading } from '@/hooks/use-active-heading'
import { useCodeCopy } from '@/hooks/use-code-copy'
import { useDiagramFigures, loadDiagramMarkup, prepareZoomMarkup, type DiagramZoomRequest } from '@/hooks/use-diagram-figures'
import { useProseHtml } from '@/hooks/use-prose-html'
import { useReadingProgress } from '@/hooks/use-reading-progress'
import { useScrollReveal } from '@/hooks/use-scroll-reveal'
import { useScrollableTables } from '@/hooks/use-scrollable-tables'

/** 正文里逐块渐显的元素（只取顶层，避免嵌套元素各自错位）。 */
const PROSE_REVEAL_SELECTOR = [
  ':scope > h2',
  ':scope > h3',
  ':scope > p',
  ':scope > ul',
  ':scope > ol',
  ':scope > .dg-table',
  ':scope > blockquote',
  ':scope > figure',
  ':scope > pre',
].join(', ')

function scrollToId(id: string) {
  requestAnimationFrame(() => {
    const reduce = window.matchMedia('(prefers-reduced-motion: reduce)').matches
    document.getElementById(id)?.scrollIntoView({
      behavior: reduce ? 'auto' : 'smooth',
      block: 'start',
    })
  })
}

export default function ArticlePage() {
  const params = useParams()
  const navigate = useNavigate()
  const location = useLocation()
  const [mobileNavOpen, setMobileNavOpen] = useState(false)
  const [zoom, setZoom] = useState<DiagramZoomRequest | null>(null)
  /** 放大对话框里的 SVG 副本（id 已加后缀）；普通图片仍用 <img> */
  const [zoomSvg, setZoomSvg] = useState<{ src: string; markup: string } | null>(null)

  const collectionId: CollectionId = isCollection(params.collection) ? params.collection : collectionOrder[0]
  const valid = isCollection(params.collection)
  const article = valid ? getArticle(collectionId, params.slug ?? 'index') : undefined

  // 正文按需加载：显式状态机（loading | loaded | error），先查模块级缓存，失败可重试。
  const bodyKey = article ? `${collectionId}/${article.slug}` : ''
  const cachedBody = article ? getCachedArticleBody(collectionId, article.slug) : undefined
  const [bodyState, setBodyState] = useState<
    | { key: string; status: 'loaded'; body: string }
    | { key: string; status: 'error' }
    | null
  >(null)
  const [retryCount, setRetryCount] = useState(0)

  const body =
    bodyState?.key === bodyKey && bodyState.status === 'loaded' ? bodyState.body : cachedBody
  const bodyLoadStatus: 'loading' | 'loaded' | 'error' = !article
    ? 'loaded'
    : body !== undefined
      ? 'loaded'
      : bodyState?.key === bodyKey && bodyState.status === 'error'
        ? 'error'
        : 'loading'
  const bodyLoading = bodyLoadStatus === 'loading'

  useEffect(() => {
    if (!article || body !== undefined) return
    let cancelled = false
    const key = `${collectionId}/${article.slug}`
    loadArticleBody(collectionId, article.slug)
      .then((text) => {
        if (!cancelled) setBodyState({ key, status: 'loaded', body: text })
      })
      .catch(() => {
        if (!cancelled) setBodyState({ key, status: 'error' })
      })
    return () => {
      cancelled = true
    }
  }, [article, body, bodyKey, collectionId, retryCount])

  const { html, toc } = useMemo(
    () => (body ? renderMarkdown(body) : { html: '', toc: [] }),
    [body],
  )
  const groups = valid ? groupArticles(collectionId) : []
  const ordered = valid ? listArticles(collectionId) : []
  const currentIdx = article ? ordered.findIndex((a) => a.slug === article.slug) : -1
  const prevArticle = currentIdx > 0 ? ordered[currentIdx - 1] : undefined
  const nextArticle =
    currentIdx !== -1 && currentIdx < ordered.length - 1 ? ordered[currentIdx + 1] : undefined

  const proseRef = useRef<HTMLDivElement>(null)
  const progressRef = useRef<HTMLSpanElement>(null)
  const tocNavRef = useRef<HTMLElement>(null)
  const tocIndicatorRef = useRef<HTMLSpanElement>(null)

  const onZoom = useCallback((request: DiagramZoomRequest) => setZoom(request), [])

  // 正文内容由 hook 写入，必须排在注入类副作用之前
  useProseHtml(proseRef, html)
  useDiagramFigures(proseRef, onZoom, html)
  useCodeCopy(proseRef, html)
  useScrollableTables(proseRef, html)
  useScrollReveal(proseRef, PROSE_REVEAL_SELECTOR, html)
  useReadingProgress(progressRef)

  // 放大对话框渲染同一份 SVG 文本（加后缀的副本），这样深色主题也能作用到它
  useEffect(() => {
    if (!zoom?.diagram) return
    const src = zoom.src
    let cancelled = false
    loadDiagramMarkup(src)
      .then((raw) => {
        if (!cancelled) setZoomSvg({ src, markup: prepareZoomMarkup(raw, '-zoom') })
      })
      .catch(() => undefined)
    return () => {
      cancelled = true
    }
  }, [zoom])

  const zoomMarkup = zoom && zoomSvg?.src === zoom.src ? zoomSvg.markup : null

  const tocIds = useMemo(() => toc.map((item) => item.id), [toc])
  const activeId = useActiveHeading(tocIds)

  // 目录左侧指示条移动到当前小节（只写 style，不额外渲染）
  useEffect(() => {
    const nav = tocNavRef.current
    const indicator = tocIndicatorRef.current
    if (!nav || !indicator) return
    const item = nav.querySelector<HTMLElement>(`[data-toc-id="${CSS.escape(activeId)}"]`)
    if (!item) {
      indicator.style.opacity = '0'
      return
    }
    indicator.style.opacity = '1'
    indicator.style.transform = `translateY(${item.offsetTop}px)`
    indicator.style.height = `${item.offsetHeight}px`
  }, [activeId, tocIds])

  useEffect(() => {
    if (article) {
      document.title = `${article.title} · ${collections[collectionId].title} · ${site.name}`
    } else {
      document.title = `页面不存在 · ${site.name}`
    }
  }, [article, collectionId])

  // 新导航先回到顶部；带锚点的等正文到货后再定位（跨文章锚点此时才存在）
  const anchorId = (location.state as { anchor?: string } | null)?.anchor

  useEffect(() => {
    if (!anchorId) window.scrollTo(0, 0)
  }, [location.key, anchorId])

  useEffect(() => {
    if (anchorId && html) scrollToId(anchorId)
  }, [anchorId, html])

  if (!valid || !article) {
    return (
      <div className="mx-auto max-w-7xl px-4 py-24 text-center">
        <h1 className="text-2xl font-bold">页面不存在</h1>
        <p className="mt-2 text-muted-foreground">该文档尚未撰写或链接有误。</p>
        <Link to="/" className="mt-4 inline-block text-primary underline">
          返回首页
        </Link>
      </div>
    )
  }

  const meta = collections[collectionId]

  const onContentClick = (e: React.MouseEvent) => {
    const a = (e.target as HTMLElement).closest('a')
    if (!a) return
    const internal = a.getAttribute('data-internal')
    const anchor = a.getAttribute('data-anchor')
    if (internal === 'cross') {
      e.preventDefault()
      const href = a.getAttribute('href') ?? ''
      const [path, targetAnchor] = href.split('#')
      navigate(`/${path}`, { state: targetAnchor ? { anchor: targetAnchor } : null })
    } else if (internal === 'article') {
      e.preventDefault()
      const href = a.getAttribute('href') ?? ''
      const [targetSlug, targetAnchor] = href.split('#')
      if (targetSlug === article.slug) {
        if (targetAnchor) scrollToId(targetAnchor)
        return
      }
      navigate(`/${collectionId}/${targetSlug}`, {
        state: targetAnchor ? { anchor: targetAnchor } : null,
      })
    } else if (anchor) {
      e.preventDefault()
      scrollToId(anchor)
    }
  }

  const showSidebar = groups.length > 1 || (groups[0]?.items.length ?? 0) > 1

  const renderNavTree = (onItemClick?: () => void) => (
    <nav className="space-y-4 pr-3 text-sm">
      {groups.map((g) => (
        <div key={g.category || '_'}>
          {g.category && (
            <p className="mb-1.5 px-2 text-xs font-medium text-muted-foreground">{g.category}</p>
          )}
          <ul className="space-y-0.5">
            {g.items.map((item) => (
              <li key={item.slug}>
                <Link
                  to={item.slug === 'index' ? `/${collectionId}` : `/${collectionId}/${item.slug}`}
                  onClick={onItemClick}
                  className={cn(
                    'block rounded-md px-2 py-1.5 transition-[background-color,color,transform] duration-200 ease-out hover:translate-x-0.5 hover:bg-accent',
                    item.slug === article.slug
                      ? 'bg-accent font-medium text-accent-foreground'
                      : 'text-muted-foreground',
                  )}
                >
                  {item.title}
                </Link>
              </li>
            ))}
          </ul>
        </div>
      ))}
    </nav>
  )

  return (
    <>
      <div className="dg-progress" aria-hidden="true">
        <span ref={progressRef} className="dg-progress-bar" />
      </div>

      <div className="mx-auto flex max-w-7xl gap-8 px-4 py-8 lg:px-8">
        {showSidebar && (
          <aside className="hidden w-60 shrink-0 lg:block">
            <div className="sticky top-20">
              <p className="mb-3 text-xs font-semibold uppercase tracking-wider text-muted-foreground">
                {meta.title}
              </p>
              <ScrollArea className="h-[calc(100vh-10rem)]">{renderNavTree()}</ScrollArea>
            </div>
          </aside>
        )}

        <main className="min-w-0 flex-1">
          <div
            key={`${collectionId}/${article.slug}`}
            className="animate-in fade-in slide-in-from-bottom-2 duration-300 motion-reduce:animate-none"
          >
            <div className="mb-6 border-b pb-6">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <p className="text-sm text-muted-foreground">
                  <Link to="/" className="hover:text-foreground">
                    首页
                  </Link>
                  <span className="mx-1.5">/</span>
                  <Link to={`/${collectionId}`} className="hover:text-foreground">
                    {meta.title}
                  </Link>
                  {article.slug !== 'index' && (
                    <>
                      <span className="mx-1.5">/</span>
                      <span className="text-foreground">{article.title}</span>
                    </>
                  )}
                </p>

                {showSidebar && (
                  <Sheet open={mobileNavOpen} onOpenChange={setMobileNavOpen}>
                    <SheetTrigger asChild>
                      <button
                        type="button"
                        className="inline-flex items-center gap-1.5 rounded-md border px-2.5 py-1 text-xs font-medium text-muted-foreground hover:bg-accent hover:text-accent-foreground lg:hidden"
                      >
                        <Menu className="h-3.5 w-3.5" />
                        章节目录
                      </button>
                    </SheetTrigger>
                    <SheetContent side="left" className="w-72 p-4">
                      <SheetHeader className="p-0 pb-3 text-left">
                        <SheetTitle className="text-base">{meta.title}</SheetTitle>
                        <SheetDescription className="text-xs">{meta.tagline}</SheetDescription>
                      </SheetHeader>
                      <ScrollArea className="h-[calc(100vh-7rem)]">
                        {renderNavTree(() => setMobileNavOpen(false))}
                      </ScrollArea>
                    </SheetContent>
                  </Sheet>
                )}
              </div>

              {article.category && (
                <div className="mt-3">
                  <Badge variant="secondary" className="font-normal">
                    {article.category}
                  </Badge>
                </div>
              )}
              <h1 className="mt-3 text-3xl font-bold tracking-tight">{article.title}</h1>
              {article.description && (
                <p className="mt-2 text-muted-foreground">{article.description}</p>
              )}
            </div>

            {bodyLoadStatus === 'loading' ? (
              <ProseSkeleton />
            ) : bodyLoadStatus === 'error' ? (
              <div className="rounded-lg border p-6 text-center text-sm text-muted-foreground">
                <p>正文加载失败，请检查本地文档服务后重试。</p>
                <button
                  type="button"
                  onClick={() => {
                    setBodyState(null)
                    setRetryCount((n) => n + 1)
                  }}
                  className="mt-3 rounded-md border px-3 py-1.5 text-xs font-medium text-foreground hover:bg-accent"
                >
                  重新加载
                </button>
              </div>
            ) : (
              <div
                ref={proseRef}
                onClick={onContentClick}
                className="dg-prose prose prose-neutral max-w-none dark:prose-invert prose-headings:scroll-mt-20 prose-a:text-primary prose-pre:bg-muted prose-pre:text-sm"
              />
            )}

            {!bodyLoading && (prevArticle || nextArticle) && (
              <nav aria-label="文章翻页" className="mt-12 grid gap-4 border-t pt-6 sm:grid-cols-2">
                {prevArticle ? (
                  <Link
                    to={
                      prevArticle.slug === 'index'
                        ? `/${collectionId}`
                        : `/${collectionId}/${prevArticle.slug}`
                    }
                    className="group flex flex-col rounded-lg border p-4 transition-[background-color,transform,box-shadow] duration-200 ease-out hover:-translate-y-0.5 hover:bg-accent/50 hover:shadow-sm"
                  >
                    <span className="flex items-center gap-1 text-xs text-muted-foreground">
                      <ArrowLeft className="h-3.5 w-3.5 transition-transform duration-200 group-hover:-translate-x-0.5" />
                      上一篇
                    </span>
                    <span className="mt-1 font-medium text-sm group-hover:text-primary">
                      {prevArticle.title}
                    </span>
                  </Link>
                ) : (
                  <div />
                )}

                {nextArticle ? (
                  <Link
                    to={
                      nextArticle.slug === 'index'
                        ? `/${collectionId}`
                        : `/${collectionId}/${nextArticle.slug}`
                    }
                    className="group flex flex-col items-end rounded-lg border p-4 text-right transition-[background-color,transform,box-shadow] duration-200 ease-out hover:-translate-y-0.5 hover:bg-accent/50 hover:shadow-sm"
                  >
                    <span className="flex items-center gap-1 text-xs text-muted-foreground">
                      下一篇
                      <ArrowRight className="h-3.5 w-3.5 transition-transform duration-200 group-hover:translate-x-0.5" />
                    </span>
                    <span className="mt-1 font-medium text-sm group-hover:text-primary">
                      {nextArticle.title}
                    </span>
                  </Link>
                ) : (
                  <div />
                )}
              </nav>
            )}
          </div>
        </main>

        {toc.length > 1 && (
          <aside className="hidden w-52 shrink-0 xl:block">
            <div className="sticky top-20">
              <p className="mb-3 text-xs font-semibold uppercase tracking-wider text-muted-foreground">
                本页目录
              </p>
              <ScrollArea className="max-h-[calc(100vh-10rem)]">
                <nav ref={tocNavRef} className="relative space-y-1.5 pl-3 pr-2 text-sm">
                  <span ref={tocIndicatorRef} className="dg-toc-indicator" aria-hidden="true" />
                  {toc.map((t) => (
                    <button
                      key={t.id}
                      data-toc-id={t.id}
                      type="button"
                      onClick={() => scrollToId(t.id)}
                      aria-current={activeId === t.id ? 'location' : undefined}
                      className={cn(
                        'block w-full truncate text-left transition-[color,transform] duration-200 ease-out hover:translate-x-0.5',
                        activeId === t.id
                          ? 'font-medium text-foreground'
                          : 'text-muted-foreground hover:text-foreground',
                        t.level === 3 && 'pl-3 text-xs',
                      )}
                    >
                      {t.text}
                    </button>
                  ))}
                </nav>
              </ScrollArea>
            </div>
          </aside>
        )}

      </div>

      <Dialog open={zoom !== null} onOpenChange={(open) => !open && setZoom(null)}>
        <DialogContent
          showCloseButton={false}
          className="max-w-[min(1180px,94vw)] p-3 sm:max-w-[min(1180px,94vw)]"
        >
          <DialogTitle className="sr-only">放大查看图示</DialogTitle>
          <DialogDescription className="sr-only">
            {zoom?.alt || '按 ESC 关闭'}
          </DialogDescription>
          {zoom?.diagram && zoomMarkup ? (
            <div
              className="dg-zoom-stage"
              // SVG 文本来自站内静态资源，且已在 prepareZoomMarkup 里改过 id
              dangerouslySetInnerHTML={{ __html: zoomMarkup }}
            />
          ) : zoom ? (
            <img className="dg-zoom-img" src={zoom.src} alt={zoom.alt} />
          ) : null}
          <button
            type="button"
            onClick={() => setZoom(null)}
            aria-label="关闭"
            className="absolute right-3 top-3 inline-flex h-7 w-7 items-center justify-center rounded-md border bg-background/90 text-muted-foreground transition-colors hover:bg-accent hover:text-accent-foreground"
          >
            <X className="h-4 w-4" />
          </button>
        </DialogContent>
      </Dialog>
    </>
  )
}
