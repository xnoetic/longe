// 犀皮漆：先起花，再一层层换着颜色上漆，最后磨平，花纹自己出来。
// 画面只由传进来的参数决定，同样的参数总是同一张。
const VERT = `#version 300 es
void main(){ gl_Position = vec4(vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2. - 1., 0., 1.); }`;

const FRAG = `#version 300 es
precision highp float;
precision highp int;
precision highp sampler2DArray;
out vec4 o;
uniform vec2 uRes, uShift, uLight;
uniform vec3 uEye, uHalf, uSeed;
uniform mat3 uCam;
uniform float uLens, uCut, uLeg, uCoat, uDepth, uBase, uPhase, uPeriod, uRoom, uGlow, uCoats, uFlat, uWear, uShade, uBare;
uniform vec4 uPress;
uniform vec4 uBump[36];
uniform int uCount, uChars;
uniform vec4 uChar[4];   // 中心 x y、半宽、写到几成
uniform float uRise[4];  // 每个字高出多少层
uniform vec3 uPaper;
uniform sampler2D uStrata;
uniform sampler2DArray uGlyph;

uvec2 pcg(uvec2 v){
  v = v * 1664525u + 1013904223u;
  v.x += v.y * 1664525u; v.y += v.x * 1664525u; v ^= v >> 16u;
  v.x += v.y * 1664525u; v.y += v.x * 1664525u; v ^= v >> 16u;
  return v;
}
vec2 rnd(ivec2 c){ return vec2(pcg(uvec2(c + 40000))) * (2. / 4294967295.) - 1.; }
vec2 noise(vec2 x){
  vec2 i = floor(x), f = x - i, u = f * f * f * (f * (f * 6. - 15.) + 10.);
  ivec2 c = ivec2(i);
  return mix(mix(rnd(c), rnd(c + ivec2(1, 0)), u.x), mix(rnd(c + ivec2(0, 1)), rnd(c + ivec2(1, 1)), u.x), u.y);
}
float smax(float a, float b, float k){ float h = max(k - abs(a - b), 0.) / k; return max(a, b) + h * h * h * k / 6.; }

float pad(vec2 p){
  float r = p.y > 0. ? .16 : .6;
  vec2 q = abs(p + vec2(0., .02)) - vec2(.93 - .05 * p.y, .84) + r;
  return min(max(q.x, q.y), 0.) + length(max(q, 0.)) - r;
}
float worn(vec2 p){
  vec2 s = p + uSeed.xy, d = p - vec2(0., .75);
  vec2 n = noise(s * 1.9), m = noise(s * 5.1 + 11.), l = noise(s * 12. - 5.);
  float rho = (length(d) - 1.17 + .05 * n.x + .02 * m.x) / (.27 + .05 * n.y), phi = atan(d.x, -d.y) / .66;
  float a = exp(-rho * rho * 1.15) * pow(max(1. - phi * phi, 0.), .75);
  return .12 + uWear * a * (1. + .22 * n.x + .16 * m.y + .05 * l.x);
}

// 磨平以后，这一点露出的是第几层。ink 是到笔画边的距离，笔画里面是负的
float field(vec2 p, out float ink){
  ink = 9.;
  if (uFlat > 1.5) return worn(p);
  vec2 s = p + uSeed.xy;
  vec2 n = noise(s * 1.7), m = noise(s * 4.3 + 11.), l = noise(s * 10.5 - 5.);
  float w = 1. + .34 * n.x + .2 * m.y + .07 * l.x;
  // 地子：行云流水
  vec2 q = s * vec2(1.05, 1.5) + n * .5 + m * .16;
  float h = uBase * (.5 + .52 * noise(q * 1.25 + 31.).x + .3 * noise(q * 2.9 - 17.).y) - uBare;
  // 一朵朵圆花
  for (int i = 0; i < uCount; i++) {
    vec4 b = uBump[i];
    vec2 d = p - b.xy;
    float r = length(d), a = atan(d.y, d.x), f = fract(b.w * 7.31);
    r *= 1. + .17 * sin(a * 2. + b.w) + .11 * sin(a * 3. - b.w * 2.3) + .05 * sin(a * 5. + b.w * 5.);
    r = r - .035 - .05 * f;
    h = smax(h, b.z - max(r, r * .22) * uCoat * w, 3.4);
  }
  // 字：笔画也是一道道起的花
  for (int i = 0; i < uChars; i++) {
    vec4 c = uChar[i];
    if (c.w <= 0.) continue;
    vec2 u = (p - c.xy) / c.z, e = clamp(u, -.985, .985);
    // 在方格外面：先找到最近的笔画，再看连过去的线从哪儿穿过方格的边
    if (e != u) for (int k = 0; k < 3; k++) {
      vec2 a = texelFetch(uGlyph, ivec3(ivec2((e * .5 + .5) * vec2(textureSize(uGlyph, 0).xy)), i), 0).xy, v = u - a;
      float t = 1.;
      if (abs(u.x) > .985) t = min(t, (sign(u.x) * .985 - a.x) / v.x);
      if (abs(u.y) > .985) t = min(t, (sign(u.y) * .985 - a.y) / v.y);
      e = a + v * t;
    }
    float d = (distance(u, e) + textureLod(uGlyph, vec3(e * .5 + .5, float(i)), 0.).z) * c.z;
    h = smax(h, uRise[i] - max(d, 0.) * uCoat * 1.12 * (1. + .2 * n.x + .1 * m.x), 2.2);
    ink = min(ink, d + (1. - c.w) * .07);
  }
  vec2 k = p - uPress.xy;
  h -= uPress.w * exp(-dot(k, k) / (uPress.z * uPress.z));
  return h;
}

float soft(float x, float a, float b, float w){ return smoothstep(a - w, a + w, x) * (1. - smoothstep(b - w, b + w, x)); }
// 屋里的光：头顶一扇长窗，远处是墙
vec3 env(vec3 r, float blur){
  float up = max(r.y, .06);
  vec2 w = r.xz / up - uLight;
  w = mat2(.92, .39, -.39, .92) * w;
  float a = soft(w.x, -.085, .085, blur) * soft(w.y, -.62, .62, blur * 1.5) * (1. - .8 * soft(w.x, -.004, .004, .004 + blur * .3)) + .5 * soft(w.x, .15, .18, blur) * soft(w.y, -.5, .7, blur * 1.5);
  vec3 wall = mix(vec3(.03, .031, .035), vec3(.12, .068, .048) * mix(.85, .14, smoothstep(-.02, .36, r.y)) * mix(.25, 1., smoothstep(-.35, 0., r.y)), uRoom);
  return wall + vec3(1., .95, .86) * a * mix(.62 + .5 * smoothstep(-.6, .6, w.y), 1.95, uRoom);
}

vec3 lacquer(vec3 P, vec3 N, vec3 V, bool top){
  vec2 p = vec2(P.x, -P.z);
  float ink, h = field(p, ink) - P.y * uDepth;
  vec2 px = dFdx(p), py = dFdy(p);
  float det = px.x * py.y - px.y * py.x, hx = dFdx(h), hy = dFdy(h);
  vec2 g = abs(det) > 1e-12 ? vec2(hx * py.y - hy * px.y, hy * px.x - hx * py.x) / det : vec2(0.);
  float gl = length(g);
  float cw = max(.12, fwidth(h) * .75), cover = smoothstep(-cw, cw, h);
  g *= min(1., 60. / max(gl, 1e-3)) * cover;
  vec4 c = texture(uStrata, vec2((max(h, 0.) + uPhase) / uPeriod, .5));
  c.rgb *= c.rgb;
  vec4 ground = vec4(.0052, .0042, .0038, 0.);
  c = mix(ground, c, cover * (1. - smoothstep(uCoats - .003, uCoats + .003, -P.y)));
  // 漆有厚薄，颜色里带一点云
  vec2 s = p + uSeed.xy;
  float cloud = uFlat > 1.5 ? .3 : 1.;
  c.rgb *= 1. + cloud * (.16 * noise(s * 3.1 + 3.).x + .1 * noise(s * 13.).y) + .05 * rnd(ivec2(floor(s * 520.))).x;
  float aa = max(fwidth(ink), 1e-4) * .8;
  float moat = top ? smoothstep(.034 + aa, .026, ink) : 0.;
  float line = top ? smoothstep(aa, -aa, ink) : 0.;
  c = mix(c, ground, moat);
  vec4 gold = vec4(vec3(.84, .60, .27) * (1. + .22 * noise(s * vec2(3., 9.)).x + .1 * noise(s * 38.).y), 1.);
  c = mix(c, gold, line);
  // 磨得再平，层和层之间还是有一点棱
  vec2 dir = g / max(gl, 1e-3);
  float side = dot(dir, vec2(-.6, .8));
  vec4 c2 = texture(uStrata, vec2((max(h, 0.) + uPhase + side * .11) / uPeriod, .5));
  float ridge = (dot(c2.rgb * c2.rgb, vec3(.4, .5, .1)) - dot(texture(uStrata, vec2((max(h, 0.) + uPhase - side * .11) / uPeriod, .5)).rgb, vec3(.4, .5, .1)) * dot(c2.rgb, vec3(.33))) * cover * (1. - moat);
  // 清漆那一层亮
  vec3 n = top ? normalize(N + vec3(-g.x, 0., g.y) * .00055 * (1. - max(line, moat)) + vec3(noise(s * 1.1).x, 0., noise(s * 1.3 + 9.).y) * .012) : N;
  vec3 r = reflect(-V, n);
  float f = .04 + .96 * pow(1. - max(dot(n, V), .22), 5.); // 擦着边看不能太亮，不然轮廓上一圈白线
  vec3 key = normalize(vec3(-.55, .95, .12));
  float lit = mix(1., .38 + .78 * max(dot(n, key), 0.), uRoom);
  vec3 metal = c.rgb * (.74 + .5 * env(r, .5) + .1 * noise(s * vec2(130., 18.)).x + .08 * rnd(ivec2(floor(s * 700.))).y);
  vec2 pool = p - vec2(-.35, .3);
  float lamp = mix(.5 + .72 * exp(-dot(pool, pool) * .34), 1., uRoom) * uGlow;
  vec3 col = mix(c.rgb * lit, metal, c.a) * lamp;
  col += max(ridge, 0.) * .22 * lamp;
  return col + env(r, mix(.018, .08, uRoom)) * f * (1. - .5 * c.a);
}

float box(vec3 p, vec3 b, float r){ vec3 q = abs(p) - b + r; return length(max(q, 0.)) + min(max(q.x, max(q.y, q.z)), 0.) - r; }
float map(vec3 p){
  float d = box(p - vec3(0., -uHalf.y - uCut * .5, 0.), uHalf - vec3(0., uCut * .5, 0.), .04);
  if (uLeg > 0.) d = min(d, box(vec3(abs(p.x) - uHalf.x + .36, p.y + 2. * uHalf.y + uLeg * .5, p.z), vec3(.075, uLeg * .5 + .02, uHalf.z * .84), .03));
  return d;
}
vec3 normal(vec3 p){
  vec2 e = vec2(.0009, -.0009);
  return normalize(e.xyy * map(p + e.xyy) + e.yyx * map(p + e.yyx) + e.yxy * map(p + e.yxy) + e.xxx * map(p + e.xxx));
}
float blot(vec2 p, vec2 b, float w){ vec2 a = smoothstep(-b - w, -b + w, p) - smoothstep(b - w, b + w, p); return a.x * a.y; }

void main(){
  vec2 ndc = (gl_FragCoord.xy / uRes) * 2. - 1.;
  ndc.x *= uRes.x / uRes.y;
  vec2 uv = gl_FragCoord.xy / uRes * 2. - 1.;
  float vig = smoothstep(.98, .22, max(abs(uv.x), abs(uv.y)));
  if (uFlat > 0.) {
    vec2 p = ndc / uLens;
    bool disc = uFlat < 1.5;
    float d = disc ? length(p) - 1. : pad(p), aa = fwidth(d);
    vec2 q = p - vec2(.035, -.085);
    float sh = disc ? length(q) - 1. : pad(q);
    vec3 col = uPaper + vec3(.034, .015, .011) * exp(-dot(p, p) * .95) * vig;
    col *= 1. - uShade * (.68 * smoothstep(.13, -.12, sh) + .32 * smoothstep(.055, -.02, sh));
    vec2 e = vec2(dFdx(d), dFdy(d)); e /= max(length(e), 1e-6);
    float rim = smoothstep(-.11, -.005, d); rim *= rim;
    vec3 N = normalize(vec3(e.x * rim, 1., -e.y * rim)), V = normalize(vec3(-p.x * .3, 1., p.y * .3));
    vec3 c = lacquer(vec3(p.x, 0., -p.y), N, V, true);
    float lip = disc ? .055 : .05;
    float rimLight = clamp(dot(e, vec2(-.55, .83)) * .5 + .5, 0., 1.);
    vec3 edge = vec3(.011, .0075, .0065) + env(reflect(-V, N), .14) * .12 + vec3(.068, .039, .022) * rimLight * smoothstep(-lip, -.004, d);
    vec3 thread = vec3(.78, .54, .22) * (.78 + .38 * dot(e, vec2(-.6, .8)));
    if (!disc) c *= 1. - .34 * smoothstep(-.42, -.02, d);
    c = mix(c, thread, smoothstep(-aa, aa, d + lip + .016));
    c = mix(c, edge, smoothstep(-aa, aa, d + lip));
    col = mix(col, c, smoothstep(aa * .7, -aa * .7, d));
    col = mix(col * 12.92, 1.055 * pow(max(col, 0.), vec3(1. / 2.4)) - .055, step(.0031308, col));
    o = vec4(col + rnd(ivec2(gl_FragCoord.xy)).x * .0022, 1.);
    return;
  }
  vec3 rd = normalize(uCam * vec3((ndc - uShift) / uLens, 1.));
  float px = 1. / (uLens * uRes.y * .5);
  float t = rd.y < 0. ? (-uCut - uEye.y) / rd.y : 1e5;
  float ground = -2. * uHalf.y - uLeg, tf = rd.y < 0. ? (ground - uEye.y) / rd.y : 1e5;
  vec3 P = uEye + rd * t, N = vec3(0., 1., 0.);
  float cov = 1.;
  // 台面当中直接算；边和腿沿着视线一步步找
  if (any(greaterThan(abs(P.xz), uHalf.xz - .045)) || t > 9e4) {
    float s = max(0., (.03 - uEye.y) / min(rd.y, -1e-3)), near = 9., at = s;
    cov = 0.;
    for (int i = 0; i < 80; i++) {
      float d = map(uEye + rd * s), c = d / (s * px);
      if (c < near) { near = c; at = s; }
      if (c < .12) { cov = 1.; break; }
      s += max(d * .92, s * px * .3); // 擦着边走的光线步子不能太碎，不然走不到后面的桌腿
      if (s > min(tf, 40.)) break;
    }
    cov = max(cov, 1. - near);
    P = uEye + rd * at;
    N = normal(P);
  }
  // 求导要连着算，漆面放在分支外头
  vec3 skin = lacquer(P, N, -rd, N.y > .985);
  vec3 col = uPaper;
  if (rd.y < 0.) {
    vec2 f = (uEye + rd * tf).xz;
    vec2 fp = (f - vec2(-.18, -.28)) / (uHalf.xz * 1.45 + .55);
    col += vec3(.052, .021, .014) * exp(-dot(fp, fp) * .62) * vig * uRoom;
    float sh = .48 * blot(f - vec2(.16, .1), uHalf.xz * vec2(1.02, .94), .58);
    if (uLeg > 0.) sh += .55 * blot(vec2(abs(f.x) - uHalf.x + .36, f.y), vec2(.09, uHalf.z * .84), .12);
    else sh += .62 * blot(f, uHalf.xz, .12);
    col *= 1. - min(sh, .92);
  }
  if (P.y < -2. * uHalf.y - .012) {
    float f = .04 + .96 * pow(1. - max(dot(N, -rd), .22), 4.5), under = .3 + .7 * smoothstep(0., .55, -2. * uHalf.y - P.y);
    vec3 keyL = normalize(vec3(-.55, .85, .45));
    vec3 rimL = normalize(vec3(.75, .35, -.55));
    vec3 legCol = vec3(.0085, .0056, .0048) * (.5 + .95 * max(dot(N, keyL), 0.)) + vec3(.024, .011, .008) * max(dot(N, rimL), 0.) * .5;
    skin = (legCol + (vec3(.11, .062, .038) + env(reflect(rd, N), .18) * .45) * f * .5) * under;
  }
  col = mix(col, skin, clamp(cov, 0., 1.));
  col = max(col, 0.);
  col = mix(col * 12.92, 1.055 * pow(col, vec3(1. / 2.4)) - .055, step(.0031308, col));
  o = vec4(col + (rnd(ivec2(gl_FragCoord.xy)).x) * .0022, 1.);
}`;

