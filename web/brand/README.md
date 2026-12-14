# Longe 品牌资源

以下文件来自 `xnoetic/longe-legacy` 的 `7d9f6a6c78c72ac2d0db4843995c2861809e18a4`。主标、吊坠和字标按原字节保存，日景与字体许可仅清理文件末尾多余空行。保留 MIT 和 Jacquard 24 的 OFL 许可。下表文件用于 Longe 内置帮助。

经典工作台使用同一提交 `web/packages/longe/client-ui-brand/src/client/approved-logo.ts` 中已用于运行界面的 `PRIMARY_MARKS[24]`（项目栏）和 `PENDANT_MARKS[48]`（新会话），以内联 SVG 形式保留像素路径。摆动与吊绳取自同目录 `brand.css.ts`。工作台签名包中同时附有 MIT 许可。

| 本机文件 | 上游路径 |
| --- | --- |
| `seal.svg` | `public/favicon.svg` |
| `pendant.svg` | `open-design/proposal/logo/v3/pendant-l/svg/s1k-128-wax.svg` |
| `wordmark-display.svg` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/brand/wordmark-display.svg` |
| `LICENSE-jacquard.txt` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/fonts/LICENSE-jacquard.txt` |
| `LICENSE` | `LICENSE` |
| `day-far.svg` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/scenes/day-far.svg` |
| `day-mid.svg` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/scenes/day-mid.svg` |
| `day-near.svg` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/scenes/day-near.svg` |
| `day-clouds.svg` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/scenes/day-clouds.svg` |
| `day-orb.svg` | `web/packages/longe/client-ui-brand/assets/themes/xiliu/scenes/day-orb.svg` |

`help-cover.css` 的色值取自同版本 `web/packages/longe/client-ui-brand/assets/themes/xiliu/tokens.css` 的日间主题。吊坠摆幅取自 `web/packages/longe/client-ui-brand/src/client/brand.css.ts`。所有动效只短暂播放，正文沿用宿主字体。

## 节气背景（D-29）

`terms/` 下的 72 个文件由 `tools/brand/shanshui.py` 生成，不手改：每个节气一张日景（`<节气>-day.svg`）、一张夜景（`-night.svg`）和一张项目栏竖图（`-rail.svg`）。山形各节气共用，季节靠色调和物候区分：雪、雨、柳、桃梨、荷、麦稻、桂、菊、枫、冰。Host 在 `web/shell.js` 的 `solarTerm` 里按本机日期选节气，顺序与脚本的 `TERMS` 一致。改了脚本后重跑 `python3 tools/brand/shanshui.py`，`build/verify.py` 用 `--check` 核对文件没有过期。

工作台吊坠的蜡封中间原本压印的是另一套像素 L，D-29 起换成与横栏左端相同的 Longe 标记（`web/index.html` 的 `i-longe`），压印处用蜡封红色填平。
