# 创作契约

- 契约 id：contract-review-sample
- 作品：review-sample
- 契约修订：r1
- 条款数量：5

## 硬约束（违反即冲突）

- 不使用：超能力、穿越
  - 条款：clause-hard-exclusions；种类：hardConstraint；来源：作者原话（opening-brief:review-sample）
- 海岛气象站里一个台风季的故事，按现实题材写成中篇；笔调平实，不要超能力
  - 条款：clause-opening-direction；种类：hardConstraint；来源：作者原话（opening-brief:review-sample）
- 故事承诺：一个刚到海岛气象站的年轻观测员，跟着快退休的老观测员守完一整个台风季，学会对每一条记录负责。
  - 条款：clause-core-promise；种类：hardConstraint；来源：AI 推断（concept-sample-1）

## 软偏好

- 偏好题材：现实
  - 条款：clause-pref-genre-sample；种类：softPreference；来源：AI 推断（opening-brief:review-sample）

## 方向关卡（需作者拍板）

- 核心身份/命运/关系逆转、世界规则边界、主线或契约冲突需作者拍板
  - 条款：clause-direction-gate；种类：directionGate；来源：AI 推断（system-default）
