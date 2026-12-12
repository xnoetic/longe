// layers：分层 / 金字塔（层间连线 + 旁注栏 + 子卡片）。

import { COLOR, MARGIN, SIZE, tone } from '../lib/theme.mjs';
import { Doc } from '../lib/svg.mjs';
import { EDGE_DELAY, EDGE_DRAW, ENTER_DURATION, waveStep } from '../lib/anim.mjs';
import { measureRuns, parseMarkup, wrapMarkup } from '../lib/text.mjs';
import { roundRect, shift, wrapBlock } from './shared.mjs';
import { canvasTitle } from './title.mjs';

const PAD_X = 20;
const PAD_TOP = 14;
const PAD_BOTTOM = 14;

function itemsLayout(items, avail, tone_) {
  const prims = [];
  const rows = [];
  let row = [];
  let x = 0;
  for (const item of items) {
    const runs = parseMarkup(item);
    const textW = measureRuns(runs, { size: 12 });
    const w = Math.min(avail, textW + 24);
    if (x > 0 && x + w > avail) {
      rows.push(row);
      row = [];
      x = 0;
    }
    row.push({ x, w, runs, textW, tone: tone_ });
    x += w + 8;
  }
  if (row.length) rows.push(row);
  let y = 0;
  for (const cells of rows) {
    for (const cell of cells) {
      prims.push({ t: 'rect', x: cell.x, y, w: cell.w, h: 26, rx: 13, fill: COLOR.white, stroke: cell.tone.strong, sw: 1, strokeOpacity: 0.35 });
      prims.push({
        t: 'text',
        x: cell.x + 12,
        y: y + 4,
        lines: [{ runs: cell.runs, width: cell.textW }],
        lh: 18,
        size: 12,
        weight: 500,
        fill: COLOR.body,
        avail: cell.w - 24,
        est: cell.textW,
      });
    }
    y += 32;
  }
  return { prims, height: rows.length ? y - 6 : 0 };
}

function layoutLayer(layer, index, { w, x, y }) {
  const t = tone(layer.tone ?? 'navy');
  const noteW = layer.note ? Math.round(w * 0.33) : 0;
  const textW = w - PAD_X * 2 - (noteW ? noteW + 26 : 0);
  const prims = [];
  const owner = `l${index}`;
  let cy = PAD_TOP;

  const title = wrapMarkup(layer.title, textW, { size: SIZE.nodeTitle, lh: 18 });
  prims.push({
    t: 'text',
    x: x + PAD_X,
    y: y + cy,
    lines: title.lines,
    lh: 18,
    size: SIZE.nodeTitle,
    weight: 600,
    fill: t.text,
    avail: textW,
    est: title.width,
    owner,
  });
  cy += title.lines.length * 18;

  if (layer.lines?.length) {
    cy += 4;
    const block = wrapBlock(layer.lines, textW, { x: x + PAD_X, y: y + cy, owner, tone: layer.tone });
    prims.push(...block.prims);
    cy += block.height;
  }

  if (layer.items?.length) {
    cy += 10;
    const block = itemsLayout(layer.items, textW, t);
    prims.push(...block.prims.map((p) => (p.t === 'rect' || p.t === 'text' ? { ...p, x: (p.x ?? 0) + x + PAD_X, y: (p.y ?? 0) + y + cy } : p)));
    cy += block.height;
  }

  const columnRects = [];
  const cardNodes = [];
  if (layer.columns?.length) {
    cy += 10;
    const n = layer.columns.length;
    const gap = 10;
    const cw = (textW - gap * (n - 1)) / n;
    const cards = layer.columns.map((column, ci) => {
      const ct = tone(column.tone ?? layer.tone ?? 'navy');
      const cp = `l${index}c${ci}`;
      const cTitle = wrapMarkup(column.title, cw - 24, { size: 12.5, lh: 17 });
      const cLines = column.lines?.length
        ? wrapBlock(column.lines, cw - 24, { x: 12, y: 0, size: 12, lh: 17, owner: cp })
        : { prims: [], height: 0 };
      const h = 10 + cTitle.lines.length * 17 + (cLines.height ? 5 + cLines.height : 0) + 10;
      return { column, ct, cp, cTitle, cLines, h, cw };
    });
    const rowH = Math.max(...cards.map((card) => card.h));
    cards.forEach((card, ci) => {
      const cx = x + PAD_X + ci * (cw + gap);
      const cprims = [
        { t: 'rect', x: 0, y: 0, w: cw, h: rowH, rx: 8, fill: COLOR.white, stroke: card.ct.strong, sw: 1, strokeOpacity: 0.35 },
        {
          t: 'text',
          x: 12,
          y: 10,
          lines: card.cTitle.lines,
          lh: 17,
          size: 12.5,
          weight: 600,
          fill: card.ct.text,
          avail: cw - 24,
          est: card.cTitle.width,
          owner: card.cp,
        },
      ];
      if (card.cLines.height) {
        cprims.push(...card.cLines.prims.map((p) => ({ ...p, y: (p.y ?? 0) + 10 + card.cTitle.lines.length * 17 + 5 })));
      }
      cardNodes.push({ id: card.cp, x: cx, y: y + cy, w: cw, h: rowH, prims: cprims });
      columnRects.push({ x: cx, w: cw, center: cx + cw / 2 });
    });
    cy += rowH;
  }

  const h = cy + PAD_BOTTOM;

  const shape = [{ t: 'rect', x, y, w, h, rx: 12, fill: t.soft, stroke: t.strong, sw: 1.2, strokeOpacity: 0.5 }];

  const extras = [];
  if (noteW) {
    const noteX = x + w - PAD_X - noteW;
    extras.push({ t: 'line', x1: noteX - 13, y1: y + 10, x2: noteX - 13, y2: y + h - 10, stroke: t.strong, sw: 1, opacity: 0.25 });
    const note = wrapMarkup(layer.note, noteW, { size: 12, lh: 17 });
    extras.push({
      t: 'text',
      x: noteX,
      y: y + PAD_TOP,
      lines: note.lines,
      lh: 17,
      size: 12,
      fill: COLOR.muted,
      avail: noteW,
      est: note.width,
      owner,
    });
  }

  return { h, prims: [...shape, ...extras, ...prims], columns: columnRects, cards: cardNodes, width: w };
}

