// flow：ELK layered 自动布局 + 正交连线（支持嵌套分组、表格节点与连线标签摆放）。

import ELK from 'elkjs/lib/elk.bundled.js';
import { COLOR, MARGIN, SIZE, tone } from '../lib/theme.mjs';
import { Doc, emitPrims } from '../lib/svg.mjs';
import {
  EDGE_DELAY,
  EDGE_DRAW,
  EDGE_LABEL_DELAY,
  ENTER_DURATION,
  introEnd,
  pulseCycle,
  pulseWindow,
  waveStep,
} from '../lib/anim.mjs';
import { measureMarkup, measureString, wrapMarkup } from '../lib/text.mjs';
import { bottomRoundedFill, nodeVisual, topRoundedBand } from './shared.mjs';
import { canvasTitle } from './title.mjs';

const elk = new ELK();

const GROUP_PAD_TOP = 44;
const GROUP_PAD_SIDE = 18;

const WIDTH_BUDGET = 840; // flow 画布建议宽度上限
const TABLE_MAX_WIDTH = 560;
const TABLE_MIN_VALUE = 150;
const TAG_MAX_WIDTH = 190;
const LABEL_LINE_H = 15;
const LABEL_MAX_WIDTH = 300;

const DEFAULT_WIDTH = { card: 260, soft: 240, table: 300, note: 220, pill: 300, terminal: 300 };

/* ------------------------------------------------------------------ 表格节点 */

/**
 * 表格型节点：键列按最长键取值（有上限），徽标单独占右侧一列并预留宽度，
 * 值列用剩余宽度换行，行高随行数增长；节点可加宽到 TABLE_MAX_WIDTH。
 */
