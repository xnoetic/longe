# M3 的来源、许可与合成样本

[任务 #39](https://github.com/xnoetic/longe/issues/39) · [来源清单](../tests/m3/sources.json) · [合成样本](../tests/m3/samples.json) · [语义包增量](../semantics/workbench/03-rules.md#m3-增量) · [待裁定事项](../semantics/workbench/open-questions.md#m3-待裁定事项)

本页沿用[工作台对照](workbench-reference.md)的做法，只审 M3 的增量。旧仓固定在 [longe-legacy 7d9f6a6c](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4)，XP 固定在立项基线 `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04`。[清单脚本](../build/review-m3.py)从两个本机克隆读 Git 对象，重算文件的 blob 编号，不联网。

```sh
python3 -B build/review-m3.py                       # 只核对随附技能的摘要
python3 -B build/review-m3.py --legacy ../longe-legacy --xp ../xnoetic-platform
```

## 旧仓 Longe.Skill 的去留

旧仓以 MIT 发布。`Longe.Skill` 引用 Cordis、AgentLoop、Core.Tools、Session.Projection 和 YamlDotNet，面向「模型按需调用技能」和「从项目、用户目录发现技能」。M3 的 R-13 规定技能只由用户选择，只取随工作台签名交付的目录，所以多数部件不迁入，只沿用其中的判定和反例。

| 旧文件 | 做什么 | 去留 | 理由 |
| --- | --- | --- | --- |
| `ScopedSkillRuntimeCatalog.cs` | 按主体管理可见技能，校验技能代码与 SHA-256，撤销时推进代数并丢弃在途刷新 | 拆适配 | 沿用两条判定：技能标识只能是单段名称，摘要是小写十六进制 SHA-256。撤销代数改为目录修订绑定应用代次，旧修订提交时按已失效拒绝。按部门分版本和制品目录不需要。 |
| `ScopedSkillRuntimeCatalogTests.cs` | 撤销与在途刷新竞争、可见性失败不泄露上一主体 | 沿用反例 | 改写成[技能目录测试](../tests/Longe.Agent.Tests/SkillTests.cs)里「旧目录修订提交被拒」「重新装配后旧修订失效」两例。 |
| `SkillDocument.cs` | 用 YamlDotNet 解析 frontmatter | 替换 | 随附技能由本仓审查，只需 `name`、`description`、`metadata.version` 三项。新解析器遇到其他结构就拒绝，不引入 YAML 依赖，也不执行模板或脚本。技能库按 [D-78](../semantics/decisions.md) 在自己的工作进程里沿用旧解析器，已随引擎迁入[复用区](../runtime/reuse/README.md)，不进宿主。 |
| `SkillModel.cs` | 错误码、调用策略（模型、用户、两者） | 沿用概念 | 只保留「仅用户调用」。错误统一走工作台已有的 `STALE`、`BAD_INPUT`。 |
| `SkillHistory.cs` | 从会话日志读出成功加载的技能、修订和字节数 | 沿用思路 | R-14 把技能标识、版本、摘要和目录修订写进受理事件，不另存正文。重开只读这份记录。 |
| `SkillPlugin.cs` | Cordis 插件，注册 `skill_get` 模型工具和目录事件 | 放弃 | 模型可见的技能工具会让模型自行触发技能，违反 R-13 的「普通对话不触发」。 |
| `SkillRegistry.cs`、`SkillCatalogView.cs`、`SkillProjections.cs` | 按工作目录合并多层技能，保留 last-good | 放弃 | 只有一份签名目录，不需要层合并。last-good 会让失效目录继续展示。 |
| `LocalSkillProvider.cs`、`LocalSkillConfig.cs` | 从项目、用户目录发现技能，用户根跟随符号链接 | 放弃 | 项目里的技能是不可信内容，跟随链接也违反工作台 R-5。用户自己的技能按 [D-78](../semantics/decisions.md) 改由技能库应用提供，只收用户明确导入的，仍不扫描项目目录。 |
| `SkillTurnResources.cs`、`SkillContent.cs` | 每轮的支持资源令牌与正文快照 | 放弃 | 三项技能没有支持资源。正文作为系统说明的一部分随任务冻结。 |
| `SkillDiscoveryDiagnostic.cs` | 发现失败的诊断 | 放弃 | 随附目录在构建时校验，运行时解析失败按应用损坏处理。 |

### 窗口与会话的复用边界

下表核对的是旧仓同一提交中的 MIT 源码和测试，路径、版本和文件摘要在[清单](../tests/m3/sources.json)中。#48、#49 只参考可观察行为，本轮没有迁入这些代码，也没运行上游测试。DSH 的对照范围另见[工作台对照](workbench-reference.md)。

| 旧仓路径 | 调用与清理 | M3 取舍及反例 |
| --- | --- | --- |
| `web/packages/client/ui-layout` | `src/client/index.ts` 注册 `WindowViews`。Cordis 按调用方释放视图入口和元数据，宿主保留通道。 | 沿用 `window-hosting.client.spec.ts` 的反例。仅登记元数据不能算已显示。注销后迟到的声明不能复活旧视图。真实系统窗口由 Host 另验。 |
| `web/packages/client/ui-dockkit` | `DockController` 管停靠树，视图订阅快照，取消订阅只移除自己的监听器。 | 借鉴 `controller.client.spec.ts` 中再次打开已有标签与显式创建副本的区别。关闭标签只改变布局，不用它判断任务是否终止。 |
| `src/Longe.Session.Projection.Runtime` | `SessionProjectionCachePlugin` 依赖投影注册表和会话持久化，释放缓存时停计时器、等在途写入结束。 | 保留现有会话日志，借鉴 `Issue128CacheDisposalTests.cs`。旧缓存退出后再写会覆盖新记录，重复释放也不能再次写入。 |

## M1、M2 已有的可复用部分

| 已有 | 可复用 | 没有覆盖 |
| --- | --- | --- |
| M1 工作区（`web/workspace.js`） | 主区、辅助栏、标签、分割和窄屏排列。两栏各留输入已有回归。 | 都在同一浏览器页面内。没有验证系统拆窗、跨屏和窗口关闭。 |
| M1 统一帮助（`web/help.js`、`web/help-cover.js`） | 离线目录、搜索、会议室题面、间隔切换、返回焦点和未保存输入保护。 | 内容是 Longe 自写的帮助，不是 XP 教程。没有章节版本和更新回退。 |
| M2 会话日志（`Journal.cs`） | 单写入者、连续序号、哈希链、末尾损坏处理。技能依据写进同一受理事件。 | 每会话只有一份草稿，没有视图归属。 |
| M2 受理（`AgentDesk.Submit`、`Decisions.Request`） | 请求号与载荷指纹，R-2 的五种结果已形式化。技能字段进入指纹后不需要新状态。 | 两个系统窗口的同时发送只在页面间验证过。 |
| M2 单文件审批（`Authority.cs`、`DocumentService.cs`、`web/authority.js`） | R-6、R-7 的决定、提交和撤销先后已形式化并回放。 | 拆出的真实窗口里审批尚未验证。两个页面的竞争测试不等于系统拆窗。 |
| 三份 0.1.0 草案（`.agents/skills/`） | 在仓库里可直接用 `$longe-…` 调用。本轮原样随工作台交付。 | 内容尚未经过 #43 至 #45 的验收。 |

现有帮助入口和它的回归（`tests/browser/help-detail.test.mjs`）保持不变。

## XP 公开教程的许可

XP 站点 `docs.xnoetic.com/xnoetic-platform/` 可以公开阅读。仓库是私有的，没有许可文件，页面也没有写再分发范围。按 #39，授权不清的资源单列，核清前不随包分发。已作为[待裁定第 8 项](../semantics/workbench/open-questions.md#m3-待裁定事项)交给所有者。

| 清单 | 内容 | 现在 |
| --- | --- | --- |
| 已发布，可公开阅读 | 站点配置、流程两页及索引、方法三页及索引、两份流程图规格和生成的 SVG、首页的会议室练习 | 记录 blob 编号，**不打包**，等裁定 |
| 可打包 | 空 | 裁定前为空 |
| 始终排除 | 未发布的方法页（交付、归属、项目基线）、`method/references/` 下的评审材料、工程样例、工程技能、交付资料、工程资源、构建产物 | 无论裁定如何都不打包 |

排除清单里有些文件提到其他项目，本页和清单只写路径模式，不写具体名称。

## 合成样本

[样本](../tests/m3/samples.json)不含真实数据。每例写明来源、独立预期、种子入口和重置方式。预期从规则直接写出，不取自程序输出。`./lg data seed m3 <样本>` 先预览，加 `--write` 后在全新临时目录写出 `sample.json` 和样本初始文件，返回目录、清单名与预期。清单保留输入、事件顺序、已有的变异和独立预期，方便重放没有初始文件的样本。此命令不安装、不启动、不发模型请求。

| 样本 | 用途 | 独立预期 |
| --- | --- | --- |
| `meeting-grid` | 会议室八格，第一课与「做验收」 | 只有 10:00、10:09 翻转。把 `≥` 改成 `>` 的变体在 0 分钟的 10:00 和 10 分钟的 10:10 两格出错 |
| `same-name-workspaces` | 两个工作区各有同名文件 | 各自只读自己的文件，跨项目写入 0 次 |
| `v7-to-v8` | 预览后原件被外部修改 | 旧批准写入 0 次，重算差异 |
| `approval-orders` | 两窗批准先到、拒绝先到、重复写同样字节 | 写入 1、0、1 次，重发 0 次。最后一例与第一例文件相同，只能靠写入次数判错 |
| `skill-versions` | 旧技能与新版 | 旧任务保留 0.1.0 的摘要，缺原版时可读并标明缺口，不重做 |
| `broken-tutorial` | 损坏的教程候选 | 定位缺章、缺图和坏链，不切换，保留上一份 |

[样本测试](../tests/m3/test_m3_samples.py)离线重算上述预期，核对来源清单和随附技能的摘要。样本或可打包清单里出现 `LONGE-UNPUBLISHED-` 加八位十六进制的合成标记时，资源检查失败，测试里另有一例故意放入标记来证明这一点。统一验证在 `m3-sources` 一步运行这组测试。

## 验证边界

本页核对了旧仓源码、XP 发布配置和两仓的 Git 对象，没有启动旧技能运行时，也没有访问 XP 站点下载内容。许可结论只到「不清楚，不打包」，再分发由所有者裁定。
