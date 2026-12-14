# 看板验证工具 vmap v0.7.2

来自 [xnoetic/vibe-map 的 v0.7.2 发行版](https://github.com/xnoetic/vibe-map/releases/tag/v0.7.2)，使用原始压缩包和[原始 MIT 许可证](LICENSE)。仅供 Linux 和 macOS 本机验证使用。产品不携带或启动这个程序。

| 发布文件 | GitHub 资产 ID | SHA-256 |
| --- | --- | --- |
| [vmap-linux-x86_64.tar.gz](https://github.com/xnoetic/vibe-map/releases/download/v0.7.2/vmap-linux-x86_64.tar.gz) | 437081682 | `3629469fe4686e3381fbb39608ba196c2e95aba6fdda25506e168f9baa59d697` |
| [vmap-linux-arm64.tar.gz](https://github.com/xnoetic/vibe-map/releases/download/v0.7.2/vmap-linux-arm64.tar.gz) | 437081686 | `54781a1ce357c32558b9838391a97675963d0397b7a5794cdcfb80d7a8596846` |
| [vmap-darwin-arm64.tar.gz](https://github.com/xnoetic/vibe-map/releases/download/v0.7.2/vmap-darwin-arm64.tar.gz) | 437081684 | `8944dc6072511071d27edb5317f553b7e705f30dc4f0bbfadfb274bdfafbd165` |

验证机临时下载发行包时曾连续超时。现在[验证脚本](../../../check-board.py)直接检查三份归档的摘要，只在临时目录取出与本机系统和架构匹配的单个文件。升级时从同一发行页核对源码、许可证、资产 ID 与摘要，同步更新脚本和本表。在仓库根通过 `bash build/check-workspace.sh` 或 `bash build/verify.sh` 核实完整测试和实际渲染。
