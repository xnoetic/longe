// 画布内标题（spec.title）：左侧 4×16 tone 竖条 + 15px/600 标题。

import { COLOR, MARGIN, SIZE, tone } from '../lib/theme.mjs';
import { wrapMarkup } from '../lib/text.mjs';

export const TITLE_SPACE = 32;

export function canvasTitle(title, width, toneName = 'navy') {
  const avail = width - MARGIN * 2 - 16;
  const wrapped = wrapMarkup(title, avail, { size: SIZE.canvasTitle, lh: 22 });
  return [
    { t: 'rect', x: MARGIN, y: 26, w: 4, h: 16, rx: 2, fill: tone(toneName).strong },
    {
      t: 'text',
      x: MARGIN + 12,
      y: 22,
      lines: wrapped.lines,
      lh: 22,
      size: SIZE.canvasTitle,
      weight: 600,
      fill: COLOR.title,
      avail,
      est: wrapped.width,
    },
  ];
}
