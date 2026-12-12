#!/usr/bin/env node
// 图示生成器 CLI：规格 → 自带动效的 SVG。
//   node scripts/diagrams/build.mjs                 渲染全部规格
//   node scripts/diagrams/build.mjs --only <图 ID>   只渲染一张
//   node scripts/diagrams/build.mjs --check         只校验（规格 + 几何 + 生成物 + 引用），不写盘
//
// 规格有两个来源（见 lib/specs.mjs）：站点自己的 diagrams/specs/，
// 和语义包里的 <模块>/specs/*.diagram.json（语义包目录由 site.config.json 的 semantics.dir 指定）。

import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { loadSiteConfig } from '../lib/site-config.mjs';
import { stripSymbolMarkers } from '../lib/symbols.mjs';

import { checkDoc } from './lib/check.mjs';
import { listSpecs } from './lib/specs.mjs';
import { formatIssue, isValidName, validateSpec } from './lib/validate.mjs';

import { render as renderFlow } from './kinds/flow.mjs';
import { render as renderSteps } from './kinds/steps.mjs';
import { render as renderLayers } from './kinds/layers.mjs';
import { render as renderTree } from './kinds/tree.mjs';
import { render as renderMatrix } from './kinds/matrix.mjs';
import { render as renderSequence } from './kinds/sequence.mjs';

const HERE = dirname(fileURLToPath(import.meta.url));
export const SITE_ROOT = resolve(HERE, '../..');
const SPECS_DIR = join(SITE_ROOT, 'diagrams/specs');
const OUT_DIR = join(SITE_ROOT, 'public/assets/diagrams');
const CONTENT_DIR = join(SITE_ROOT, 'content');

const RENDERERS = {
  flow: renderFlow,
  steps: renderSteps,
  layers: renderLayers,
  tree: renderTree,
  matrix: renderMatrix,
  sequence: renderSequence,
};

function parseArgs(argv) {
  const args = { only: null, check: false, quiet: false, help: false };
  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    if (arg === '--check') args.check = true;
    else if (arg === '--quiet') args.quiet = true;
    else if (arg === '--help' || arg === '-h') args.help = true;
    else if (arg === '--only') args.only = argv[++i] ?? '';
    else if (arg.startsWith('--only=')) args.only = arg.slice('--only='.length);
    else throw new Error(`未知参数 ${arg}`);
  }
  return args;
}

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

let cachedConfig = null;
function siteConfig() {
  cachedConfig ??= loadSiteConfig(SITE_ROOT);
  return cachedConfig;
}

/** 语义包目录（绝对路径）；配置里写的是相对站点根的路径。 */
function semanticsDir() {
  return resolve(SITE_ROOT, siteConfig().semantics.dir);
}

/** 全部规格与位置不对的规格文件：{ specs, misplaced }。 */
export function discoverSpecs() {
  return listSpecs({ siteRoot: SITE_ROOT, semanticsDir: semanticsDir() });
}

export function loadSpecs({ only = null } = {}) {
  const { specs } = discoverSpecs();
  return only ? specs.filter((spec) => spec.id === only) : specs;
}

function collectReferences() {
  const refs = new Map();
  const files = walk(CONTENT_DIR).filter((file) => file.endsWith('.md'));
  for (const file of files) {
    const text = readFileSync(file, 'utf8');
    const re = /!\[([^\]]*)\]\(assets\/diagrams\/([a-z0-9-]+)\.svg(?:\s+"([^"]*)")?\)/g;
    let match;
    while ((match = re.exec(text)) !== null) {
      const rel = relative(SITE_ROOT, file).split('\\').join('/');
      refs.set(match[2], { alt: match[1], file: rel });
    }
    const loose = /assets\/diagrams\/([a-z0-9-]+)\.svg/g;
    while ((match = loose.exec(text)) !== null) {
      if (!refs.has(match[1])) {
        refs.set(match[1], { alt: null, file: relative(SITE_ROOT, file).split('\\').join('/') });
      }
    }
  }
  return refs;
}

