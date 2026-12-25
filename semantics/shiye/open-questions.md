# 拾页笔记：待裁定事项

目前无阻塞 `#136` 的未决项。以下为按 [D-105](../decisions.md) 与既有裁定采用的工程默认，供所有者随时修订：

1. 正式只读资源接口命名定为 `longe.resource.read@1`（含 `listContainers`、`listItems`、`readContainer`、`readItem` 四项只读操作），供拾页及未来任何第三方只读资料应用复用；`listContainers` 仅限宿主受信授权界面调用，不暴露给沙箱页面或 Agent。
2. 拾页笔记首期采用契约 `>=1.0.0 <2.0.0`、`capabilities: ["data.read", "data.write"]`，多本笔记保存在应用私有 `draft.json`（上限 24,000 字符），无后台工作进程，卸载或停用后仍可直接走宿主既有导出入口取回。
3. 本机合成数据命令定为 `./lg data seed shiye`，默认预览，加 `--write` 在临时目录签出拾页安装包并生成含两本同名《山谷书店》与一本《秋日手札》的合成样本。
