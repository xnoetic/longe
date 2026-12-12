// 各 kind 共用的节点视觉与排版构件。

import { COLOR, SIZE, tone } from '../lib/theme.mjs';
import { measureMarkup, parseMarkup, wrapMarkup } from '../lib/text.mjs';

/** 逐段折行并累积高度，返回图元与高度。 */
export function wrapBlock(markupLines, avail, opts = {}) {
  const {
    x = 0,
    y = 0,
    size = SIZE.body,
    lh = SIZE.bodyLh,
    fill = COLOR.body,
    anchor = 'start',
    bullet = false,
    owner = '',
  } = opts;
  const prims = [];
  const wrapped = [];
  let cursor = y;
  for (const src of markupLines ?? []) {
    const { lines, width } = wrapMarkup(src, bullet ? avail - 13 : avail, { size, lh });
    if (bullet) {
      prims.push({ t: 'circle', cx: x + 3.5, cy: cursor + lh / 2, r: 2, fill: tone(opts.tone ?? 'slate').strong, opacity: 0.55 });
    }
    prims.push({
      t: 'text',
      x: bullet ? x + 13 : x,
      y: cursor,
      lines,
      lh,
      size,
      fill,
      anchor,
      avail: bullet ? avail - 13 : avail,
      est: width,
      owner,
    });
    wrapped.push({ src, lines, width });
    cursor += lines.length * lh;
  }
  return { prims, wrapped, height: cursor - y };
}

/** 顶部圆角的色带填充（底部方角，外框描边最后画）。 */
export function topRoundedBand(x, y, w, h, r, fill) {
  const d =
    `M ${x} ${y + h} V ${y + r} A ${r} ${r} 0 0 1 ${x + r} ${y} ` +
    `H ${x + w - r} A ${r} ${r} 0 0 1 ${x + w} ${y + r} V ${y + h} Z`;
  return { t: 'path', d, fill, bbox: { x, y, w, h } };
}

/** 底部圆角的填充：方角矩形 + 全圆角矩形叠加。 */
export function bottomRoundedFill(x, y, w, h, r, fill) {
  return [
    { t: 'rect', x, y, w, h: Math.min(r, h), fill },
    { t: 'rect', x, y, w, h, rx: r, fill },
  ];
}

export function outline(x, y, w, h, r, stroke, sw, extra = {}) {
  return { t: 'rect', x, y, w, h, rx: r, fill: 'none', stroke, sw, ...extra };
}

/* --------------------------------------------------------------- 节点视觉 */

function badgePrims(x, y, bandH, text, t) {
  const cy = y + bandH / 2;
  return [
    { t: 'circle', cx: x + 20, cy, r: 11, fill: COLOR.white, opacity: 0.92 },
    {
      t: 'text',
      x: x + 20,
      y: cy - 9,
      lines: [{ runs: parseMarkup(text).map((run) => ({ ...run, bold: true })), width: measureMarkup(text, { size: SIZE.badge }) }],
      lh: 18,
      size: SIZE.badge,
      weight: 700,
      fill: t.strong,
      anchor: 'middle',
    },
  ];
}

/** card：色带标题 + 白底正文。 */
export function cardNode(node, width, { owner = node.id } = {}) {
  const t = tone(node.tone);
  const padX = 14;
  const badge = node.badge ? String(node.badge) : null;
  const titleAvail = width - padX * 2 - (badge ? 28 : 0);
  const title = wrapMarkup(node.title, titleAvail, { size: SIZE.nodeTitle, lh: 18 });
  const bandH = title.lines.length * 18 + 16;
  const lines = node.lines ?? [];
  const bodyW = width - padX * 2;
  const body = lines.length
    ? wrapBlock(lines, bodyW, { size: SIZE.body, lh: SIZE.bodyLh, bullet: lines.length >= 2, owner, tone: node.tone })
    : { prims: [], wrapped: [], height: 0 };
  const bodyPad = lines.length ? 10 : 0;
  const h = bandH + bodyPad * 2 + body.height;

  const draw = (x, y) => {
    const prims = [
      { t: 'rect', x, y, w: width, h, rx: 10, fill: COLOR.white },
      topRoundedBand(x, y, width, bandH, 10, t.strong),
    ];
    if (badge) prims.push(...badgePrims(x, y, bandH, badge, t));
    prims.push({
      t: 'text',
      x: x + padX + (badge ? 28 : 0),
      y: y + 8,
      lines: title.lines,
      lh: 18,
      size: SIZE.nodeTitle,
      weight: 600,
      fill: COLOR.white,
      avail: titleAvail,
      est: title.width,
      owner,
    });
    if (lines.length) prims.push(...body.prims.map((p) => shift(p, x + padX, y + bandH + bodyPad)));
    prims.push(outline(x, y, width, h, 10, t.strong, 1.4));
    return prims;
  };
  return { w: width, h, draw, bandH };
}

