# Longe 品牌资源

以下文件来自 `xnoetic/longe-legacy` 的 `7d9f6a6c78c72ac2d0db4843995c2861809e18a4`。主标、吊坠和字标按原字节保存，日景与字体许可仅清理文件末尾多余空行。保留 MIT 和 Jacquard 24 的 OFL 许可。下表文件用于 Longe 内置帮助。

经典工作台使用同一提交 `web/packages/longe/client-ui-brand/src/client/approved-logo.ts` 中已用于运行界面的 `PRIMARY_MARKS[24]`（应用横栏、窄屏项目栏）和 `PENDANT_MARKS[48]`（新会话），以内联 SVG 形式保留像素路径。签名包保留来自同目录 `brand.css.ts` 的吊绳与摆动样式及 MIT 许可。Host 显示工作台时改用静态印记。印记中间按 #58 换成与横栏相同的 `PRIMARY_MARKS[24]`，由 `web/index.html` 的 `#workbenchAppearance` 覆盖，签名包不变。

工作台的山水由 [landscape.js](../landscape.js) 用 Canvas 绘制，节气转盘的刻度由 [season.js](../season.js) 用 SVG 绘制。题记和盘上的节气名使用系统自带的行书字体（macOS 的行楷、Windows 上随 Office 安装的华文行楷），没有时退为楷体或宋体，仓库不附带字体文件。近景、远景与日夜配色都在本地生成。日期按本机日历切换，沿用 #58 的 21 世纪估算并校正 2026 年雨水。2024 至 2036 年的日期对照过[香港天文台年历](https://www.hko.gov.hk/en/gts/time/conversion.htm)。其他年份为估计值，画面不指示精确交节时刻。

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
