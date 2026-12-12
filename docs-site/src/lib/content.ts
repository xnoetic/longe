import { parseFrontMatter } from './front-matter'
import { site, type CollectionConfig } from './site'

/** 集合由项目配置（site.config.json 的 collections）决定，这里不写死。 */
export type CollectionId = string

export type CollectionMeta = CollectionConfig

export interface Article {
  collection: CollectionId
  slug: string
  title: string
  description: string
  category: string
  order: number
}

/** `?docmeta` 虚拟模块导出的元数据（由 vite.config.ts 里的插件生成）。 */
interface DocMeta {
  title?: string
  description?: string
  category?: string
  order?: number
}

export const collections: Record<CollectionId, CollectionMeta> = Object.fromEntries(
  site.collections.map((c) => [c.id, c]),
)

/** 导航与首页的集合顺序 = 配置里的书写顺序。 */
export const collectionOrder: CollectionId[] = site.collections.map((c) => c.id)

/** 导航、首页、目录、上一篇/下一篇只需要元数据：正文不进首包。 */
const metaModules = import.meta.glob('../../content/**/*.md', {
  query: '?docmeta',
  import: 'default',
  eager: true,
}) as Record<string, DocMeta>

/** 正文按文章懒加载（每篇一个独立 chunk），模块级缓存避免重复请求。 */
const bodyModules = import.meta.glob('../../content/**/*.md', {
  query: '?raw',
  import: 'default',
}) as Record<string, () => Promise<string>>

function parsePath(path: string): { collection: CollectionId; slug: string } {
  const m = /content\/(\w+)\/([\w-]+)\.md$/.exec(path)
  return { collection: m?.[1] ?? collectionOrder[0], slug: m?.[2] ?? 'index' }
}

const articles: Article[] = Object.entries(metaModules)
  .map(([path, meta]) => {
    const { collection, slug } = parsePath(path)
    return {
      collection,
      slug,
      title: meta.title?.trim() || slug,
      description: meta.description ?? '',
      category: meta.category ?? '',
      order: typeof meta.order === 'number' ? meta.order : 999,
    }
  })
  .sort((a, b) => a.order - b.order || a.slug.localeCompare(b.slug))

const bodyLoaders = new Map<string, () => Promise<string>>()
for (const [path, loader] of Object.entries(bodyModules)) {
  const { collection, slug } = parsePath(path)
  bodyLoaders.set(`${collection}/${slug}`, loader)
}

const bodyCache = new Map<string, string>()

/** 剥掉 front matter 与与页面标题重复的首行 H1。 */
export function normalizeArticleBody(raw: string): string {
  const { body } = parseFrontMatter(raw)
  return body.replace(/^\s*#\s+[^\n]*\n+/, '')
}

/** 已加载过的正文（同步），用于切回已访问文章时直接渲染、不闪骨架。 */
export function getCachedArticleBody(collection: CollectionId, slug: string): string | undefined {
  return bodyCache.get(`${collection}/${slug}`)
}

export async function loadArticleBody(collection: CollectionId, slug: string): Promise<string> {
  const key = `${collection}/${slug}`
  const cached = bodyCache.get(key)
  if (cached !== undefined) return cached
  const loader = bodyLoaders.get(key)
  if (!loader) throw new Error(`未知文章：${key}`)
  const raw = await loader()
  const body = normalizeArticleBody(raw)
  bodyCache.set(key, body)
  return body
}

export function getArticle(collection: CollectionId, slug: string): Article | undefined {
  return articles.find((a) => a.collection === collection && a.slug === slug)
}

export function listArticles(collection: CollectionId): Article[] {
  return articles.filter((a) => a.collection === collection)
}

/** 按 category 分组（保留出现顺序），无 category 的归入空串组。 */
export function groupArticles(collection: CollectionId): { category: string; items: Article[] }[] {
  const groups: { category: string; items: Article[] }[] = []
  for (const a of listArticles(collection)) {
    let g = groups.find((x) => x.category === a.category)
    if (!g) {
      g = { category: a.category, items: [] }
      groups.push(g)
    }
    g.items.push(a)
  }
  return groups
}

export function listAllArticles(): Article[] {
  return collectionOrder.flatMap((id) => listArticles(id))
}

export function isCollection(id: string | undefined): id is CollectionId {
  return !!id && Object.hasOwn(collections, id)
}