/** soft：浅底卡片。 */
export function softNode(node, width, { owner = node.id } = {}) {
  const t = tone(node.tone);
  const padX = 14;
  const title = wrapMarkup(node.title, width - padX * 2, { size: SIZE.nodeTitle, lh: 18 });
  const lines = node.lines ?? [];
  const body = lines.length
    ? wrapBlock(lines, width - padX * 2, { size: SIZE.body, lh: SIZE.bodyLh, bullet: lines.length >= 2, owner, tone: node.tone })
    : { prims: [], height: 0 };
  const h = 10 + title.lines.length * 18 + (lines.length ? 6 + body.height : 0) + 10;
  const draw = (x, y) => {
    const prims = [
      { t: 'rect', x, y, w: width, h, rx: 10, fill: t.soft, stroke: t.strong, sw: 1.2, strokeOpacity: 0.55 },
      {
        t: 'text',
        x: x + padX,
        y: y + 10,
        lines: title.lines,
        lh: 18,
        size: SIZE.nodeTitle,
        weight: 600,
        fill: t.text,
        avail: width - padX * 2,
        est: title.width,
        owner,
      },
    ];
    if (lines.length) prims.push(...body.prims.map((p) => shift(p, x + padX, y + 10 + title.lines.length * 18 + 6)));
    return prims;
  };
  return { w: width, h, draw };
}

/** pill / terminal：单行胶囊（terminal 为实心）。 */
export function pillNode(node, { terminal = false, owner = node.id } = {}) {
  const t = tone(node.tone);
  const size = terminal ? SIZE.terminal : SIZE.pill;
  const lh = terminal ? 21 : 19;
  const padX = terminal ? 18 : 16;
  const padY = terminal ? 9 : 8;
  const maxAvail = node.width ?? 300;
  const wrapped = wrapMarkup(node.title, maxAvail, { size, lh });
  const w = Math.max(...wrapped.lines.map((l) => l.width)) + padX * 2 + 2;
  const h = wrapped.lines.length * lh + padY * 2;
  const draw = (x, y) => [
    {
      t: 'rect',
      x,
      y,
      w,
      h,
      rx: h / 2,
      fill: terminal ? t.strong : t.soft,
      stroke: terminal ? null : t.strong,
      sw: 1.2,
      shadow: terminal ? undefined : undefined,
    },
    {
      t: 'text',
      x: x + w / 2,
      y: y + padY,
      lines: wrapped.lines,
      lh,
      size,
      weight: 600,
      fill: terminal ? COLOR.white : t.text,
      anchor: 'middle',
      avail: maxAvail,
      est: wrapped.width,
      owner,
    },
  ];
  return { w, h, draw };
}

/** note：虚线便签。 */
export function noteNode(node, width, { owner = node.id } = {}) {
  const toneName = node.tone ?? 'amber';
  const t = tone(toneName);
  const padX = 12;
  const body = wrapBlock(node.lines?.length ? node.lines : [node.title], width - padX * 2, {
    size: SIZE.note,
    lh: SIZE.noteLh,
    owner,
    tone: toneName,
    fill: t.text,
  });
  const h = 10 + body.height + 10;
  const draw = (x, y) => [
    { t: 'rect', x, y, w: width, h, rx: 8, fill: t.soft, stroke: t.strong, sw: 1, dash: '4 3' },
    ...body.prims.map((p) => shift(p, x + padX, y + 10)),
  ];
  return { w: width, h, draw };
}

