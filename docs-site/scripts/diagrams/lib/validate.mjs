// 规格逐字段校验：错误带文件与 JSON 路径（README §9）。

import { TONE_NAMES } from './theme.mjs';
import { findBoxChars } from './text.mjs';

export const KINDS = ['flow', 'steps', 'layers', 'tree', 'matrix', 'sequence'];
const ID_RE = /^[a-z0-9][a-z0-9-]*$/;
const NAME_RE = /^[a-z0-9]+(-[a-z0-9]+)*$/;
const STYLES = ['card', 'soft', 'pill', 'terminal', 'note', 'table'];
const FLOW_EDGE_STYLES = ['solid', 'dashed'];
const ARROWS = ['end', 'both', 'none'];

export function isValidId(value) {
  return typeof value === 'string' && ID_RE.test(value);
}

export function isValidName(value) {
  return typeof value === 'string' && NAME_RE.test(value);
}

function isPlainObject(value) {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function validateSpec(spec, { file = 'spec.json', id = '' } = {}) {
  const errors = [];
  const warnings = [];
  const fail = (path, message) => errors.push({ file, path, message });
  const warn = (path, message) => warnings.push({ file, path, message });

  if (!isPlainObject(spec)) {
    fail('/', '规格必须是 JSON 对象');
    return { errors, warnings };
  }

  const allowedTop = {
    flow: ['kind', 'alt', 'title', 'width', 'direction', 'nodes', 'groups', 'edges'],
    steps: ['kind', 'alt', 'title', 'width', 'start', 'steps', 'end', 'numbered', 'tone'],
    layers: ['kind', 'alt', 'title', 'width', 'shape', 'order', 'layers', 'links'],
    tree: ['kind', 'alt', 'title', 'width', 'root'],
    matrix: ['kind', 'alt', 'title', 'width', 'columns', 'rows', 'rowHeader', 'header'],
    sequence: ['kind', 'alt', 'title', 'width', 'actors', 'messages'],
  }[spec.kind];
  if (!allowedTop) {
    fail('kind', `非法值 ${JSON.stringify(spec.kind)}（可选 ${KINDS.join(' / ')}）`);
    return { errors, warnings };
  }

  const keys = (obj, allowed, path) => {
    for (const key of Object.keys(obj)) {
      if (!allowed.includes(key)) fail(path ? `${path}.${key}` : key, `未知字段 "${key}"`);
    }
  };
  const needString = (obj, path, key, { required = false, min = 1 } = {}) => {
    const value = obj[key];
    if (value === undefined) {
      if (required) fail(path ? `${path}.${key}` : key, '缺少必填字段');
      return;
    }
    if (typeof value !== 'string') fail(path ? `${path}.${key}` : key, '必须是字符串');
    else if (value.length < min) fail(path ? `${path}.${key}` : key, `长度必须 ≥ ${min}`);
  };
  const checkTone = (obj, path) => {
    if (obj.tone === undefined) return;
    if (!TONE_NAMES.includes(obj.tone)) {
      fail(`${path}.tone`, `非法值 ${JSON.stringify(obj.tone)}（可选 ${TONE_NAMES.join(' / ')}）`);
    }
  };
  const checkText = (value, path) => {
    if (typeof value !== 'string') return;
    const hits = findBoxChars(value);
    if (hits.length) fail(path, `禁止使用 ASCII 框线字符 ${JSON.stringify(hits.join(''))}，请改用规格字段表达结构`);
    if (value.includes('\n') && value.split('\n').length > 6) warn(path, '换行过多');
  };

  keys(spec, allowedTop, '');
  needString(spec, '', 'alt', { required: true, min: 20 });
  needString(spec, '', 'title');
  if (spec.width !== undefined) {
    if (typeof spec.width !== 'number' || !Number.isFinite(spec.width)) fail('width', '必须是数字');
    else if (spec.kind !== 'flow' && (spec.width < 480 || spec.width > 900)) fail('width', '必须在 480–900 之间');
  }

  const walkTexts = (value, path) => {
    if (typeof value === 'string') checkText(value, path);
    else if (Array.isArray(value)) value.forEach((item, i) => walkTexts(item, `${path}[${i}]`));
    else if (isPlainObject(value)) {
      for (const [key, inner] of Object.entries(value)) {
        if (['kind', 'tone', 'style', 'icon', 'direction', 'shape', 'order', 'arrow', 'id', 'from', 'to', 'fromColumn', 'toColumn'].includes(key)) continue;
        walkTexts(inner, path ? `${path}.${key}` : key);
      }
    }
  };

  const requireArray = (path, key, min) => {
    const value = spec[key];
    if (!Array.isArray(value)) {
      fail(key, '必须是数组');
      return null;
    }
    if (value.length < min) fail(key, `至少 ${min} 项`);
    return value;
  };

  if (spec.kind === 'flow') {
    if (spec.direction !== undefined && !['down', 'right'].includes(spec.direction)) {
      fail('direction', `非法值 ${JSON.stringify(spec.direction)}（可选 down / right）`);
    }
    const nodes = requireArray('nodes', 'nodes', 1);
    const groups = spec.groups === undefined ? [] : requireArray('groups', 'groups', 1) ?? [];
    const edges = spec.edges === undefined ? [] : requireArray('edges', 'edges', 1) ?? [];

    const ids = new Set();
    const groupIds = new Set();
    for (const [i, node] of (nodes ?? []).entries()) {
      const path = `nodes[${i}]`;
      if (!isPlainObject(node)) {
        fail(path, '必须是对象');
        continue;
      }
      keys(node, ['id', 'title', 'lines', 'style', 'tone', 'badge', 'width', 'rows'], path);
      needString(node, path, 'id', { required: true });
      needString(node, path, 'title', { required: true });
      if (node.id !== undefined) {
        if (!isValidId(node.id)) fail(`${path}.id`, `非法值 ${JSON.stringify(node.id)}（须匹配 ${ID_RE}）`);
        else if (ids.has(node.id)) fail(`${path}.id`, `id "${node.id}" 重复`);
        else ids.add(node.id);
      }
      if (node.style !== undefined && !STYLES.includes(node.style)) {
        fail(`${path}.style`, `非法值 ${JSON.stringify(node.style)}（可选 ${STYLES.join(' / ')}）`);
      }
      checkTone(node, path);
      if (node.width !== undefined) {
        if (typeof node.width !== 'number') fail(`${path}.width`, '必须是数字');
        else if (node.width < 120 || node.width > 420) fail(`${path}.width`, '必须在 120–420 之间');
      }
      if (node.badge !== undefined && String(node.badge).length > 3) fail(`${path}.badge`, '最多 3 个字符');
      if (node.lines !== undefined && !Array.isArray(node.lines)) fail(`${path}.lines`, '必须是数组');
      if (node.style === 'table') {
        if (!Array.isArray(node.rows) || node.rows.length === 0) fail(`${path}.rows`, 'table 节点必须有 rows');
        else {
          node.rows.forEach((row, r) => {
            const rp = `${path}.rows[${r}]`;
            if (!isPlainObject(row)) return fail(rp, '必须是对象');
            keys(row, ['key', 'value', 'tone', 'tag'], rp);
            needString(row, rp, 'key', { required: true });
            checkTone(row, rp);
          });
        }
      } else if (node.rows !== undefined) {
        fail(`${path}.rows`, '只有 style=table 的节点才有 rows');
      }
    }

    for (const [i, group] of groups.entries()) {
      const path = `groups[${i}]`;
      if (!isPlainObject(group)) {
        fail(path, '必须是对象');
        continue;
      }
      keys(group, ['id', 'title', 'children', 'tone', 'lines', 'direction', 'dashed'], path);
      needString(group, path, 'id', { required: true });
      needString(group, path, 'title', { required: true });
      if (group.id !== undefined) {
        if (!isValidId(group.id)) fail(`${path}.id`, `非法值 ${JSON.stringify(group.id)}（须匹配 ${ID_RE}）`);
        else if (ids.has(group.id)) fail(`${path}.id`, `id "${group.id}" 与节点或其他分组重名`);
        else {
          ids.add(group.id);
          groupIds.add(group.id);
        }
      }
      checkTone(group, path);
      if (group.direction !== undefined && !['down', 'right'].includes(group.direction)) {
        fail(`${path}.direction`, `非法值 ${JSON.stringify(group.direction)}（可选 down / right）`);
      }
      if (!Array.isArray(group.children) || group.children.length === 0) fail(`${path}.children`, '必须是非空数组');
    }

    const owner = new Map();
    for (const [i, group] of groups.entries()) {
      for (const [j, child] of (group.children ?? []).entries()) {
        if (!ids.has(child)) {
          fail(`groups[${i}].children[${j}]`, `引用了不存在的 id ${JSON.stringify(child)}`);
        } else if (owner.has(child)) {
          fail(`groups[${i}].children[${j}]`, `"${child}" 同时属于 ${owner.get(child)} 与 ${group.id}`);
        } else {
          owner.set(child, group.id);
        }
      }
    }

    for (const [i, edge] of edges.entries()) {
      const path = `edges[${i}]`;
      if (!isPlainObject(edge)) {
        fail(path, '必须是对象');
        continue;
      }
      keys(edge, ['from', 'to', 'label', 'tone', 'style', 'arrow', 'flow'], path);
      needString(edge, path, 'from', { required: true });
      needString(edge, path, 'to', { required: true });
      for (const end of ['from', 'to']) {
        if (edge[end] !== undefined && !ids.has(edge[end])) {
          fail(`${path}.${end}`, `悬空端点 ${JSON.stringify(edge[end])}（未定义的节点或分组）`);
        }
      }
      checkTone(edge, path);
      if (edge.style !== undefined && !FLOW_EDGE_STYLES.includes(edge.style)) {
        fail(`${path}.style`, `非法值 ${JSON.stringify(edge.style)}（可选 ${FLOW_EDGE_STYLES.join(' / ')}）`);
      }
      if (edge.arrow !== undefined && !ARROWS.includes(edge.arrow)) {
        fail(`${path}.arrow`, `非法值 ${JSON.stringify(edge.arrow)}（可选 ${ARROWS.join(' / ')}）`);
      }
      if (edge.flow !== undefined && typeof edge.flow !== 'boolean') fail(`${path}.flow`, '必须是布尔值');
    }
    if (!edges.length) warn('edges', '没有连线');
  }

  if (spec.kind === 'steps') {
    if (spec.tone !== undefined) checkTone(spec, '');
    if (spec.numbered !== undefined && typeof spec.numbered !== 'boolean') fail('numbered', '必须是布尔值');
    const steps = requireArray('steps', 'steps', 2) ?? [];
    const pill = (obj, path) => {
      keys(obj, ['title', 'lines', 'tone'], path);
      needString(obj, path, 'title', { required: true });
      checkTone(obj, path);
      if (obj.lines !== undefined && !Array.isArray(obj.lines)) fail(`${path}.lines`, '必须是数组');
    };
    if (spec.start !== undefined) {
      if (!isPlainObject(spec.start)) fail('start', '必须是对象');
      else pill(spec.start, 'start');
    }
    if (spec.end !== undefined) {
      if (!isPlainObject(spec.end)) fail('end', '必须是对象');
      else pill(spec.end, 'end');
    }
    steps.forEach((step, i) => {
      const path = `steps[${i}]`;
      if (!isPlainObject(step)) return fail(path, '必须是对象');
      keys(step, ['title', 'lines', 'items', 'branches', 'tag', 'aside', 'connector', 'badge', 'tone'], path);
      needString(step, path, 'title', { required: true });
      checkTone(step, path);
      for (const key of ['lines', 'items', 'branches']) {
        if (step[key] !== undefined && !Array.isArray(step[key])) fail(`${path}.${key}`, '必须是数组');
      }
      for (const [j, item] of (step.items ?? []).entries()) {
        if (!isPlainObject(item)) fail(`${path}.items[${j}]`, '必须是对象');
        else {
          keys(item, ['text', 'tone'], `${path}.items[${j}]`);
          needString(item, `${path}.items[${j}]`, 'text', { required: true });
          checkTone(item, `${path}.items[${j}]`);
        }
      }
      for (const [j, branch] of (step.branches ?? []).entries()) {
        const bp = `${path}.branches[${j}]`;
        if (!isPlainObject(branch)) fail(bp, '必须是对象');
        else {
          keys(branch, ['when', 'then', 'tone'], bp);
          needString(branch, bp, 'when', { required: true });
          needString(branch, bp, 'then', { required: true });
          checkTone(branch, bp);
        }
      }
      if (step.badge !== undefined && String(step.badge).length > 3) fail(`${path}.badge`, '最多 3 个字符');
    });
  }

  if (spec.kind === 'layers') {
    if (spec.shape !== undefined && !['stack', 'pyramid'].includes(spec.shape)) {
      fail('shape', `非法值 ${JSON.stringify(spec.shape)}（可选 stack / pyramid）`);
    }
    if (spec.order !== undefined && !['top-down', 'bottom-up'].includes(spec.order)) {
      fail('order', `非法值 ${JSON.stringify(spec.order)}（可选 top-down / bottom-up）`);
    }
    const layers = requireArray('layers', 'layers', 2) ?? [];
    layers.forEach((layer, i) => {
      const path = `layers[${i}]`;
      if (!isPlainObject(layer)) return fail(path, '必须是对象');
      keys(layer, ['title', 'lines', 'items', 'note', 'tone', 'columns'], path);
      needString(layer, path, 'title', { required: true });
      checkTone(layer, path);
      if (layer.items !== undefined && !Array.isArray(layer.items)) fail(`${path}.items`, '必须是数组（字符串数组）');
      if (layer.columns !== undefined) {
        if (!Array.isArray(layer.columns) || layer.columns.length === 0) fail(`${path}.columns`, '必须是非空数组');
        (layer.columns ?? []).forEach((column, j) => {
          const cp = `${path}.columns[${j}]`;
          if (!isPlainObject(column)) return fail(cp, '必须是对象');
          keys(column, ['title', 'lines', 'tone'], cp);
          needString(column, cp, 'title', { required: true });
          checkTone(column, cp);
        });
      }
    });
    const links = spec.links === undefined ? [] : requireArray('links', 'links', 1) ?? [];
    links.forEach((link, i) => {
      const path = `links[${i}]`;
      if (!isPlainObject(link)) return fail(path, '必须是对象');
      keys(link, ['from', 'to', 'fromColumn', 'toColumn', 'label', 'lines', 'arrow', 'tone'], path);
      for (const end of ['from', 'to']) {
        if (typeof link[end] !== 'number' || !Number.isInteger(link[end])) {
          fail(`${path}.${end}`, '必须是层下标（整数）');
        } else if (link[end] < 0 || link[end] >= layers.length) {
          fail(`${path}.${end}`, `层下标 ${link[end]} 越界（共 ${layers.length} 层）`);
        }
      }
      if (link.arrow !== undefined && !ARROWS.includes(link.arrow)) {
        fail(`${path}.arrow`, `非法值 ${JSON.stringify(link.arrow)}（可选 ${ARROWS.join(' / ')}）`);
      }
      checkTone(link, path);
      for (const key of ['fromColumn', 'toColumn']) {
        if (link[key] === undefined) continue;
        if (!Number.isInteger(link[key])) fail(`${path}.${key}`, '必须是子卡片下标');
        else {
          const target = layers[link[key === 'fromColumn' ? 'from' : 'to']];
          const cols = target?.columns ?? [];
          if (link[key] >= cols.length) fail(`${path}.${key}`, `子卡片下标越界（该层共 ${cols.length} 个）`);
        }
      }
    });
  }

  if (spec.kind === 'tree') {
    if (!isPlainObject(spec.root)) fail('root', '必须是对象');
    else {
      const walk = (node, path) => {
        keys(node, ['name', 'note', 'children', 'icon', 'tone', 'mono'], path);
        needString(node, path, 'name', { required: true });
        checkTone(node, path);
        if (node.icon !== undefined && !['folder', 'file', 'none'].includes(node.icon)) {
          fail(`${path}.icon`, `非法值 ${JSON.stringify(node.icon)}（可选 folder / file / none）`);
        }
        if (node.mono !== undefined && typeof node.mono !== 'boolean') fail(`${path}.mono`, '必须是布尔值');
        if (node.children !== undefined) {
          if (!Array.isArray(node.children) || node.children.length === 0) fail(`${path}.children`, '必须是非空数组');
          else node.children.forEach((child, i) => walk(child, `${path}.children[${i}]`));
        }
      };
      walk(spec.root, 'root');
    }
  }

  if (spec.kind === 'matrix') {
    if (spec.rowHeader !== undefined && typeof spec.rowHeader !== 'boolean') fail('rowHeader', '必须是布尔值');
    if (spec.header !== undefined && typeof spec.header !== 'boolean') fail('header', '必须是布尔值');
    const columns = requireArray('columns', 'columns', 1) ?? [];
    columns.forEach((column, i) => {
      const path = `columns[${i}]`;
      if (!isPlainObject(column)) return fail(path, '必须是对象');
      keys(column, ['title', 'lines', 'tone', 'weight'], path);
      needString(column, path, 'title', { required: true });
      checkTone(column, path);
      if (column.weight !== undefined && (typeof column.weight !== 'number' || column.weight <= 0)) {
        fail(`${path}.weight`, '必须是正数');
      }
    });
    const rows = requireArray('rows', 'rows', 1) ?? [];
    rows.forEach((row, i) => {
      const path = `rows[${i}]`;
      if (!isPlainObject(row)) return fail(path, '必须是对象');
      keys(row, ['cells'], path);
      if (!Array.isArray(row.cells) || row.cells.length === 0) return fail(`${path}.cells`, '必须是非空数组');
      let spanSum = 0;
      row.cells.forEach((cell, j) => {
        const cp = `${path}.cells[${j}]`;
        if (!isPlainObject(cell)) return fail(cp, '必须是对象');
        keys(cell, ['text', 'title', 'lines', 'tone', 'span'], cp);
        checkTone(cell, cp);
        if (!('text' in cell) && !('title' in cell) && !('lines' in cell)) {
          fail(cp, '必须有 text 或 title 或 lines（占位空格用 text: ""）');
        }
        if (cell.span !== undefined) {
          if (!Number.isInteger(cell.span) || cell.span < 1) fail(`${cp}.span`, '必须是正整数');
          else spanSum += cell.span;
        } else {
          spanSum += 1;
        }
      });
      if (spanSum !== columns.length) {
        fail(`${path}.cells`, `span 之和 ${spanSum} 与列数 ${columns.length} 不符`);
      }
    });
  }

  if (spec.kind === 'sequence') {
    const actors = requireArray('actors', 'actors', 2) ?? [];
    const actorIds = new Set();
    actors.forEach((actor, i) => {
      const path = `actors[${i}]`;
      if (!isPlainObject(actor)) return fail(path, '必须是对象');
      keys(actor, ['id', 'title', 'lines', 'tone'], path);
      needString(actor, path, 'id', { required: true });
      needString(actor, path, 'title', { required: true });
      if (actor.id !== undefined) {
        if (!isValidId(actor.id)) fail(`${path}.id`, `非法值 ${JSON.stringify(actor.id)}（须匹配 ${ID_RE}）`);
        else if (actorIds.has(actor.id)) fail(`${path}.id`, `id "${actor.id}" 重复`);
        else actorIds.add(actor.id);
      }
      checkTone(actor, path);
    });
    const messages = requireArray('messages', 'messages', 1) ?? [];
    messages.forEach((message, i) => {
      const path = `messages[${i}]`;
      if (!isPlainObject(message)) return fail(path, '必须是对象');
      keys(message, ['from', 'to', 'label', 'lines', 'note', 'state', 'tone', 'style'], path);
      needString(message, path, 'label', { required: true });
      for (const end of ['from', 'to']) {
        if (typeof message[end] !== 'string') fail(`${path}.${end}`, '必须是参与方 id');
        else if (!actorIds.has(message[end])) fail(`${path}.${end}`, `引用了不存在的参与方 ${JSON.stringify(message[end])}`);
      }
      checkTone(message, path);
      if (message.style !== undefined && !['solid', 'dashed'].includes(message.style)) {
        fail(`${path}.style`, `非法值 ${JSON.stringify(message.style)}（可选 solid / dashed）`);
      }
    });
  }

  walkTexts(spec, '');

  if (id && !isValidName(id)) warn('id', '图 ID 格式异常');

  return { errors, warnings };
}

export function formatIssue(issue) {
  return issue.path ? `${issue.file}: ${issue.path} ${issue.message}` : `${issue.file}: ${issue.message}`;
}
