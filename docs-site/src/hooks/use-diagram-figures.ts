import { useEffect, type RefObject } from 'react'

/**
 * 图示放大请求：交给文章页的 Dialog 渲染同一份 SVG 文本（带 id 后缀的副本，
 * 这样能跟着站点主题走，也不会与正文里那份撞 id）。
 */
export interface DiagramZoomRequest {
  src: string
  alt: string
  /** 内联 SVG 图示为 true；普通截图类图片仍走 <img> */
  diagram: boolean
}

/** 同一张图的 SVG 文本只取一次（跨文章、跨路由复用），同时去重并发请求。 */
const svgTextCache = new Map<string, string>()
const svgInFlight = new Map<string, Promise<string>>()

/** 取一张图的 SVG 文本（缓内直接返回）。 */
export function loadDiagramMarkup(src: string): Promise<string> {
  return fetchSvgText(new URL(src, document.baseURI).href)
}

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
}

/**
 * 放大副本：同一份 SVG 文本加 `dg-inline` 类（生成器的深色规则按
 * `html.dark svg.dg.dg-inline` 生效），并把所有 `id` 与 `url(#…)` / `href="#…"` /
 * `aria-labelledby` 之类的引用统一加后缀，避免与正文副本重复。
 */
export function prepareZoomMarkup(raw: string, suffix: string): string {
  const parsed = new DOMParser().parseFromString(raw, 'image/svg+xml')
  const root = parsed.documentElement
  if (!root || root.localName !== 'svg') throw new Error('bad svg')
  root.classList.add('dg-inline')

  // 根节点自己也可能带 id（SVG 根就是），querySelectorAll 不包含根，要单独补上
  const withIds = [root, ...Array.from(root.querySelectorAll('[id]'))].filter(
    (el) => (el.getAttribute('id') ?? '').length > 0,
  )
  const ids = withIds.map((el) => el.getAttribute('id') as string)
  if (!ids.length) return new XMLSerializer().serializeToString(root)

  const renamed = new Map(ids.map((id) => [id, `${id}${suffix}`]))
  for (const el of withIds) {
    el.setAttribute('id', `${el.getAttribute('id')}${suffix}`)
  }

  // 不带 # 的裸 id 引用（无障碍关联）
  for (const attribute of ['aria-labelledby', 'aria-describedby']) {
    for (const el of root.querySelectorAll(`[${attribute}]`)) {
      const value = el.getAttribute(attribute)
      if (!value) continue
      el.setAttribute(
        attribute,
        value
          .split(/\s+/)
          .map((token) => renamed.get(token) ?? token)
          .join(' '),
      )
    }
  }

  // 长 id 优先替换，避免 a 是 ab 的前缀时误伤
  const pattern = new RegExp(
    `#(${[...ids].sort((a, b) => b.length - a.length).map(escapeRegExp).join('|')})`,
    'g',
  )
  return new XMLSerializer()
    .serializeToString(root)
    .replace(pattern, (_match, id: string) => `#${renamed.get(id) ?? id}`)
}

const ICON_REPLAY =
  '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" ' +
  'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
  '<path d="M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8"/><path d="M3 3v5h5"/></svg>'

const ICON_ZOOM =
  '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" ' +
  'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
  '<path d="M15 3h6v6"/><path d="M9 21H3v-6"/><path d="M21 3l-7 7"/><path d="M3 21l7-7"/></svg>'

function fetchSvgText(href: string): Promise<string> {
  const cached = svgTextCache.get(href)
  if (cached !== undefined) return Promise.resolve(cached)
  const existing = svgInFlight.get(href)
  if (existing) return existing
  const pending = fetch(href)
    .then((res) => {
      if (!res.ok) throw new Error(`diagram fetch ${res.status}`)
      return res.text()
    })
    .then((text) => {
      svgTextCache.set(href, text)
      return text
    })
    .finally(() => {
      svgInFlight.delete(href)
    })
  svgInFlight.set(href, pending)
  return pending
}