async function buildOne(spec) {
  const errors = [];
  const warnings = [];
  const push = (list, prefix) => {
    for (const issue of list) {
      const text = formatIssue(issue);
      (prefix ? warnings : errors).push(text);
    }
  };

  let raw;
  try {
    raw = JSON.parse(readFileSync(spec.file, 'utf8'));
  } catch (error) {
    errors.push(`${spec.relFile}: JSON 解析失败：${error.message}`);
    return { spec, errors, warnings, svg: null };
  }

  // 规格里的代码符号标记（`sym:Foo`）只给符号核对脚本看，画图前去掉前缀。
  raw = stripSymbolMarkers(raw, siteConfig().symbols.marker);

  const result = validateSpec(raw, { file: spec.relFile, id: spec.id });
  push(result.errors, false);
  push(result.warnings, true);
  if (result.errors.length) return { spec, errors, warnings, svg: null };

  if (!isValidName(spec.name)) errors.push(`${spec.relFile}: 图名必须是 kebab-case（^[a-z0-9]+(-[a-z0-9]+)*$）`);
  if (!isValidName(spec.scope)) {
    errors.push(`${spec.relFile}: 规格所在的${spec.source === 'semantics' ? '模块' : '集合'}目录名必须是 kebab-case（它是图 ID 的前半段）`);
  }

  let doc;
  try {
    doc = await RENDERERS[raw.kind](raw, { id: spec.id, spec, file: spec.relFile });
  } catch (error) {
    errors.push(`${spec.relFile}: 渲染失败：${error.message}`);
    return { spec, errors, warnings, svg: null };
  }

  const geo = checkDoc(doc);
  for (const issue of geo.errors) errors.push(`${spec.relFile}: ${issue.message}`);
  for (const issue of geo.warnings) warnings.push(`${spec.relFile}: ${issue.message}`);

  const svg = doc.toSvg();
  return { spec, errors, warnings, svg, doc, raw };
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  if (args.help) {
    console.log('用法：node scripts/diagrams/build.mjs [--only <图 ID>] [--check]');
    return 0;
  }

  const { specs: allSpecs, misplaced } = discoverSpecs();
  const specs = args.only ? allSpecs.filter((spec) => spec.id === args.only) : allSpecs;
  if (args.only && !specs.length) {
    console.error(`没有找到图 ${args.only}`);
    return 1;
  }

  const refs = collectReferences();
  let errorCount = 0;
  let warningCount = 0;
  const lines = [];

  for (const file of misplaced) {
    console.error(`error ${file}: 语义包里的图示规格必须放在 <模块>/specs/<名字>.diagram.json`);
    errorCount += 1;
  }

  // 两个来源的规格可能撞出同一个图 ID（模块和集合同名时）。
  const firstById = new Map();
  for (const spec of allSpecs) {
    const first = firstById.get(spec.id);
    if (first) {
      console.error(`error ${spec.relFile}: 图 ID ${spec.id} 与 ${first.relFile} 重复，改其中一个的文件名`);
      errorCount += 1;
    } else {
      firstById.set(spec.id, spec);
    }
  }

  for (const spec of specs) {
    const { errors, warnings, svg, doc, raw } = await buildOne(spec);
    for (const warning of warnings) {
      console.warn(`warn  ${warning}`);
      warningCount += 1;
    }
    if (errors.length) {
      for (const error of errors) console.error(`error ${error}`);
      errorCount += errors.length;
      lines.push(`✗ ${spec.id}`);
      continue;
    }

    const target = join(OUT_DIR, `${spec.id}.svg`);
    if (args.check) {
      if (!existsSync(target)) {
        console.error(`error ${spec.relFile}: 缺少生成物 public/assets/diagrams/${spec.id}.svg（运行 npm run diagrams）`);
        errorCount += 1;
        lines.push(`✗ ${spec.id}`);
        continue;
      }
      const existing = readFileSync(target, 'utf8');
      if (existing !== svg) {
        const hint = diffHint(existing, svg);
        console.error(`error ${spec.relFile}: 生成物与规格不一致（${hint}），请运行 npm run diagrams 重新生成`);
        errorCount += 1;
        lines.push(`✗ ${spec.id}`);
        continue;
      }
      lines.push(`✓ ${spec.id} ${doc.width}×${doc.height}（与提交物一致）`);
    } else {
      mkdirSync(OUT_DIR, { recursive: true });
      writeFileSync(target, svg, 'utf8');
      lines.push(`✓ ${spec.id} ${doc.width}×${doc.height}`);
    }

    const ref = refs.get(spec.id);
    if (!ref) {
      console.warn(`warn  ${spec.relFile}: 没有被任何正文引用（content/**/*.md 里没有 assets/diagrams/${spec.id}.svg）`);
      warningCount += 1;
    } else if (ref.alt !== null && raw.alt && ref.alt.trim() !== raw.alt.trim()) {
      console.warn(`warn  ${ref.file}: 图片 alt 与规格 alt 不一致`);
      warningCount += 1;
    }
  }

  // 正文引用必须有规格。
  const allIds = new Set(allSpecs.map((spec) => spec.id));
  for (const [id, ref] of refs) {
    if (allIds.has(id)) continue;
    console.error(
      `error ${ref.file}: 引用了不存在的图示 assets/diagrams/${id}.svg` +
        `（规格放 diagrams/specs/<集合>/<名字>.json，或语义包的 <模块>/specs/<名字>.diagram.json）`,
    );
    errorCount += 1;
  }

  // 生成物目录里没有规格的孤儿文件。
  if (existsSync(OUT_DIR)) {
    const known = new Set(allSpecs.map((spec) => `${spec.id}.svg`));
    for (const file of readdirSync(OUT_DIR).sort()) {
      if (file.endsWith('.svg') && !known.has(file)) {
        console.warn(`warn  public/assets/diagrams/${file}: 没有对应规格`);
        warningCount += 1;
      }
    }
  }

  if (!args.quiet && lines.length) console.log(lines.join('\n'));
  console.log(`\n${args.check ? '校验' : '渲染'}完成：${specs.length} 张图，${errorCount} 个错误，${warningCount} 个告警`);
  return errorCount > 0 ? 1 : 0;
}

function diffHint(a, b) {
  const la = a.split('\n');
  const lb = b.split('\n');
  for (let i = 0; i < Math.max(la.length, lb.length); i += 1) {
    if (la[i] !== lb[i]) return `第 ${i + 1} 行起不同`;
  }
  return '字节不同';
}

const isEntry = process.argv[1] && resolve(process.argv[1]) === resolve(fileURLToPath(import.meta.url));
if (isEntry) {
  main()
    .then((code) => process.exit(code))
    .catch((error) => {
      console.error(error.message ?? error);
      process.exit(1);
    });
}

export { buildOne, main, OUT_DIR, SPECS_DIR, CONTENT_DIR };
