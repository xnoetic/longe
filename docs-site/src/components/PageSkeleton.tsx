/**
 * 加载占位：正文骨架与路由级 Suspense 兜底共用。
 *
 * 只在「正文/页面代码还没到」时出现，样式上不画白屏、不做大幅跳动。
 */
export function ProseSkeleton({ lines = 6 }: { lines?: number }) {
  const widths = [96, 88, 72, 92, 84, 60, 94, 78]
  return (
    <div className="space-y-4 py-1" aria-busy="true">
      <span className="sr-only">正文加载中…</span>
      {Array.from({ length: lines }, (_, i) => (
        <div
          key={i}
          className="h-3.5 animate-pulse rounded bg-muted motion-reduce:animate-none"
          style={{ width: `${widths[i % widths.length]}%` }}
        />
      ))}
    </div>
  )
}

/** 文章路由代码分包尚未到位时的兜底：标题条 + 正文骨架。 */
export function ArticlePageSkeleton() {
  return (
    <div className="mx-auto max-w-7xl px-4 py-8 lg:px-8" aria-busy="true">
      <div className="mb-6 space-y-3 border-b pb-6">
        <div className="h-3 w-40 animate-pulse rounded bg-muted motion-reduce:animate-none" />
        <div className="h-8 w-2/3 animate-pulse rounded bg-muted motion-reduce:animate-none" />
        <div className="h-3.5 w-1/2 animate-pulse rounded bg-muted motion-reduce:animate-none" />
      </div>
      <ProseSkeleton lines={8} />
    </div>
  )
}
