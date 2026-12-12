// SVG 底层：转义、数字格式、图元发射、圆角正交路径、箭头与文档装配（README §8）。

import { readFileSync } from 'node:fs';
import { COLOR, darkFor, FONT_MONO, FONT_SANS, round1, tone } from './theme.mjs';
import { keyTimesFor } from './anim.mjs';

const STYLE = readFileSync(new URL('./style.css', import.meta.url), 'utf8').trim();

export { STYLE };

export function esc(value) {
  return String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

/** 统一保留 1 位小数，避免浮点噪声（输出确定性）。 */
export function n(value) {
  const r = round1(Number(value) || 0);
  return Object.is(r, -0) ? '0' : String(r);
}

const FLOOD = '[flood-color]{flood-color:#000000;flood-opacity:.45}';
const TAG_ATTR = /<(\/?)([a-zA-Z][\w:-]*)((?:\s+[^\s/>]+="[^"]*")*)\s*\/?>/g;
const ATTR = /([\w:-]+)="([^"]*)"/g;

/**
 * 这一张图实际用到的颜色，按「用法」分开收集：
 * 文字元素的填充、图形元素的填充、描边（含文字光晕）。
 * 同一颜色值可能既是底色又是文字，两者深色去向不同，必须分开（README §8）。
 */
