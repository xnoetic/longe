// 思维白板 · 文件预览：Word、Excel、PowerPoint、表格文本和纯文本。只读内容，不运行脚本，不访问外面的地址。
const officeMAX_ROWS = 500, officeMAX_COLS = 60, officeMAX_CELL = 2000, officeMAX_PARA = 5000, officeMAX_SHEETS = 30, officeMAX_SLIDES = 200, officeMAX_TEXT = 400000, officeMAX_ENTRIES = 4000;
const officeMAX_TOTAL = 80 * 1024 * 1024, officeMAX_XML = 30 * 1024 * 1024, officeMAX_IMG = 12 * 1024 * 1024;
const officeNUM_RE = /^-?\d+(\.\d+)?%?$/, officeDOCX_HL = { yellow: '#FEF08A', green: '#BBF7D0', cyan: '#A5F3FC', magenta: '#F5D0FE', blue: '#BFDBFE', red: '#FECACA', darkYellow: '#FDE047', lightGray: '#E5E7EB', darkGray: '#CBD5E1', darkBlue: '#93C5FD', darkGreen: '#86EFAC', darkRed: '#FCA5A5' };
function officeDecodeText(input) {
  const u8 = input instanceof Uint8Array ? input : new Uint8Array(input);
  if (u8.length >= 3 && u8[0] === 0xEF && u8[1] === 0xBB && u8[2] === 0xBF) return new TextDecoder('utf-8').decode(u8);
  if (u8.length >= 2 && u8[0] === 0xFF && u8[1] === 0xFE) return new TextDecoder('utf-16le').decode(u8);
  if (u8.length >= 2 && u8[0] === 0xFE && u8[1] === 0xFF) return new TextDecoder('utf-16be').decode(u8);
  try { return new TextDecoder('utf-8', { fatal: true }).decode(u8); } catch {}
  try { return new TextDecoder('gb18030').decode(u8); } catch {} return new TextDecoder('utf-8').decode(u8);
}
function officeBase64(bytes) { let bin = ''; for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000)); return btoa(bin); }
function officeFindAll(root, local) { return Array.from(root.getElementsByTagName('*')).filter(el => el.localName === local); }
function officeFind(root, local) { return officeFindAll(root, local)[0] || null; }
function officeElemChildren(el) { return Array.from(el.childNodes).filter(n => n.nodeType === 1); }
function officeChild(el, local) { return el ? officeElemChildren(el).find(n => n.localName === local) || null : null; }
function officeAttr(el, name) { if (!el) return ''; let plain = ''; for (const a of Array.from(el.attributes || [])) if (a.localName === name) { if (a.namespaceURI && /relationships/i.test(a.namespaceURI)) return a.value; if (!plain) plain = a.value; } return plain; }
function officeParseXml(text) { const doc = new DOMParser().parseFromString(text, 'application/xml'); if (doc.getElementsByTagName('parsererror').length || Array.from(doc.getElementsByTagName('*')).some(el => el.localName === 'parsererror')) throw new Error('这份文件里的内容读不出来，可能已经损坏。'); return doc; }
function officeResolvePath(baseDir, target) { const t = String(target || '').replace(/\\/g, '/'), parts = (t.startsWith('/') ? [] : String(baseDir || '').split('/')).concat(t.replace(/^\/+/, '').split('/')), out = []; for (const seg of parts) { if (!seg || seg === '.') continue; if (seg === '..') out.pop(); else out.push(seg); } return out.join('/'); }
async function officeRels(zip, filePath) {
  const cut = filePath.lastIndexOf('/'), dir = cut >= 0 ? filePath.slice(0, cut) : '', base = filePath.slice(cut + 1), map = new Map();
  const relPath = (dir ? dir + '/' : '') + '_rels/' + base + '.rels';
  if (!zip.has(relPath)) return map;
  const doc = await zip.xml(relPath);
  for (const el of officeFindAll(doc, 'Relationship')) {
    const id = officeAttr(el, 'Id'), tgt = officeAttr(el, 'Target'), mode = officeAttr(el, 'TargetMode');
    if (!id || !tgt) continue;
    const external = mode === 'External' || /^(https?:|mailto:|file:|\/\/)/i.test(tgt);
    map.set(id, { path: external ? '' : officeResolvePath(dir, tgt), type: officeAttr(el, 'Type') || '', external });
  }
  return map;
}
async function officeOpenZip(input) {
  const u8 = input instanceof Uint8Array ? input : new Uint8Array(input), len = u8.length, dv = new DataView(u8.buffer, u8.byteOffset, u8.byteLength);
  const bad = () => new Error('压缩包读不出来，可能已经损坏。');
  let eocd = -1;
  for (let i = len - 22; i >= Math.max(0, len - 65558); i--) if (dv.getUint32(i, true) === 0x06054b50) { eocd = i; break; }
  if (eocd < 0) throw bad();
  const total = dv.getUint16(eocd + 10, true), cdSize = dv.getUint32(eocd + 12, true), cdOff = dv.getUint32(eocd + 16, true);
  if (total > officeMAX_ENTRIES) throw new Error('压缩包里的条目超过 4000 个，无法预览。');
  if (cdOff + 4 > len || cdOff + cdSize > len) throw bad();
  const dec = new TextDecoder('utf-8'), byName = new Map(), byLower = new Map();
  let p = cdOff;
  for (let i = 0; i < total; i++) {
    if (p + 46 > len || dv.getUint32(p, true) !== 0x02014b50) throw bad();
    const flags = dv.getUint16(p + 8, true), method = dv.getUint16(p + 10, true), compSize = dv.getUint32(p + 20, true);
    const nameLen = dv.getUint16(p + 28, true), extraLen = dv.getUint16(p + 30, true), commentLen = dv.getUint16(p + 32, true), localOff = dv.getUint32(p + 42, true);
    if (p + 46 + nameLen + extraLen + commentLen > len) throw bad();
    if (flags & 1) throw new Error('压缩包已加密，无法预览。');
    if (method !== 0 && method !== 8) throw new Error('压缩包里有不支持的压缩方式。');
    const rawName = dec.decode(u8.subarray(p + 46, p + 46 + nameLen)).replace(/\\/g, '/').replace(/^\/+/, '');
    if (localOff + 30 > len || dv.getUint32(localOff, true) !== 0x04034b50) throw bad();
    const dataStart = localOff + 30 + dv.getUint16(localOff + 26, true) + dv.getUint16(localOff + 28, true);
    if (dataStart > len || dataStart + compSize > len) throw new Error('压缩包里的条目越界，可能已经损坏。');
    const entry = { name: rawName, method, compSize, dataStart };
    byName.set(rawName, entry); byLower.set(rawName.toLowerCase(), entry);
    p += 46 + nameLen + extraLen + commentLen;
  }
  const cache = new Map();
  let totalOut = 0;
  const lookup = name => byName.get(name) || byLower.get(String(name || '').replace(/\\/g, '/').replace(/^\/+/, '').toLowerCase());
  const read = async name => {
    const entry = lookup(name);
    if (!entry) throw new Error('压缩包里缺少需要的文件。');
    if (cache.has(entry)) return cache.get(entry);
    const isXml = /\.(xml|rels)$/i.test(entry.name), cap = Math.min(isXml ? officeMAX_XML : officeMAX_TOTAL, officeMAX_TOTAL - totalOut);
    const sizeErr = () => new Error(isXml ? '压缩包里的单个 XML 超过 30 MB，无法预览。' : '压缩包解压后超过 80 MB，无法预览。');
    if (entry.method === 0) {
      if (entry.compSize > cap) throw sizeErr();
      const out = u8.slice(entry.dataStart, entry.dataStart + entry.compSize);
      totalOut += out.length; cache.set(entry, Promise.resolve(out));
      return out;
    }
    if (typeof DecompressionStream === 'undefined') throw new Error('当前浏览器不支持解压。');
    const raw = u8.subarray(entry.dataStart, entry.dataStart + entry.compSize), reader = new Blob([raw]).stream().pipeThrough(new DecompressionStream('deflate-raw')).getReader(), chunks = [];
    let size = 0;
    try {
      while (true) {
        const step = await reader.read();
        if (step.done) break;
        size += step.value.length;
        if (size > cap) { try { await reader.cancel(); } catch {} throw sizeErr(); }
        chunks.push(step.value);
      }
    } catch (err) { if (err && /超过/.test(err.message || '')) throw err; throw new Error('压缩包解压失败，可能已经损坏。'); }
    const out = new Uint8Array(size);
    let at = 0;
    for (const c of chunks) { out.set(c, at); at += c.length; }
    totalOut += size; cache.set(entry, Promise.resolve(out));
    return out;
  };
  return { has: name => !!lookup(name), names: () => Array.from(byName.keys()), read, text: async name => dec.decode(await read(name)), xml: async name => officeParseXml(dec.decode(await read(name))) };
}
function officeImageStore() {
  const cache = new Map(), state = { used: 0, total: 0, shown: 0, unsupported: 0, over: 0 };
  return {
    resolve: async (zip, path) => {
      if (!path) return { kind: 'unsupported' };
      const key = String(path).toLowerCase(), m = /\.([a-z0-9]+)$/.exec(key), ext = m ? m[1] : '';
      if (cache.has(key)) return cache.get(key);
      if (!['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'svg'].includes(ext) || !zip.has(path)) { const r = { kind: 'unsupported' }; cache.set(key, r); return r; }
      let bytes;
      try { bytes = await zip.read(path); } catch { const r = { kind: 'unsupported' }; cache.set(key, r); return r; }
      if (state.used + bytes.length > officeMAX_IMG) { const r = { kind: 'over' }; cache.set(key, r); return r; }
      state.used += bytes.length;
      const mime = ext === 'jpg' || ext === 'jpeg' ? 'image/jpeg' : ext === 'svg' ? 'image/svg+xml' : 'image/' + ext;
      const r = { kind: 'ok', url: 'data:' + mime + ';base64,' + officeBase64(bytes) };
      cache.set(key, r);
      return r;
    },
    count: r => { state.total++; if (r.kind === 'ok') state.shown++; else if (r.kind === 'unsupported') state.unsupported++; else state.over++; },
    note: () => {
      if (!state.total || state.shown === state.total) return '';
      const parts = [`共 ${state.total} 张图片，显示了 ${state.shown} 张。`];
      if (state.unsupported) parts.push(`其中 ${state.unsupported} 张格式不支持。`);
      if (state.over) parts.push('图片合计最多 12 MB，超出的不显示。');
      return parts.join('');
    }
  };
}
function officeClipCell(value, stats) { if (value.length <= officeMAX_CELL) return value; stats.clipped++; return value.slice(0, officeMAX_CELL) + '…'; }
function officeColRef(ref) {
  const m = /^([A-Z]+)(\d+)$/i.exec(ref || '');
  if (!m) return null;
  let col = 0;
  for (const ch of m[1].toUpperCase()) col = col * 26 + (ch.charCodeAt(0) - 64);
  return { r: parseInt(m[2], 10) - 1, c: col - 1 };
}
function officeColName(idx) { let n = idx + 1, s = ''; while (n > 0) { const rem = (n - 1) % 26; s = String.fromCharCode(65 + rem) + s; n = Math.floor((n - 1) / 26); } return s; }
function officeExcelDate(serial, is1904, timeOnly) {
  const n = Number(serial), dt = (() => { if (!Number.isFinite(n) || n < 0 || n > 200000) return null; let base = is1904 ? Date.UTC(1904, 0, 1) : Date.UTC(1899, 11, 30); if (!is1904 && n < 60) base += 86400000; return new Date(base + Math.floor(n) * 86400000); })();
  if (!dt) return String(serial);
  // 只写到分。差一点点到整分的（0.7083333 是 17:00）先凑到秒，不到一秒的零头不会把 23:59 写成 24:00。
  const secs = Math.min(86399, Math.round((n - Math.floor(n)) * 86400));
  const y = dt.getUTCFullYear(), m = String(dt.getUTCMonth() + 1).padStart(2, '0'), d = String(dt.getUTCDate()).padStart(2, '0');
  if (timeOnly || secs > 8) {
    const time = `${String(Math.floor(secs / 3600)).padStart(2, '0')}:${String(Math.floor((secs % 3600) / 60)).padStart(2, '0')}`;
    // 不到一天的数只是时间，没有日期。
    return timeOnly || n < 1 ? time : `${y}-${m}-${d} ${time}`;
  }
  return `${y}-${m}-${d}`;
}
function officeRichText(root) { let s = ''; for (const ch of officeElemChildren(root)) { if (ch.localName === 'rPh') continue; s += ch.localName === 't' ? (ch.textContent || '') : officeRichText(ch); } return s; }
function officeNumberCell(raw, is1904, styles, styleAttr) {
  const style = styleAttr === '' ? NaN : parseInt(styleAttr, 10), num = Number(raw);
  if (styles.dateXf.has(style)) return { val: officeExcelDate(raw, is1904, styles.timeXf.has(style)), numeric: false };
  // R-7. Keep the source digits, including long identifiers. Small percentages should not round to zero.
  if (styles.pctXf.has(style) && Number.isFinite(num)) return { val: officePercent.format(num), numeric: true };
  return { val: raw, numeric: Number.isFinite(num) };
}
const officePercent = new Intl.NumberFormat('zh-CN', { style: 'percent', useGrouping: false, maximumSignificantDigits: 15 });
function officeParseStyles(doc) {
  const dateXf = new Set(), timeXf = new Set(), pctXf = new Set(), customDate = new Set(), customTime = new Set(), customPct = new Set(), xfs = officeFind(doc, 'cellXfs');
  for (const el of officeFindAll(doc, 'numFmt')) {
    const id = parseInt(officeAttr(el, 'numFmtId'), 10), code = (officeAttr(el, 'formatCode') || '').replace(/"[^"]*"/g, '').toLowerCase();
    if (code.includes('%')) customPct.add(id);
    else if (/h/.test(code) && !/[yd]|\[h\]/.test(code)) customTime.add(id);
    else if (/[ymd]/.test(code) && !/\[h\]/.test(code)) customDate.add(id);
  }
  if (xfs) {
    let idx = 0;
    for (const xf of officeElemChildren(xfs)) {
      if (xf.localName !== 'xf') continue;
      const nid = parseInt(officeAttr(xf, 'numFmtId'), 10);
      if (nid === 9 || nid === 10 || customPct.has(nid)) pctXf.add(idx);
      else if ((nid >= 18 && nid <= 21) || customTime.has(nid)) { dateXf.add(idx); timeXf.add(idx); }
      else if ((nid >= 14 && nid <= 22) || (nid >= 27 && nid <= 36) || (nid >= 45 && nid <= 47) || (nid >= 50 && nid <= 58) || customDate.has(nid)) dateXf.add(idx);
      idx++;
    }
  }
  return { dateXf, timeXf, pctXf };
}
async function officeWorksheetData(zip, sheet, shared, styles, is1904, stats) {
  const xml = await zip.xml(sheet.path), mergeSpan = new Map(), mergeSkip = new Set(), isNumeric = new Set(), cells = new Map();
  let fullR = 0, fullC = 0;
  // 合并区域互相重叠时会越算越多，所以盖住过的不再算，个数也有上限。
  for (const mc of officeFindAll(xml, 'mergeCell').slice(0, 2000)) {
    const pair = (officeAttr(mc, 'ref') || '').split(':'), p1 = officeColRef(pair[0]), p2 = officeColRef(pair[1]);
    if (!p1 || !p2 || mergeSpan.has(`${p1.r},${p1.c}`) || mergeSkip.has(`${p1.r},${p1.c}`)) continue;
    fullR = Math.max(fullR, p2.r + 1); fullC = Math.max(fullC, p2.c + 1);
    const r2 = Math.min(p2.r, officeMAX_ROWS - 1), c2 = Math.min(p2.c, officeMAX_COLS - 1);
    if (p1.r <= r2 && p1.c <= c2 && p1.r >= 0 && p1.c >= 0) {
      mergeSpan.set(`${p1.r},${p1.c}`, { rs: r2 - p1.r + 1, cs: c2 - p1.c + 1 });
      for (let r = p1.r; r <= r2; r++) for (let c = p1.c; c <= c2; c++) if (r !== p1.r || c !== p1.c) mergeSkip.add(`${r},${c}`);
    }
  }
  let nextRow = 0;
  for (const rowEl of officeFindAll(xml, 'row')) {
    const rAttr = parseInt(officeAttr(rowEl, 'r'), 10), r = rAttr > 0 ? rAttr - 1 : nextRow;
    nextRow = r + 1;
    let fallbackC = 0;
    for (const cEl of officeElemChildren(rowEl)) {
      if (cEl.localName !== 'c') continue;
      const ref = officeAttr(cEl, 'r'), pos = ref ? officeColRef(ref) : { r, c: fallbackC };
      if (!pos) continue;
      fallbackC = pos.c + 1;
      if (officeChild(cEl, 'f')) stats.formula = true;
      const t = officeAttr(cEl, 't');
      let val = '', numeric = false;
      if (t === 'inlineStr') { const isEl = officeChild(cEl, 'is'); val = isEl ? officeRichText(isEl) : ''; }
      else {
        const vEl = officeChild(cEl, 'v'), raw = vEl ? (vEl.textContent || '') : '';
        if (raw === '') val = '';
        else if (t === 's') val = shared[parseInt(raw, 10)] ?? '';
        else if (t === 'b') val = raw === '1' || raw.toLowerCase() === 'true' ? 'TRUE' : 'FALSE';
        else if (t === 'str' || t === 'e' || t === 'd') val = raw;
        else { const n = officeNumberCell(raw, is1904, styles, officeAttr(cEl, 's')); val = n.val; numeric = n.numeric; }
      }
      if (val === '') continue;
      if (pos.r + 1 > fullR) fullR = pos.r + 1;
      if (pos.c + 1 > fullC) fullC = pos.c + 1;
      if (pos.r >= 0 && pos.c >= 0 && pos.r < officeMAX_ROWS && pos.c < officeMAX_COLS) {
        val = officeClipCell(val, stats);
        const key = `${pos.r},${pos.c}`;
        cells.set(key, val); if (numeric) isNumeric.add(key);
      }
    }
  }
  return { data: { maxR: Math.max(1, Math.min(fullR, officeMAX_ROWS)), maxC: Math.max(1, Math.min(fullC, officeMAX_COLS)), cells, mergeSpan, mergeSkip, isNumeric }, totalR: fullR, totalC: fullC };
}
function officeSheetTable(data) {
  const head = h('tr', null, h('th', { class: 'corner' }, ''), ...Array.from({ length: data.maxC }, (_, c) => h('th', null, officeColName(c))));
  const rows = [];
  for (let r = 0; r < data.maxR; r++) {
    const cells = [h('th', { class: 'rowNum' }, String(r + 1))];
    for (let c = 0; c < data.maxC; c++) {
      const key = `${r},${c}`;
      if (data.mergeSkip.has(key)) continue;
      const sp = data.mergeSpan.get(key), props = {};
      if (sp) { if (sp.rs > 1) props.rowspan = sp.rs; if (sp.cs > 1) props.colspan = sp.cs; }
      if (data.isNumeric.has(key)) props.class = 'num';
      cells.push(h('td', props, data.cells.get(key) ?? ''));
    }
    rows.push(h('tr', null, ...cells));
  }
  return h('div', { class: 'sheet' }, h('table', null, h('thead', null, head), h('tbody', null, ...rows)));
}
function officeBuildSheetView(sheets) {
  const host = h('div', { class: 'sheetHost' });
  let tabs = null;
  const show = idx => {
    host.replaceChildren(officeSheetTable(sheets[idx].data));
    if (tabs) tabs.querySelectorAll('[role="tab"]').forEach((b, i) => b.setAttribute('aria-selected', i === idx ? 'true' : 'false'));
  };
  if (sheets.length > 1) tabs = h('div', { class: 'sheetTabs', role: 'tablist' }, ...sheets.map((s, i) => h('button', { type: 'button', role: 'tab', 'aria-selected': i === 0 ? 'true' : 'false', title: s.name, on: { click: () => show(i) } }, s.name)));
  show(0);
  return tabs ? h('div', { class: 'workbook' }, tabs, host) : h('div', { class: 'workbook' }, host);
}
async function officeXlsx(bytes) {
  const zip = await officeOpenZip(bytes);
  if (!zip.has('xl/workbook.xml')) throw new Error('这份 Excel 文件读不出来，可能已经损坏。');
  const wb = await zip.xml('xl/workbook.xml'), wbPr = officeFind(wb, 'workbookPr');
  const is1904 = wbPr ? ['1', 'true'].includes(officeAttr(wbPr, 'date1904')) : false;
  const rels = await officeRels(zip, 'xl/workbook.xml'), shared = [];
  if (zip.has('xl/sharedStrings.xml')) for (const si of officeFindAll(await zip.xml('xl/sharedStrings.xml'), 'si')) shared.push(officeRichText(si));
  const styles = zip.has('xl/styles.xml') ? officeParseStyles(await zip.xml('xl/styles.xml')) : { dateXf: new Set(), timeXf: new Set(), pctXf: new Set() };
  const visible = [];
  let hidden = 0;
  officeFindAll(wb, 'sheet').forEach((el, seq) => {
    const state = officeAttr(el, 'state');
    if (state === 'hidden' || state === 'veryHidden') { hidden++; return; }
    const name = officeAttr(el, 'name') || 'Sheet' + (seq + 1), rel = rels.get(officeAttr(el, 'id'));
    const path = (rel && rel.path) || 'xl/worksheets/sheet' + (seq + 1) + '.xml';
    if (zip.has(path)) visible.push({ name, path });
  });
  if (!visible.length) throw new Error('这份 Excel 文件里没有可显示的工作表。');
  const notes = [], stats = { clipped: 0, formula: false }, sheets = [];
  if (visible.length > officeMAX_SHEETS) notes.push(`工作簿共 ${visible.length} 张工作表，只显示前 ${officeMAX_SHEETS} 张。`);
  if (hidden) notes.push(`已跳过 ${hidden} 张隐藏的工作表。`);
  for (const sheet of visible.slice(0, officeMAX_SHEETS)) {
    const parsed = await officeWorksheetData(zip, sheet, shared, styles, is1904, stats);
    sheets.push({ name: sheet.name, data: parsed.data });
    if (parsed.totalR > officeMAX_ROWS || parsed.totalC > officeMAX_COLS) notes.push(`工作表「${sheet.name}」共 ${Math.max(parsed.totalR, 1)} 行 × ${Math.max(parsed.totalC, 1)} 列，只显示前 ${parsed.data.maxR} 行 × ${parsed.data.maxC} 列。`);
  }
  if (stats.clipped) notes.push(`有 ${stats.clipped} 个单元格的文字超过 2000 字，只显示前 2000 字。`);
  if (stats.formula) notes.push('公式显示的是文件里存着的结果。');
  if (zip.names().some(n => /^xl\/charts\//i.test(n))) notes.push('图表不显示。');
  return { view: officeBuildSheetView(sheets), note: notes.join('') };
}
function officeParseDelimited(text, forced) {
  const s = String(text || '').replace(/^\uFEFF/, '');
  let delim = forced;
  if (!delim) {
    // R-7。一起数第一条记录里的分隔符，字段开头的引号里即使有别的分隔符也不计。
    let tabs = 0, commas = 0, semis = 0, quoted = false;
    for (let i = 0; i < s.length; i++) {
      const ch = s[i];
      if (quoted && ch === '"' && s[i + 1] === '"') i++;
      else if (ch === '"' && (quoted || !i || /[\t,;]/.test(s[i - 1]))) quoted = !quoted;
      else if (!quoted) {
        if (ch === '\n' || ch === '\r') break;
        if (ch === '\t') tabs++;
        if (ch === ',') commas++;
        if (ch === ';') semis++;
      }
    }
    delim = tabs > commas && tabs >= semis ? '\t' : semis > commas && semis > 0 ? ';' : ',';
  }
  const rows = [];
  let row = [], field = '', inQ = false;
  for (let i = 0; i < s.length; i++) {
    const ch = s[i];
    if (inQ) { if (ch === '"' && s[i + 1] === '"') { field += '"'; i++; } else if (ch === '"') inQ = false; else field += ch; }
    else if (ch === '"' && (!i || s[i - 1] === delim || /[\r\n]/.test(s[i - 1]))) inQ = true;
    else if (ch === delim) { row.push(field); field = ''; }
    else if (ch === '\r' || ch === '\n') { if (ch === '\r' && s[i + 1] === '\n') i++; row.push(field); rows.push(row); row = []; field = ''; }
    else field += ch;
  }
  if (field.length || row.length) { row.push(field); rows.push(row); }
  return rows;
}
function officeDelimited(bytes, ext) {
  const rows = officeParseDelimited(officeDecodeText(bytes), ext === 'tsv' ? '\t' : ''), notes = [];
  let totalC = 0;
  for (const r of rows) totalC = Math.max(totalC, r.length);
  const maxR = Math.min(rows.length, officeMAX_ROWS), maxC = Math.min(totalC, officeMAX_COLS), cells = new Map(), isNumeric = new Set(), stats = { clipped: 0 };
  for (let r = 0; r < maxR; r++) for (let c = 0; c < maxC; c++) {
    let v = rows[r][c] ?? '';
    if (v === '') continue;
    v = officeClipCell(v, stats);
    const key = `${r},${c}`;
    cells.set(key, v); if (officeNUM_RE.test(v.trim())) isNumeric.add(key);
  }
  const data = { maxR: Math.max(1, maxR), maxC: Math.max(1, maxC), cells, mergeSpan: new Map(), mergeSkip: new Set(), isNumeric };
  if (rows.length > maxR || totalC > maxC) notes.push(`表格共 ${rows.length} 行 × ${totalC} 列，只显示前 ${maxR} 行 × ${maxC} 列。`);
  if (stats.clipped) notes.push(`有 ${stats.clipped} 个单元格的文字超过 2000 字，只显示前 2000 字。`);
  return { view: officeBuildSheetView([{ name: ext === 'tsv' ? 'TSV 数据表' : 'CSV 数据表', data }]), note: notes.join('') };
}
function officeDocxHeading(pPr) {
  const ps = officeAttr(officeChild(pPr, 'pStyle'), 'val').toLowerCase().replace(/\s+/g, '');
  if (!ps) return 0;
  if (/^title/.test(ps) || ps === '标题') return 1;
  const m = /^(?:heading|标题|h)?([1-6])$/.exec(ps);
  return m ? parseInt(m[1], 10) : 0;
}
function officeRunStyle(rPr) {
  const st = {};
  if (!rPr) return st;
  const on = el => { const v = officeAttr(el, 'val'); return !(v === '0' || v === 'false' || v === 'none' || v === 'off'); };
  const b = officeChild(rPr, 'b'), it = officeChild(rPr, 'i'), u = officeChild(rPr, 'u'), strike = officeChild(rPr, 'strike');
  if (b && on(b)) st.fontWeight = '700';
  if (it && on(it)) st.fontStyle = 'italic';
  if (u && on(u)) st.textDecoration = 'underline';
  if (strike && on(strike)) st.textDecoration = st.textDecoration === 'underline' ? 'underline line-through' : 'line-through';
  const col = officeAttr(officeChild(rPr, 'color'), 'val'), hl = officeAttr(officeChild(rPr, 'highlight'), 'val'), fill = officeAttr(officeChild(rPr, 'shd'), 'fill');
  if (/^[0-9a-f]{6}$/i.test(col)) st.color = '#' + col;
  if (hl && officeDOCX_HL[hl]) st.background = officeDOCX_HL[hl];
  else if (/^[0-9a-f]{6}$/i.test(fill) && fill.toUpperCase() !== 'FFFFFF') st.background = '#' + fill;
  const sz = parseInt(officeAttr(officeChild(rPr, 'sz'), 'val'), 10);
  if (sz >= 16 && sz <= 72) st.fontSize = Math.round(sz * 0.68) + 'px';
  return st;
}
function officeDocxImage(rid, imgMap) {
  const res = rid ? imgMap[rid] : null;
  return res && res.kind === 'ok' ? h('img', { src: res.url, alt: '', style: { maxWidth: '100%', height: 'auto' } }) : res && res.kind === 'over' ? '[图片：超出显示上限]' : '[图片：格式不支持]';
}
function officeRenderRun(r, imgMap) {
  const st = officeRunStyle(officeChild(r, 'rPr')), kids = [];
  for (const ch of officeElemChildren(r)) {
    const ln = ch.localName;
    if (ln === 't') kids.push(ch.textContent || '');
    else if (ln === 'tab') kids.push('\u2003');
    else if (ln === 'br' || ln === 'cr') kids.push(h('br'));
    else if (ln === 'drawing' || ln === 'pict') {
      const blip = officeFind(ch, 'blip'), pic = officeFind(ch, 'imagedata');
      const rid = blip ? officeAttr(blip, 'embed') : pic ? officeAttr(pic, 'id') : '';
      if (rid) kids.push(officeDocxImage(rid, imgMap));
    }
  }
  if (!kids.length) return [];
  return Object.keys(st).length ? [h('span', { style: st }, ...kids)] : kids;
}
function officeIsOrdered(numbering, numId, level) {
  const abs = numbering ? numbering.nums.get(String(numId)) : null, lvls = abs != null ? numbering.abs.get(abs) : null, fmt = lvls ? lvls.get(level) : null;
  return !!fmt && fmt !== 'bullet' && fmt !== 'none';
}
function officeDocxPara(p, ctx, inCell) {
  if (ctx.shown >= officeMAX_PARA) return null;
  const pPr = officeChild(p, 'pPr'), heading = officeDocxHeading(pPr), style = {}, tag = heading ? 'h' + heading : 'p';
  const jc = officeAttr(officeChild(pPr, 'jc'), 'val');
  if (jc === 'center' || jc === 'right') style.textAlign = jc;
  let num = null;
  if (tag === 'p' && pPr) {
    const numPr = officeChild(pPr, 'numPr');
    if (numPr) {
      const level = Math.min(8, parseInt(officeAttr(officeChild(numPr, 'ilvl'), 'val'), 10) || 0), numId = parseInt(officeAttr(officeChild(numPr, 'numId'), 'val'), 10);
      if (numId) num = { level, ordered: officeIsOrdered(ctx.numbering, numId, level) };
    }
  }
  const kids = [];
  for (const ch of officeElemChildren(p)) {
    const ln = ch.localName;
    if (ln === 'r') kids.push(...officeRenderRun(ch, ctx.imgMap));
    else if (['hyperlink', 'ins', 'sdt', 'smartTag', 'sdtContent'].includes(ln)) for (const r of officeFindAll(ch, 'r')) kids.push(...officeRenderRun(r, ctx.imgMap));
  }
  if (!kids.some(k => typeof k !== 'string' || k.trim() !== '')) return null;
  ctx.shown++;
  const props = Object.keys(style).length ? { style } : null;
  return num ? { num, node: h('li', props, ...kids) } : { num: null, node: h(tag, props, ...kids) };
}
function officeBuildLists(items) {
  const roots = [], stack = [];
  for (const item of items) {
    let top = stack[stack.length - 1];
    while (top && (top.level > item.num.level || (top.level === item.num.level && top.ordered !== item.num.ordered))) {
      stack.pop();
      top = stack.at(-1);
    }
    if (!top || top.level < item.num.level || top.ordered !== item.num.ordered) {
      const parentLi = top ? top.lastLi : null, list = h(item.num.ordered ? 'ol' : 'ul', null);
      if (parentLi) parentLi.appendChild(list); else roots.push(list);
      top = { level: item.num.level, ordered: item.num.ordered, list, lastLi: null };
      stack.push(top);
    }
    top.lastLi = item.node; top.list.appendChild(item.node);
  }
  return roots;
}
function officeDocxTable(tbl, ctx) {
  const grid = [], trs = officeElemChildren(tbl).filter(x => x.localName === 'tr');
  trs.forEach((tr, rIdx) => {
    const row = [];
    let col = 0;
    for (const tc of officeElemChildren(tr)) {
      if (tc.localName !== 'tc') continue;
      const tcPr = officeChild(tc, 'tcPr'), span = Math.max(1, parseInt(officeAttr(officeChild(tcPr, 'gridSpan'), 'val'), 10) || 1);
      const vEl = officeChild(tcPr, 'vMerge'), vVal = vEl ? (officeAttr(vEl, 'val') || 'continue') : '';
      if (vVal === 'continue' && rIdx > 0) {
        for (let up = rIdx - 1; up >= 0; up--) { const prev = grid[up].find(c => c.col === col && !c.skip); if (prev) { prev.rowspan++; break; } }
        row.push({ col, skip: true }); col += span; continue;
      }
      const fill = officeAttr(officeChild(tcPr, 'shd'), 'fill'), bg = /^[0-9a-f]{6}$/i.test(fill) && fill.toUpperCase() !== 'FFFFFF' ? '#' + fill : '', content = [];
      for (const ch of officeElemChildren(tc)) {
        if (ch.localName === 'p') { const r = officeDocxPara(ch, ctx, true); if (r) content.push(r.num ? h('ul', null, r.node) : r.node); }
        else if (ch.localName === 'tbl') content.push(officeDocxTable(ch, ctx));
      }
      row.push({ col, colspan: span, rowspan: 1, bg, content, skip: false });
      col += span;
    }
    grid.push(row);
  });
  const rows = grid.map(row => h('tr', null, ...row.filter(c => !c.skip).map(c => {
    const props = {};
    if (c.colspan > 1) props.colspan = c.colspan;
    if (c.rowspan > 1) props.rowspan = c.rowspan;
    if (c.bg) props.style = { background: c.bg };
    return h('td', props, ...(c.content.length ? c.content : ['\u00a0']));
  })));
  return h('table', { class: 'docxTable' }, h('tbody', null, ...rows));
}
async function officeDocx(bytes) {
  const zip = await officeOpenZip(bytes);
  if (!zip.has('word/document.xml')) throw new Error('这份 Word 文件读不出来，可能已经损坏。');
  const doc = await zip.xml('word/document.xml'), rels = await officeRels(zip, 'word/document.xml'), numbering = { nums: new Map(), abs: new Map() };
  if (zip.has('word/numbering.xml')) {
    const nd = await zip.xml('word/numbering.xml');
    for (const el of officeFindAll(nd, 'abstractNum')) {
      const lvls = new Map();
      for (const lvl of officeElemChildren(el)) if (lvl.localName === 'lvl') lvls.set(parseInt(officeAttr(lvl, 'ilvl'), 10) || 0, officeAttr(officeChild(lvl, 'numFmt'), 'val'));
      numbering.abs.set(officeAttr(el, 'abstractNumId'), lvls);
    }
    for (const el of officeFindAll(nd, 'num')) numbering.nums.set(officeAttr(el, 'numId'), officeAttr(officeChild(el, 'abstractNumId'), 'val'));
  }
  const store = officeImageStore(), imgMap = {};
  for (const blip of officeFindAll(doc, 'blip')) {
    const rid = officeAttr(blip, 'embed');
    if (!rid) continue;
    const rel = rels.get(rid), res = rel && rel.path ? await store.resolve(zip, rel.path) : { kind: 'unsupported' };
    store.count(res); imgMap[rid] = res;
  }
  for (const pic of officeFindAll(doc, 'imagedata')) {
    const rid = officeAttr(pic, 'id');
    if (!rid) continue;
    const rel = rels.get(rid), res = rel && rel.path ? await store.resolve(zip, rel.path) : { kind: 'unsupported' };
    store.count(res); imgMap[rid] = res;
  }
  const body = officeFind(doc, 'body');
  if (!body) throw new Error('这份 Word 文件读不出来，可能已经损坏。');
  const ctx = { shown: 0, numbering, imgMap }, nodes = [];
  let pending = [];
  const flush = () => { if (!pending.length) return; nodes.push(...officeBuildLists(pending)); pending = []; };
  const walk = el => {
    for (const ch of officeElemChildren(el)) {
      if (ctx.shown >= officeMAX_PARA) break;
      if (ch.localName === 'p') {
        const r = officeDocxPara(ch, ctx, false);
        if (!r) continue;
        if (r.num) pending.push(r); else { flush(); nodes.push(r.node); }
      } else if (ch.localName === 'tbl') { flush(); nodes.push(officeDocxTable(ch, ctx)); }
      else if (ch.localName === 'sdt') { flush(); const c = officeChild(ch, 'sdtContent'); if (c) walk(c); }
    }
  };
  walk(body); flush();
  if (!nodes.length) nodes.push(h('p', null, '（空文档）'));
  const notes = [], imgNote = store.note(), totalParas = officeFindAll(doc, 'p').length;
  if (totalParas > officeMAX_PARA) notes.push(`文档共 ${totalParas} 段，只显示前 ${officeMAX_PARA} 段。`);
  if (imgNote) notes.push(imgNote);
  if (officeFind(doc, 'chart')) notes.push('图表不显示。');
  return { view: h('div', { class: 'paper' }, ...nodes), note: notes.join('') };
}
function officePptParagraphText(p) { return officeFindAll(p, 't').map(t => t.textContent || '').join(''); }
function officePptTable(tbl) {
  const rows = [];
  for (const tr of officeElemChildren(tbl)) {
    if (tr.localName !== 'tr') continue;
    const cells = [];
    for (const tc of officeElemChildren(tr)) {
      if (tc.localName !== 'tc') continue;
      const texts = officeElemChildren(tc).filter(x => x.localName === 'p' || x.localName === 'txBody').flatMap(x => x.localName === 'p' ? [x] : officeElemChildren(x).filter(y => y.localName === 'p'));
      cells.push(h('td', null, texts.map(officePptParagraphText).map(s => s.trim()).filter(Boolean).join(' ')));
    }
    rows.push(h('tr', null, ...cells));
  }
  return h('table', { class: 'slideTable' }, h('tbody', null, ...rows));
}
function officePptPara(p) { const text = officePptParagraphText(p).trim(), pPr = officeChild(p, 'pPr'); return text ? { text, level: Math.min(8, parseInt(officeAttr(pPr, 'lvl'), 10) || 0) } : null; }
async function officePptNotes(zip, rels) {
  const rel = Array.from(rels.values()).find(x => !x.external && (/notesSlide/i.test(x.type) || /notesSlide\d+\.xml$/i.test(x.path)));
  if (!rel || !zip.has(rel.path)) return '';
  const doc = await zip.xml(rel.path), lines = [], shapes = officeFindAll(doc, 'sp');
  for (const sp of shapes) {
    const ph = officeFind(sp, 'ph'), type = ph ? officeAttr(ph, 'type') : '';
    if (['sldNum', 'dt', 'hdr', 'ftr'].includes(type)) continue;
    const tx = officeChild(sp, 'txBody');
    if (!tx) continue;
    for (const p of officeElemChildren(tx)) if (p.localName === 'p') { const t = officePptParagraphText(p).trim(); if (t) lines.push(t); }
  }
  if (!lines.length && !shapes.length) for (const t of officeFindAll(doc, 't')) if (t.textContent && t.textContent.trim()) lines.push(t.textContent.trim());
  return lines.join(' ');
}
async function officePptx(bytes) {
  const zip = await officeOpenZip(bytes);
  if (!zip.has('ppt/presentation.xml')) throw new Error('这份 PPT 文件读不出来，可能已经损坏。');
  const pres = await zip.xml('ppt/presentation.xml'), rels = await officeRels(zip, 'ppt/presentation.xml'), slides = [];
  for (const el of officeFindAll(pres, 'sldId')) { const rel = rels.get(officeAttr(el, 'id')); if (rel && rel.path && zip.has(rel.path)) slides.push(rel.path); }
  if (!slides.length) throw new Error('这份 PPT 文件里没有可显示的幻灯片。');
  const notes = [], store = officeImageStore(), sections = [];
  let hasChart = false;
  if (slides.length > officeMAX_SLIDES) notes.push(`演示文稿共 ${slides.length} 页，只显示前 ${officeMAX_SLIDES} 页。`);
  for (let i = 0; i < Math.min(slides.length, officeMAX_SLIDES); i++) {
    const slidePath = slides[i], doc = await zip.xml(slidePath), sRels = await officeRels(zip, slidePath), imgs = new Map();
    for (const blip of officeFindAll(doc, 'blip')) {
      const rid = officeAttr(blip, 'embed');
      if (!rid) continue;
      const rel = sRels.get(rid), res = rel && rel.path ? await store.resolve(zip, rel.path) : { kind: 'unsupported' };
      store.count(res); imgs.set(rid, res);
    }
    if (officeFind(doc, 'chart')) hasChart = true;
    const parts = [], titleParts = [];
    const pushLi = para => parts.push({ type: 'li', para, node: h('li', { style: { marginLeft: (para.level * 18) + 'px' } }, para.text) });
    const handleShape = sp => {
      const tx = officeChild(sp, 'txBody');
      if (!tx) return;
      const ph = officeFind(sp, 'ph'), type = ph ? officeAttr(ph, 'type') : '', isTitle = type === 'title' || type === 'ctrTitle';
      for (const p of officeElemChildren(tx)) {
        if (p.localName !== 'p') continue;
        const para = officePptPara(p);
        if (!para) continue;
        if (isTitle) titleParts.push(para.text); else pushLi(para);
      }
    };
    const handleBlip = ch => {
      const rid = officeAttr(ch, 'embed'), res = rid ? imgs.get(rid) : null;
      if (res && res.kind === 'ok') parts.push({ type: 'node', node: h('img', { src: res.url, alt: '', style: { maxWidth: '100%', maxHeight: '360px' } }) });
      else parts.push({ type: 'node', node: h('p', { class: 'slideImageNote' }, res && res.kind === 'over' ? '[图片：超出显示上限]' : '[图片：格式不支持]') });
    };
    const walk = el => {
      for (const ch of officeElemChildren(el)) {
        const ln = ch.localName;
        if (ln === 'sp') handleShape(ch);
        else if (ln === 'tbl') parts.push({ type: 'node', node: officePptTable(ch) });
        else if (ln === 'blip') handleBlip(ch);
        else if (ln === 'p') { const para = officePptPara(ch); if (para) pushLi(para); }
        else walk(ch);
      }
    };
    walk(doc.documentElement);
    let title = titleParts.join(' ').trim();
    if (!title) { const first = parts.find(x => x.type === 'li'); if (first) { title = first.para.text; parts.splice(parts.indexOf(first), 1); } }
    const blocks = [];
    let run = [];
    const flushRun = () => { if (!run.length) return; blocks.push(...officeBuildLists(run)); run = []; };
    for (const part of parts) {
      if (part.type === 'li') run.push({ node: part.node, num: { level: part.para.level, ordered: false } });
      else { flushRun(); blocks.push(part.node); }
    }
    flushRun();
    const heading = title ? `第 ${i + 1} 页 · ${title}` : `第 ${i + 1} 页`, secChildren = [h('h3', null, heading), ...blocks], noteText = await officePptNotes(zip, sRels);
    if (noteText) secChildren.push(h('p', { class: 'slideNote' }, '备注：' + noteText));
    sections.push(h('section', { class: 'slide' }, ...secChildren));
  }
  if (hasChart) notes.push('图表不显示。');
  const imgNote = store.note(); if (imgNote) notes.push(imgNote);
  return { view: h('div', { class: 'slides' }, ...sections), note: notes.join('') };
}
function officeMarkdown(bytes) {
  let text = officeDecodeText(bytes); const total = text.length, notes = [];
  if (total > officeMAX_TEXT) { text = text.slice(0, officeMAX_TEXT); notes.push(`文件共 ${total} 字，只显示前 400,000 字。`); }
  return { view: h('div', { class: 'paper' }, markdownView(text)), note: notes.join('') };
}
function officeHtml(name, bytes) { return { view: h('iframe', { sandbox: '', srcdoc: officeDecodeText(bytes), class: 'pageFrame', title: name }), note: '网页里的脚本不运行，外面的图片不显示。' }; }
function officePlain(bytes) {
  let text = officeDecodeText(bytes);
  if (text.includes('\u0000')) throw new Error('这份文件不是文本，思维白板打不开。');
  const total = text.length, notes = [];
  if (total > officeMAX_TEXT) { text = text.slice(0, officeMAX_TEXT); notes.push(`文件共 ${total} 字，只显示前 400,000 字。`); }
  return { view: h('pre', { class: 'plain' }, text), note: notes.join('') };
}
async function previewFile(name, bytes) {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes || []), n = String(name || ''), dot = n.lastIndexOf('.');
  const ext = dot >= 0 ? n.slice(dot + 1).toLowerCase() : '';
  try {
    if (ext === 'docx') return await officeDocx(u8);
    if (ext === 'xlsx') return await officeXlsx(u8);
    if (ext === 'pptx') return await officePptx(u8);
    if (ext === 'csv' || ext === 'tsv') return officeDelimited(u8, ext);
    if (ext === 'md' || ext === 'markdown') return officeMarkdown(u8);
    if (ext === 'html' || ext === 'htm') return officeHtml(n, u8);
    return officePlain(u8);
  } catch (err) {
    if (/[\u4e00-\u9fff]/.test((err && err.message) || '')) throw err;
    throw new Error('这份文件读不出来，可能已经损坏。');
  }
}
