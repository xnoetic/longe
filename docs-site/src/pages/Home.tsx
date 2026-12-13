import { useEffect, useRef } from 'react'
import { Link } from 'react-router'
import { ArrowRight } from 'lucide-react'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import { useScrollReveal } from '@/hooks/use-scroll-reveal'
import { collectionOrder, collections, listArticles } from '@/lib/content'
import { site } from '@/lib/site'

/** 首页：站名、一段说明、各集合的入口。文案都来自 site.config.json。 */
export default function Home() {
  const rootRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    document.title = site.name
  }, [])

  useScrollReveal(rootRef, '[data-reveal]', 'home')

  return (
    <div ref={rootRef}>
      <section className="relative overflow-hidden border-b bg-muted/40">
        <div className="dg-hero-glow" aria-hidden="true" />
        <div className="relative mx-auto max-w-7xl px-4 py-16 text-center lg:px-8">
          <h1 className="dg-fade-up mx-auto max-w-3xl text-4xl font-bold leading-tight tracking-tight">
            {site.name}
          </h1>
          {site.description && (
            <p className="dg-fade-up mx-auto mt-5 max-w-2xl text-lg text-muted-foreground">
              {site.description}
            </p>
          )}
        </div>
      </section>

      <section>
        <div className="mx-auto max-w-7xl px-4 py-14 lg:px-8">
          <p data-reveal className="mx-auto max-w-2xl text-center text-muted-foreground">
            按内容选择入口；也可随时按{' '}
            <kbd className="rounded border bg-muted px-1.5 py-0.5 font-mono text-xs">⌘K</kbd> 全文检索。
          </p>
          <div className="mt-10 grid gap-6 sm:grid-cols-2 lg:grid-cols-3">
            {collectionOrder.map((id) => {
              const c = collections[id]
              const count = listArticles(id).length
              return (
                <Link key={id} to={`/${id}`} className="group" data-reveal>
                  <Card className="h-full transition-[transform,box-shadow] duration-200 ease-out group-hover:-translate-y-0.5 group-hover:shadow-md">
                    <CardHeader>
                      <div className="mb-2">
                        <Badge variant="secondary" className="font-normal">
                          {count} 篇
                        </Badge>
                      </div>
                      <CardTitle className="flex items-center gap-2">
                        {c.title}
                        <ArrowRight className="h-4 w-4 -translate-x-1 opacity-0 transition-[opacity,transform] duration-200 group-hover:translate-x-0 group-hover:opacity-100" />
                      </CardTitle>
                    </CardHeader>
                    <CardContent>
                      <p className="text-sm text-muted-foreground">{c.tagline}</p>
                    </CardContent>
                  </Card>
                </Link>
              )
            })}
          </div>
        </div>
      </section>
    </div>
  )
}
