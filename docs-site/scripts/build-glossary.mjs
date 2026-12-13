#!/usr/bin/env node
// 术语页生成：把语义包第 ① 层的词表拼成站点的术语页。术语页不手写——
// 要改某个词，改语义包里的词表，再运行本脚本。
//
// 事实源（语义包目录由 site.config.json 的 semantics.dir 指定）：
//   <语义包目录>/glossary.md             项目级词表（可选，排最前）
//   <语义包目录>/**/01-glossary.md       各模块的词表（按模块目录名排序）
// 产物：site.config.json 的 semantics.glossaryPage（默认 content/glossary/index.md）。
//
// 用法（在站点目录下运行）：
//   node scripts/build-glossary.mjs           生成
//   node scripts/build-glossary.mjs --check   只核对：产物与词表不一致时退出码 1，不写盘
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

import { SITE_ROOT, loadSiteConfig, relPath, walkFiles } from './lib/site-config.mjs'

const MODULE_GLOSSARY = '01-glossary.md'
const PROJECT_GLOSSARY = 'glossary.md'

/** 拆出词表文件的标题（第一个一级标题）和正文（去掉 front matter 与该标题）。 */
export function splitGlossary(source) {
  const body = source.replace(/^---\r?\n[\s\S]*?\r?\n---\r?\n?/, '').replace(/\r\n/g, '\n')
  const m = /^\s*#\s+([^\n]+)\n?/.exec(body)
  return m ? { title: m[1].trim(), body: body.slice(m[0].length) } : { title: null, body }
}

/**
 * 把词表正文嵌进术语页：
 * - 标题整体降一级（词表里的 `##` 变成页内的 `###`），围栏代码块里的 `#` 不动；
 * - 指向语义包内其他文件的相对链接在站点上打不开，只保留链接文字。
 */
export function embedGlossaryBody(body) {
  let fence = null
  const lines = body.split('\n').map((line) => {
    const f = /^\s*(`{3,}|~{3,})/.exec(line)
    if (fence) {
      if (f && f[1][0] === fence[0] && f[1].length >= fence.length) fence = null
      return line
    }
    if (f) {
      fence = f[1]
      return line
    }
    const h = /^(#{1,6})(\s.*)$/.exec(line)
    const text = h ? `${'#'.repeat(Math.min(6, h[1].length + 1))}${h[2]}` : line
    return text.replace(/(?<!!)\[([^\]]+)\]\((?![a-z][a-z0-9+.-]*:|#)[^)]*\)/gi, '$1')
  })
  return lines.join('\n').trim()
}

/** 词表里有多少个词：数表格里以 `T-<序号>` 开头的行。 */
export function countTerms(body) {
  return (body.match(/^\s*\|\s*T-\d+\s*\|/gm) ?? []).length
}

/** 生成术语页全文。sections 是 [{ title, from, body }]，顺序即页面顺序。 */
export function renderGlossaryPage({ title, description, sections }) {
  const out = [
    '---',
    `title: ${title}`,
    `description: ${description}`,
    'order: 1',
    '---',
    '',
    '> 本页由 `npm run glossary` 从语义包的词表生成，不要直接改。要改某个词，改语义包里对应的词表，再重新生成。',
    '',
  ]
  if (!sections.length) out.push('语义包里还没有词表。', '')
  for (const section of sections) {
    out.push(`## ${section.title}`, '', `来源：\`${section.from}\``, '')
    if (section.body) out.push(section.body, '')
  }
  return out.join('\n')
}

/** 读语义包，返回要拼进术语页的各节；dirLabel 用于在页面上标出处。 */
export function collectSections(semanticsDir) {
  const dirLabel = path.basename(semanticsDir)
  const sections = []
  const read = (file, fallbackTitle) => {
    const { title, body } = splitGlossary(fs.readFileSync(file, 'utf8'))
    const rel = path.relative(semanticsDir, file).split(path.sep).join('/')
    sections.push({ title: title ?? fallbackTitle, from: `${dirLabel}/${rel}`, body: embedGlossaryBody(body), terms: countTerms(body) })
  }

  const project = path.join(semanticsDir, PROJECT_GLOSSARY)
  if (fs.existsSync(project)) read(project, '项目级词表')
  for (const file of walkFiles(semanticsDir)) {
    if (path.basename(file) !== MODULE_GLOSSARY) continue
    read(file, path.relative(semanticsDir, path.dirname(file)).split(path.sep).join('/'))
  }
  return sections
}

export function buildGlossary({ root = SITE_ROOT, check = false, log = console.log, error = console.error } = {}) {
  const config = loadSiteConfig(root)
  const semanticsDir = path.resolve(root, config.semantics.dir)
  const pageRel = config.semantics.glossaryPage ?? 'content/glossary/index.md'
  const m = /^content\/([^/]+)\/[\w-]+\.md$/.exec(pageRel)
  const collection = m && config.collections.find((c) => c.id === m[1])
  if (!collection) {
    error(`error site.config.json: semantics.glossaryPage（${pageRel}）必须是某个已配置集合下的页面，形如 content/<集合>/index.md`)
    return 1
  }
  if (!fs.existsSync(semanticsDir) || !fs.statSync(semanticsDir).isDirectory()) {
    error(`error 语义包目录不存在：${config.semantics.dir}（site.config.json 的 semantics.dir，相对站点根）`)
    return 1
  }

  const sections = collectSections(semanticsDir)
  const page = renderGlossaryPage({
    title: collection.title,
    description: collection.tagline ?? '',
    sections,
  })
  const target = path.join(root, pageRel)
  const terms = sections.reduce((sum, s) => sum + s.terms, 0)
  const summary = `${sections.length} 份词表，${terms} 个词`

  if (check) {
    const existing = fs.existsSync(target) ? fs.readFileSync(target, 'utf8') : null
    if (existing !== page) {
      error(`error ${relPath(target, root)}: ${existing === null ? '术语页还没有生成' : '术语页与语义包的词表不一致'}，请运行 npm run glossary 重新生成`)
      return 1
    }
    log(`术语页与语义包一致：${summary}`)
    return 0
  }

  if (!sections.length) log(`warn  ${config.semantics.dir} 下没有找到 ${PROJECT_GLOSSARY} 或 ${MODULE_GLOSSARY}，术语页是空的`)
  fs.mkdirSync(path.dirname(target), { recursive: true })
  fs.writeFileSync(target, page, 'utf8')
  log(`已生成 ${relPath(target, root)}：${summary}`)
  return 0
}

const isEntry = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)
if (isEntry) {
  const args = process.argv.slice(2)
  const unknown = args.filter((a) => a !== '--check')
  if (unknown.length) {
    console.error(`未知参数 ${unknown.join(' ')}`)
    process.exit(1)
  }
  try {
    process.exit(buildGlossary({ check: args.includes('--check') }))
  } catch (error) {
    console.error(error.message)
    process.exit(1)
  }
}
