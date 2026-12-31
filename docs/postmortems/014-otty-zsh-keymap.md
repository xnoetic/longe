# 014 - 终端验收继承 vi 键位，Esc 后的尺寸查询只输入了 ze

日期：2026-12-29 | 来源：19251e46 | 模块：Workbench / Terminal | 相关规则：D-33、R-23

## 现象

macOS 上运行 S-45、S-46、S-49，退出全屏程序并测试最大化面板中的 Esc 后，缩窄窗口输入 `stty size`，zsh 报找不到命令 `ze`，尺寸断言超时。

## 原因

测试隔离了 zsh 的历史和提示符，行编辑键位仍受继承的 VISUAL 和 EDITOR 影响。在真实伪终端用 vi 键位复现时，Esc 切入命令模式，Ctrl+U 没有恢复插入模式。`stty size` 中直到 `i` 才进入插入模式，只剩 `ze` 成为命令。在 Emacs 键位下同一串按键能执行完整命令。

## 修法

在测试临时目录的 zsh 配置中用 `bindkey -e` 明确按键脚本所需的 Emacs 键位。真实终端继续使用用户配置。

## 防再犯

- `tests/browser/workbench-tools.test.mjs` 的 S-45 S-46 S-49 在 VISUAL 和 EDITOR 都为 vi 时也应通过。保持终端内 Esc、面板按钮上 Esc、实际输入尺寸查询及其行数与屏幕一致的检查。
