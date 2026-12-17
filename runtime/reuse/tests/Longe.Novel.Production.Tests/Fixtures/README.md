# 生产测试用的合成样例

本目录的文件全部是为这些测试手写的合成样例：故事、人物和模型应答都是虚构的，没有调用任何模型，也不含凭据。旧仓这里放的是早先几次真实试跑留下的模型输出，所有者 2026-12-17 裁定换成合成样例。新样例只模仿当时见过的输出形态，不沿用当时的文字、人物和情节。

| 文件 | 用在哪里 | 覆盖的行为 |
|---|---|---|
| `review-response-chapter-0003.txt` | `NovelBatchRevisionFindingsTests` | 开头几行 `#` 说明，读取时跳过；正文与 `Longe.Novel.Review.Tests/Fixtures/review-sample/review-response-chapter-0003.r1.json` 相同。两条 major 可验证冲突进入受控修订提示：第一条的引文含「比自动站多两毫米，正常」和「照量杯的数抄，记录还是多的」，第二条的解释写「手电和雨衣」，引文写「雨衣和手电」，用来区分解释与引文。第三条引用的契约条款在批次的契约文档里找不到，整条被证据校验拒收 |
| `concepts-mixed-choice.json` | `NovelDirectionSampleReplayTests` | 三个格式规范的候选概念。候选 1 的主角是「苏禾」，前两章章纲用到这个名字，故事承诺里不写姓名；候选 2 的主角是「程屿」；候选 3 只提供背景。用来回放混搭选向：种子里的主角姓名被换成「程屿」，主角小传取候选 2 的欲望/缺口 |
| `concepts-object-chapters.txt` | `NovelEnvelopeShapeTests` | 带 ```` ```json ```` 围栏的三个候选，`firstThreeChapters` 是 `{chapter, title, summary}` 对象数组，其余列表字段是字符串数组。第一个候选的第一章标题是「九级风」，摘要含「百叶箱的门只关上一半」 |
| `concepts-truncated.txt` | 同上 | 只有开头围栏，列表字段全是单个字符串；第二个候选在 `firstThreeChapters` 的字符串中途截断，没有结尾，宽容解析也必须判为无效 |

改动这些文件时，先核对表里列出的性质仍然成立，再跑对应的测试类。