const LINK_LABEL_SIZE = 11.5;
const LINK_LABEL_LH = 15;
const LINK_GAP_MIN = 64;
const LINK_GAP_BASE = 14;

/**
 * 层间连接标签块：主标签（可多行）、副标签行、整块高度，以及该层间至少需要的间距。
 * 标签宽度上限为层宽减左右内边距，保证框与文字都在层内。
 */
export function linkLabelBlock(link, avail) {
  const width = Math.max(120, avail);
  const label = link.label ? wrapMarkup(link.label, width, { size: LINK_LABEL_SIZE, lh: LINK_LABEL_LH }) : null;
  const labelH = label ? Math.max(20, label.lines.length * LINK_LABEL_LH + 6) : 0;
  const subLines = (link.lines ?? []).flatMap(
    (line) => wrapMarkup(line, width, { size: LINK_LABEL_SIZE, lh: LINK_LABEL_LH }).lines,
  );
  const subH = subLines.length * LINK_LABEL_LH;
  const blockH = labelH + (subH ? subH + 4 : 0);
  return {
    label,
    labelH,
    subLines,
    subH,
    blockH,
    gap: Math.max(LINK_GAP_MIN, blockH + 24),
    width: Math.max(label?.width ?? 0, ...subLines.map((line) => line.width), 0),
  };
}

