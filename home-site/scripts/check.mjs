// 发布前看一遍：引用的文件都在，不从外面拿东西，标题字体不缺字，脚本能解析，没有试验页混进来。
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const root = join(here, '../public');
const bad = [];
const files = readdirSync(root, { recursive: true }).filter((f) => statSync(join(root, f)).isFile());
const read = (f) => readFileSync(join(root, f), 'utf8');
const KEEP = /^(index\.html|404\.html|robots\.txt|_headers|favicon\.svg|(og|poster|poster-tall)\.jpg|site\.css|(early|lacquer|main|page|rope|stage|title)\.js|fonts\/(zhuque\.woff2|OFL-(MaShanZheng|Zhuque)\.txt))$/;

for (const f of files) if (!KEEP.test(f)) bad.push(`${f} 不该发出去，或者忘了记进 check.mjs`);

const used = new Set(['index.html', '404.html', 'robots.txt', '_headers']);
for (const f of files.filter((f) => /\.(html|css|js)$/.test(f))) {
  const text = read(f);
  // 点过去的链接可以指到外面，页面自己要加载的东西不行
  const loads = f.endsWith('.html')
    ? [...text.matchAll(/<(?:script|img|link)\b[^>]*?\b(?:src|href)="([^"]+)"[^>]*>/g)].filter(([tag]) => !/rel="canonical"/.test(tag)).map((m) => m[1])
    : f.endsWith('.css') ? [...text.matchAll(/url\(([^)]+)\)/g)].map((m) => m[1]) : [...text.matchAll(/from '(\.[^']+)'/g)].map((m) => m[1].replace('./', '/'));
  if (f === 'index.html') loads.push(...[...text.matchAll(/content="https:\/\/longe\.io(\/[^"]+)"/g)].map((m) => m[1]));
  for (const url of loads) {
    if (!url.startsWith('/')) bad.push(`${f} 从外面加载：${url}`);
    else if (!existsSync(join(root, url))) bad.push(`${f} 引用的 ${url} 不在`);
    else used.add(url.slice(1));
  }
  if (f.endsWith('.js')) {
    try {
      execFileSync(process.execPath, ['--check', join(root, f)], { stdio: 'pipe' });
    } catch (e) {
      bad.push(`${f} 解析不过：${String(e.stderr).split('\n').slice(0, 4).join(' ')}`);
    }
  }
}
for (const f of files) if (!used.has(f) && !f.endsWith('.txt')) bad.push(`${f} 没有地方用到`);

const chars = new Set(readFileSync(join(here, 'zhuque-chars.txt'), 'utf8'));
const lack = new Set(files.filter((f) => /\.(html|js)$/.test(f)).flatMap((f) => [...read(f)]).filter((c) => /\p{Script=Han}/u.test(c) && !chars.has(c)));
if (lack.size) bad.push(`标题字体里没有：${[...lack].join('')}，重跑 scripts/subset-fonts.sh`);

if (bad.length) {
  console.error(bad.map((b) => `✗ ${b}`).join('\n'));
  process.exit(1);
}
const kb = (list) => Math.round(list.reduce((n, f) => n + statSync(join(root, f)).size, 0) / 1024);
console.log(`检查通过。首次打开要下 ${kb(files.filter((f) => !/(jpg|txt|404\.html|_headers)$/.test(f)))} KB（没压缩），共 ${files.length} 个文件。`);
