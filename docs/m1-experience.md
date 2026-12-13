# 打开 Longe，直接管理应用

[本机操作](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/m1-start.md) · [验收记录](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/m1-verification.md) · [应用契约](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/local-package.md) · [M1 规划](build-order.md)

以下为 Linux 调试版由真实启动器进入 Chrome 后的画面，取自私有任务 `job-20261213031432-c2b129`。使用独立档案和合成内容。只有测试人员明确生成、选择、确认两个本机签名包后，列表里才有随记和待办。M2 的 Agent 工作台将在通过相同的接入检查后作为独立应用出现。

## 初次启动

左栏只有应用管理和运行状态，右侧一个主操作。用户既不需要创建账户，也不必启动任意应用。

![应用管理空档案](assets/m1-empty.png)

## 先看包，再决定

选择本机文件，核对发布者、版本、来源和请求的权限。取消后仍是空档案。只有新的签名包版本更高才出现升级确认。签名错误不提供确认操作。

![真实本地签名包预检](assets/m1-preview.png)

## 应用已安装

左栏显示可打开的应用。列表每一行提供「打开」和更多管理操作。右上角继续添加应用。停用后列表保留，左栏入口和调用权限一起撤销。运行状态来自当前进程。

![安装两个不同身份的应用](assets/m1-management.png)

[查看运行时及宿主服务](assets/m1-runtime.png) · [查看卸载后保留的内容](assets/m1-removed.png) · [查看只读诊断](assets/m1-diagnostics.png)

## 窄屏下的常用操作

下图分别为应用列表、待办内容和应用损坏时的操作。损坏场景中，随记的在用版本和恢复副本都不可用，用户仍可导出原文或重新选择经过核验的安装包。

| 管理 | 打开应用 | 处理故障 |
| --- | --- | --- |
| ![管理](assets/m1-management-mobile.png) | ![打开待办](assets/m1-application-mobile.png) | ![故障](assets/m1-repair-mobile.png) |

浏览器覆盖了 320、390、820、1120 和 1440 像素宽的入口与列表。窄屏来自调整视口的桌面浏览器。未用手机实机、系统级安装程序或物理断网环境完成验收。