function addTools(figure: HTMLElement): void {
  if (figure.querySelector(':scope > .dg-tools')) return
  const tools = document.createElement('div')
  tools.className = 'dg-tools'
  const isDiagram = figure.hasAttribute('data-dg-diagram')
  if (isDiagram) {
    tools.insertAdjacentHTML(
      'beforeend',
      `<button type="button" class="dg-tool" data-dg-action="replay" aria-label="重播图示动效" title="重播">${ICON_REPLAY}</button>`,
    )
  }
  tools.insertAdjacentHTML(
    'beforeend',
    `<button type="button" class="dg-tool" data-dg-action="zoom" aria-label="放大查看图示" title="放大">${ICON_ZOOM}</button>`,
  )
  figure.appendChild(tools)
}

function replay(figure: HTMLElement): void {
  const svg = figure.querySelector('svg.dg')
  if (!(svg instanceof SVGSVGElement)) return
  figure.classList.add('is-resetting')
  // 强制回流，让 animation:none 生效，随后移除即从零重播
  void figure.offsetWidth
  figure.classList.remove('is-resetting')
  try {
    svg.setCurrentTime(0)
  } catch {
    /* 非 SMIL 文档 */
  }
  figure.classList.add('is-playing')
  try {
    svg.unpauseAnimations()
  } catch {
    /* ignore */
  }
}

function play(figure: HTMLElement): void {
  figure.classList.add('is-playing')
  // 减弱动效：直接终态，SVG 自身的 SMIL 与入场动画都保持停止
  if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) return
  const svg = figure.querySelector('svg.dg')
  if (svg instanceof SVGSVGElement) {
    try {
      svg.unpauseAnimations()
    } catch {
      /* ignore */
    }
  }
}

/** 取回 SVG 文本 → 替换 fallback img → 暂停到起始帧 → 等进视口再放行。 */
async function inlineFigure(
  figure: HTMLElement,
  isCancelled: () => boolean,
  reduceMotion: boolean,
): Promise<void> {
  if (figure.dataset.dgState === 'loading' || figure.dataset.dgState === 'ready') return
  const src = figure.getAttribute('data-dg-src')
  const fallback = figure.querySelector<HTMLImageElement>('img')
  const stage = figure.querySelector<HTMLElement>('.dg-stage')
  if (!src || !fallback || !stage) return
  figure.dataset.dgState = 'loading'

  let text: string
  try {
    text = await fetchSvgText(new URL(src, document.baseURI).href)
  } catch {
    // 取不到就保留 <img> 兜底，figure 不加 dg-armed（内容照常可见）
    if (isCancelled() || !figure.isConnected) {
      if (figure.dataset.dgState === 'loading') delete figure.dataset.dgState
      return
    }
    figure.dataset.dgState = 'failed'
    return
  }
  if (isCancelled() || !figure.isConnected) {
    if (figure.dataset.dgState === 'loading') delete figure.dataset.dgState
    return
  }

  const parsed = new DOMParser().parseFromString(text, 'image/svg+xml')
  const root = parsed.documentElement
  if (!root || root.localName !== 'svg' || !root.classList.contains('dg')) {
    figure.dataset.dgState = 'failed'
    return
  }

  const svg = document.importNode(root, true) as unknown as SVGSVGElement
  // 生成器的深色配色规则挂在 `html.dark svg.dg.dg-inline` 上
  svg.classList.add('dg-inline')
  const nativeWidth = Number(svg.getAttribute('width'))
  if (Number.isFinite(nativeWidth) && nativeWidth > 0) {
    // 不超过原生宽度，小屏保底 560px 并允许 stage 横向滚动
    svg.style.maxWidth = `${nativeWidth}px`
    svg.style.minWidth = `${Math.min(nativeWidth, 560)}px`
  }
  svg.style.marginInline = 'auto'

  fallback.replaceWith(svg)
  try {
    svg.pauseAnimations()
  } catch {
    /* ignore */
  }
  figure.dataset.dgState = 'ready'
  figure.classList.add('dg-armed')
  if (reduceMotion || figure.classList.contains('is-playing')) play(figure)
}

/**
 * 文章正文的图示集成：
 * - 内联 `assets/diagrams/*.svg`（模块级缓存），进视口才播放；减弱动效时直接终态
 * - figure 工具条：重播 / 放大（放大交给 React Dialog）
 * - 悬停聚焦：事件委托给正文容器，节点置 hot、其余淡出
 */
