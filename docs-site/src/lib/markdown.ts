import MarkdownIt, { type MarkdownIt as MarkdownItInstance, type StateCore } from 'markdown-it'
import markdownItCjkFriendly from 'markdown-it-cjk-friendly'
import hljs from 'highlight.js/lib/core'
import bash from 'highlight.js/lib/languages/bash'
import csharp from 'highlight.js/lib/languages/csharp'
import json from 'highlight.js/lib/languages/json'
import python from 'highlight.js/lib/languages/python'
import typescript from 'highlight.js/lib/languages/typescript'
import lean from './hljs-lean'
import { site } from './site'

// 只挂正文实际用到的语言：完整版 highlight.js 带 190+ 种语言、约 0.9 MB，手机上首屏代价太大。
// 语言别名（sh / zsh / cs / ts / py / jsonc 等）由各语言定义自带，shell 额外补一个。
hljs.registerLanguage('bash', bash)
hljs.registerLanguage('csharp', csharp)
hljs.registerLanguage('json', json)
hljs.registerLanguage('python', python)
hljs.registerLanguage('typescript', typescript)
hljs.registerLanguage('lean', lean)
hljs.registerAliases(['shell'], { languageName: 'bash' })

export interface TocItem {
  level: 2 | 3
  text: string
  id: string
}

function escapeHtml(s: string): string {
  return s
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
}

/** 代码符号的标记前缀（如 `sym:`）：只给符号核对脚本看，渲染时去掉。见 README.md「代码符号」。 */
const SYMBOL_MARKER = site.symbols.marker

/** 图示横幅：`assets/diagrams/<图 ID>.svg`（见 diagrams/README.md §8）。 */
const DIAGRAM_SRC_RE = /^assets\/diagrams\/[a-z0-9-]+\.svg$/

/** 站外图片或 data URI：不包装成 figure，也不内联。 */
function isExternalImage(src: string): boolean {
  return !src.startsWith('data:') && /^[a-z][a-z0-9+.-]*:/i.test(src)
}

interface FigureFlags {
  figure?: boolean
  figureParagraph?: boolean
}

function flags(token: { meta: Record<string, unknown> | null }): FigureFlags {
  return (token.meta ?? {}) as FigureFlags
}

/**
 * 标记「独占一个段落」的图片：
 * - 图片 token 会被渲染成 figure（见下方 image 规则）
 * - 包住它的 `<p>` 一并去掉，避免块级元素被段落包裹
 */
function markFigureImages(md: MarkdownItInstance): void {
  md.core.ruler.push('dg_figure_images', (state: StateCore) => {
    const tokens = state.tokens
    for (let i = 0; i < tokens.length; i++) {
      if (tokens[i].type !== 'paragraph_open') continue
      const inline = tokens[i + 1]
      const close = tokens[i + 2]
      if (!inline || inline.type !== 'inline' || !close || close.type !== 'paragraph_close') continue
      const children = inline.children ?? []
      if (children.length !== 1) continue
      const image = children[0]
      if (image.type !== 'image') continue
      const src = String(image.attrGet('src') ?? '')
      if (!src || isExternalImage(src)) continue
      image.meta = { ...(image.meta ?? {}), figure: true }
      tokens[i].meta = { ...(tokens[i].meta ?? {}), figureParagraph: true }
      close.meta = { ...(close.meta ?? {}), figureParagraph: true }
    }
  })
}

