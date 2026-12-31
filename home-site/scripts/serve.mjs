// 本机预览：照 public/_headers 发响应头，和线上一样，内容安全策略写错了在这里就看得出来。
import { createServer } from 'node:http';
import { readFileSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../public', import.meta.url));
const port = Number(process.argv[2] ?? 4321);
const TYPE = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.svg': 'image/svg+xml', '.jpg': 'image/jpeg', '.woff2': 'font/woff2', '.txt': 'text/plain; charset=utf-8' };

function headers(path) {
  const out = {};
  let on = false;
  for (const line of readFileSync(join(root, '_headers'), 'utf8').split('\n')) {
    if (/^\S/.test(line)) on = new RegExp(`^${line.trim().replaceAll('.', '\\.').replaceAll('*', '.*')}$`).test(path);
    else if (on && line.trim()) out[line.slice(0, line.indexOf(':')).trim()] = line.slice(line.indexOf(':') + 1).trim();
  }
  return { ...out, 'Cache-Control': 'no-store' };
}

createServer(async (req, res) => {
  const path = normalize(decodeURIComponent(new URL(req.url, 'http://x').pathname));
  const file = path.endsWith('/') ? `${path}index.html` : path;
  try {
    if (file === '/_headers') throw 0;
    const body = await readFile(/^\/poster\.(html|js)$/.test(file) ? join(root, '../scripts', file) : join(root, file));
    res.writeHead(200, { ...headers(path), 'Content-Type': TYPE[extname(file)] ?? 'application/octet-stream' }).end(body);
  } catch {
    res.writeHead(404, { ...headers(path), 'Content-Type': TYPE['.html'] }).end(await readFile(join(root, '404.html')));
  }
}).listen(port, '127.0.0.1', () => console.log(`http://127.0.0.1:${port}/`));
