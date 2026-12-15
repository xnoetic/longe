# 用户终端

宿主持有的本机 shell，规则见 [R-23](../../semantics/workbench/03-rules.md)，与旧版的差别见[工作台说明](../../docs/workbench-classic.md#终端与旧版的差别)。

- `PosixPty.cs` 建立伪终端、改尺寸、按会话查找进程。支持 macOS 和 Linux，不编译也不附带本机程序。
- `TerminalProcess.cs` 管一个 shell 的输入、输出和收尾。`OutputRing.cs` 只在内存里留最近 1 MiB。
- `TerminalHub.cs` 管标签、输入权、空闲回收和补全来源。
- `SuggestionSocket.cs` 让 shell 通过私有目录里的 Unix 套接字取模型补全，不开端口。
- `Integration/` 是随 shell 启动加载的脚本。`autosuggest.zsh` 源自 zsh-autosuggestions v0.7.1，经旧仓改写，保留其 [MIT 许可](LICENSE-zsh-autosuggestions)。

只有受信宿主页能调用，入口在 [TerminalRoutes.cs](../Longe.Host/TerminalRoutes.cs)。