export function collectColors(html) {
  const roles = { textFill: [], shapeFill: [], stroke: [] };
  const seen = new Set();
  const push = (bucket, hex) => {
    const key = `${bucket}:${hex}`;
    if (seen.has(key)) return;
    seen.add(key);
    roles[bucket].push(hex);
  };
  let insideText = 0;
  for (const tag of String(html).matchAll(TAG_ATTR)) {
    const [, closing, name, attrText] = tag;
    if (name === 'text') {
      insideText += closing ? -1 : 1;
      if (closing) continue;
    }
    const isText = insideText > 0 || name === 'text' || name === 'tspan';
    for (const attr of attrText.matchAll(ATTR)) {
      const [, prop, value] = attr;
      const hex = value.toUpperCase();
      if (!/^#[0-9A-F]{6}$/.test(hex)) continue;
      if (prop === 'fill') push(isText ? 'textFill' : 'shapeFill', hex);
      else if (prop === 'stroke') push('stroke', hex);
    }
  }
  return roles;
}

/** 该颜色在两种角色下的深色去向是否不同（不同就必须按元素区分选择器）。 */
export function isRoleSplit(colors, hex) {
  const inText = colors.textFill?.includes(hex);
  const inShape = colors.shapeFill?.includes(hex);
  return inText && inShape && darkFor(hex, 'text') !== darkFor(hex, 'shape');
}

/**
 * 深色覆盖规则（README §8）：浅色标记一律不动，只按属性选择器改值。
 * 站点内联：html.dark svg.dg.dg-inline；单独打开 / <img>：prefers-color-scheme。
 * 文字与图形分开：text[fill] 走文字色，:not(text):not(tspan)[fill] 走底色，
 * 否则色块上的白字会被一起映射成深色。每条选择器都带上下文前缀——漏了前缀会在浅色下也生效。
 */
export function buildDarkCss(colors) {
  const { textFill = [], shapeFill = [], stroke = [] } = colors;
  const decls = [];
  for (const hex of textFill) {
    const dark = darkFor(hex, 'text');
    if (dark) decls.push([`text[fill="${hex}"]`, `fill:${dark}`]);
  }
  for (const hex of shapeFill) {
    const dark = darkFor(hex, 'shape');
    if (dark) decls.push([`:not(text):not(tspan)[fill="${hex}"]`, `fill:${dark}`]);
  }
  for (const hex of stroke) {
    const dark = darkFor(hex, 'shape');
    if (dark) decls.push([`[stroke="${hex}"]`, `stroke:${dark}`]);
  }
  if (!decls.length) return '';
  const scoped = (scope) =>
    decls.map(([sel, decl]) => `${scope} ${sel}{${decl}}`).join('') +
    `${scope} [flood-color]{flood-color:#000000;flood-opacity:.45}`;
  return `${scoped('html.dark svg.dg.dg-inline')}@media (prefers-color-scheme:dark){${scoped('svg.dg:not(.dg-inline)')}}`;
}

export function attrs(map) {
  const out = [];
  for (const [key, value] of Object.entries(map)) {
    if (value === undefined || value === null || value === false) continue;
    out.push(`${key}="${value === true ? 'true' : esc(value)}"`);
  }
  return out.join(' ');
}

/* ------------------------------------------------------------------ 图元 */

// { t:'rect', x,y,w,h,rx,fill,stroke,sw,opacity,fillOpacity,strokeOpacity,dash,cls,style,animate,shadow }
// { t:'text', x,y,lines,lh,size,weight,fill,anchor,cls,avail,owner,est }
// { t:'circle', cx,cy,r,fill,stroke,sw,opacity,cls }
// { t:'line', x1,y1,x2,y2,stroke,sw,dash,opacity,cls }
// { t:'path', d,fill,stroke,sw,dash,opacity,cls,style }

export function rect(p) {
  const parts = [
    'x="' + n(p.x) + '"',
    'y="' + n(p.y) + '"',
    'width="' + n(p.w) + '"',
    'height="' + n(p.h) + '"',
  ];
  if (p.rx) parts.push('rx="' + n(p.rx) + '"');
  if (p.cls) parts.push('class="' + esc(p.cls) + '"');
  parts.push(attrs({ fill: p.fill ?? 'none' }));
  if (p.stroke) parts.push(attrs({ stroke: p.stroke, 'stroke-width': n(p.sw ?? 1) }));
  if (p.dash) parts.push('stroke-dasharray="' + esc(p.dash) + '"');
  if (p.opacity !== undefined) parts.push('opacity="' + n(p.opacity) + '"');
  if (p.fillOpacity !== undefined) parts.push('fill-opacity="' + n(p.fillOpacity) + '"');
  if (p.strokeOpacity !== undefined) parts.push('stroke-opacity="' + n(p.strokeOpacity) + '"');
  if (p.shadow) parts.push('filter="url(#' + p.shadow + ')"');
  if (p.style) parts.push('style="' + esc(p.style) + '"');
  const kids = (p.animate ?? []).join('');
  if (!kids) return `<rect ${parts.join(' ')}/>`;
  return `<rect ${parts.join(' ')}>${kids}</rect>`;
}

function tspans(runs) {
  return runs
    .map((run) => {
      const cls = run.code ? ' class="dg-mono"' : '';
      const weight = run.bold ? ' font-weight="600"' : '';
      return `<tspan${cls}${weight}>${esc(run.text)}</tspan>`;
    })
    .join('');
}

export function text(p) {
  const lines = p.lines ?? [];
  const lh = p.lh ?? (p.size ?? 12.5) + 6;
  const anchor = p.anchor ?? 'start';
  const out = [];
  lines.forEach((line, i) => {
    const y = p.y + i * lh + lh / 2;
    const parts = [
      'x="' + n(p.x) + '"',
      'y="' + n(y) + '"',
      'dominant-baseline="central"',
    ];
    if (anchor !== 'start') parts.push('text-anchor="' + anchor + '"');
    if (p.size) parts.push('font-size="' + n(p.size) + '"');
    if (p.weight) parts.push('font-weight="' + p.weight + '"');
    parts.push('fill="' + esc(p.fill ?? COLOR.body) + '"');
    if (p.halo) {
      // 画布底色描边 + paint-order: stroke，让连线从文字下方穿过而不压字。
      parts.push('stroke="' + esc(p.halo) + '"');
      parts.push('stroke-width="' + n(p.haloWidth ?? 3.4) + '"');
      parts.push('stroke-linejoin="round"');
      parts.push('paint-order="stroke"');
    }
    if (p.cls) parts.push('class="' + esc(p.cls) + '"');
    out.push(`<text ${parts.join(' ')}>${tspans(line.runs)}</text>`);
  });
  return out.join('');
}

export function circle(p) {
  const parts = ['cx="' + n(p.cx) + '"', 'cy="' + n(p.cy) + '"', 'r="' + n(p.r) + '"'];
  if (p.cls) parts.push('class="' + esc(p.cls) + '"');
  parts.push('fill="' + esc(p.fill ?? 'none') + '"');
  if (p.stroke) parts.push(attrs({ stroke: p.stroke, 'stroke-width': n(p.sw ?? 1) }));
  if (p.opacity !== undefined) parts.push('opacity="' + n(p.opacity) + '"');
  if (p.dash) parts.push('stroke-dasharray="' + esc(p.dash) + '"');
  return `<circle ${parts.join(' ')}/>`;
}

export function line(p) {
  const parts = [
    'x1="' + n(p.x1) + '"',
    'y1="' + n(p.y1) + '"',
    'x2="' + n(p.x2) + '"',
    'y2="' + n(p.y2) + '"',
  ];
  if (p.cls) parts.push('class="' + esc(p.cls) + '"');
  parts.push(attrs({ stroke: p.stroke ?? COLOR.rail, 'stroke-width': n(p.sw ?? 1.5) }));
  if (p.dash) parts.push('stroke-dasharray="' + esc(p.dash) + '"');
  if (p.opacity !== undefined) parts.push('opacity="' + n(p.opacity) + '"');
  return `<line ${parts.join(' ')}/>`;
}

export function path(p) {
  const parts = ['d="' + esc(p.d) + '"'];
  if (p.id) parts.push('id="' + esc(p.id) + '"');
  if (p.cls) parts.push('class="' + esc(p.cls) + '"');
  parts.push(attrs({ fill: p.fill ?? 'none' }));
  if (p.stroke) parts.push(attrs({ stroke: p.stroke, 'stroke-width': n(p.sw ?? 1.6) }));
  if (p.dash) parts.push('stroke-dasharray="' + esc(p.dash) + '"');
  if (p.opacity !== undefined) parts.push('opacity="' + n(p.opacity) + '"');
  if (p.pathLength) parts.push('pathLength="' + p.pathLength + '"');
  if (p.style) parts.push('style="' + esc(p.style) + '"');
  return `<path ${parts.join(' ')}/>`;
}

export function emitPrim(prim) {
  switch (prim.t) {
    case 'rect':
      return rect(prim);
    case 'text':
      return text(prim);
    case 'circle':
      return circle(prim);
    case 'line':
      return line(prim);
    case 'path':
      return path(prim);
    case 'raw':
      return prim.svg;
    default:
      throw new Error(`未知图元 ${prim.t}`);
  }
}

export function emitPrims(prims) {
  return prims.map(emitPrim).join('');
}

export function translatePrims(prims, dx, dy) {
  if (!dx && !dy) return prims;
  return prims.map((prim) => {
    const copy = { ...prim };
    for (const key of ['x', 'cx', 'x1', 'x2', 'y', 'cy', 'y1', 'y2']) {
      if (copy[key] !== undefined) copy[key] += key.startsWith('x') ? dx : dy;
    }
    return copy;
  });
}

/* ------------------------------------------------------------------ 路径 */

/** 圆角正交折线：拐角用半径 r 的二次贝塞尔。 */
export function roundedPath(points, r = 8) {
  if (!points || points.length === 0) return '';
  const pts = points.map((p) => ({ x: round1(p.x), y: round1(p.y) }));
  if (pts.length === 1) return `M ${n(pts[0].x)} ${n(pts[0].y)}`;
  let d = `M ${n(pts[0].x)} ${n(pts[0].y)}`;
  for (let i = 1; i < pts.length; i += 1) {
    const cur = pts[i];
    const prev = pts[i - 1];
    const isCorner = i < pts.length - 1;
    if (!isCorner) {
      d += ` L ${n(cur.x)} ${n(cur.y)}`;
      continue;
    }
    const next = pts[i + 1];
    const inLen = Math.hypot(cur.x - prev.x, cur.y - prev.y);
    const outLen = Math.hypot(next.x - cur.x, next.y - cur.y);
    const rr = Math.min(r, inLen / 2, outLen / 2);
    if (rr < 0.6) {
      d += ` L ${n(cur.x)} ${n(cur.y)}`;
      continue;
    }
    const inUx = (cur.x - prev.x) / (inLen || 1);
    const inUy = (cur.y - prev.y) / (inLen || 1);
    const outUx = (next.x - cur.x) / (outLen || 1);
    const outUy = (next.y - cur.y) / (outLen || 1);
    const a = { x: cur.x - inUx * rr, y: cur.y - inUy * rr };
    const b = { x: cur.x + outUx * rr, y: cur.y + outUy * rr };
    d += ` L ${n(a.x)} ${n(a.y)} Q ${n(cur.x)} ${n(cur.y)} ${n(b.x)} ${n(b.y)}`;
  }
  return d;
}

/** 独立的实心三角箭头（9×7），tip 在给定点，朝向 angle（弧度）。 */
export function arrowPath(tip, angle) {
  const len = 9;
  const half = 3.5;
  const ux = Math.cos(angle);
  const uy = Math.sin(angle);
  const px = -uy;
  const py = ux;
  const base = { x: tip.x - ux * len, y: tip.y - uy * len };
  const p1 = { x: base.x + px * half, y: base.y + py * half };
  const p2 = { x: base.x - px * half, y: base.y - py * half };
  return `M ${n(tip.x)} ${n(tip.y)} L ${n(p1.x)} ${n(p1.y)} L ${n(p2.x)} ${n(p2.y)} Z`;
}

export function polylineLength(points) {
  let total = 0;
  for (let i = 1; i < points.length; i += 1) {
    total += Math.hypot(points[i].x - points[i - 1].x, points[i].y - points[i - 1].y);
  }
  return total;
}

export function pointAtRatio(points, ratio) {
  const total = polylineLength(points);
  if (total === 0) return { ...points[0] };
  let target = total * Math.min(1, Math.max(0, ratio));
  for (let i = 1; i < points.length; i += 1) {
    const seg = Math.hypot(points[i].x - points[i - 1].x, points[i].y - points[i - 1].y);
    if (target <= seg || i === points.length - 1) {
      const t = seg === 0 ? 0 : target / seg;
      return {
        x: points[i - 1].x + (points[i].x - points[i - 1].x) * t,
        y: points[i - 1].y + (points[i].y - points[i - 1].y) * t,
      };
    }
    target -= seg;
  }
  return { ...points[points.length - 1] };
}

/* ------------------------------------------------------------------ 文档 */

export class Doc {
  constructor({ id, kind, alt, title, width, height }) {
    this.id = id;
    this.kind = kind;
    this.alt = alt;
    this.title = title;
    this.width = width;
    this.height = height;
    this.groups = [];
    this.nodes = [];
    this.edges = [];
    this.pulses = [];
    this.chrome = [];
    this.geo = { boxes: [], texts: [], edges: [], labels: [], prims: new Map() };
    this.edgeCount = 0;
  }

  /** 画布级装饰（标题等）：绘制在背景之上、分组之下。 */
  setChrome(prims) {
    this.collect(prims, 'chrome');
    this.chrome = prims;
  }

  addGroup({ id, delay = 0, prims }) {
    this.collect(prims, id);
    this.groups.push({ id, delay, svg: emitPrims(prims) });
  }

  addNode({ id, delay = 0, prims }) {
    this.collect(prims, id);
    this.geo.prims.set(id, prims);
    this.nodes.push({ id, delay, svg: emitPrims(prims) });
  }

  collect(prims, owner) {
    for (const prim of prims) {
      if (prim.t === 'text' && prim.avail !== undefined) {
        const est = prim.est ?? 0;
        this.geo.texts.push({
          owner: prim.owner ?? owner,
          avail: prim.avail,
          est,
          sample: (prim.lines?.[0]?.runs ?? []).map((r) => r.text).join('').slice(0, 24),
        });
      }
    }
  }

  /**
   * 连线。points 为绝对坐标折线；label 为 { text, width } 或 null。
   */
  addEdge({
    from,
    to,
    points,
    delay = 0,
    draw = 480,
    color = COLOR.edge,
    sw = 1.6,
    dash = null,
    arrow = 'end',
    label = null,
    labelAt = null,
    pulse = null,
    extraPrims = null,
    geoCheck = true,
    linear = false,
    grow = false,
  }) {
    const index = this.edgeCount;
    this.edgeCount += 1;
    const pathId = `${this.id}-e${index}`;
    const d = roundedPath(points, 8);
    const segCount = points.length;
    const last = points[segCount - 1];
    const beforeLast = points[Math.max(0, segCount - 2)];
    const first = points[0];
    const second = points[Math.min(1, segCount - 1)];
    const endAngle = Math.atan2(last.y - beforeLast.y, last.x - beforeLast.x);
    const startAngle = Math.atan2(second.y - first.y, second.x - first.x);

    const lineSvg = path({
      id: pathId,
      cls: grow
        ? 'dg-line dg-line--dashed dg-grow'
        : dash
          ? 'dg-line dg-line--dashed dg-in'
          : `dg-line dg-draw${linear ? ' dg-draw--linear' : ''}`,
      d,
      stroke: color,
      sw,
      dash,
      pathLength: dash ? undefined : 1,
      style: `--dg-d:${Math.round(delay)}ms;--dg-t:${Math.round(draw)}ms`,
    });

    const arrows = [];
    if (arrow === 'end' || arrow === 'both') {
      arrows.push(
        path({
          cls: 'dg-arrow dg-in',
          d: arrowPath(last, endAngle),
          fill: color,
          style: `--dg-d:${Math.round(delay + 420)}ms`,
        }),
      );
    }
    if (arrow === 'both') {
      arrows.push(
        path({
          cls: 'dg-arrow dg-in',
          d: arrowPath(first, startAngle + Math.PI),
          fill: color,
          style: `--dg-d:${Math.round(delay + 420)}ms`,
        }),
      );
    }

    let labelSvg = '';
    let labelPrims = null;
    if (label) {
      const at = labelAt ?? pointAtRatio(points, 0.5);
      const w = label.width + 16;
      const h = label.height ?? 20;
      labelPrims = [
        {
          t: 'rect',
          x: at.x - w / 2,
          y: at.y - h / 2,
          w,
          h,
          rx: 9,
          fill: COLOR.white,
          stroke: COLOR.labelBorder,
          sw: 1,
        },
        {
          t: 'text',
          x: at.x,
          y: at.y - h / 2,
          lh: h,
          lines: label.lines,
          size: 11.5,
          weight: 500,
          fill: label.color ?? COLOR.labelText,
          anchor: 'middle',
        },
      ];
      labelSvg = `<g class="dg-elabel dg-in" style="--dg-d:${Math.round(delay + 420)}ms">${emitPrims(labelPrims)}</g>`;
      this.geo.labels.push({ from, to, x: at.x - w / 2, y: at.y - h / 2, w, h });
    }

    this.geo.edges.push({ from, to, points, dash: Boolean(dash), geoCheck });
    const extra = extraPrims ? emitPrims(extraPrims) : '';
    this.edges.push({
      from,
      to,
      delay,
      svg: `<g class="dg-edge" data-dg-from="${esc(from)}" data-dg-to="${esc(to)}">${lineSvg}${arrows.join('')}${extra}${labelSvg}</g>`,
      pathId,
      points,
    });

    if (pulse) {
      this.addPulse({ pathId, ...pulse });
    }
    return { pathId, index };
  }

  addPulse({ pathId, begin = 3, cycle = 5, t0 = 0.2, t1 = 1.2, color = tone('navy').strong }) {
    const cn = cycle;
    const keyTimes = keyTimesFor(t0, t1, cn).join(';');
    this.pulses.push(
      `<g class="dg-pulse" opacity="0"><circle r="7" fill="${esc(color)}" fill-opacity="0.16"/><circle r="3.4" fill="${esc(color)}"/>` +
        `<animateMotion dur="${n(cn)}s" begin="${n(begin)}s" repeatCount="indefinite" calcMode="linear" keyPoints="0;0;1;1" keyTimes="${keyTimes}"><mpath href="#${esc(pathId)}"/></animateMotion>` +
        `<animate attributeName="opacity" dur="${n(cn)}s" begin="${n(begin)}s" repeatCount="indefinite" calcMode="linear" values="0;0;1;0" keyTimes="${keyTimes}"/></g>`,
    );
  }

  defs() {
    const id = this.id;
    return (
      `<defs>` +
      `<pattern id="${id}-grid" width="20" height="20" patternUnits="userSpaceOnUse">` +
      `<circle cx="1" cy="1" r="0.9" fill="${COLOR.dot}" opacity="0.7"/></pattern>` +
      `<filter id="${id}-shadow" x="-30%" y="-30%" width="160%" height="170%">` +
      `<feDropShadow dx="0" dy="1.5" stdDeviation="2.2" flood-color="#0F172A" flood-opacity="0.08"/></filter>` +
      `<clipPath id="${id}-clip"><rect x="0" y="0" width="${n(this.width)}" height="${n(this.height)}" rx="16"/></clipPath>` +
      `</defs>`
    );
  }

  background() {
    const id = this.id;
    return (
      `<rect class="dg-bg" x="0" y="0" width="${n(this.width)}" height="${n(this.height)}" rx="16" fill="${COLOR.bg}"/>` +
      `<g clip-path="url(#${id}-clip)"><rect x="0" y="0" width="${n(this.width)}" height="${n(this.height)}" fill="url(#${id}-grid)"/></g>`
    );
  }

  toSvg() {
    const id = this.id;
    const groups = this.groups
      .map(
        (g) =>
          `<g class="dg-group" data-dg-group="${esc(g.id)}"><g class="dg-in" style="--dg-d:${Math.round(g.delay)}ms">${g.svg}</g></g>`,
      )
      .join('');
    const nodes = this.nodes
      .map(
        (node) =>
          `<g class="dg-node" data-dg-node="${esc(node.id)}"><g class="dg-in" style="--dg-d:${Math.round(node.delay)}ms">${node.svg}</g></g>`,
      )
      .join('');
    const edges = this.edges.map((e) => e.svg).join('');
    const pulses = this.pulses.join('');
    const body = [
      this.defs(),
      this.background(),
      this.chrome.length ? `<g class="dg-chrome">${emitPrims(this.chrome)}</g>` : '',
      `<g class="dg-groups">${groups}</g>`,
      `<g class="dg-edges">${edges}</g>`,
      `<g class="dg-nodes">${nodes}</g>`,
      `<g class="dg-pulses">${pulses}</g>`,
    ].join('\n');
    this.usedColors = collectColors(body);
    const darkCss = buildDarkCss(this.usedColors);
    return [
      `<svg xmlns="http://www.w3.org/2000/svg" id="${esc(id)}" class="dg dg--${esc(this.kind)}" viewBox="0 0 ${n(this.width)} ${n(this.height)}" width="${n(this.width)}" height="${n(this.height)}" role="img" aria-labelledby="${esc(id)}-title ${esc(id)}-desc" data-dg-version="1">`,
      `<title id="${esc(id)}-title">${esc(this.title || this.alt)}</title>`,
      `<desc id="${esc(id)}-desc">${esc(this.alt)}</desc>`,
      `<style>${STYLE}${darkCss}</style>`,
      body,
      `</svg>`,
      '',
    ].join('\n');
  }
}

export function fontFamily(mono = false) {
  return mono ? FONT_MONO : FONT_SANS;
}

export function toneOf(name) {
  return tone(name);
}
