# 458 - 远程守护专项测试全绿，凭据拒读与远端权限仍有缺口

日期：2027-01-02 | 来源：#444 至 #458 | 模块：远程守护 | 相关规则：宿主 R-105 至 R-110、工作台 R-73 至 R-76、D-141

## 现象

合并前评审发现，M18 的专项测试与模型回放全部通过，但：

- Linux 沙箱内的项目命令仍能读到主密钥、密库和管理密钥。
- 远端可不经确认放宽会话权限，可读到仅限本机的记忆，也可操作外部 Agent 的会话。
- 设备吊销后，已排队的业务帧仍会发出；长会话重连会因补发过多而断开。
- 命令行会把管理密钥发给占用端口的任意进程，打印的二维码无法扫描。
- 设备账本把角色和权限上限存成数字，枚举顺序一变，旧账本的含义就会错位。
- 为一处属主检查改动共享存储库，使随附技能库的签名制品校验失败。
- 远程页面无法完成完整的一轮对话与审批，提醒没有正文。
- 合并主干后跑全量门禁还发现：`test_local_host.py` 沙箱漏拷 `tools/longe` 导致 23 项 `local-acceptance` 失败；无档案 `--apps` 入口漏挂空只读 `/api/daemon` 与 `/api/remote-bridge/hosts` 导致 A-106 探针报 404；`run-route-parity.py` 漏登记 25 条 M18 路由预期状态。

## 原因

- Landlock 只能放行，不能在已放行的目录下排除子路径。原实现先放行根目录，拒读参数因此无效；测试只在 macOS 上跑过。
- 放宽确认、会话可见性与执行者限制分散在各个入口，新入口没有逐一接上。
- 模型只证明抽象的授权规则，没有覆盖传输队列、命令行和页面。
- 只跑了 M18 专项，没有跑 Host 全量、源码锁定和随附应用校验，后两项问题因此没有暴露。
- 页面测试只检查元素存在，没有用真实宿主走完流程。

## 修法

PR #458 中：沙箱改为放行受保护路径之外的各级目录；远端入口统一检查确认、可见性与执行者；流在发送前复核设备代次；命令行要求宿主先证明持有同一密钥；二维码按标准生成；账本按名称保存枚举；属主检查改用存储库现有的公开接口；远程页面与本机面板重写，并接入真实浏览器流程。后续全量门禁补齐：在 `tests/host/test_local_host.py` 沙箱补拷 `tools/longe`；在 `host/Longe.Host/Program.cs` 无档案 `empty` 只读路由表补挂关闭态 `/api/daemon` 与空列表 `/api/remote-bridge/hosts`；在 `tools/aot/run-route-parity.py` 补齐 25 条 M18 路由的参数占位、示例请求体与预期状态校验。

## 防再犯

- `tests/Longe.Host.Tests/RemoteHardeningTests.cs`：放宽确认、记忆越权、外部 Agent、超长改动、长历史补发与吊销后断流。
- `tests/Longe.Host.Tests/HeadlessVaultAndSandboxTests.cs`：沙箱拒读凭据；没有 Landlock 的 Linux 上会失败，不会跳过。
- `tests/Longe.Host.Tests/RemoteClientBridgeTests.cs`：等待主机确认，以及权限变更后自动重新登录。
- `tests/Longe.Host.Tests/JsonContractTests.cs`：落盘枚举必须写成名称；`build/tests/test_workbench_sources.py`：共享存储库不得改动。
- `tests/longe-cli.test.mjs`：未证明身份的进程收不到管理密钥；二维码矩阵与已解码核对的结果一致。
- `tests/browser/remote-daemon-browser.test.mjs`：真实宿主与 Chromium 走完对话、审批、断线重连和吊销。
- `tests/host/test_local_host.py`、`tests/browser/production_entry.py`、`tools/aot/test_route_parity.py`：锁定沙箱拷贝、无档案入口零 404 与 250 条路由全量对拍。