export function useDiagramFigures(
  containerRef: RefObject<HTMLElement | null>,
  onZoom: (request: DiagramZoomRequest) => void,
  html: string,
): void {
  useEffect(() => {
    const root = containerRef.current
    if (!root) return
    const figures = Array.from(root.querySelectorAll<HTMLElement>('.dg-figure'))
    if (!figures.length) return

    let cancelled = false
    const isCancelled = () => cancelled
    const reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches

    for (const figure of figures) addTools(figure)

    const observer =
      !reduceMotion && typeof IntersectionObserver !== 'undefined'
        ? new IntersectionObserver(
            (entries) => {
              for (const entry of entries) {
                if (!entry.isIntersecting) continue
                const tallerThanViewport =
                  entry.boundingClientRect.height > window.innerHeight * 0.75
                if (entry.intersectionRatio < 0.25 && !tallerThanViewport) continue
                const figure = entry.target as HTMLElement
                play(figure)
                observer?.unobserve(figure)
              }
            },
            { threshold: [0, 0.25, 0.5] },
          )
        : null

    for (const figure of figures) {
      if (figure.hasAttribute('data-dg-diagram')) {
        void inlineFigure(figure, isCancelled, reduceMotion)
      }
      if (reduceMotion) {
        figure.classList.add('is-playing')
      } else {
        observer?.observe(figure)
      }
    }

    // ---- 悬停聚焦（事件委托，不给每个节点单独绑） ----
    let hotSvg: SVGSVGElement | null = null
    let hotNode: Element | null = null

    const clearHot = () => {
      if (hotSvg) {
        hotSvg.classList.remove('dg-focus')
        hotSvg.querySelectorAll('.dg-hot').forEach((el) => el.classList.remove('dg-hot'))
      }
      hotSvg = null
      hotNode = null
    }

    const focusNode = (node: Element | null) => {
      if (node === hotNode) return
      clearHot()
      if (!node) return
      const svg = node.closest('svg.dg')
      if (!(svg instanceof SVGSVGElement)) return
      svg.classList.add('dg-focus')
      node.classList.add('dg-hot')
      const id = node.getAttribute('data-dg-node')
      if (id) {
        const escaped = CSS.escape(id)
        svg
          .querySelectorAll(`[data-dg-from="${escaped}"], [data-dg-to="${escaped}"]`)
          .forEach((el) => el.classList.add('dg-hot'))
      }
      hotSvg = svg
      hotNode = node
    }

    const closestNode = (target: EventTarget | null): Element | null => {
      if (!(target instanceof Element)) return null
      return target.closest('[data-dg-node]')
    }

    const onPointerOver = (event: PointerEvent) => {
      focusNode(closestNode(event.target))
    }

    const onPointerOut = (event: PointerEvent) => {
      const from = closestNode(event.target)
      if (!from) return
      const to = closestNode(event.relatedTarget as EventTarget | null)
      if (to !== from) focusNode(to)
    }

    const onClick = (event: MouseEvent) => {
      const button = event.target instanceof Element ? event.target.closest('[data-dg-action]') : null
      if (!button) return
      const figure = button.closest('.dg-figure')
      if (!(figure instanceof HTMLElement)) return
      const action = button.getAttribute('data-dg-action')
      if (action === 'replay') {
        replay(figure)
      } else if (action === 'zoom') {
        const src = figure.getAttribute('data-dg-src') ?? ''
        if (!src) return
        const caption = figure.querySelector('figcaption')?.textContent ?? ''
        const alt = figure.querySelector('img')?.getAttribute('alt') ?? caption
        onZoom({
          src,
          alt: caption || alt,
          diagram: figure.hasAttribute('data-dg-diagram'),
        })
      }
    }

    root.addEventListener('pointerover', onPointerOver)
    root.addEventListener('pointerout', onPointerOut)
    root.addEventListener('click', onClick)

    return () => {
      cancelled = true
      for (const figure of figures) {
        if (figure.dataset.dgState === 'loading') delete figure.dataset.dgState
      }
      observer?.disconnect()
      root.removeEventListener('pointerover', onPointerOver)
      root.removeEventListener('pointerout', onPointerOut)
      root.removeEventListener('click', onClick)
      clearHot()
    }
  }, [containerRef, onZoom, html])
}
