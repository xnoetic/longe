# Longe Host 网页入口

这三个静态文件随 Host 复制。应用管理和诊断不依赖任何工作台包，运行时无需第三方前端库。独立工作台在 [apps/workbench](../apps/workbench/README.md) 维护。浏览器验收工具按 [M1 验证说明](../docs/m1-verification.md) 单独安装。

为现有 Linux 组保留独立的 pnpm 工作目录和锁文件。只从本机启动器打开页面，静态文件不能在缺少本机身份的情况下操作宿主。