function flowTable(node, requestedWidth) {
  const t = tone(node.tone);
  const padX = 12;
  const gap = 10;
  const rows = node.rows ?? [];
  const owner = node.id;

  // 键列按等宽字体的真实宽度取值（上游测宽函数对 mono 片段按 code 计算）。
  const keyWidths = rows.map((row) => measureString(row.key, { size: SIZE.tableKey, mono: true }));
  const keyW = Math.round(Math.min(220, Math.max(64, Math.max(0, ...keyWidths) + 16)));
  const hasTag = rows.some((row) => row.tag);
  const tagTextW = Math.max(0, ...rows.map((row) => (row.tag ? measureMarkup(row.tag, { size: 11 }) : 0)));
  const tagW = hasTag ? Math.min(TAG_MAX_WIDTH, Math.max(64, tagTextW + 18)) : 0;
  const minWidth = padX * 2 + keyW + gap + TABLE_MIN_VALUE + (tagW ? tagW + gap : 0);
  const width = Math.round(Math.min(TABLE_MAX_WIDTH, Math.max(requestedWidth, minWidth)));
  const valueW = Math.max(90, width - padX * 2 - keyW - gap - (tagW ? tagW + gap : 0));

  const titleAvail = width - padX * 2;
  const title = wrapMarkup(node.title, titleAvail, { size: SIZE.nodeTitle, lh: 18 });
  const bandH = title.lines.length * 18 + 16;

  const layoutRows = rows.map((row, index) => {
    const keyTextW = keyWidths[index];
    const key =
      keyTextW <= keyW - 10
        ? { lines: [{ runs: [{ text: row.key, code: true, bold: false }], width: keyTextW }], width: keyTextW }
        : wrapMarkup(row.key, keyW - 12, { size: SIZE.tableKey });
    const value = row.value ? wrapMarkup(row.value, valueW, { size: SIZE.tableValue, lh: 15 }) : null;
    const tag = row.tag ? wrapMarkup(row.tag, tagW - 16, { size: 11, lh: 13 }) : null;
    const h = Math.max(
      SIZE.tableRow,
      key.lines.length * 15 + 12,
      value ? value.lines.length * 15 + 12 : 0,
      tag ? tag.lines.length * 13 + 10 : 0,
    );
    return { row, key, value, tag, h };
  });

  const bodyH = layoutRows.reduce((sum, item) => sum + item.h, 0);
  const h = bandH + bodyH;

  const draw = (x, y) => {
    const prims = [
      { t: 'rect', x, y, w: width, h, rx: 10, fill: COLOR.white },
      topRoundedBand(x, y, width, bandH, 10, t.strong),
      {
        t: 'text',
        x: x + padX,
        y: y + 8,
        lines: title.lines,
        lh: 18,
        size: SIZE.nodeTitle,
        weight: 600,
        fill: COLOR.white,
        avail: titleAvail,
        est: title.width,
        owner,
      },
    ];
    let cy = y + bandH;
    layoutRows.forEach((item, index) => {
      const rowTone = item.row.tone ? tone(item.row.tone) : null;
      const isLast = index === layoutRows.length - 1;
      const fill = rowTone ? rowTone.soft : index % 2 === 1 ? COLOR.zebra : COLOR.white;
      if (isLast) prims.push(...bottomRoundedFill(x, cy, width, item.h, 10, fill));
      else prims.push({ t: 'rect', x, y: cy, w: width, h: item.h, fill });
      if (rowTone) prims.push({ t: 'rect', x, y: cy, w: 3, h: item.h, fill: rowTone.strong });

      const keyH = item.key.lines.length * 15;
      prims.push({
        t: 'text',
        x: x + padX,
        y: cy + (item.h - keyH) / 2,
        lines: item.key.lines,
        lh: 15,
        size: SIZE.tableKey,
        fill: rowTone ? rowTone.text : COLOR.title,
        cls: 'dg-mono',
        avail: keyW,
        est: item.key.width,
        owner,
      });

      if (item.value) {
        const valueH = item.value.lines.length * 15;
        prims.push({
          t: 'text',
          x: x + padX + keyW + gap,
          y: cy + (item.h - valueH) / 2,
          lines: item.value.lines,
          lh: 15,
          size: SIZE.tableValue,
          fill: COLOR.value,
          avail: valueW,
          est: item.value.width,
          owner,
        });
      }

      if (item.tag) {
        const tagH = item.tag.lines.length * 13 + 8;
        const tagX = x + width - padX - tagW;
        const tagY = cy + (item.h - tagH) / 2;
        prims.push({
          t: 'rect',
          x: tagX,
          y: tagY,
          w: tagW,
          h: tagH,
          rx: 8,
          fill: rowTone ? rowTone.strong : COLOR.rail,
        });
        prims.push({
          t: 'text',
          x: tagX + tagW / 2,
          y: tagY + 4,
          lines: item.tag.lines,
          lh: 13,
          size: 11,
          fill: COLOR.white,
          anchor: 'middle',
          avail: tagW - 16,
          est: item.tag.width,
          owner,
        });
      }

      cy += item.h;
    });
    prims.push({ t: 'rect', x, y, w: width, h, rx: 10, fill: 'none', stroke: t.strong, sw: 1.4 });
    return prims;
  };

  // 单元格几何（相对节点左上角），由 render 换算成绝对坐标供自检使用。
  let cy = bandH;
  const cells = layoutRows.map((item) => {
    const cell = {
      owner,
      row: item.row.key,
      y: cy,
      h: item.h,
      key: { x: padX, w: keyW, est: item.key.width },
      value: item.value ? { x: padX + keyW + gap, w: valueW, est: item.value.width } : null,
      tag: item.tag ? { x: width - padX - tagW, w: tagW, est: item.tag.width } : null,
    };
    cy += item.h;
    return cell;
  });

  return { w: width, h, draw, cells };
}

/* ------------------------------------------------------------------ 节点视觉 */

function nodeBaseWidth(node) {
  return node.width ?? DEFAULT_WIDTH[node.style ?? 'card'];
}

/** 标题放在一行所需的最小节点宽度（含内边距与徽标）。 */
function nodeTitleWidth(node) {
  const cap = node.style === 'card' || node.style === 'soft' ? 300 : 340;
  const titleW = measureMarkup(node.title, { size: SIZE.nodeTitle }) + 30 + (node.badge ? 28 : 0);
  return Math.min(cap, Math.max(nodeBaseWidth(node), titleW));
}

function visualFor(node, extra = 0) {
  if (node.style === 'table') return flowTable(node, node.width ?? 320);
  const base = nodeBaseWidth(node);
  const target = nodeTitleWidth(node);
  const width = Math.max(base, Math.round(Math.min(target, base + Math.max(0, extra))));
  return nodeVisual({ ...node, width });
}