const linear = (hex) => [1, 3, 5].map((i) => {
  const v = parseInt(hex.slice(i, i + 2), 16) / 255;
  return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
});

// 一层层的颜色和厚薄。大片的朱和墨压底，几道细金线成束地走
export const COATS = {
  ink: '#150e0b', soot: '#2a1510', red: '#9c2114', rust: '#6b180e', ember: '#b83a18', amber: '#b9791f', honey: '#d39c3a', moss: '#48573a', gold: '#e6b856',
};
const ORDER = `ink 1 gold .1 red .3 ink .13 red 1.5 gold .1 ink .2 gold .08 rust .4 ink .14 amber .26 ink .12 rust .7 soot .5 gold .1 rust .3 red 1.8
 ink .14 honey .16 ink .12 honey .1 ink .7 moss .24 ink .16 gold .08 red .8 ember .3 ink .13 gold .1 ink 1.3 rust .3 gold .08 rust .4 amber .3 ink .13 amber .14 red 1.2 ink .13
 gold .1 ink .22 red .32 soot .8 moss .16 honey .12 ink .18 ember .5 rust .7 gold .1`;

export function strata(order = ORDER, size = 4096) {
  const coats = order.trim().split(/\s+/).reduce((a, w, i) => (i % 2 ? (a.at(-1).push(+w), a) : [...a, [w]]), []);
  const period = coats.reduce((s, [, w]) => s + w, 0);
  const px = new Float32Array(size * 4);
  let i = 0;
  let from = 0;
  for (const [name, w] of coats) {
    const c = linear(COATS[name]);
    const to = from + w;
    for (; i < size && (i + 0.5) / size * period <= to + 1e-6; i++) {
      const k = ((i + 0.5) / size * period - from) / w; // 每层里头亮、边上沉
      const shade = name === 'gold' ? 1 : 1.12 - 0.3 * k * k;
      for (let n = 0; n < 3; n++) px[i * 4 + n] = c[n] * shade;
      px[i * 4 + 3] = name === 'gold' ? 1 : 0;
    }
    from = to;
  }
  // 上一层会渗一点进下一层
  const seep = Math.round(size / period * 0.035);
  const raw = px.slice();
  for (i = 0; i < size; i++) for (let n = 0; n < 4; n++) {
    let v = 0;
    for (let d = -seep; d <= seep; d++) v += raw[((i + d + size) % size) * 4 + n];
    px[i * 4 + n] = v / (seep * 2 + 1);
  }
  // 漆是半透的：金线旁边的颜色会被照亮一点
  const out = new Uint8Array(size * 4);
  const reach = Math.round(size / period * 0.22);
  for (i = 0; i < size; i++) {
    let glow = 0;
    for (let d = -reach; d <= reach; d += 2) glow += px[((i + d + size) % size) * 4 + 3] * (1 - Math.abs(d) / reach) * 2 / reach;
    const metal = px[i * 4 + 3];
    const lift = [0.1, 0.045, 0.012];
    for (let n = 0; n < 3; n++) out[i * 4 + n] = Math.round(255 * Math.sqrt(Math.min(1, px[i * 4 + n] + (1 - metal) * glow * lift[n])));
    out[i * 4 + 3] = metal * 255;
  }
  return { data: out, size, period };
}

