# 单章审校样本素材（#1122 / #1121）

全部照抄自 M58 真实试写（live-final4 轮）证据目录与随后的真实单章审校样本，已脱敏、无凭据：

| 文件 | 来源 | 说明 |
|---|---|---|
| `chapter-0001.r2.txt` | M58 真实试写（live-final4 轮）证据目录里第一章文档的 `body` 块 | 逐字节一致，1711 字；真实审校就是按这个修订（r2）跑的 |
| `creative-contract.r2.md` | 同一轮第 2–4 章审校提示里的基线块 | 创作契约 r2（含风格校准），报告钉住的作者基线 |
| `review-response-live.chapter-0001.r2.json` | **真实单章审校样本**：#1122 落地提交 `fcfd1860b` 上的真实运行，DeepSeek deepseek-flash，2026-11-02 | 只有模型输出的 JSON 数组（10 条发现），不含请求、请求头或任何凭据字段 |
| `review-response-chapter-000{2,3,4}.r*.json` | 同一轮真实试写的 `llm-responses.jsonl` | #1118 用到的真实审校应答（第 2–4 章） |

## `review-response-live.chapter-0001.r2.json` 的性质

- 是**真实模型输出**（DeepSeek deepseek-flash 单章审校，1 次调用、预算上限 1 次）。
- 这轮真实运行暴露了接受面的一个缺口：其中 3 条发现的 `quote` 把相邻两段拼成了一句
  （丢掉了段落之间的空行），内容逐字正确却被 `invalid-evidence:quote-mismatch` 误拒。
  补修后引文定位先精确、再按空白不敏感重试，区间映射回原文、`QuoteHash` 对原文切片求哈希，
  这 3 条都被采纳（回放测试 `NovelReviewChapterSampleTests` 钉住）。
- 复现这次真实运行：`novel-live-trial.mjs --review-sample tests/Longe.Novel.Review.Tests/Fixtures/live-m58`
  （真实模式需要 `DEEPSEEK_API_KEY` 在进程环境里；契约里没有、也不允许写入任何凭据）。
- 每条 `quote` 都能在 `chapter-0001.r2.txt` 里按「精确 → 空白不敏感」的规则定位
  （回放测试会断言 Span 与 QuoteHash）。
