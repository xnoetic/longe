// 视觉令牌：色调、字体、字号、基础色（见 diagrams/README.md §3、§6）。

export const TONES = {
  navy: { strong: '#28493F', soft: '#EDF5F1', text: '#183F32' },
  teal: { strong: '#1F7A6D', soft: '#E8F5F2', text: '#155E54' },
  blue: { strong: '#2563EB', soft: '#EBF2FE', text: '#1D4ED8' },
  violet: { strong: '#6D4AA8', soft: '#F2EEFA', text: '#553A87' },
  amber: { strong: '#B7791F', soft: '#FDF6E7', text: '#8A5A12' },
  red: { strong: '#C0392B', soft: '#FDEEEC', text: '#9B2C22' },
  green: { strong: '#2F855A', soft: '#EAF6EF', text: '#22643F' },
  slate: { strong: '#64748B', soft: '#F1F5F9', text: '#334155' },
};

export const TONE_NAMES = Object.keys(TONES);
export const DEFAULT_TONE = 'navy';

export function tone(name) {
  return TONES[name] ?? TONES[DEFAULT_TONE];
}

export const FONT_SANS =
  '"PingFang SC","Hiragino Sans GB","Microsoft YaHei","Noto Sans CJK SC","Source Han Sans SC",system-ui,-apple-system,"Segoe UI",Roboto,sans-serif';
export const FONT_MONO =
  '"SF Mono","JetBrains Mono",Menlo,Consolas,"Liberation Mono",monospace';

export const COLOR = {
  bg: '#FBFCFE',
  dot: '#DCE3EC',
  title: '#0F172A',
  body: '#334155',
  muted: '#64748B',
  code: '#183F32',
  value: '#475569',
  edge: '#94A3B8',
  grid: '#E2E8F0',
  rail: '#CBD5E1',
  zebra: '#F8FAFC',
  white: '#FFFFFF',
  labelBorder: '#E2E8F0',
  labelText: '#475569',
};

// 深色配色（README §8）：与上面一一对应，浅色标记一个字节都不改，
// 深色由 SVG 内嵌样式里的属性选择器覆盖。
// 画布色刻意贴着站点深色外框 #171C26 与页面底色 #11151D，图示外框不留浅色缝。
export const DARK_COLOR = {
  bg: '#171C26',
  dot: '#2C3542',
  title: '#E8EDF4',
  body: '#C4CFDC',
  muted: '#9AA6B5',
  code: '#A9C7F0',
  value: '#AFBCCB',
  edge: '#7C8899',
  grid: '#2C3542',
  rail: '#3B4653',
  zebra: '#1B2029',
  white: '#1E242F',
  labelBorder: '#2C3542',
  labelText: '#AFBCCB',
};

// 深色下标题条保持色相、压暗到白字 ≥ 4.5:1；淡底换成同色相的低明度底；文字提亮。
export const DARK_TONES = {
  navy: { strong: '#335F9B', soft: '#172233', text: '#A9C7F0' },
  teal: { strong: '#22796C', soft: '#132B27', text: '#82D6C5' },
  blue: { strong: '#2F63D9', soft: '#16243C', text: '#93B7FA' },
  violet: { strong: '#7E5BBB', soft: '#231C31', text: '#C6AFE9' },
  amber: { strong: '#9A6414', soft: '#2B2317', text: '#E8BE7A' },
  red: { strong: '#B33B2E', soft: '#2E1E1C', text: '#EFA296' },
  green: { strong: '#2A7A52', soft: '#16261E', text: '#8FD9B0' },
  slate: { strong: '#5A6779', soft: '#20262F', text: '#C3CFDC' },
};

export const DARK_CANVAS = DARK_COLOR.bg;

// 同一个颜色值既当底色又当文字时，两套去向分开（README §8）：
// 卡片白底要变深，色块上的白字必须保持浅色。按元素角色取色见 darkFor()。
export const DARK_TEXT = {
  // 浅色里当文字用的颜色，深色下要换成对它自己底色的浅色；
  // 先按基础色（如 muted），再按色调（tone.strong 当文字时取该色调的浅色 text），
  // 最后是显式覆盖——顺序有意义，后写的赢。
  ...Object.fromEntries(
    ['title', 'body', 'muted', 'code', 'value', 'labelText'].map((key) => [COLOR[key].toUpperCase(), DARK_COLOR[key]]),
  ),
  ...Object.fromEntries(Object.entries(TONES).map(([key, value]) => [value.strong.toUpperCase(), DARK_TONES[key].text])),
  '#FFFFFF': '#F1F5F9', // 色块上的白字：深色下用不刺眼的近白色，不跟着卡片底变深
};

/** 取深色值：role 为 'text' 时先查文字专用表，遇不到再回落到通用表。 */
export function darkFor(hex, role = 'shape') {
  const key = String(hex).toUpperCase();
  if (role === 'text' && DARK_TEXT[key]) return DARK_TEXT[key];
  return DARK_MAP[key] ?? null;
}

function buildDarkMap() {
  const map = {};
  for (const [key, light] of Object.entries(COLOR)) {
    const dark = DARK_COLOR[key];
    if (light && dark) map[light.toUpperCase()] = dark;
  }
  for (const [name, palette] of Object.entries(TONES)) {
    const darkPalette = DARK_TONES[name];
    for (const slot of ['strong', 'soft', 'text']) {
      map[palette[slot].toUpperCase()] = darkPalette[slot];
    }
  }
  return map;
}

/** 浅色值（大写十六进制）→ 深色值。缺项即未覆盖的深色配色。 */
export const DARK_MAP = buildDarkMap();

export const SIZE = {
  canvasTitle: 15,
  nodeTitle: 14,
  body: 12.5,
  bodyLh: 19,
  edgeLabel: 11.5,
  badge: 12,
  pill: 12.5,
  terminal: 13,
  note: 12,
  noteLh: 18,
  groupTitle: 13,
  groupLine: 12,
  tableKey: 12,
  tableValue: 12,
  tableRow: 26,
};

export const MARGIN = 24;

export function round1(n) {
  return Math.round(n * 10) / 10;
}
