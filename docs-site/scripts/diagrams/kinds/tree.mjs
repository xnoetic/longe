// tree：目录树 / 分级清单（肘形连线 + 说明列 + 奇偶行底色）。

import { COLOR, MARGIN, SIZE, tone } from '../lib/theme.mjs';
import { Doc } from '../lib/svg.mjs';
import { waveStep } from '../lib/anim.mjs';
import { wrapMarkup } from '../lib/text.mjs';
import { roundedPath } from '../lib/svg.mjs';
import { canvasTitle } from './title.mjs';

const INDENT = 26;
const ROW_PAD = 6;

function flatten(node, level, out) {
  out.push({ node, level });
  for (const child of node.children ?? []) flatten(child, level + 1, out);
}

function folderIcon(x, y, color) {
  const w = 14;
  const h = 12;
  return {
    t: 'path',
    bbox: { x, y, w, h: 12 },
    d:
      `M ${x} ${y + 3} V ${y + h} H ${x + w} V ${y + 2} H ${x + 5.5} L ${x + 4} ${y} H ${x + 1.5} ` +
      `Z`,
    fill: color,
    opacity: 0.85,
  };
}

function fileIcon(x, y, color) {
  return {
    t: 'path',
    bbox: { x, y, w: 13, h: 13 },
    d: `M ${x + 1} ${y} H ${x + 10} L ${x + 13} ${y + 3} V ${y + 13} H ${x + 1} Z`,
    fill: COLOR.white,
    stroke: color,
    sw: 1.2,
  };
}

export function render(spec, meta) {
  const W = spec.width ?? 760;
  const M = MARGIN;
  const contentW = W - M * 2;
  const top = M + (spec.title ? 32 : 0);

  const rows = [];
  flatten(spec.root, 0, rows);

  const noteX = M + Math.round(contentW * 0.45);
  const noteAvail = W - M - noteX;
  const nameX = (level) => M + level * INDENT + 26;

  let y = top;
  for (const [index, row] of rows.entries()) {
    const mono = row.node.mono !== false;
    const avail = Math.max(60, noteX - nameX(row.level) - 14);
    const name = wrapMarkup(row.node.name, avail, { size: SIZE.body });
    const note = row.node.note ? wrapMarkup(row.node.note, noteAvail, { size: 12, lh: 19 }) : { lines: [], width: 0 };
    row.index = index;
    row.y = y;
    row.h = Math.max(30, Math.max(name.lines.length, note.lines.length) * 19 + ROW_PAD * 2);
    row.name = name;
    row.note = note;
    row.mono = mono;
    row.avail = avail;
    y += row.h;
  }

  const height = Math.round(y + M - ROW_PAD);
  const doc = new Doc({ id: meta.id, kind: 'tree', alt: spec.alt, title: spec.title, width: W, height });
  if (spec.title) doc.setChrome(canvasTitle(spec.title, W));

  const step = waveStep(rows.length);
  const delayOf = (index) => Math.round(index * step);

  const parentOf = new Map();
  const walkParents = (node, parent) => {
    for (const child of node.children ?? []) {
      parentOf.set(child, node);
      walkParents(child, node);
    }
  };
  walkParents(spec.root, null);

  const rowOf = new Map(rows.map((row) => [row.node, row]));

  for (const row of rows) {
    const t = tone(row.node.tone ?? 'navy');
    const prims = [];
    if (row.index % 2 === 1) {
      prims.push({ t: 'rect', x: M, y: row.y, w: contentW, h: row.h, fill: COLOR.zebra });
    }

    // 肘形连线
    const parent = parentOf.get(row.node);
    if (parent) {
      const prow = rowOf.get(parent);
      const px = M + prow.level * INDENT + 13;
      const childX = M + row.level * INDENT + 6;
      const cy = row.y + row.h / 2;
      prims.push({
        t: 'path',
        d: roundedPath(
          [
            { x: px, y: prow.y + prow.h - 1 },
            { x: px, y: cy },
            { x: childX, y: cy },
          ],
          6,
        ),
        fill: 'none',
        stroke: COLOR.rail,
        sw: 1.5,
        outside: true,
      });
    }

    const iconKind = row.node.icon ?? (row.node.children?.length || row.node.name.endsWith('/') ? 'folder' : 'file');
    const iconX = M + row.level * INDENT + 6;
    if (iconKind === 'folder') prims.push(folderIcon(iconX, row.y + row.h / 2 - 6, t.strong));
    else if (iconKind === 'file') prims.push(fileIcon(iconX, row.y + row.h / 2 - 6.5, t.strong));

    prims.push({
      t: 'text',
      x: nameX(row.level),
      y: row.y + (row.h - row.name.lines.length * 19) / 2,
      lines: row.name.lines,
      lh: 19,
      size: row.mono ? 12.5 : 13,
      weight: 600,
      fill: t.text,
      cls: row.mono ? 'dg-mono' : null,
      avail: row.avail,
      est: row.name.width,
      owner: `r${row.index}`,
    });

    if (row.note.lines.length) {
      prims.push({
        t: 'text',
        x: noteX,
        y: row.y + (row.h - row.note.lines.length * 19) / 2,
        lines: row.note.lines,
        lh: 19,
        size: 12,
        fill: COLOR.value,
        avail: noteAvail,
        est: row.note.width,
        owner: `r${row.index}`,
      });
    }

    doc.addNode({ id: `r${row.index}`, delay: delayOf(row.index), prims });
    doc.geo.boxes.push({ id: `r${row.index}`, x: M, y: row.y, w: contentW, h: row.h, container: 'root' });
  }

  return doc;
}
