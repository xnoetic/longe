# 白瓷 GitHub 应用：待裁定

[词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md) · [界面](05-ui.md) · [验收](06-acceptance.md) · [进度](progress.md)

M19 的八项产品与架构取舍（Q1 至 Q8）已于 2027-01-02 经所有者全部裁定并记入 [D-144](../decisions.md)，当前无阻塞实现的待裁定语义问题。

## 外部前置条件（非语义待裁定）

1. **官方 Longe GitHub App 注册与 `clientId`**：需由负责人按 D-144 Q3 权限集在 `github.com` 注册官方 Longe GitHub App 后填入正式包 `clientId`。在提供前，正式包里的 GitHub 登录保持关闭（`GITHUB_APP_UNCONFIGURED`），全部实现与自动化验收通过开发者模式本机回环假 GitHub 服务完成，线上真账号联调诚实单列于 `outsideScope`。
