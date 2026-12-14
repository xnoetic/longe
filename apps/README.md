# 随附应用

`workbench/` 是可审查的源文件。随附目录 `development-catalog.json` 包含已签名的双文件归档、公钥和文档服务的签名摘要。Host 构建时嵌入目录，首次明确安装后才启动应用。安装器不接受本机任意文件自带的信任根。

- `dotnet run --project build/PrepareBundledApp` 核对归档中的清单和 HTML 与源码一致，并检查签名和文档服务摘要。只做验证，不创建签名。
- 开发样例首次签名使用 `-- --write`。只在明确需要替换开发样例时才用 `-- --write --rotate-development-fixture`。临时私钥不落盘，重新生成会改变发布者身份，现有用户历史按原身份独立保留。普通构建和启动不会重新签名。
- 项目只随附开发样例。正式发行需要独立受控的稳定发布者身份，不能把本工具当作升级签名或许可签发服务。

[从桌面开始](../docs/agent.md) · [服务边界](../delivery/README.md) · [选择与批准](../semantics/workbench/03-rules.md)