function slugify(text: string, used: Map<string, number>): string {
  const base = text
    .trim()
    .toLowerCase()
    .replace(/[`*_[\]()]/g, '')
    .replace(/\s+/g, '-')
    .replace(/[^\p{Script=Han}\w-]/gu, '')
  const n = used.get(base) ?? 0
  used.set(base, n + 1)
  return n === 0 ? base : `${base}-${n}`
}

/**
 * 渲染一篇 markdown 文章：
 * - h2/h3 自动加锚点并收入目录（保留中文锚点）
 * - 站内文章链接（<slug>.md / <slug>.html）保留为 data-internal 属性，由 ArticlePage 拦截跳转
 * - 外链自动 target=_blank
 */
export function renderMarkdown(src: string): { html: string; toc: TocItem[] } {
  const toc: TocItem[] = []
  const used = new Map<string, number>()

  const md = new MarkdownIt({
    html: false,
    linkify: true,
    highlight(str: string, lang: string): string {
      if (lang && hljs.getLanguage(lang)) {
        try {
          const highlightFn = hljs.highlight as unknown as (
            code: string,
            options: { language: string },
          ) => { value: string }
          const out = highlightFn(str, { language: lang }).value
          // 带上语言类名，便于站点样式与自检定位具体语言
          return `<pre class="hljs language-${escapeHtml(lang)}"><code>${out}</code></pre>`
        } catch {
          /* fall through */
        }
      }
      return `<pre class="hljs"><code>${escapeHtml(str)}</code></pre>`
    },
  })

  markFigureImages(md)

  // CommonMark 把紧邻中日韩字符与标点的 `**` 判为字面星号；中文文档里必须按强调处理（MIT）
  md.use(markdownItCjkFriendly)

  // 独占段落的图片 → <figure>（图示带 data-dg-src 供文章页内联 SVG），其余图片只包成可放大的 figure
  md.renderer.rules.image = (tokens, idx, options, env, self) => {
    const token = tokens[idx]
    const src = escapeHtml(String(token.attrGet('src') ?? ''))
    const alt = escapeHtml(self.renderInlineAsText(token.children ?? [], options, env))
    const title = String(token.attrGet('title') ?? '')
    const img = `<img src="${src}" alt="${alt}" loading="lazy" decoding="async">`
    if (!flags(token).figure) return img

    const isDiagram = DIAGRAM_SRC_RE.test(String(token.attrGet('src') ?? ''))
    const caption = title ? `<figcaption>${escapeHtml(title)}</figcaption>` : ''
    return (
      `<figure class="dg-figure${isDiagram ? '' : ' dg-figure--image'}"` +
      ` data-dg-src="${src}"${isDiagram ? ' data-dg-diagram=""' : ''}>` +
      `<div class="dg-stage">${img}</div>${caption}</figure>`
    )
  }

  // 标记过的代码符号：去掉前缀，加类名（样式里画一道虚线，与普通行内代码区分）
  md.renderer.rules.code_inline = (tokens, idx) => {
    const content = tokens[idx].content
    // 只有前缀、后面没有名字的（正文在讲这个写法本身）按普通行内代码渲染
    if (!content.startsWith(SYMBOL_MARKER) || content.length === SYMBOL_MARKER.length) {
      return `<code>${escapeHtml(content)}</code>`
    }
    const symbol = escapeHtml(content.slice(SYMBOL_MARKER.length))
    return `<code class="dg-symbol" title="代码符号：检查命令核对它在源码里存在">${symbol}</code>`
  }

  md.renderer.rules.table_open = () => '<div class="dg-table"><table>\n'
  md.renderer.rules.table_close = () => '</table></div>\n'

  md.renderer.rules.paragraph_open = (tokens, idx, options, _env, self) =>
    flags(tokens[idx]).figureParagraph ? '' : self.renderToken(tokens, idx, options)

  md.renderer.rules.paragraph_close = (tokens, idx, options, _env, self) =>
    flags(tokens[idx]).figureParagraph ? '' : self.renderToken(tokens, idx, options)

  // h2/h3 末尾挂一个悬停才淡入的定位锚点（HashRouter 下不写真实 hash，交给文章的 data-anchor 处理）
  md.renderer.rules.heading_close = (tokens, idx, _options, _env, self) => {
    const tag = tokens[idx].tag
    if (tag === 'h2' || tag === 'h3') {
      const id = tokens[idx - 2]?.attrGet('id')
      if (id) {
        const anchor =
          `<a class="dg-anchor" href="javascript:void(0)" data-anchor="${escapeHtml(String(id))}"` +
          ` aria-label="定位到本节">#</a>`
        return `${anchor}</${tag}>\n`
      }
    }
    return self.renderToken(tokens, idx, _options)
  }

  md.renderer.rules.heading_open = (tokens, idx, options, _env, self) => {
    const token = tokens[idx]
    if (token.tag === 'h2' || token.tag === 'h3') {
      const inline = tokens[idx + 1]
      const text = (inline?.content ?? '').replaceAll('`' + SYMBOL_MARKER, '`')
      const id = slugify(text, used)
      token.attrSet('id', id)
      toc.push({ level: token.tag === 'h2' ? 2 : 3, text, id })
    }
    return self.renderToken(tokens, idx, options)
  }

  const defaultLinkOpen = md.renderer.rules.link_open
  md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
    const token = tokens[idx]
    const href = String(token.attrGet('href') ?? '')
    const internal = /^([\w-]+)\.(md|html)(#.*)?$/.exec(href)
    const cross = /^\.\.\/(\w+)\/([\w-]+)\.(md|html)(#.*)?$/.exec(href)
    if (internal) {
      token.attrSet('href', `${internal[1]}${internal[3] ?? ''}`)
      token.attrSet('data-internal', 'article')
    } else if (cross) {
      token.attrSet('href', `${cross[1]}/${cross[2]}${cross[4] ?? ''}`)
      token.attrSet('data-internal', 'cross')
    } else if (/^https?:\/\//.test(href)) {
      token.attrSet('target', '_blank')
      token.attrSet('rel', 'noreferrer')
    } else if (href.startsWith('#')) {
      token.attrSet('data-anchor', href.slice(1))
      token.attrSet('href', 'javascript:void(0)')
    }
    return defaultLinkOpen
      ? defaultLinkOpen(tokens, idx, options, env, self)
      : self.renderToken(tokens, idx, options)
  }

  return { html: md.render(src), toc }
}

/** front matter 解析已拆到 `./front-matter`（构建配置也要用），这里保留再导出。 */
export { parseFrontMatter } from './front-matter'
