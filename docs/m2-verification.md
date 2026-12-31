# M2 工作台验收

[从桌面开始](agent.md) · [场景进度](../semantics/workbench/progress.md) · [19 组判据](../semantics/workbench/06-acceptance.md) · [对照与差异](workbench-reference.md) · [交付检查 #32](https://github.com/xnoetic/longe/issues/32)

从「Longe」直接打开预装工作台。新档案不需手动安装，也不能自动开通材料、编辑或模型权限。先按[经典模式清单](workbench-classic.md)核对普通工作流。离线练习只从「教程 → 开始练习」进入。合成练习、真实推理、设备现场分别验收。

## 看一项工作能否完成

1. 录入两份合成材料，上一场会议在 10:00 结束，决议要求留空 10 分钟。也可用 `./lg data seed meeting 0` 预览，在命令末尾加 `--write` 生成四个隔离项目。不要选择排除项。
2. 先查看生效决议和来源。缺决议时应追问。要求留空时 10:09 仍不能预约，10:10 可以。留空为零时 10:00 即可。核对本次实际决议编号。
3. 启用文档编辑后确认计划，再审阅原件、目标、换行和拟写的全文。先拒绝，核对文件未变。重提并批准一次，从回执打开文档，与获批字节逐一比较。用另一窗口停用，旧窗口的批准应失效。
4. 重启、重新启用，在原会话选「交接复核」，只交接该计划。复查决议编号和起始时间。未选的材料和授权不能交给下一模型。该练习使用两个本机脚本。用户主动卸载后，仍可从应用管理导出历史，重启不自动装回。
5. 打开「设置 → 帮助与教程」，在首屏切换「Agent 工作台」和「语义设计」，分别进入「查看详细帮助」。核对工作台说明和术语练习，按 Escape 退出设置后草稿仍在。示意动效不替代实际任务。
6. 主页面和工作台右上角都不应出现教程按钮，正式会话列表里没有练习会话。在「设置 → 帮助与教程 → 会议室练习」点「开始工作台练习」或「继续练习」，确认用户可以主动找回练习，点「返回工作」回到正式会话。

## 本机复验

使用与待核对提交对应的干净工作树。运行环境与依赖见[本机验收](m1-start.md#本机验收)。先用 `./lg doctor` 核对环境。受支持的本机执行 `./lg verify --write`，需要上游源码对照时先[准备固定快照](workbench-reference.md#在-mac-上重跑固定版本)，再执行 `LONGE_VERIFY_DSH_SOURCES=1 ./lg verify --write`。完整入口在 Linux（x86_64、arm64）和 macOS（arm64）上都能直接运行。

分项复验示例如下。所有浏览器使用独立临时档案，替换的是系统开窗命令。其中包含帮助的两条详情检查。统一入口在浏览器分项里单独运行它们，报告写入 `help-detail.xml`。

```sh
export CHROME_BIN="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
export LONGE_NODE="$(command -v node)"
mkdir -p artifacts/verification
./lg doctor
dotnet build host/Longe.slnx
dotnet run --project build/PrepareBundledApp
dotnet test tests/Longe.Host.Tests --logger 'trx;LogFileName=host.trx' --results-directory "$PWD/artifacts/verification"
dotnet test tests/Longe.Agent.Tests --logger 'trx;LogFileName=workbench.trx' --results-directory "$PWD/artifacts/verification"
LONGE_FORMAL_REPORT="$PWD/artifacts/verification/model.trx" bash formal/gate/formal-gate.sh
python3 -B build/check-python.py build/tests 'test_*.py' artifacts/verification/workbench-sources.json
npm ci --prefix tests/browser --prefer-offline --ignore-scripts --no-audit --no-fund
node --test --test-concurrency=1 --test-reporter=junit --test-reporter-destination=artifacts/verification/desktop-paths.xml tests/browser/entry.test.mjs tests/browser/help-detail.test.mjs tests/browser/workbench-*.test.mjs tests/browser/loopback.test.mjs
python3 -B build/check-results.py desktop-paths.xml entry.json layout.json workbench.json workbench-stream.json workbench-void.json workbench-competition.json workbench-revocation.json workbench-cycles.json workbench-classic.json
python3 -B build/workbench_evidence.py
```

本机结果只留在 `artifacts/verification/`。每次复测按候选分别归档，保留首次失败、环境、命令、退出码、耗时、通过与跳过的范围。统一结果见 `result.json`。核对 `revision`、`dirty`、系统及架构，再查 `host-build` 的 `candidate` 和 `m2-evidence`。后者记录 18 组离线场景对应的具名测试、报告摘要、工具版本及未做的真实任务。分项输出 `desktop-paths.xml` 含 26 条。统一入口把同一批检查分别写入 `browser.xml`（21 条，其中入口 6 条、工作台 15 条）、`help-detail.xml`（2 条）和 `loopback.xml`（3 条）。两处是同一批检查，不相加。

| 主线 | 本地检查 | 独立复核 |
| --- | --- | --- |
| F-1 管理 | [安装和重装](../tests/Longe.Host.Tests/WorkbenchUpgradeTests.cs)，[双入口与撤权](../tests/browser/workbench-lifecycle.test.mjs) | 实机未验证，见下方 T18 |
| F-2 持续工作 | [任务驱动](../runtime/workbench/Longe.Agent/TaskDriver.cs)、[换模与长会话](../tests/Longe.Agent.Tests/ContextTests.cs) | 三条百轮对话，每 20 轮重连。真实模型另验 |
| F-3 边界 | [材料](../runtime/workbench/Longe.Agent/ProjectFiles.cs)、[文档](../tests/Longe.Agent.Tests/DocumentTests.cs) | 对比文件字节、旧代次、审批顺序、撤权与受限信息。外部进程、文件系统持久性仍受平台能力限制 |
| F-4 可恢复 | [240 组次序](../tests/Longe.Agent.Tests/OrderingTests.cs)、[11 处进程中断](../tests/Longe.Agent.Tests/CrashTests.cs)、[请求收尾](../tests/Longe.Agent.Tests/AttemptTests.cs)、[Harness 协议回归](../tests/Longe.Agent.Tests/HarnessProtocolTests.cs) | 两次冷恢复不得重复发布。未知结果只按原号查，不凭内容相同断言成功；回合账本、执行资源游标、授权来源、能力快照与单回合检查点覆盖 C/R/A/D/K 竞态向量 |
| F-5 可复核 | [模型与回放](../formal/README.md)、[来源与 A01–A14](workbench-reference.md)、[证据校验](../build/workbench_evidence.py) | 636 条工作台向量、288 条驱动向量、604 条 Harness 协议向量与 429 条 Host 向量（含 D-27 的 24 个启动组合）分列。模型仅覆盖声明的性质，不证明操作系统原语 |

## 联网模型另行验收

按 [D-41](../semantics/decisions.md)，产品里已经没有「OpenCode Go 计量验收」入口，以下方案目前无法执行，是否继续见[待裁定事项](../semantics/workbench/open-questions.md)。方案原文保留备查，G0 的回环校验仍在测试中运行。

按 [#30](https://github.com/xnoetic/longe/issues/30) 使用专用测试账户、新档案和合成文件。仅用户在受信窗口中保存凭据。macOS 用钥匙串，Linux 需系统 Secret Service、secret-tool 与本机用户会话总线。没有可用安全存储时停止。不得把值交给聊天、脚本、命令行或项目。不得把用户真实项目、账号资料或截图上传。

| 阶段 | 作业数 | 每作业最多推理请求 | 每请求输入 / 输出上限 | 阶段上限 |
| --- | ---: | ---: | ---: | ---: |
| G0 回环契约与账户前置 | 0 | 0 | 0 | 0 |
| G1 先 A 后 B，逐笔核对 | 2 | 1 | 2,048 / 512 | 5,120 |
| G2 读取、拒绝、重新批准、重启后接续 | 4 | 4 | 4,096 / 1,024 | 81,920 |
| G3 三个种子各四类回归 | 12 | 6 | 8,192 / 2,048 | 737,280 |

- G0 回环校验覆盖目录、用量及推理的 User-Agent 和 x-opencode-session。每个出口另有缺头反例。会话重开同号，新会话换号。用户还须核实实际目录、计量与额度。候选 A 为 `deepseek-v4.1-flash`，B 为 `glm-5.3-flash`。公共目录无法证明账户可用。
- 先确认 [Use balance](https://opencode.ai/docs/console/go/#usage-beyond-limits) 已关闭，再核对 5 小时、周、月三个窗口。额外余额支付上限为零。当前开发版要求每项任务单独确认。累计套餐上限最多 1 个百分点，可再降低。首笔至多 2,560 token。确认输出包含推理、缓存与计量口径后才能继续。
- 全批最多 18 个作业，90 次推理，输入 659,456 和输出 164,864 合计 824,320 token。并发 1，验收禁用自动重试。G3 的 A 转 B 使用同一作业的 6 次总限额。达到任一核准上限的 80% 时暂停复核。未知计量保留预留，截断不自动扩额，限额、权限或路由异常立即停止。日常模式另行计数，最多 12 项，每项含重试最多 6 次，共用本机套餐上限。
- 每笔核对「导出用量记录」与服务端用量。另在本机记录候选摘要、场景、种子、批准与文件摘要、工具次数、故障类型、费用前后差异。记录通过数与计划总数，不删除失败。缺原始计量、无法合并跨设备账本或无法确认余额设置时不进入下一批。没有最终用量的请求可逐条按预留额计入。这只解除暂停，不算该阶段通过，所占的作业名额也不退回。

## T18 与放行边界

[宿主交接 #14](https://github.com/xnoetic/longe/issues/14) 仍需专用设备 S-1。按 [#31](https://github.com/xnoetic/longe/issues/31) 在专用 macOS 和 Linux 桌面各从两个真实入口分别联网、断外网启动，共 8 条。macOS 通过 Finder，Linux 通过已安装的[两个用户菜单项](m1-start.md#linux-桌面入口)。只在专用设备断开外网，保留回环。逐项记录实际窗口、安装、留稿、停用、重启读回、失败升级与双窗撤权。重连不应自动送出草稿。两端真实工作从已批准的 G2 或 G3 分配，不另加预算。Windows 的原生目录保护、初始化和开窗仍不满足要求。

本机脚本通过后仍须独立复核真实模型、每个平台和宿主交接。未满足的主线继续在[看板](board.md)记录。开发签名仅用于本次测试，不构成生产发行或部署。
