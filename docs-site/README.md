# Longe 开发手册

从 [XP 文档站资源](https://github.com/xnoetic/xnoetic-platform/tree/ffe1fca4172f0940d347b7b47f0cb6856b7ffd04/resources/foundation/docs-site)引入。移除借阅样例与公开部署脚本，以 `../semantics` 为术语和流程图的来源。仓库可直接阅读的入口是[全局规划](../docs/global-plan.md)和[进度看板](../docs/board.md)。

编辑流转页时，对应修改 `semantics/host/specs/*.diagram.json` 与 `content/flows/*.md`。使用 Node 24 及以上版本，`npm ci` 安装锁定依赖，`npm run generate` 更新派生文件，`npm run dev -- --host 127.0.0.1` 仅供本机预览。看板渲染方式见[看板说明](../board/README.md)。

检查顺序为核对已提交图和词表、核对符号及链接、构建站点。在本机仓库根目录运行 `bash build/verify.sh` 检查整个项目。禁止把开发版、看板或构建目录推到公开 Pages。