// 到笔画边的距离，连同最近那一点在哪儿
export function distance(canvas) {
  const { width: w, height: h } = canvas;
  const a = canvas.getContext('2d', { willReadFrequently: true }).getImageData(0, 0, w, h).data;
  const run = (inside) => {
    const n = w * h;
    const f = new Float32Array(n);
    const from = new Int32Array(n);
    for (let i = 0; i < n; i++) {
      const v = a[i * 4 + 3] / 255;
      const c = inside ? 1 - v : v;
      f[i] = c >= 0.999 ? 0 : c <= 0.001 ? 1e10 : Math.max(0, 0.5 - c) ** 2;
      from[i] = i;
    }
    const m = Math.max(w, h);
    const v = new Int32Array(m);
    const z = new Float32Array(m + 1);
    const g = new Float32Array(m);
    const src = new Int32Array(m);
    const pass = (start, step, len) => {
      for (let i = 0; i < len; i++) {
        g[i] = f[start + i * step];
        src[i] = from[start + i * step];
      }
      let k = 0;
      v[0] = 0;
      z[0] = -1e20;
      z[1] = 1e20;
      for (let i = 1; i < len; i++) {
        let s;
        do s = (g[i] + i * i - g[v[k]] - v[k] * v[k]) / (2 * i - 2 * v[k]);
        while (s <= z[k] && --k > -1);
        k++;
        v[k] = i;
        z[k] = s;
        z[k + 1] = 1e20;
      }
      for (let i = 0, j = 0; i < len; i++) {
        while (z[j + 1] < i) j++;
        f[start + i * step] = (i - v[j]) ** 2 + g[v[j]];
        from[start + i * step] = src[v[j]];
      }
    };
    for (let x = 0; x < w; x++) pass(x, w, h);
    for (let y = 0; y < h; y++) pass(y * w, 1, w);
    return [f, from];
  };
  const [out, near] = run(false);
  const [inn] = run(true);
  let far = new Float32Array(w * h);
  for (let i = 0; i < far.length; i++) far[i] = Math.sqrt(out[i]) - Math.sqrt(inn[i]);
  // 抹两遍，笔画边上就没有像素的台阶
  for (const step of [1, w, 1, w]) {
    const next = far.slice();
    for (let i = step; i < far.length - step; i++) next[i] = (far[i - step] + 2 * far[i] + far[i + step]) / 4;
    far = next;
  }
  const px = new Float32Array(w * h * 4);
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      const i = y * w + x;
      const j = ((h - 1 - y) * w + x) * 4; // 上下翻过来，和画面的 y 朝上一致
      px[j] = ((near[i] % w) + 0.5) / w * 2 - 1;
      px[j + 1] = 1 - (Math.floor(near[i] / w) + 0.5) / h * 2;
      px[j + 2] = far[i] * 2 / w;
    }
  }
  return px;
}

