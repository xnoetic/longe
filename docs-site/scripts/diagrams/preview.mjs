#!/usr/bin/env node
// 预览：把 public/assets/diagrams/*.svg 平铺成一张白底页面（生成到 .diagram-preview/，不入库）。

import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const SITE_ROOT = resolve(HERE, '../..');
const SVG_DIR = join(SITE_ROOT, 'public/assets/diagrams');
const OUT_DIR = join(SITE_ROOT, '.diagram-preview');

function readViewBox(file) {
  const text = readFileSync(file, 'utf8');
  const box = /viewBox="([^"]+)"/.exec(text);
  const title = /<title[^>]*>([\s\S]*?)<\/title>/.exec(text);
  const match = box ? box[1].split(/\s+/).map(Number) : [0, 0, 0, 0];
  return {
    width: match[2] || 0,
    height: match[3] || 0,
    title: title ? title[1].replace(/&amp;/g, '&').replace(/&lt;/g, '<').slice(0, 80) : '',
  };
}

function main() {
  if (!existsSync(SVG_DIR)) {
    console.error(`没有找到 ${SVG_DIR}，先运行 npm run diagrams`);
    return 1;
  }
  const files = readdirSync(SVG_DIR)
    .filter((file) => file.endsWith('.svg'))
    .sort();

  const cards = files
    .map((file) => {
      const info = readViewBox(join(SVG_DIR, file));
      const id = file.replace(/\.svg$/, '');
      // 内联，才能跟 <html class="dark"> 一起切深色（README §8 的站点路径）。
      const svg = readFileSync(join(SVG_DIR, file), 'utf8')
        .trim()
        .replace(/class="dg /, 'class="dg dg-inline ');
      return (
        `<figure class="card">` +
        `<figcaption><strong>${id}</strong><span>${info.width}×${info.height}</span></figcaption>` +
        `<div class="shot" style="max-width:${info.width}px">${svg}</div>` +
        `</figure>`
      );
    })
    .join('\n');

  const html = `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<title>图示预览（${files.length}）</title>
<style>
  :root { color-scheme: light; }
  html.dark { color-scheme: dark; }
  body { margin: 0; padding: 24px; background: #ffffff; color: #0f172a;
         font: 14px/1.5 "PingFang SC","Hiragino Sans GB","Microsoft YaHei",system-ui,sans-serif; }
  h1 { font-size: 16px; margin: 0 0 16px; }
  .grid { display: flex; flex-wrap: wrap; gap: 24px; align-items: flex-start; }
  .card { margin: 0; padding: 12px; border: 1px solid #e2e8f0; border-radius: 12px; background: #fff; }
  .shot svg { display: block; width: 100%; height: auto; }
  html.dark body { background: #11151d; color: #e8edf4; }
  html.dark .card { background: #171c26; border-color: #2c3542; }
  html.dark figcaption { color: #9aa6b5; }
  html.dark figcaption strong { color: #e8edf4; }
  .switch { display: inline-flex; align-items: center; gap: 6px; font-size: 13px; margin-left: 16px; }
  figcaption { display: flex; justify-content: space-between; gap: 16px; font-size: 12px; color: #475569; margin-bottom: 8px; }
  figcaption strong { color: #0f172a; font-family: ui-monospace, Menlo, monospace; font-weight: 600; }
  img { display: block; max-width: 780px; height: auto; }
</style>
</head>
<body>
<h1>图示预览 · ${files.length} 张（按图 ID 排序）
  <label class="switch"><input type="checkbox" id="theme">深色</label></h1>
<script>
  const box = document.getElementById('theme');
  const apply = (dark) => document.documentElement.classList.toggle('dark', dark);
  box.addEventListener('change', () => apply(box.checked));
  apply(matchMedia('(prefers-color-scheme: dark)').matches);
</script>
<div class="grid">
${cards}
</div>
</body>
</html>
`;

  mkdirSync(OUT_DIR, { recursive: true });
  const target = join(OUT_DIR, 'index.html');
  writeFileSync(target, html, 'utf8');
  console.log(`已生成 ${target}（${files.length} 张图）`);
  return 0;
}

process.exit(main());