export function render(spec, meta) {
  const W = spec.width ?? 760;
  const M = MARGIN;
  const contentW = W - M * 2;
  const top = M + (spec.title ? 32 : 0);
  const layers = spec.layers ?? [];
  const shapeName = spec.shape ?? 'stack';
  const geometry = layers.map((layer, index) => {
    const ratio = layers.length === 1 ? 1 : 1 - (shapeName === 'pyramid' ? 0.45 * (1 - index / (layers.length - 1)) : 0);
    const w = Math.round(contentW * ratio);
    const x = M + (contentW - w) / 2;
    return { index, x, w };
  });

  // 每道层间的间距按该处连接标签块的实际高度计算；没有连线的层间用小间距。
  const gapBefore = new Array(Math.max(0, layers.length - 1)).fill(LINK_GAP_BASE);
  const linkBlocks = (spec.links ?? []).map((link) => {
    const from = geometry[link.from];
    const to = geometry[link.to];
    const avail = Math.min(from?.w ?? contentW, to?.w ?? contentW) - PAD_X * 2;
    return { link, block: linkLabelBlock(link, avail) };
  });
  for (const { link, block } of linkBlocks) {
    if (link.to !== link.from + 1) continue;
    const need = block.blockH > 0 ? block.gap : LINK_GAP_MIN;
    gapBefore[link.from] = Math.max(gapBefore[link.from], need);
  }

  let y = top;
  const placed = [];
  layers.forEach((layer, index) => {
    const g = geometry[index];
    const laid = layoutLayer(layer, index, { w: g.w, x: g.x, y });
    placed.push({ index, x: g.x, y, w: g.w, h: laid.h, ...laid });
    if (index < layers.length - 1) y += laid.h + gapBefore[index];
    else y += laid.h;
  });

  const height = Math.round(y + M);
  const doc = new Doc({ id: meta.id, kind: 'layers', alt: spec.alt, title: spec.title, width: W, height });
  if (spec.title) doc.setChrome(canvasTitle(spec.title, W));

  const order = spec.order === 'bottom-up' ? [...placed].reverse() : placed;
  const step = waveStep(placed.length);
  const delayOf = new Map(order.map((item, i) => [item.index, Math.round(i * step)]));

  const items = [];
  for (const item of placed) items.push({ delay: delayOf.get(item.index), duration: ENTER_DURATION });
  for (const link of spec.links ?? []) items.push({ delay: 0, duration: EDGE_DRAW });

  for (const item of placed) {
    const layer = layers[item.index];
    const t = tone(layer.tone ?? 'navy');
    const prims = [...item.prims];
    if (shapeName !== 'pyramid') {
      prims.splice(1, 0, roundRect(item.x, item.y, 5, item.h, { tl: 12, bl: 12 }, { fill: t.strong }));
    }
    doc.addNode({ id: `l${item.index}`, delay: delayOf.get(item.index), prims });
    for (const card of item.cards ?? []) {
      doc.addNode({
        id: card.id,
        delay: Math.min(delayOf.get(item.index) + 60, 2400),
        prims: card.prims.map((p) => shift(p, card.x, card.y)),
      });
      doc.geo.boxes.push({ id: card.id, x: card.x, y: card.y, w: card.w, h: card.h, container: `l${item.index}` });
    }
    doc.geo.boxes.push({ id: `l${item.index}`, x: item.x, y: item.y, w: item.w, h: item.h, container: 'root' });
  }

  (spec.links ?? []).forEach((link, blockIndex) => {
    const from = placed.find((item) => item.index === link.from);
    const to = placed.find((item) => item.index === link.to);
    if (!from || !to) return;
    const t = tone(link.tone ?? 'slate');
    const sx = link.fromColumn !== undefined && from.columns[link.fromColumn] ? from.columns[link.fromColumn].center : from.x + from.w / 2;
    const tx = link.toColumn !== undefined && to.columns[link.toColumn] ? to.columns[link.toColumn].center : to.x + to.w / 2;
    const startY = from.y + from.h;
    const endY = to.y;
    const points = [
      { x: sx, y: startY },
      { x: sx, y: startY + (endY - startY) / 2 },
      { x: tx, y: startY + (endY - startY) / 2 },
      { x: tx, y: endY },
    ];
    const block = linkBlocks[blockIndex].block;
    const label = block.label;
    // 标签块贴着上层下方，把剩余间距留给连线与箭头，避免箭头压住副标签。
    const blockTop = startY + 6;
    const labelCenterY = blockTop + (block.labelH || 0) / 2;
    const subTop = blockTop + (block.labelH || 0) + (block.labelH ? 2 : 0);
    doc.addEdge({
      from: `l${link.from}`,
      to: `l${link.to}`,
      points,
      delay: (delayOf.get(link.from) ?? 0) + EDGE_DELAY - 120,
      draw: Math.max(240, (delayOf.get(link.to) ?? 0) - (delayOf.get(link.from) ?? 0) - 60),
      color: t.strong,
      sw: 1.8,
      arrow: link.arrow ?? 'end',
      label: label ? { ...label, height: block.labelH, color: t.text } : null,
      labelAt: { x: (sx + tx) / 2, y: labelCenterY },
      extraPrims: block.subLines.length
        ? [
            {
              t: 'text',
              x: (sx + tx) / 2,
              y: subTop,
              lines: block.subLines,
              lh: LINK_LABEL_LH,
              size: LINK_LABEL_SIZE,
              fill: COLOR.muted,
              anchor: 'middle',
              halo: COLOR.bg,
            },
          ]
        : null,
    });
  });

  return doc;
}
