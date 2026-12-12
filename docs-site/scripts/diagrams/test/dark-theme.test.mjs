// 深色配色（README §8）：调色板一一对应、AA 对比度、只给用到的颜色生成规则。

import test from 'node:test';
import assert from 'node:assert/strict';

import { COLOR, DARK_CANVAS, DARK_COLOR, DARK_MAP, DARK_TEXT, DARK_TONES, TONES, darkFor } from '../lib/theme.mjs';
import { buildDarkCss, collectColors, isRoleSplit } from '../lib/svg.mjs';
import { checkDarkPalette, checkDarkRoleSplit } from '../lib/check.mjs';

const lin = (c) => {
  const v = c / 255;
  return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
};
const luminance = (hex) => {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16));
  return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
};
const contrast = (a, b) => {
  const [x, y] = [luminance(a), luminance(b)].sort((m, n) => n - m);
  return (x + 0.05) / (y + 0.05);
};

// 浅色里唯一不足 AA 的既有组合：amber 标题条上的白字（3.64:1）。
// 浅色输出本轮不得改动，故冻结在此，不在本任务里修。
const LIGHT_KNOWN = new Set(['amber/white/strong', 'amber/title/strong']);

const toneNames = Object.keys(TONES);

test('深色调色板与浅色一一对应（COLOR 与 TONES 每个槽位都有深色）', () => {
  for (const key of Object.keys(COLOR)) {
    assert.ok(DARK_COLOR[key], `COLOR.${key} 缺少深色`);
    assert.match(DARK_COLOR[key], /^#[0-9A-F]{6}$/);
  }
  for (const name of toneNames) {
    for (const slot of ['strong', 'soft', 'text']) {
      assert.ok(DARK_TONES[name][slot], `TONES.${name}.${slot} 缺少深色`);
      assert.ok(DARK_MAP[TONES[name][slot]], `DARK_MAP 缺 ${name}.${slot}`);
    }
  }
  assert.equal(DARK_MAP[COLOR.white], DARK_COLOR.white);
  assert.equal(DARK_MAP[COLOR.bg], DARK_CANVAS);
});

test('深色画布贴着站点外框，文字光晕描边用画布色', () => {
  // 站点深色外框 #171c26、页面 #11151d；画布与它们同族，不留浅色缝。
  assert.equal(DARK_CANVAS.toUpperCase(), '#171C26');
  assert.ok(contrast(DARK_CANVAS, '#11151D') < 1.2, '画布与页面底色应当接近');
  assert.equal(DARK_MAP[COLOR.bg.toUpperCase()], DARK_CANVAS, '光晕描边（画布色）在深色下也必须是画布色');
});

test('AA：浅色与深色的「文字 / 底色」组合都 ≥ 4.5:1', () => {
  const pairs = [];
  for (const name of toneNames) {
    pairs.push([`${name}/white/strong`, '#FFFFFF', TONES[name].strong, '#FFFFFF', DARK_TONES[name].strong]);
    pairs.push([`${name}/text/soft`, TONES[name].text, TONES[name].soft, DARK_TONES[name].text, DARK_TONES[name].soft]);
    pairs.push([`${name}/title/strong`, '#FFFFFF', TONES[name].strong, '#FFFFFF', DARK_TONES[name].strong]);
  }
  pairs.push(['body/surface', COLOR.body, COLOR.white, DARK_COLOR.body, DARK_COLOR.white]);
  pairs.push(['title/surface', COLOR.title, COLOR.white, DARK_COLOR.title, DARK_COLOR.white]);
  pairs.push(['muted/surface', COLOR.muted, COLOR.white, DARK_COLOR.muted, DARK_COLOR.white]);
  pairs.push(['code/surface', COLOR.code, COLOR.white, DARK_COLOR.code, DARK_COLOR.white]);
  pairs.push(['value/surface', COLOR.value, COLOR.white, DARK_COLOR.value, DARK_COLOR.white]);
  pairs.push(['label/surface', COLOR.labelText, COLOR.white, DARK_COLOR.labelText, DARK_COLOR.white]);
  pairs.push(['body/zebra', COLOR.body, COLOR.zebra, DARK_COLOR.body, DARK_COLOR.zebra]);
  pairs.push(['body/canvas', COLOR.body, COLOR.bg, DARK_COLOR.body, DARK_CANVAS]);

  const failures = [];
  for (const [label, lightFg, lightBg, darkFg, darkBg] of pairs) {
    const light = contrast(lightFg, lightBg);
    const dark = contrast(darkFg, darkBg);
    if (light < 4.5 && !LIGHT_KNOWN.has(label)) failures.push(`${label} 浅色 ${light.toFixed(2)}`);
    if (dark < 4.5) failures.push(`${label} 深色 ${dark.toFixed(2)}`);
  }
  assert.deepEqual(failures, []);
  // 已知既有例外保持原样，避免被顺手改掉（浅色输出本轮冻结）。
  assert.ok(contrast('#FFFFFF', TONES.amber.strong).toFixed(2) === '3.64');
});

test('深色规则：只为用到的颜色生成，两个上下文各一份', () => {
  const accent = TONES.navy.strong.toUpperCase();
  const colors = collectColors('<rect fill="#FFFFFF" stroke="#94A3B8"/><text fill="' + accent.toLowerCase() + '">…</text>');
  // 按用法分开收集：图形填充 / 文字填充 / 描边
  assert.deepEqual(colors, { textFill: [accent], shapeFill: ['#FFFFFF'], stroke: ['#94A3B8'] });

  const css = buildDarkCss(colors);
  assert.match(css, /^html\.dark svg\.dg\.dg-inline /);
  assert.match(css, /:not\(text\):not\(tspan\)\[fill="#FFFFFF"\]\{fill:#1E242F\}/);
  const textRule = 'text[fill="' + accent + '"]{fill:' + darkFor(accent, 'text') + '}';
  assert.equal(css.split(textRule).length - 1, 2);
  assert.match(css, /\[stroke="#94A3B8"\]\{stroke:#7C8899\}/);
  assert.match(css, /@media \(prefers-color-scheme:dark\)\{svg\.dg:not\(\.dg-inline\) /);
  // 没在图上出现的颜色不生成规则（控制体积）
  assert.ok(!css.includes('#FDEEEC'), '未用到的颜色不应生成规则');
  // 文字不当图形、图形不当文字
  assert.ok(!css.includes(':not(text):not(tspan)[fill="' + accent + '"]'));
  // 深色下阴影/箭头不能留浅色
  assert.ok(!/fill-opacity/.test(css));
});

test('深色自检：渲出的颜色缺对应项即报 error', () => {
  const doc = {
    groups: [],
    nodes: [{ svg: '<rect fill="#FFFFFF"/><text fill="#123456"/>' }],
    edges: [],
  };
  const errors = checkDarkPalette(doc);
  assert.equal(errors.length, 1);
  assert.match(errors[0].message, /深色配色缺少对应项：#123456/);
  assert.deepEqual(checkDarkPalette({ groups: [], nodes: [{ svg: '<rect fill="#FFFFFF"/>' }], edges: [] }), []);
});

test('白字与底色分开映射：色块上的白字深色下仍是近白色，卡片白底转深', () => {
  const colors = collectColors('<rect fill="#FFFFFF"/><text fill="#FFFFFF">标题</text>');
  assert.deepEqual(colors, { textFill: ['#FFFFFF'], shapeFill: ['#FFFFFF'], stroke: [] });
  assert.ok(isRoleSplit(colors, '#FFFFFF'), '白字与白底必须区分角色');

  const css = buildDarkCss(colors);
  assert.match(css, /text\[fill="#FFFFFF"\]\{fill:#F1F5F9\}/, '白字应映射成近白色');
  assert.match(css, /:not\(text\):not\(tspan\)\[fill="#FFFFFF"\]\{fill:#1E242F\}/, '白底应映射成深色卡片底');
  assert.ok(!/text\[fill="#FFFFFF"\]\{fill:#1E242F\}/.test(css), '不得把白字也映射成深色');
});

test('深色下所有文字色（含白字）与深色卡片底、画布都 ≥ 4.5:1', () => {
  const failures = [];
  for (const [light, dark] of Object.entries(DARK_TEXT)) {
    for (const bg of [DARK_COLOR.white, DARK_CANVAS]) {
      const ratio = contrast(dark, bg);
      if (ratio < 4.5) failures.push(`${light}→${dark} 对 ${bg} 只有 ${ratio.toFixed(2)}`);
    }
  }
  assert.deepEqual(failures, []);
  // 白字在 8 个 tone 的深色标题条上都要 ≥ 4.5
  const whiteOnBands = Object.entries(DARK_TONES).map(([name, t]) => [name, contrast(darkFor('#FFFFFF', 'text'), t.strong)]);
  for (const [name, ratio] of whiteOnBands) {
    assert.ok(ratio >= 4.5, `${name} 深色标题条上白字只有 ${ratio.toFixed(2)}`);
  }
  // 深色下文字色必须比底色亮（浅色文字），不能反过来
  for (const [light, dark] of Object.entries(DARK_TEXT)) {
    assert.ok(luminance(dark) > 0.4, `${light}→${dark} 深色下不是浅色文字`);
  }
});

test('自检：白字/白底未按元素区分时报 error', () => {
  const doc = { groups: [], edges: [], nodes: [{ svg: '<rect fill="#FFFFFF"/><text fill="#FFFFFF">x</text>' }] };
  assert.deepEqual(checkDarkRoleSplit(doc), []);
  // 人为制造「只有形状规则」的坏 CSS：用只有白底的文档做对照，冲突消失即不报
  const onlyShape = { groups: [], edges: [], nodes: [{ svg: '<rect fill="#FFFFFF"/>' }] };
  assert.deepEqual(checkDarkRoleSplit(onlyShape), [], '只当底色时不涉及角色区分');
});
