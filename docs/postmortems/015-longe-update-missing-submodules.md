# 015 - longe update 拉取主干未同步子模块，导致发布 Longe.Host 缺少 vendor/suban

日期：2027-01-02 | 来源：longe update 实测 | 模块：Host / Lifecycle | 相关规则：D-120、D-145

## 现象

D-145 通过 `git submodule` 引入 `vendor/suban` 后，已有或全新安装的常驻 CLI 执行 `longe update` 时在 `dotnet publish Longe.Host` 阶段报错退出：找不到 `vendor/suban/src/Suban.Core/Suban.Core.csproj`，提示先运行 `git submodule update --init --recursive`。

## 原因

1. `tools/longe/builder.mjs` 的 `syncSource()` 在独立源码目录执行首次 `git clone` 与增量 `fetch/checkout/reset/clean` 时均未执行子模块同步与检出。
2. `tools/longe/cli.mjs` 的 `cmdUpdate()` 在自举切换（`--_source-ready`）分支中直接把旧版拉好的托管目录按 `fromLocal` 复用，即便旧版 `longe update` 拉下新版脚本并完成 re-exec，当次更新也不会补拉子模块。
3. 既有 CLI 端到端与单测夹具仅构造无子模块的最小仓库，未覆盖含 `.gitmodules` 与子模块指针推进的情形。

## 修法

- 在 `tools/longe/builder.mjs` 新增 `syncSubmodules()`：存在 `.gitmodules` 时先 `git submodule sync --recursive`，优先浅检出 `submodule update --init --recursive --force --depth 1`，在锁定的非尖端提交不支持浅拉取时自动回退完整检出；由 `syncSource()` 远端分支统一调用。
- 在 `tools/longe/cli.mjs` 的 `--_source-ready` 自举分支中，对 CLI 托管源码目录（非用户 `--from` 仓库）同样先调用 `syncSubmodules()`，保证从旧版 `longe` 首次执行 `longe update` 即可一次自愈成功且工作区不标 `dirty`。
- 同步更新 `tools/longe/README.md` 说明。

## 防再犯

- 回归测试：`tests/longe-cli.test.mjs` 中的 `D-120 / D-145: syncSource and syncSubmodules initialize, advance, and repair submodules cleanly on clone, update, and re-exec handoff` 覆盖非尖端提交首次克隆、子模块指针推进增量更新，以及模拟旧版无子模块克隆后的 `--_source-ready` 补齐且保持工作区干净。
- 端到端回归：`tests/host/test_longe_cli.py` 持续覆盖 `longe install` / `longe update` 全生命周期。