/** table：色带标题 + 行。 */
export function tableNode(node, width, { owner = node.id } = {}) {
  const t = tone(node.tone);
  const padX = 12;
  const title = wrapMarkup(node.title, width - padX * 2, { size: SIZE.nodeTitle, lh: 18 });
  const bandH = title.lines.length * 18 + 16;
  const rows = node.rows ?? [];
  const keyW = Math.max(
    70,
    Math.min(width * 0.42, Math.max(...rows.map((r) => measureMarkup(r.key, { size: SIZE.tableKey, mono: true })), 0) + 12),
  );
  const tagW = Math.max(0, ...rows.map((r) => (r.tag ? measureMarkup(r.tag, { size: 11 }) + 16 : 0)));
  const valueAvail = width - padX * 2 - keyW - tagW - 12;
  const rowLayout = rows.map((row) => ({
    row,
    value: row.value ? wrapMarkup(row.value, Math.max(40, valueAvail), { size: SIZE.tableValue, lh: 16 }) : null,
    height: Math.max(SIZE.tableRow, (row.value ? wrapMarkup(row.value, Math.max(40, valueAvail), { size: SIZE.tableValue, lh: 16 }).lines.length : 1) * 16 + 10),
  }));
  const bodyH = rowLayout.reduce((sum, r) => sum + r.height, 0);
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
        avail: width - padX * 2,
        est: title.width,
        owner,
      },
    ];
    let cy = y + bandH;
    rowLayout.forEach((item, index) => {
      const rowTone = item.row.tone ? tone(item.row.tone) : null;
      const isLast = index === rowLayout.length - 1;
      const fill = rowTone ? rowTone.soft : index % 2 === 1 ? COLOR.zebra : COLOR.white;
      if (isLast) prims.push(...bottomRoundedFill(x, cy, width, item.height, 10, fill));
      else prims.push({ t: 'rect', x, y: cy, w: width, h: item.height, fill });
      if (rowTone) prims.push({ t: 'rect', x, y: cy, w: 3, h: item.height, fill: rowTone.strong });
      prims.push({
        t: 'text',
        x: x + padX,
        y: cy + (item.height - 16) / 2,
        lines: [
          {
            runs: parseMarkup(item.row.key).map((run) => ({ ...run, code: true, bold: false })),
            width: measureMarkup(item.row.key, { size: SIZE.tableKey, mono: true }),
          },
        ],
        lh: 16,
        size: SIZE.tableKey,
        fill: rowTone ? rowTone.text : COLOR.title,
        cls: 'dg-mono',
        avail: keyW,
        est: measureMarkup(item.row.key, { size: SIZE.tableKey, mono: true }),
        owner,
      });
      if (item.value) {
        prims.push({
          t: 'text',
          x: x + padX + keyW,
          y: cy + (item.height - 16) / 2,
          lines: item.value.lines,
          lh: 15,
          size: SIZE.tableValue,
          fill: COLOR.value,
          avail: Math.max(40, valueAvail),
          est: item.value.width,
          owner,
        });
      }
      if (item.row.tag) {
        const tw = measureMarkup(item.row.tag, { size: 11 }) + 16;
        prims.push({
          t: 'rect',
          x: x + width - padX - tw,
          y: cy + item.height / 2 - 9,
          w: tw,
          h: 18,
          rx: 9,
          fill: rowTone ? rowTone.strong : COLOR.rail,
        });
        prims.push({
          t: 'text',
          x: x + width - padX - tw / 2,
          y: cy + item.height / 2 - 8,
          lines: [{ runs: parseMarkup(item.row.tag), width: measureMarkup(item.row.tag, { size: 11 }) }],
          lh: 16,
          size: 11,
          fill: COLOR.white,
          anchor: 'middle',
          avail: tw,
          est: measureMarkup(item.row.tag, { size: 11 }),
          owner,
        });
      }
      cy += item.height;
    });
    prims.push(outline(x, y, width, h, 10, t.strong, 1.4));
    return prims;
  };
  return { w: width, h, draw, bandH };
}

/** 依据 style 生成节点视觉（返回 {w,h,draw}）。 */
export function nodeVisual(node, owner = node.id) {
  const style = node.style ?? 'card';
  if (style === 'pill') return pillNode(node, { owner });
  if (style === 'terminal') return pillNode(node, { terminal: true, owner });
  if (style === 'soft') return softNode(node, node.width ?? 240, { owner });
  if (style === 'note') return noteNode(node, node.width ?? 220, { owner });
  if (style === 'table') return tableNode(node, node.width ?? 300, { owner });
  return cardNode(node, node.width ?? 260, { owner });
}

/** 图元整体平移（仅 rect / text / circle / line）。 */
export function shift(prim, dx, dy) {
  if (!dx && !dy) return prim;
  const copy = { ...prim };
  for (const key of ['x', 'x1', 'x2', 'cx']) if (copy[key] !== undefined) copy[key] += dx;
  for (const key of ['y', 'y1', 'y2', 'cy']) if (copy[key] !== undefined) copy[key] += dy;
  return copy;
}

export function shiftAll(prims, dx, dy) {
  return prims.map((p) => shift(p, dx, dy));
}

/** 连线标签：白底胶囊居中，返回测量结果。 */
export function edgeLabel(markup, maxWidth = 200) {
  const wrapped = wrapMarkup(markup, maxWidth, { size: SIZE.edgeLabel, lh: 16 });
  return { lines: wrapped.lines, width: wrapped.width, height: Math.max(20, wrapped.lines.length * 16 + 4) };
}

/** 按角半径构造圆角矩形 path（半径 0 即直角）。 */
export function roundRect(x, y, w, h, radii, extra = {}) {
  const r = typeof radii === 'number' ? { tl: radii, tr: radii, br: radii, bl: radii } : radii;
  const cap = (v) => Math.max(0, Math.min(v ?? 0, w / 2, h / 2));
  const tl = cap(r.tl);
  const tr = cap(r.tr);
  const br = cap(r.br);
  const bl = cap(r.bl);
  const arc = (r, px, py) => (r > 0 ? `A ${r} ${r} 0 0 1 ${px} ${py}` : `L ${px} ${py}`);
  const d =
    `M ${x + tl} ${y} H ${x + w - tr} ${arc(tr, x + w, y + tr)} ` +
    `V ${y + h - br} ${arc(br, x + w - br, y + h)} ` +
    `H ${x + bl} ${arc(bl, x, y + h - bl)} ` +
    `V ${y + tl} ${arc(tl, x + tl, y)} Z`;
  return { t: 'path', d, bbox: { x, y, w, h }, ...extra };
}
