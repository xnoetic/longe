import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { FileText, Search } from 'lucide-react'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Badge } from '@/components/ui/badge'
import { collections, listAllArticles, loadArticleBody, type Article } from '@/lib/content'
import { site } from '@/lib/site'
import { cn } from '@/lib/utils'

interface SearchHit {
  article: Article
  snippet: string
  score: number
}

interface IndexedArticle {
  article: Article
  plain: string
  titleLower: string
  descLower: string
  catLower: string
  plainLower: string
}

function stripMarkdown(md: string): string {
  return md
    .replace(/```[\s\S]*?```/g, ' ')
    // 代码符号的标记前缀不进索引，摘要里不出现
    .replaceAll('`' + site.symbols.marker, '`')
    // 图片保留 alt 文本，让图示内容也能被检索并出现在摘要里
    .replace(/!\[([^\]]*)]\([^)]*\)/g, ' $1 ')
    .replace(/\[([^\]]+)]\([^)]*\)/g, '$1')
    .replace(/[#>*`|_-]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
}

function buildSnippet(plain: string, terms: string[]): string {
  if (!terms.length) return plain.slice(0, 90)
  const lower = plain.toLowerCase()
  let firstIdx = -1
  for (const t of terms) {
    const idx = lower.indexOf(t)
    if (idx !== -1 && (firstIdx === -1 || idx < firstIdx)) {
      firstIdx = idx
    }
  }
  if (firstIdx === -1) return plain.slice(0, 90)
  const start = Math.max(0, firstIdx - 24)
  const end = Math.min(plain.length, firstIdx + 76)
  return (start > 0 ? '…' : '') + plain.slice(start, end) + (end < plain.length ? '…' : '')
}

type IndexLoadState =
  | { status: 'idle' }
  | { status: 'loading' }
  | { status: 'ready'; items: IndexedArticle[] }
  | { status: 'error' }

export function SearchDialog() {
  const [open, setOpen] = useState(false)
  const [query, setQuery] = useState('')
  const [activeIndex, setActiveIndex] = useState(0)
  const inputRef = useRef<HTMLInputElement>(null)
  const navigate = useNavigate()

  // 正文是按文章懒加载的：第一次打开搜索才去并行取全部正文建索引，之后复用。
  const [indexState, setIndexState] = useState<IndexLoadState>({ status: 'idle' })
  const indexStatusRef = useRef<IndexLoadState['status']>('idle')
  const mountedRef = useRef(true)

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
    }
  }, [])

  const ensureIndex = useCallback(() => {
    if (indexStatusRef.current === 'ready' || indexStatusRef.current === 'loading') return
    indexStatusRef.current = 'loading'
    setIndexState({ status: 'loading' })
    const all = listAllArticles()
    Promise.all(
      all.map(async (article) => {
        const body = await loadArticleBody(article.collection, article.slug)
        const plain = stripMarkdown(body)
        return {
          article,
          plain,
          titleLower: article.title.toLowerCase(),
          descLower: article.description.toLowerCase(),
          catLower: article.category.toLowerCase(),
          plainLower: plain.toLowerCase(),
        }
      }),
    )
      .then((items) => {
        if (!mountedRef.current) return
        indexStatusRef.current = 'ready'
        setIndexState({ status: 'ready', items })
      })
      .catch(() => {
        if (!mountedRef.current) return
        indexStatusRef.current = 'error'
        setIndexState({ status: 'error' })
      })
  }, [])

  const handleOpenChange = useCallback(
    (nextOpen: boolean) => {
      if (nextOpen) ensureIndex()
      setOpen(nextOpen)
      setActiveIndex(0)
      if (!nextOpen) setQuery('')
    },
    [ensureIndex],
  )

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        handleOpenChange(!open)
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [handleOpenChange, open])

  const indexed = indexState.status === 'ready' ? indexState.items : null

  const hits = useMemo<SearchHit[]>(() => {
    if (!indexed) return []
    const trimmed = query.trim().toLowerCase()
    if (!trimmed) {
      return indexed.slice(0, 12).map((item) => ({
        article: item.article,
        snippet: item.article.description || item.plain.slice(0, 80),
        score: 1,
      }))
    }
    const terms = trimmed.split(/\s+/).filter(Boolean)
    const results: SearchHit[] = []
    for (const item of indexed) {
      let matchedAll = true
      let score = 0
      for (const t of terms) {
        const inTitle = item.titleLower.includes(t)
        const inDesc = item.descLower.includes(t)
        const inCat = item.catLower.includes(t)
        const inBody = item.plainLower.includes(t)
        if (!inTitle && !inDesc && !inCat && !inBody) {
          matchedAll = false
          break
        }
        if (inTitle) score += 10
        if (inCat) score += 4
        if (inDesc) score += 5
        if (inBody) score += 2
      }
      if (matchedAll) {
        results.push({
          article: item.article,
          snippet: buildSnippet(item.article.description ? `${item.article.description} · ${item.plain}` : item.plain, terms),
          score,
        })
      }
    }
    return results.sort((a, b) => b.score - a.score).slice(0, 20)
  }, [indexed, query])

  const selectHit = (hit: SearchHit) => {
    handleOpenChange(false)
    const target =
      hit.article.slug === 'index'
        ? `/${hit.article.collection}`
        : `/${hit.article.collection}/${hit.article.slug}`
    navigate(target)
  }

  const onInputKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (!hits.length) return
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      setActiveIndex((i) => (i + 1) % hits.length)
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      setActiveIndex((i) => (i - 1 + hits.length) % hits.length)
    } else if (e.key === 'Enter') {
      e.preventDefault()
      const hit = hits[activeIndex]
      if (hit) selectHit(hit)
    }
  }

  return (
    <>
      <button
        type="button"
        onClick={() => handleOpenChange(true)}
        className="inline-flex h-8 items-center gap-2 rounded-md border bg-muted/40 px-2.5 text-xs text-muted-foreground transition-colors hover:bg-accent hover:text-accent-foreground"
        aria-label="搜索文档"
      >
        <Search className="h-3.5 w-3.5" />
        <span className="hidden sm:inline">搜索文档…</span>
        <kbd className="pointer-events-none hidden h-5 select-none items-center gap-0.5 rounded border bg-background px-1.5 font-mono text-[10px] font-medium text-muted-foreground md:inline-flex">
          ⌘K
        </kbd>
      </button>

      <Dialog open={open} onOpenChange={handleOpenChange}>
        <DialogHeader className="sr-only">
          <DialogTitle>搜索文档</DialogTitle>
          <DialogDescription>在全部文档中全文检索</DialogDescription>
        </DialogHeader>
        <DialogContent className="max-w-2xl gap-0 overflow-hidden p-0" showCloseButton={false}>
          <div className="flex items-center gap-2 border-b px-4 py-3">
            <Search className="h-4 w-4 shrink-0 text-muted-foreground" />
            <input
              ref={inputRef}
              value={query}
              onChange={(e) => {
                setQuery(e.target.value)
                setActiveIndex(0)
              }}
              onKeyDown={onInputKeyDown}
              placeholder="搜索流程、术语、模块、状态或错误码…"
              className="flex-1 bg-transparent text-sm outline-none placeholder:text-muted-foreground"
              autoFocus
            />
            <button
              type="button"
              onClick={() => handleOpenChange(false)}
              className="rounded border px-1.5 py-0.5 text-[11px] text-muted-foreground hover:bg-accent"
            >
              ESC
            </button>
          </div>

          <div className="max-h-[65vh] overflow-y-auto p-2">
            {indexState.status === 'error' ? (
              <div className="space-y-3 py-10 text-center text-sm text-muted-foreground">
                <p>索引加载失败，请重试。</p>
                <button
                  type="button"
                  onClick={ensureIndex}
                  className="rounded-md border px-3 py-1 text-xs font-medium text-foreground hover:bg-accent"
                >
                  重新加载索引
                </button>
              </div>
            ) : !indexed ? (
              <div className="py-10 text-center text-sm text-muted-foreground">正在加载索引…</div>
            ) : hits.length === 0 ? (
              <div className="py-10 text-center text-sm text-muted-foreground">
                未找到匹配「{query}」的文档，请尝试其他关键词。
              </div>
            ) : (
              <ul className="space-y-1">
                {hits.map((hit, idx) => {
                  const col = collections[hit.article.collection]
                  const active = idx === activeIndex
                  return (
                    <li
                      key={`${hit.article.collection}/${hit.article.slug}#${query}`}
                      className="dg-stagger-item"
                      style={{ animationDelay: `${Math.min(idx, 7) * 16}ms` }}
                    >
                      <button
                        type="button"
                        onMouseEnter={() => setActiveIndex(idx)}
                        onClick={() => selectHit(hit)}
                        className={cn(
                          'flex w-full items-start gap-3 rounded-md px-3 py-2.5 text-left transition-colors duration-150',
                          active ? 'bg-accent text-accent-foreground' : 'hover:bg-accent/60',
                        )}
                      >
                        <FileText className="mt-0.5 h-4 w-4 shrink-0 text-primary" />
                        <div className="min-w-0 flex-1">
                          <div className="flex flex-wrap items-center gap-2">
                            <span className="font-medium text-sm">{hit.article.title}</span>
                            <Badge variant="secondary" className="text-[11px] font-normal">
                              {col.title}
                              {hit.article.category ? ` · ${hit.article.category}` : ''}
                            </Badge>
                          </div>
                          {hit.snippet && (
                            <p className="mt-1 line-clamp-2 text-xs text-muted-foreground">
                              {hit.snippet}
                            </p>
                          )}
                        </div>
                      </button>
                    </li>
                  )
                })}
              </ul>
            )}
          </div>
        </DialogContent>
      </Dialog>
    </>
  )
}