/* ------------------------------------------------------------------ ELK */

function buildElk(spec, visuals, groupMap, direction) {
  const makeNode = (id) => {
    const visual = visuals.get(id);
    return { id, width: visual.w, height: visual.h };
  };

  const makeGroup = (group) => {
    const lines = group.lines ?? [];
    const padTop = GROUP_PAD_TOP + lines.length * 18;
    return {
      id: group.id,
      layoutOptions: {
        'elk.padding': `[top=${padTop},left=${GROUP_PAD_SIDE},bottom=${GROUP_PAD_SIDE},right=${GROUP_PAD_SIDE}]`,
        'elk.direction': (group.direction ?? spec.direction ?? 'down') === 'right' ? 'RIGHT' : 'DOWN',
      },
      children: (group.children ?? []).map((child) => (groupMap.has(child) ? makeGroup(groupMap.get(child)) : makeNode(child))),
    };
  };

  const nested = new Set((spec.groups ?? []).flatMap((group) => group.children ?? []));
  const children = [];
  for (const group of spec.groups ?? []) {
    if (!nested.has(group.id)) children.push(makeGroup(group));
  }
  for (const node of spec.nodes) {
    if (!nested.has(node.id)) children.push(makeNode(node.id));
  }

  // 分组内若没有任何连线，ELK 会把子节点放进同一层（并排）；用只参与布局的虚拟链
  // 让它们按声明顺序纵向排列，绘制时丢弃这些边。
  const virtual = [];
  const addVirtualChains = (group) => {
    const kids = group.children ?? [];
    const linked = new Set();
    for (const edge of spec.edges) {
      if (kids.includes(edge.from) && kids.includes(edge.to)) linked.add(`${edge.from}>${edge.to}`);
    }
    for (const child of kids) {
      if (groupMap.has(child)) addVirtualChains(groupMap.get(child));
    }
    if (linked.size === 0 && kids.length > 1 && (group.direction ?? spec.direction ?? 'down') !== 'right') {
      for (let i = 1; i < kids.length; i += 1) {
        virtual.push({ id: `v${virtual.length}`, sources: [kids[i - 1]], targets: [kids[i]] });
      }
    }
  };
  for (const group of spec.groups ?? []) {
    if (!nested.has(group.id)) addVirtualChains(group);
  }

  return {
    id: 'root',
    layoutOptions: {
      'elk.algorithm': 'layered',
      'elk.direction': direction === 'right' ? 'RIGHT' : 'DOWN',
      'elk.edgeRouting': 'ORTHOGONAL',
      'elk.hierarchyHandling': 'INCLUDE_CHILDREN',
      'elk.layered.considerModelOrder.strategy': 'NODES_AND_EDGES',
      'elk.layered.spacing.nodeNodeBetweenLayers': '56',
      'elk.spacing.nodeNode': '28',
      'elk.spacing.edgeNode': '24',
      'elk.spacing.edgeEdge': '18',
      'elk.padding': '[top=0,left=0,bottom=0,right=0]',
    },
    children,
    edges: [
      ...spec.edges.map((edge, index) => ({ id: `e${index}`, sources: [edge.from], targets: [edge.to] })),
      ...virtual,
    ],
  };
}

function collectOrigins(root) {
  const origins = new Map();
  const walk = (node, ox, oy) => {
    origins.set(node.id, { x: ox, y: oy });
    for (const child of node.children ?? []) walk(child, ox + (child.x ?? 0), oy + (child.y ?? 0));
  };
  walk(root, 0, 0);
  return origins;
}

function findNode(layout, id) {
  const stack = [layout];
  while (stack.length) {
    const node = stack.pop();
    if (node.id === id) return node;
    for (const child of node.children ?? []) stack.push(child);
  }
  return null;
}

/** ELK 的连线坐标相对其 container 节点，须换算成绝对坐标。 */
function edgePoints(edge, origins) {
  const origin = origins.get(edge.container ?? 'root') ?? { x: 0, y: 0 };
  const points = [];
  for (const section of edge.sections ?? []) {
    points.push({ x: section.startPoint.x + origin.x, y: section.startPoint.y + origin.y });
    for (const bend of section.bendPoints ?? []) points.push({ x: bend.x + origin.x, y: bend.y + origin.y });
    points.push({ x: section.endPoint.x + origin.x, y: section.endPoint.y + origin.y });
  }
  return points;
}

