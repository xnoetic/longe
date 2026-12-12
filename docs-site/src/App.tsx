import { Suspense, lazy } from 'react'
import { Route, Routes } from 'react-router'
import { SiteFooter, SiteHeader } from '@/components/SiteHeader'
import { BackToTop } from '@/components/BackToTop'
import { ArticlePageSkeleton } from '@/components/PageSkeleton'
import Home from '@/pages/Home'

// 文章页按需加载：markdown-it、highlight.js 与文章 UI 只在真的看文档时才下载。
const ArticlePage = lazy(() => import('@/pages/ArticlePage'))

export default function App() {
  return (
    <div className="flex min-h-screen flex-col">
      <SiteHeader />
      <div className="flex-1">
        <Suspense fallback={<ArticlePageSkeleton />}>
          <Routes>
            <Route path="/" element={<Home />} />
            <Route path="/:collection" element={<ArticlePage />} />
            <Route path="/:collection/:slug" element={<ArticlePage />} />
          </Routes>
        </Suspense>
      </div>
      <SiteFooter />
      <BackToTop />
    </div>
  )
}
