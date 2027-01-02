# 白瓷 GitHub 应用：进度

[场景](02-scenarios.md) · [规则](03-rules.md) · [界面](05-ui.md) · [验收](06-acceptance.md) · [待裁定](open-questions.md)

## 主线

| 主线 | 阶段 | 备注 |
| --- | --- | --- |
| F-1 | 已实现 | D-144、#435、#436、#439、#443　随附官方签名包 `ai.longe.github`、柔雕白瓷跨仓收件箱/专注审阅与 GitHub 专用 DOMParser 清洗白名单均已在 macOS arm64 通过 `fragment-sanitizer.test.mjs`、12 类恶意载荷验证及双主题三宽度（1440/1120/390px）零溢出实测；待完整 `build/verify.sh` 与线上官方 `clientId` 联调（`outsideScope`）。 |
| F-2 | 已实现 | D-144、#435、#436、#439、#443　零网络 `Longe.GitHub.Worker` 分区缓存、Q8 私有/internal/未知仓正文不落盘、公开转私有清旧文、403/404 清仓与退登崩溃安全擦除（`GITHUB_CACHE_ERASING`）均已在 macOS arm64 通过 Lean 103 向量回放、`GitHubAppAndActionsTests` 与回环 E2E；待完整 `build/verify.sh` 与 Linux/Windows 实机验证。 |
| F-3 | 已实现 | D-144、#435、#436、#440、#443　封闭七动作通道、Q1 分级确认、账户/摘要/`headSha` 绑定一次性票据、串行节流、抗刷新草稿与 `unknownOutcome` 零自动重发重启恢复均已在 macOS arm64 通过 Lean 回放、`GitHubAppAndActionsTests` 与回环 E2E；待完整 `build/verify.sh` 与线上真账号验证。 |
| F-4 | 已实现 | D-144、#435、#436、#441、#443　多号活动快照、`ai.longe.github.activity@1` 日历双源去重共存、工作台公私仓权威可见性密级水位门、Agent 写提议百分百确认与低调 Q3 合并提示均已在 macOS arm64 通过 Lean 回放、`GitHubEcosystemTests`、`references.test.mjs` 与回环 E2E；待完整 `build/verify.sh` 与线上真账号验证。 |

## 场景

| 场景 | 状态 | 备注 |
| --- | --- | --- |
| S-1 | 进行中 | #439、#443　随附白瓷跨仓收件箱与 0 安装引导已在 macOS arm64 通过 `PrepareBundledApp` 与 `github.test.mjs`；待完整 `build/verify.sh` 与官方 `clientId` 线上验证。 |
| S-2 | 进行中 | #439、#443　专注审阅、分页 Diff 与 12 类恶意载荷 GitHub 专用清洗白名单已在 macOS arm64 通过 `fragment-sanitizer.test.mjs` 与 `github.test.mjs`；待完整 `build/verify.sh` 终验。 |
| S-3 | 进行中 | #439、#443　离线快照先显与 Q8 私有/internal/未知仓正文不落盘已在 macOS arm64 通过 Lean 回放与 `GitHubAppAndActionsTests`；待完整 `build/verify.sh` 终验。 |
| S-4 | 进行中 | #439、#443　退登/撤权原子擦除分区（含 `.erasing` 崩溃扫尾且不伤其他账号）已在 macOS arm64 通过 `GitHubAppAndActionsTests` 与 `github.test.mjs`（计数 7 = 0）；待完整 `build/verify.sh` 终验。 |
| S-5 | 进行中 | #440、#443　单激活账户轻量写与抗刷新草稿已在 macOS arm64 通过 `GitHubAppAndActionsTests` 与 `github.test.mjs`；待完整 `build/verify.sh` 终验。 |
| S-6 | 进行中 | #440、#443　正式 PR 评审受信确认（含 `headSha` 漂移作废）与 `unknownOutcome` 零重发恢复已在 macOS arm64 通过 `GitHubAppAndActionsTests`；待完整 `build/verify.sh` 终验。 |
| S-7 | 进行中 | #441、#443　多号活动流与日历双源去重共存已在 macOS arm64 通过 `GitHubEcosystemTests`；待完整 `build/verify.sh` 终验。 |
| S-8 | 进行中 | #441、#443　工作台交材料密级水位门、Agent 写提议确认与低调 Q3 合并提示已在 macOS arm64 通过 `GitHubEcosystemTests` 与 `github.test.mjs`（计数 3、5 = 0）；待完整 `build/verify.sh` 终验。 |