function simplify(points) {
  const out = [];
  for (const p of points) {
    const prev = out[out.length - 1];
    if (prev && Math.abs(prev.x - p.x) < 0.05 && Math.abs(prev.y - p.y) < 0.05) continue;
    out.push(p);
  }
  for (let i = 1; i < out.length - 1; i += 1) {
    const a = out[i - 1];
    const b = out[i];
    const c = out[i + 1];
    const cross = (b.x - a.x) * (c.y - b.y) - (b.y - a.y) * (c.x - b.x);
    if (Math.abs(cross) < 0.05) {
      out.splice(i, 1);
      i -= 1;
    }
  }
  return out;
}

function drawGroup(group, x, y, w, h) {
  const t = tone(group.tone ?? 'slate');
  const lines = group.lines ?? [];
  const prims = [
    {
      t: 'rect',
      x,
      y,
      w,
      h,
      rx: 14,
      fill: t.soft,
      fillOpacity: 0.55,
      stroke: t.strong,
      sw: 1.2,
      strokeOpacity: 0.35,
      dash: group.dashed ? '6 4' : null,
    },
    { t: 'circle', cx: x + 16, cy: y + 17, r: 3, fill: t.strong },
    {
      t: 'text',
      x: x + 26,
      y: y + 8,
      lines: wrapMarkup(group.title, w - 40, { size: SIZE.groupTitle, lh: 18 }).lines,
      lh: 18,
      size: SIZE.groupTitle,
      weight: 600,
      fill: t.text,
      avail: w - 40,
      est: measureMarkup(group.title, { size: SIZE.groupTitle }),
    },
  ];
  if (lines.length) {
    prims.push({
      t: 'text',
      x: x + 26,
      y: y + 26,
      lines: lines.flatMap((line) => wrapMarkup(line, w - 46, { size: SIZE.groupLine, lh: 17 }).lines),
      lh: 17,
      size: SIZE.groupLine,
      fill: COLOR.muted,
      avail: w - 46,
      est: Math.max(...lines.map((line) => measureMarkup(line, { size: SIZE.groupLine }))),
    });
  }
  return prims;
}

/* ------------------------------------------------------------------ 连线标签 */

function pointAt(points, ratio) {
  const total = points.reduce((sum, p, i) => (i === 0 ? 0 : sum + Math.hypot(p.x - points[i - 1].x, p.y - points[i - 1].y)), 0);
  let target = Math.min(1, Math.max(0, ratio)) * total;
  for (let i = 1; i < points.length; i += 1) {
    const a = points[i - 1];
    const b = points[i];
    const len = Math.hypot(b.x - a.x, b.y - a.y);
    if (target <= len || i === points.length - 1) {
      const t = len === 0 ? 0 : target / len;
      return {
        x: a.x + (b.x - a.x) * t,
        y: a.y + (b.y - a.y) * t,
        ux: len === 0 ? 1 : (b.x - a.x) / len,
        uy: len === 0 ? 0 : (b.y - a.y) / len,
        total,
      };
    }
    target -= len;
  }
  return { x: points[0].x, y: points[0].y, ux: 1, uy: 0, total: 0 };
}

/** 标签文字：最多换两行（靠加宽而不是截断），返回行与胶囊尺寸。 */
function labelLayout(text) {
  let wrapped = wrapMarkup(text, 180, { size: 11.5, lh: LABEL_LINE_H });
  for (const width of [220, 260, LABEL_MAX_WIDTH]) {
    if (wrapped.lines.length <= 2) break;
    wrapped = wrapMarkup(text, width, { size: 11.5, lh: LABEL_LINE_H });
  }
  const lines = wrapped.lines;
  return {
    lines,
    textWidth: wrapped.width,
    width: Math.ceil(wrapped.width) + 18,
    height: Math.max(20, lines.length * LABEL_LINE_H + 6),
  };
}

function overlapArea(a, b) {
  const dx = Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x);
  const dy = Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y);
  if (dx <= 0 || dy <= 0) return 0;
  return dx * dy;
}