export class Lacquer {
  constructor(canvas, { alpha = false, keep = false, order } = {}) {
    const gl = canvas.getContext('webgl2', { alpha, antialias: false, depth: false, stencil: false, powerPreference: 'high-performance', preserveDrawingBuffer: keep });
    if (!gl) throw new Error('没有 WebGL2');
    this.canvas = canvas;
    this.gl = gl;
    const shader = (type, src) => {
      const s = gl.createShader(type);
      gl.shaderSource(s, src);
      gl.compileShader(s);
      return s;
    };
    const vs = shader(gl.VERTEX_SHADER, VERT);
    const fs = shader(gl.FRAGMENT_SHADER, FRAG);
    const p = (this.program = gl.createProgram());
    gl.attachShader(p, vs);
    gl.attachShader(p, fs);
    gl.linkProgram(p);
    if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error(gl.getShaderInfoLog(fs) || gl.getProgramInfoLog(p) || '着色器没编过');
    gl.useProgram(p);
    this.at = {};
    for (let i = 0; i < gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS); i++) {
      const { name } = gl.getActiveUniform(p, i);
      this.at[name.replace('[0]', '')] = gl.getUniformLocation(p, name);
    }
    gl.bindVertexArray(gl.createVertexArray());
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
    this.coat(order);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    const aniso = gl.getExtension('EXT_texture_filter_anisotropic');
    if (aniso) gl.texParameteri(gl.TEXTURE_2D, aniso.TEXTURE_MAX_ANISOTROPY_EXT, 4);
    gl.uniform1i(this.at.uStrata, 0);
    this.write([new Float32Array(4)], 1);
    gl.uniform1i(this.at.uGlyph, 1);
  }

  // 换一套漆的颜色和次序
  coat(order) {
    const { gl } = this;
    const { data, size, period } = strata(order);
    this.period = period;
    gl.activeTexture(gl.TEXTURE0);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA8, size, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, data);
    gl.generateMipmap(gl.TEXTURE_2D);
  }

  // 每个字一层，size 见方
  write(list, size) {
    const { gl } = this;
    gl.activeTexture(gl.TEXTURE1);
    gl.deleteTexture(this.glyph);
    this.glyph = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D_ARRAY, this.glyph);
    gl.texStorage3D(gl.TEXTURE_2D_ARRAY, 1, gl.RGBA16F, size, size, list.length);
    list.forEach((px, i) => gl.texSubImage3D(gl.TEXTURE_2D_ARRAY, 0, 0, 0, i, size, size, 1, gl.RGBA, gl.FLOAT, px));
    for (const [k, v] of [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]]) gl.texParameteri(gl.TEXTURE_2D_ARRAY, k, v);
    this.chars = list.length;
  }

  draw(s) {
    const { gl, at, canvas } = this;
    const { width: w, height: h } = canvas;
    gl.viewport(0, 0, w, h);
    const f = (k, v) => gl.uniform1f(at[k], v);
    gl.uniform2f(at.uRes, w, h);
    gl.uniform2fv(at.uShift, s.shift ?? [0, 0]);
    gl.uniform2fv(at.uLight, s.light ?? [-0.2, 0]);
    if (s.cam) {
      gl.uniform3fv(at.uEye, s.cam.eye);
      gl.uniformMatrix3fv(at.uCam, false, s.cam.basis);
      gl.uniform3fv(at.uHalf, s.half);
    }
    f('uLens', s.cam?.lens ?? s.zoom ?? 1);
    gl.uniform3fv(at.uSeed, s.seed ?? [0, 0, 0]);
    f('uCut', s.cut ?? 0);
    f('uLeg', s.leg ?? 0);
    f('uCoat', s.coat ?? 30);
    f('uDepth', s.depth ?? 40);
    f('uBase', s.base ?? 8);
    f('uPhase', s.phase ?? 0);
    f('uPeriod', this.period);
    f('uRoom', s.room ?? 0);
    f('uGlow', s.glow ?? 1);
    f('uCoats', s.coats ?? 9);
    f('uFlat', s.flat ?? 0);
    f('uWear', s.wear ?? 0);
    f('uBare', s.bare ?? 0);
    f('uShade', s.shade ?? 1);
    gl.uniform4fv(at.uPress, s.press ?? [0, 0, 1, 0]);
    const n = Math.min(36, s.bumps?.length ?? 0);
    gl.uniform1i(at.uCount, n);
    if (n) gl.uniform4fv(at.uBump, new Float32Array(s.bumps.slice(0, n).flat()));
    const c = Math.min(this.chars, s.chars?.length ?? 0);
    gl.uniform1i(at.uChars, c);
    if (c) {
      gl.uniform4fv(at.uChar, new Float32Array(s.chars.slice(0, c).flatMap((x) => x.box)));
      gl.uniform1fv(at.uRise, new Float32Array(s.chars.slice(0, c).map((x) => x.rise)));
    }
    gl.uniform3fv(at.uPaper, s.paper ?? PAPER);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
  }
}
export const PAPER = linear('#140d0b');

