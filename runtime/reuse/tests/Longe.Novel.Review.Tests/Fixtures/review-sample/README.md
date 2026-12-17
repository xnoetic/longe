# 审校回放用的合成样例

本目录的文件全部是为这些测试手写的合成样例：故事、人物、正文和审校应答都是虚构的，没有调用任何模型，也不含凭据。旧仓这里放的是早先一次真实试跑留下的模型输出与正文，所有者 2026-12-17 裁定换成合成样例。新样例只模仿当时见过的应答形态（模型把相邻两段拼成一句、把契约条款当证据、只引用契约的发现等），不沿用当时的文字、人物和情节。

应答文件只有模型应该输出的 JSON 数组，字段与生产解析的一致。每条 `quote` 能否在正文里定位，是按审校服务的规则（先精确匹配，再忽略空白）事先核对过的。

| 文件 | 用在哪里 | 覆盖的行为 |
|---|---|---|
| `chapter-0001.r2.txt` | `NovelReviewChapterSampleTests` | 第一章正文：「了一下」恰好 8 次（超过每千字 4 次的阈值），只有一处问句被逐字复述的对白；另有雨衣颜色、相框朝向、动作顺序、视角四处章内矛盾，一处没有前文的「那张字条」，以及跨段落的重复信息 |
| `review-response-chapter-0001.r2.json` | 同上 | 9 条发现全部可采纳：4 条可验证冲突、2 条待确认、3 条文风建议；其中 3 条引文把相邻两段拼成一句，只能按忽略空白的规则定位；问句复述那条的第一句引文在文件里只出现一次，供篡改测试替换 |
| `creative-contract.r2.md` | `NovelReviewChapterSampleTests`、`NovelReviewBaselineEvidenceTests` | 钉住的创作契约 r2，沿用旧渲染格式，正文里仍写「契约修订：r1」，与基线修订号 2 并排，供「只引用契约」的发现引用 |
| `chapter-0002.r1.txt`、`review-response-chapter-0002.r1.json` | `NovelReviewBaselineEvidenceTests` | 一条带半角逗号引文的文风建议被采纳；第 2 条只引用契约，按 `baseline-only` 拒绝 |
| `chapter-0003.r1.txt`、`review-response-chapter-0003.r1.json` | 同上 | 3 条发现全部采纳；第 3 条同时引用两句契约条款和两句正文 |
| `chapter-0003.r2.txt`、`review-response-chapter-0003.r2.json` | 同上 | 2 条采纳；1 条的第二句引文去掉空白后仍对不上正文，按 `quote-mismatch` 拒绝；1 条只引用契约，按 `baseline-only` 拒绝 |
| `chapter-0004.r1.txt`、`review-response-chapter-0004.r1.json` | 同上 | 第 1 条只引用契约，按 `baseline-only` 拒绝；其余 3 条（严重度 major、minor、info）采纳 |

`Longe.Novel.Production.Tests/Fixtures/review-response-chapter-0003.txt` 是第三章 r1 那份应答的同一份内容，加了说明头。改这里的第三章正文或应答时两边一起改。