/** 标签是否压住矩形的边框带（内部允许）。 */
function crossesRing(rect, box, thickness = 5) {
  if (overlapArea(rect, box) === 0) return false;
  const inner = { x: box.x + thickness, y: box.y + thickness, w: box.w - thickness * 2, h: box.h - thickness * 2 };
  const inside = rect.x >= inner.x - 0.5 && rect.y >= inner.y - 0.5 && rect.x + rect.w <= inner.x + inner.w + 0.5 && rect.y + rect.h <= inner.y + inner.h + 0.5;
  return !inside;
}

function samplePoints(points, step = 14) {
  const out = [];
  for (let i = 1; i < points.length; i += 1) {
    const a = points[i - 1];
    const b = points[i];
    const len = Math.hypot(b.x - a.x, b.y - a.y);
    const count = Math.max(1, Math.round(len / step));
    for (let k = 0; k <= count; k += 1) {
      out.push({ x: a.x + (b.x - a.x) * (k / count), y: a.y + (b.y - a.y) * (k / count) });
    }
  }
  return out;
}

/**
 * 连线标签摆放：沿折线取候选点并尝试垂直偏移，用惩罚分避开节点、分组边框、
 * 其他连线与已放置的标签；同一对节点的一来一回两条边分置两侧。
 */
function placeLabels(entries, { nodeBoxes, groupBoxes }) {
  const placed = [];
  const edgeSamples = entries.map((entry) => samplePoints(entry.points));

  for (const [index, entry] of entries.entries()) {
    const { width: w, height: h, points } = entry;
    const candidates = [];
    // 偏移从「贴着连线」逐步放宽到「整块标签让到一侧」，保证一来一回的两条边能分开。
    const offsets = [
      0,
      h / 2 + 6,
      -(h / 2 + 6),
      h / 2 + 16,
      -(h / 2 + 16),
      h / 2 + 30,
      -(h / 2 + 30),
      w / 2 + 8,
      -(w / 2 + 8),
      w / 2 + 28,
      -(w / 2 + 28),
    ];
    const ratios = [0.5, 0.38, 0.62, 0.26, 0.74, 0.16, 0.84, 0.1, 0.9];
    for (const ratio of ratios) {
      const at = pointAt(points, ratio);
      const nx = -at.uy;
      const ny = at.ux;
      for (const off of offsets) {
        candidates.push({ x: at.x + nx * off - w / 2, y: at.y + ny * off - h / 2, w, h, ratio, off });
      }
    }
    // 折线两端外延：连线太短、标签放不下时，把标签推到图形外侧（画布会随之扩大）。
    const ends = [
      { point: points[0], ux: points[0].x - points[1].x, uy: points[0].y - points[1].y, ratio: 0 },
      { point: points[points.length - 1], ux: points[points.length - 1].x - points[points.length - 2].x, uy: points[points.length - 1].y - points[points.length - 2].y, ratio: 1 },
    ];
    for (const end of ends) {
      const len = Math.hypot(end.ux, end.uy) || 1;
      const ux = end.ux / len;
      const uy = end.uy / len;
      const nx = -uy;
      const ny = ux;
      for (const distance of [20, 45, 70]) {
        for (const off of [0, h / 2 + 6, -(h / 2 + 6)]) {
          candidates.push({
            x: end.point.x + ux * distance + nx * off - w / 2,
            y: end.point.y + uy * distance + ny * off - h / 2,
            w,
            h,
            ratio: end.ratio,
            off,
            extended: distance,
          });
        }
      }
    }

    let best = null;
    for (const candidate of candidates) {
      let score = 0;
      for (const box of nodeBoxes) {
        const area = overlapArea(candidate, box);
        if (area > 0) score += 1e6 + area;
      }
      for (const box of groupBoxes) {
        if (crossesRing(candidate, box)) score += 2e5;
      }
      for (const other of edgeSamples) {
        if (other === edgeSamples[index]) continue;
        for (const point of other) {
          if (point.x > candidate.x - 5 && point.x < candidate.x + candidate.w + 5 && point.y > candidate.y - 5 && point.y < candidate.y + candidate.h + 5) {
            score += 800;
          }
        }
      }
      for (const box of placed) {
        const area = overlapArea(candidate, box);
        if (area > 0) score += 1e6 + area;
      }
      score += Math.abs(candidate.ratio - 0.5) * 40 + Math.abs(candidate.off) * 0.8 + (candidate.extended ?? 0) * 3;
      if (entry.sideBias && candidate.off !== 0 && Math.sign(candidate.off) !== entry.sideBias) score += 120;
      if (!best || score < best.score) best = { score, ...candidate };
    }

    const rect = { x: best.x, y: best.y, w, h };
    placed.push(rect);
    entry.rect = rect;
    entry.at = { x: rect.x + w / 2, y: rect.y + h / 2 };
  }
}