// 机位：绕着 target 转，el 是抬头角，90 度就是从正上方往下看
export function camera({ target = [0, 0, 0], dist, el = 90, az = 0, fov = 28 }) {
  const e = el * Math.PI / 180;
  const a = az * Math.PI / 180;
  const out = [Math.sin(a) * Math.cos(e), Math.sin(e), Math.cos(a) * Math.cos(e)];
  const right = [Math.cos(a), 0, -Math.sin(a)];
  const fwd = out.map((v) => -v);
  const up = [right[1] * fwd[2] - right[2] * fwd[1], right[2] * fwd[0] - right[0] * fwd[2], right[0] * fwd[1] - right[1] * fwd[0]];
  return { eye: target.map((v, i) => v + out[i] * dist), basis: new Float32Array([...right, ...up, ...fwd]), lens: 1 / Math.tan(fov * Math.PI / 360) };
}

// 和着色器里同一套随机数，点下去之前先知道那一点现在是第几层
const mul = Math.imul;
function pcg(x, y) {
  x = (mul(x, 1664525) + 1013904223) | 0;
  y = (mul(y, 1664525) + 1013904223) | 0;
  for (let i = 0; i < 2; i++) {
    x = (x + mul(y, 1664525)) | 0;
    y = (y + mul(x, 1664525)) | 0;
    x ^= x >>> 16;
    y ^= y >>> 16;
  }
  return [(x >>> 0) * (2 / 4294967295) - 1, (y >>> 0) * (2 / 4294967295) - 1];
}
function noise(x, y) {
  const i = Math.floor(x);
  const j = Math.floor(y);
  const e = (f) => f * f * f * (f * (f * 6 - 15) + 10);
  const u = e(x - i);
  const v = e(y - j);
  const [a, b, c, d] = [[0, 0], [1, 0], [0, 1], [1, 1]].map(([p, q]) => pcg(i + p + 40000, j + q + 40000));
  return [0, 1].map((n) => (a[n] * (1 - u) + b[n] * u) * (1 - v) + (c[n] * (1 - u) + d[n] * u) * v);
}
export function height([x, y], { bumps, base, coat, seed, bare = 0 }) {
  const s = x + seed[0];
  const t = y + seed[1];
  const n = noise(s * 1.7, t * 1.7);
  const m = noise(s * 4.3 + 11, t * 4.3 + 11);
  const w = 1 + 0.34 * n[0] + 0.2 * m[1];
  const q = [s * 1.05 + n[0] * 0.5 + m[0] * 0.16, t * 1.5 + n[1] * 0.5 + m[1] * 0.16];
  let h = base * (0.5 + 0.52 * noise(q[0] * 1.25 + 31, q[1] * 1.25 + 31)[0] + 0.3 * noise(q[0] * 2.9 - 17, q[1] * 2.9 - 17)[1]) - bare;
  for (const [bx, by, z] of bumps) {
    const r = Math.hypot(x - bx, y - by) - 0.06;
    h = Math.max(h, z - Math.max(r, r * 0.22) * coat * w);
  }
  return h;
}
