// 封面图和分享图从这一页截，只在本机预览里有。?og 带上名字那一行，?q=1 是退远看整张桌子。
import { Lacquer } from '/lacquer.js';
import { aim, plan, scene } from '/stage.js';
import { title } from '/title.js';

const query = new URLSearchParams(location.search);
const canvas = document.querySelector('canvas');
canvas.width = innerWidth * devicePixelRatio;
canvas.height = innerHeight * devicePixelRatio;
const lac = new Lacquer(canvas, { keep: true });
lac.write(title(320), 320);
const table = plan(innerWidth / innerHeight, 1);
const shot = aim(table, Number(query.get('q') ?? 0));
lac.draw({ ...scene(table, Number(query.get('grown') ?? 1)), ...shot, room: shot.k, glow: 1 + 0.08 * shot.k, light: [-0.1, 0] });
if (!query.has('og')) document.querySelector('footer').remove();
