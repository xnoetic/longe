// 规格文件从哪里来（README §1）。两个来源：
//   diagrams/specs/<集合>/<名字>.json                站点自己的图，图 ID = <集合>-<名字>
//   <语义包目录>/<模块>/specs/<名字>.diagram.json     语义包里的图，图 ID = <模块>-<名字>
// 语义包的 specs/ 里还有别的机器可读规格（决策表、验收数据），所以图示规格用后缀区分。

import { existsSync, readdirSync } from 'node:fs';
import { join, relative, sep } from 'node:path';

export const SEMANTIC_SPEC_SUFFIX = '.diagram.json';

function walk(dir) {
  if (!existsSync(dir)) return [];
  const out = [];
  for (const entry of readdirSync(dir, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1))) {
    const full = join(dir, entry.name);
    if (entry.isDirectory()) out.push(...walk(full));
    else out.push(full);
  }
  return out;
}

const posix = (file) => file.split(sep).join('/');

/**
 * 列出全部图示规格。
 * 返回 { specs, misplaced }：misplaced 是语义包目录里后缀对、位置不对的文件，
 * 调用方要把它们报成错误，不能悄悄跳过。
 */
export function listSpecs({ siteRoot, semanticsDir = null }) {
  const specs = [];
  const misplaced = [];

  const localDir = join(siteRoot, 'diagrams/specs');
  for (const file of walk(localDir)) {
    if (!file.endsWith('.json')) continue;
    const parts = posix(relative(localDir, file)).split('/');
    if (parts.length !== 2) continue; // 只接受 <集合>/<名字>.json
    const [scope, filename] = parts;
    const name = filename.replace(/\.json$/, '');
    specs.push({ file, relFile: posix(relative(siteRoot, file)), source: 'site', scope, name, id: `${scope}-${name}` });
  }

  if (semanticsDir) {
    for (const file of walk(semanticsDir)) {
      if (!file.endsWith(SEMANTIC_SPEC_SUFFIX)) continue;
      const relFile = posix(relative(siteRoot, file));
      const parts = posix(relative(semanticsDir, file)).split('/');
      if (parts.length !== 3 || parts[1] !== 'specs') {
        misplaced.push(relFile);
        continue;
      }
      const scope = parts[0];
      const name = parts[2].slice(0, -SEMANTIC_SPEC_SUFFIX.length);
      specs.push({ file, relFile, source: 'semantics', scope, name, id: `${scope}-${name}` });
    }
  }

  return { specs, misplaced };
}
