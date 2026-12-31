// 正文测试：遍历 content/ 下的全部正文，不写死篇目。
// 经 Vite 加载站点真正用的 src/lib/content.ts，测到的就是页面上会出现的东西。
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test, { after, before } from 'node:test'
import { createServer } from 'vite'

import { checkFlowPage } from './lib/flow-page.mjs'
import { SITE_ROOT, loadSiteConfig, relPath, walkFiles } from './lib/site-config.mjs'
import { maskFences } from './lib/symbols.mjs'

const config = loadSiteConfig()
const contentDir = path.join(SITE_ROOT, 'content')
const collectionIds = config.collections.map((c) => c.id)

/** content/ 下的全部 .md，拆成 { file, collection, slug }；位置不对的 collection 为 null。 */
const files = walkFiles(contentDir).filter((f) => f.endsWith('.md')).map((file) => {
  const m = /^([^/]+)\/([\w-]+)\.md$/.exec(path.relative(contentDir, file).split(path.sep).join('/'))
  return { file: relPath(file), collection: m?.[1] ?? null, slug: m?.[2] ?? null }
})

let server
let content

before(async () => {
  server = await createServer({
    root: SITE_ROOT,
    appType: 'custom',
    logLevel: 'silent',
    server: { middlewareMode: true, watch: null, hmr: false },
    optimizeDeps: { noDiscovery: true },
  })
  content = await server.ssrLoadModule('/src/lib/content.ts')
})

after(() => server?.close())

test('正文都放在 content/<集合>/<slug>.md，集合都在 site.config.json 里', () => {
  const misplaced = files.filter((f) => !f.collection || !collectionIds.includes(f.collection)).map((f) => f.file)
  assert.deepEqual(misplaced, [], '这些文件不在任何已配置的集合里，站点上看不到')
})

test('每个集合都有首页 index.md', () => {
  const missing = collectionIds.filter((id) => !files.some((f) => f.collection === id && f.slug === 'index'))
  assert.deepEqual(missing, [], '这些集合缺 index.md，点导航会落到「页面不存在」')
})

test('每篇正文都能加载，标题、摘要、正文都不为空', async () => {
  const { parseFrontMatter } = await server.ssrLoadModule('/src/lib/front-matter.ts')
  const placed = files.filter((f) => collectionIds.includes(f.collection))
  assert.equal(content.listAllArticles().length, placed.length, '站点加载到的篇数与 content/ 下的文件数不一致')

  const problems = []
  for (const f of placed) {
    const { meta } = parseFrontMatter(fs.readFileSync(path.join(SITE_ROOT, f.file), 'utf8'))
    if (!meta.title) problems.push(`${f.file}: front matter 缺 title`)
    if (!meta.description) problems.push(`${f.file}: front matter 缺 description`)
    const body = await content.loadArticleBody(f.collection, f.slug)
    if (!body.trim()) problems.push(`${f.file}: 正文为空`)
  }
  assert.deepEqual(problems, [])
})

test('流转集合的每一页都按固定结构写', async () => {
  const flowCollections = config.collections.filter((c) => c.layout === 'flow').map((c) => c.id)
  const problems = []
  for (const id of flowCollections) {
    for (const article of content.listArticles(id)) {
      if (article.slug === 'index') continue
      const body = await content.loadArticleBody(id, article.slug)
      for (const problem of checkFlowPage(body, { marker: config.symbols.marker })) {
        problems.push(`content/${id}/${article.slug}.md: ${problem}`)
      }
    }
  }
  assert.deepEqual(problems, [])
})

test('站内链接都指向存在的页面', () => {
  const known = new Set(files.map((f) => `${f.collection}/${f.slug}`))
  const problems = []
  for (const f of files) {
    const text = maskFences(fs.readFileSync(path.join(SITE_ROOT, f.file), 'utf8'))
    for (const m of text.matchAll(/(?<!!)\[[^\]]*\]\(([^)\s]+)[^)]*\)/g)) {
      // 与 src/lib/markdown.ts 认的两种站内链接写法保持一致：同集合 <slug>.md，跨集合 ../<集合>/<slug>.md
      const same = /^([\w-]+)\.(?:md|html)(?:#.*)?$/.exec(m[1])
      const cross = /^\.\.\/(\w+)\/([\w-]+)\.(?:md|html)(?:#.*)?$/.exec(m[1])
      const target = same ? `${f.collection}/${same[1]}` : cross ? `${cross[1]}/${cross[2]}` : null
      if (target && !known.has(target)) problems.push(`${f.file}: 链接 ${m[1]} 指向不存在的页面`)
    }
  }
  assert.deepEqual(problems, [])
})
