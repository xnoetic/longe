# 第三方许可声明（Third-Party Notices）

[Alma 借鉴台账](docs/alma-reference.md) · [Alma 基线清单](tests/alma/baselines.json) · [工作台源码对照](docs/workbench-reference.md) · [M3 来源清单](docs/m3-reference.md)

本文件集中收录本仓库借鉴、复看或移植时所涉及第三方开源项目的许可原文与署名约定。

> **关于 Longe 仓库自身许可**：按 [D-125](semantics/decisions.md)，Longe 自身采用 MIT License，原文见根目录 [LICENSE](LICENSE)。本文件只登记第三方声明，从别处搬来的代码和字体仍按各自的许可。

## 1. yetone/alma（MIT）

- **上游仓库**：[yetone/alma](https://github.com/yetone/alma)
- **许可类型**：MIT License
- **核对锚点**：[`5e3ffa4251efebffe32a1e52a1af7836df50fbcd`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/LICENSE)（`LICENSE` blob SHA：`f5a50156ae763f959f5ade367cc5fc746f9b2631`）
- **台账与基线**：详见 [docs/alma-reference.md](docs/alma-reference.md) 与 [tests/alma/baselines.json](tests/alma/baselines.json)

### 借法分档与署名约定

1. **只借思路**：仅参考设计思路、问题归因或结构形态，不复制上游源码、正则或测试向量。不要求在代码文件头署名，但须在台账登记上游永久链接与 blob 摘要。
2. **移植测试向量**：从上游移植具体测试样例、边界向量或反例集合。目标文件头部必须写明 `yetone/alma` 完整 40 位 SHA 永久链接与 MIT 声明，并在 `tests/alma/baselines.json` 对应条目的 `portedTargets` 中登记。
3. **移植代码或正则**：从上游逐字或近似移植代码片段、封闭词表或正则表达式。目标文件头部必须写明 `yetone/alma` 完整 40 位 SHA 永久链接与 MIT 声明，并在 `tests/alma/baselines.json` 对应条目的 `portedTargets` 中登记。

### 当前仓库核对结果

截至主干提交 `a123a7d2c09393cac2d3f3a808ce35768940fd60`，Alma 借鉴批次中已合入的 [#224](https://github.com/xnoetic/longe/issues/224)（`ActiveWorkCompactor.cs` 与 18 组原生对拍向量 `tests/active-work/active_work_vectors.json`）、[#225](https://github.com/xnoetic/longe/issues/225)（`host/Longe.Core/Rearview.cs`）、[#226](https://github.com/xnoetic/longe/issues/226)（`apps/workbench/thread-state-ledger.js`）、[#227](https://github.com/xnoetic/longe/issues/227)（`ProviderDefense.cs`）、[#236](https://github.com/xnoetic/longe/issues/236)（PR-0 性能基线）、[#244](https://github.com/xnoetic/longe/issues/244)（`relayE2E/v1`），以及随后合入的 [#228](https://github.com/xnoetic/longe/issues/228)、[#229](https://github.com/xnoetic/longe/issues/229)、[#230](https://github.com/xnoetic/longe/issues/230)、[#231](https://github.com/xnoetic/longe/issues/231)、[#235](https://github.com/xnoetic/longe/issues/235)、[#237](https://github.com/xnoetic/longe/issues/237)、[#239](https://github.com/xnoetic/longe/issues/239)、[#242](https://github.com/xnoetic/longe/issues/242)、[#243](https://github.com/xnoetic/longe/issues/243)，均归为「只借思路」，核对依据与局限见 [Alma 借鉴台账](docs/alma-reference.md)。[#282](https://github.com/xnoetic/longe/issues/282) 的 `RefusedFieldFallback.cs` 与 `RefusedFieldFallbackTests.cs` 分别改编自 Alma 的拒收判定正则和测试向量，文件头保留上游永久链接与 MIT 声明，移植目标由 `python3 -B build/review-alma.py --check` 离线核对。PR #294（#276、#277）的正文工具调用识别、下一步动作识别和两组测试向量已在文件头署名，并在基线清单的 `portedTargets` 登记，由 `python3 -B build/review-alma.py --check` 离线核对。

### MIT License 原文

```text
MIT License

Copyright (c) 2025-2026 yetone

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## 2. 仓库内其他已有第三方声明位置

本仓库其余复用与对照来源的许可文件保留在各自子目录，此处一并索引：

- `xnoetic/longe-legacy`（MIT）：[runtime/workbench/Longe.Agent/Legacy/LICENSE](runtime/workbench/Longe.Agent/Legacy/LICENSE)
- `deepseek-ai/deepseek-harness`（MIT，仅限测试目录）：[tests/workbench/dsh/LICENSE](tests/workbench/dsh/LICENSE)

## 素版 · Suban（Apache-2.0）

拾页笔记的素版排版引擎与样式来自 [xnoetic/suban](https://github.com/xnoetic/suban)，以 `vendor/suban` 子模块固定版本引用，未复制第二份。许可原文见 [Apache License 2.0](https://github.com/xnoetic/suban/blob/83f396578b2af46b9c6cadf251a87bc1f009af73/LICENSE)，它所带第三方内容（霞鹜文楷、KaTeX、ICU 映射表等）的声明见 [NOTICE](https://github.com/xnoetic/suban/blob/83f396578b2af46b9c6cadf251a87bc1f009af73/NOTICE)。

## 清琉 · 白瓷 · Longe UI（MIT）

工作台按 [xnoetic/longe-ui 的固定版本](https://github.com/xnoetic/longe-ui/tree/792fa7b6249f4546bae2b8228398c2ec3bb4caf2) 收录目录、绘制说明、十份合成样例和本地绘制器（默认清琉风格，保留白瓷切换，D-151）。版权为 2027 Longe UI Contributors，见 [MIT 许可原文](runtime/workbench/Longe.Agent/GeneratedUi/LICENSE)。工作台内嵌绘制器保留同一声明，并将样式作用域调整到界面自己的 Shadow DOM。未复制上游的 A2UI 协议文件。
