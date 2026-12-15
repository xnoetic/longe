# xterm.js

用户终端的屏幕绘制，从 npm 官方包原样复制，没有修改，不含源码映射。只由宿主页在首次打开终端时加载，不访问网络。

| 文件 | 来源 | 许可 | SHA-256 |
| --- | --- | --- | --- |
| `xterm.mjs`、`xterm.css` | `@xterm/xterm` 6.0.0 的 `lib/xterm.mjs`、`css/xterm.css` | [MIT](LICENSE) | `b336ec65a086c056d4804b3d4c2347da5663d3f23c3f25be866467bd8857ad59`、`854a7c0fb70e8b1a083c16797ab827299fb18744f5ad34f227b48337e33293c6` |
| `addon-fit.mjs` | `@xterm/addon-fit` 0.11.0 的 `lib/addon-fit.mjs` | [MIT](LICENSE-addon-fit) | `2d87e1bddc73be9111de8beee5370c3bb7aac9c94e18e6f245f02ca741ef1769` |

升级时从 npm 重新取包，核对许可与摘要，再运行终端的浏览器用例。