function labelSvg(rect, label, color, delay) {
  const prims = [
    { t: 'rect', x: rect.x, y: rect.y, w: rect.w, h: rect.h, rx: 9, fill: COLOR.white, stroke: COLOR.labelBorder, sw: 1 },
    {
      t: 'text',
      x: rect.x + rect.w / 2,
      y: rect.y + 3,
      lines: label.lines,
      lh: LABEL_LINE_H,
      size: 11.5,
      weight: 500,
      fill: color,
      anchor: 'middle',
    },
  ];
  return `<g class="dg-elabel dg-in" style="--dg-d:${Math.round(delay + 420)}ms">${emitPrims(prims)}</g>`;
}

/* ------------------------------------------------------------------ 渲染 */

export async function render(spec, meta) {
  const direction = spec.direction ?? 'down';
  const groupMap = new Map((spec.groups ?? []).map((g) => [g.id, g]));

  const layoutFor = async (extras) => {
    const visuals = new Map();
    for (const node of spec.nodes) visuals.set(node.id, visualFor(node, extras.get(node.id) ?? 0));
    const layout = await elk.layout(buildElk(spec, visuals, groupMap, direction));
    return { visuals, layout };
  };

  // 标题优先放一行：在画布预算内按「需要的宽度从小到大」加宽节点。
  const zero = new Map(spec.nodes.map((node) => [node.id, 0]));
  let { visuals, layout } = await layoutFor(zero);
  const baseWidth = layout.width + MARGIN * 2;
  const needs = spec.nodes
    .map((node) => ({ id: node.id, need: Math.max(0, nodeTitleWidth(node) - nodeBaseWidth(node)) }))
    .filter((item) => item.need > 0)
    .sort((a, b) => a.need - b.need);
  const budget = WIDTH_BUDGET - 4 - baseWidth;
  if (needs.length && budget > 0) {
    let remaining = budget;
    const extras = new Map(spec.nodes.map((node) => [node.id, 0]));
    for (const item of needs) {
      const give = Math.min(item.need, remaining);
      extras.set(item.id, give);
      remaining -= give;
    }
    let attempt = await layoutFor(extras);
    let width = attempt.layout.width + MARGIN * 2;
    if (width > WIDTH_BUDGET) {
      const shrink = Math.max(0, (WIDTH_BUDGET - baseWidth) / Math.max(1, width - baseWidth));
      const scaled = new Map([...extras].map(([id, extra]) => [id, extra * shrink]));
      const shrunk = await layoutFor(scaled);
      if (shrunk.layout.width + MARGIN * 2 <= WIDTH_BUDGET) attempt = shrunk;
      width = attempt.layout.width + MARGIN * 2;
    }
    if (width <= WIDTH_BUDGET) ({ visuals, layout } = attempt);
  }

  const origins = collectOrigins(layout);
  const parentOf = new Map();
  for (const group of spec.groups ?? []) {
    for (const child of group.children ?? []) parentOf.set(child, group.id);
  }

  // 布局空间中的节点与分组盒子（供标签避让与自检）。
  const nodeBoxes = spec.nodes.map((node) => {
    const origin = origins.get(node.id);
    const visual = visuals.get(node.id);
    return { id: node.id, x: origin.x, y: origin.y, w: visual.w, h: visual.h, container: parentOf.get(node.id) ?? 'root' };
  });
  const groupBoxes = (spec.groups ?? []).map((group) => {
    const origin = origins.get(group.id);
    const box = findNode(layout, group.id);
    return { id: group.id, x: origin.x, y: origin.y, w: box.width, h: box.height };
  });

  const layoutEdges = new Map((layout.edges ?? []).map((edge) => [edge.id, edge]));
  const edgeGeom = [];
  for (const [index, edge] of spec.edges.entries()) {
    const laid = layoutEdges.get(`e${index}`);
    if (!laid) continue;
    const points = simplify(edgePoints(laid, origins));
    if (points.length < 2) continue;
    edgeGeom.push({ index, edge, points });
  }

  // 一来一回的两条边：标签分置两侧。
  const pairKey = (edge) => [edge.from, edge.to].sort().join('\u0000');
  const pairs = new Map();
  for (const item of edgeGeom) {
    const key = pairKey(item.edge);
    pairs.set(key, (pairs.get(key) ?? 0) + 1);
  }

  const labelEntries = [];
  for (const item of edgeGeom) {
    if (!item.edge.label) continue;
    const label = labelLayout(item.edge.label);
    const bidirectional = pairs.get(pairKey(item.edge)) > 1;
    labelEntries.push({
      item,
      ...label,
      points: item.points,
      sideBias: bidirectional ? (item.index % 2 === 0 ? 1 : -1) : 0,
    });
  }
  placeLabels(labelEntries, { nodeBoxes, groupBoxes });

  // 画布 = 节点 / 分组 / 标签的并集，四周留 MARGIN。
  const allBoxes = [...nodeBoxes, ...groupBoxes, ...labelEntries.map((entry) => entry.rect)];
  const minX = Math.min(...allBoxes.map((box) => box.x));
  const minY = Math.min(...allBoxes.map((box) => box.y));
  const maxX = Math.max(...allBoxes.map((box) => box.x + box.w));
  const maxY = Math.max(...allBoxes.map((box) => box.y + box.h));
  const titleSpace = spec.title ? 32 : 0;
  const offsetX = MARGIN - minX;
  const offsetY = MARGIN + titleSpace - minY;
  const width = Math.round(maxX - minX + MARGIN * 2);
  const height = Math.round(maxY - minY + MARGIN * 2 + titleSpace);

  const doc = new Doc({ id: meta.id, kind: 'flow', alt: spec.alt, title: spec.title, width, height });
  doc.geo.tableCells = [];
  if (spec.title) doc.setChrome(canvasTitle(spec.title, width));
  doc.geo.groupBoxes = groupBoxes.map((box) => ({ ...box, x: box.x + offsetX, y: box.y + offsetY }));

  // 波次：按主轴起始坐标分波（相差 < 24px 视为同一波）。
  const axis = (id) => {
    const origin = origins.get(id) ?? { x: 0, y: 0 };
    return direction === 'right' ? origin.x : origin.y;
  };
  const sorted = spec.nodes.map((node) => ({ id: node.id, pos: axis(node.id) })).sort((a, b) => a.pos - b.pos);
  const nodeWaves = new Map();
  let wave = -1;
  let anchor = Number.NEGATIVE_INFINITY;
  for (const item of sorted) {
    if (wave < 0 || item.pos - anchor >= 24) {
      wave += 1;
      anchor = item.pos;
    }
    nodeWaves.set(item.id, wave);
  }
  const waveCount = wave + 1;
  const step = waveStep(waveCount);
  const delayOf = (id) => Math.max(0, (nodeWaves.get(id) ?? 0) * step);

  const groupDelay = new Map();
  const resolveGroupDelays = () => {
    for (const group of spec.groups ?? []) {
      const childDelays = (group.children ?? []).map((child) =>
        groupMap.has(child) ? groupDelay.get(child) ?? 0 : delayOf(child),
      );
      groupDelay.set(group.id, Math.max(0, Math.min(...childDelays) - 120));
    }
  };
  resolveGroupDelays();
  for (let pass = 0; pass < (spec.groups?.length ?? 0); pass += 1) resolveGroupDelays();

  // 先算入场总时长（含连线与标签），再写脉冲 begin。
  const items = [];
  for (const node of spec.nodes) items.push({ delay: delayOf(node.id), duration: ENTER_DURATION });
  for (const group of spec.groups ?? []) items.push({ delay: groupDelay.get(group.id) ?? 0, duration: ENTER_DURATION });
  const edgeDelays = new Map();
  for (const edge of spec.edges) {
    const delay = delayOf(edge.from) + EDGE_DELAY;
    edgeDelays.set(edge, delay);
    items.push({ delay, duration: EDGE_DRAW });
    items.push({ delay: delay + EDGE_LABEL_DELAY, duration: ENTER_DURATION });
  }
  const begin = (introEnd(items) + 300) / 1000;
  const cycle = pulseCycle(waveCount);

  const drawnGroups = new Set();
  const drawGroupRecursive = (group) => {
    if (drawnGroups.has(group.id)) return;
    drawnGroups.add(group.id);
    const origin = origins.get(group.id);
    const box = findNode(layout, group.id);
    doc.addGroup({
      id: group.id,
      delay: groupDelay.get(group.id) ?? 0,
      prims: drawGroup(group, origin.x + offsetX, origin.y + offsetY, box.width, box.height),
    });
    for (const child of group.children ?? []) {
      if (groupMap.has(child)) drawGroupRecursive(groupMap.get(child));
    }
  };
  const nestedGroups = new Set((spec.groups ?? []).flatMap((group) => group.children ?? []));
  for (const group of spec.groups ?? []) {
    if (!nestedGroups.has(group.id)) drawGroupRecursive(group);
  }

  for (const node of spec.nodes) {
    const origin = origins.get(node.id);
    const visual = visuals.get(node.id);
    doc.addNode({
      id: node.id,
      delay: delayOf(node.id),
      prims: visual.draw(origin.x + offsetX, origin.y + offsetY),
    });
    doc.geo.boxes.push({
      id: node.id,
      x: origin.x + offsetX,
      y: origin.y + offsetY,
      w: visual.w,
      h: visual.h,
      container: parentOf.get(node.id) ?? 'root',
    });
    for (const cell of visual.cells ?? []) {
      doc.geo.tableCells.push({
        owner: node.id,
        row: cell.row,
        x: origin.x + offsetX,
        y: origin.y + offsetY + cell.y,
        w: visual.w,
        h: cell.h,
        key: cell.key ? { ...cell.key, x: origin.x + offsetX + cell.key.x } : null,
        value: cell.value ? { ...cell.value, x: origin.x + offsetX + cell.value.x } : null,
        tag: cell.tag ? { ...cell.tag, x: origin.x + offsetX + cell.tag.x } : null,
      });
    }
  }

  const labelByIndex = new Map(labelEntries.map((entry) => [entry.item.index, entry]));

  for (const item of edgeGeom) {
    const { index, edge, points } = item;
    const t = edge.tone ? tone(edge.tone) : null;
    const style = edge.style ?? 'solid';
    const wantsPulse = edge.flow ?? style !== 'dashed';

    let pulse = null;
    if (wantsPulse) {
      const length = points.reduce(
        (sum, p, i) => (i === 0 ? 0 : sum + Math.hypot(p.x - points[i - 1].x, p.y - points[i - 1].y)),
        0,
      );
      pulse = {
        begin,
        cycle,
        ...pulseWindow({ srcWave: nodeWaves.get(edge.from) ?? 0, waveCount, length, cycle }),
        color: t ? t.strong : tone('navy').strong,
      };
    }

    doc.addEdge({
      from: edge.from,
      to: edge.to,
      points: points.map((p) => ({ x: p.x + offsetX, y: p.y + offsetY })),
      delay: edgeDelays.get(edge),
      draw: EDGE_DRAW,
      color: t ? t.strong : COLOR.edge,
      sw: t ? 1.8 : 1.6,
      dash: style === 'dashed' ? '6 5' : null,
      arrow: edge.arrow ?? 'end',
      pulse,
    });

    const entry = labelByIndex.get(index);
    if (entry) {
      const rect = { ...entry.rect, x: entry.rect.x + offsetX, y: entry.rect.y + offsetY };
      const color = t ? t.text : COLOR.labelText;
      const svg = labelSvg(rect, entry, color, edgeDelays.get(edge));
      const last = doc.edges[doc.edges.length - 1];
      last.svg = `${last.svg.slice(0, -4)}${svg}</g>`;
      doc.geo.labels.push({ from: edge.from, to: edge.to, ...rect });
    }
  }

  return doc;
}

/* ------------------------------------------------------------------ 供测试使用 */

export const __internal = { labelLayout, placeLabels, flowTable, pointAt, crossesRing };
