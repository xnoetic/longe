# 第一次运行 Longe

[从启动到卸载的截图](m1-experience.md) · [进度看板](board.md) · [本机包契约](local-package.md) · [调试命令](../tools/lg/README.md) · [验证记录](m1-verification.md)

本文对应当前分支的多应用开发版。当前验证范围见[验收证据](m1-verification.md)。M1 使用本机回环服务和浏览器。安装器、系统菜单与远程安装另行验收。

## 启动和退出

使用 macOS 或 Linux，准备 .NET 10 SDK、Node.js 24+、Python 3.11+、Git 和现代浏览器。从仓库根目录操作。首次构建可能要恢复依赖，构建完成后宿主不依赖账号或在线服务。第一次试用时，可先让 `LONGE_DEV_HOME` 指向仓库外一个尚不存在的独立目录，之后所有命令使用同一目录。

```sh
./lg doctor
bash build/local.sh up --open
```

在 macOS 的 Finder 中打开 [Longe.command](../desktop/Longe.command) 直接进入[预装工作台](workbench-classic.md)。打开 [应用管理.command](../desktop/应用管理.command) 则只进入管理页。停用、卸载或损坏后，两条入口都可以管理应用。Linux 可在终端运行同一对脚本。验证真实桌面入口时需要先[生成并安装用户菜单项](#linux-桌面入口)。后续调用会复用已有进程。再次打开可用 `./lg login --open --write`，加 `--apps` 可直达管理页。用 `./lg status` 比较本地提交和实际运行的版本。切换代码前先保存内容并用 `bash build/local.sh down` 停止旧进程，随后重新启动。

## 查阅帮助

在项目栏底部点问号「帮助」。项目栏收起时先点「展开项目与会话」。空档案也能使用，无需先安装应用。在简介中选择「Agent 工作台」或「语义设计」。「设置 → 显示教程」开启时可查看会议室示例。关闭后只显示普通工作示例，重启后仍生效。帮助不会调用模型、写文件或提交预订。点「查看详细帮助」阅读对应章节，点「返回简介」回到示例。想直接了解宿主操作，可点「使用入门」。

在详情中用目录选章，或在帮助内按 ⌘ K（其他系统为 Ctrl K）搜索「请求号」「导出」等词。回车打开第一条，Esc 先清除搜索或收起窄屏目录，再按一次关闭帮助。编辑时可随时查阅，关闭后回到原应用，未保存的输入仍在。

显示教程时，「会议室练习」可以切换两场会议的最小间隔，点任一开始时间查看判断原因。搜索和练习只用本页内容，不访问外部网站，不提交预订。

## 第一次使用

1. **新档案**　打开「Longe」即可输入任务，左栏只有项目与会话。若要单独核对管理页空态，在全新档案中先打开「应用管理」。可选「添加应用」或「打开工作台」，没有虚构的已安装记录。切到「运行状态」能查看服务。
2. **准备两个包**　只在开发测试时运行下列命令。第一条预览，第二条在当前开发档案的 `samples` 下生成随记和待办两份签名包。输出的 `result.files` 给出可选取的文件。生成包不会安装示例。

   ```sh
   ./lg data seed
   ./lg data seed --write
   ```
3. **添加**　选择 `notebook.longe`，核对发布者、版本、来源和数据权限。先取消，确认列表没变。再选一次并确认安装。按同样方式选择 `tasks.longe`。
4. **并排使用**　打开随记，写下「第一章」并保存。在上方点「展开辅助栏」，选待办并添加一项。切回应用管理，旁边的待办会保留。点击「随记」标签即可继续写作。分别保存后再关闭窗口，重新打开两个应用，核对各自已有内容。
5. **停用与卸载**　从随记行的更多操作进入详情。停用后顶栏「应用」不再显示随记，待办仍然可用。再启用，确认卸载，检查「已卸载」内仍能导出。重启两次后，再使用同一个签名包重新安装。正文仍在，旧窗口不能写入。
6. **真正升级**　只有选择同一身份的更高版本包后，界面才提供升级确认。按[作者契约](local-package.md)另行制作。签名损坏、旧进程失联和并发冲突由隔离的验收用例制造，不要改动自己的数据。

## 让工作区适合自己

- **调整位置和大小**　点「设置」，分别选择项目栏和辅助栏靠左或靠右。两栏在同一侧时，项目栏靠外。拖动分隔线调整尺寸，双击恢复默认大小。也可用设置里的滑块，或用 Tab 选中分隔线后按方向键。Home 和 End 直接调到两端。
- **交换或更换**　辅助栏顶部的「交换位置」对调两个页面，「更换」改选另一个应用。主区在管理页或运行状态时，选择「移到主区」会把当前辅助栏里的应用移过去。
- **腾出空间**　点各栏顶部靠近分隔线的面板图标收起，再点主区同侧的图标展开。窄屏下方的辅助栏从栏头右上角收起。「设置」里可以隐藏页面标签，或者点「只看主区」一起收起。用角落的「退出专注」恢复之前的布局。「重置布局」保留已打开的页面。
- **窄屏使用**　项目栏临时浮在内容上，选择会话后自动收起。应用从顶栏「应用」切换。用「已打开的页面」切换。屏幕更窄时，辅助栏移到下方，拖动横向分隔线调整高度。回到宽屏后沿用原来的宽度。

切换、并排和收起都保留当前窗口内的输入。点页面的关闭按钮会先请求确认。关闭页面、刷新网页或退出浏览器前，请先在应用里保存。只有应用管理里的停用、卸载等操作才会改变应用的安装状态。

## Linux 桌面入口

在目标 Linux 桌面用专用测试用户操作。确认桌面启动环境中有 Bash、Node.js、.NET 和 xdg-open，安装有 desktop-file-utils。先在受信目录核对代码和启动脚本，构建后固定该目录和提交。下面只用于开发版。预览不会写入文件。写入命令要求一个全新目录，不会自动修改应用菜单或信任设置。

```sh
dotnet build host/Longe.slnx
python3 -B desktop/linux.py --prebuilt
mkdir -p artifacts
python3 -B desktop/linux.py --prebuilt --write artifacts/linux-entries
desktop-file-validate artifacts/linux-entries/*.desktop
```

核对生成的两条 Exec 都指向这份代码的启动脚本。在新用户的菜单中确认同名条目不存在，再逐项安装。若桌面需要额外确认，先核对来源。

```sh
menu="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
mkdir -p "$menu"
desktop-file-install --dir="$menu" artifacts/linux-entries/ai.longe.Development.desktop
desktop-file-install --dir="$menu" artifacts/linux-entries/ai.longe.Management.desktop
```

从应用菜单分别点「Longe」和「Longe 应用管理」。两条入口共用该用户的开发档案。加上 `--prebuilt` 时跳过启动时的构建，适合已预构建的离线验收。切换目录或提交后重新构建并重新核对菜单项。保留窗口、联网情况与重启结果。终端调用或检查菜单文件只覆盖准备步骤。专用设备的完整操作见 [M2 验收](m2-verification.md)。

## 断网验收

仅在专用设备上进行。共享设备保持联网。先用同一提交准备好开发构建、运行时和浏览器，记下设备类型、操作系统、应用版本及提交。依赖未准备好或代码已切换时，不能沿用上一次构建。默认启动会调用 `dotnet build`，预构建模式跳过这个步骤。

确认设备已经断开外网，保留本机回环。在仓库根目录使用专用临时档案。以下命令不更改网络。

```sh
test_dir="$(mktemp -d)" || exit 1
export LONGE_DEV_HOME="$test_dir/profile"
export LONGE_DEV_PREBUILT=1
./desktop/Longe.command
```

1. 在实际打开的工作台中核对新会话与顶栏「应用」，进入「应用管理」。执行 `./lg data seed --write`，选中随记，取消一次。应只有预装的工作台。重新选择并确认，随记只产生一条安装记录。
2. 在随记中保存一段合成文字，回到管理页停用随记。执行 `bash build/local.sh down`，确认已停止。
3. 保持断网，在同一终端执行 `./desktop/应用管理.command`。确认随记仍停用，重新启用后读回同一段文字。执行 `bash build/local.sh down`，随后 `unset LONGE_DEV_PREBUILT LONGE_DEV_HOME test_dir`。
4. 记录上述各步的实际结果、时间和错误，注明有无在线登录、更新或依赖下载提示。记录里不要包含正文、账号、档案路径、票据或密钥。保留测试档案，确认后自行清理。

自动验证的 `prepared.json` 会核对无工程文件的启动副本、取消、保存、两次冷启动与停用恢复。五次取样分别记录网络接口。若系统拒绝枚举网卡，仅确认能绑定本机回环地址，`loopbackOnly` 记为 `null`。设置 `LONGE_CHECK_LOOPBACK_ONLY=1` 时，发现外部接口或无法取证均失败。测试接管了系统打开命令，不能证明实体设备断网或原生窗口启动。

## 保存位置

默认开发目录为 `~/.local/share/longe-host/development`。用户内容没有磁盘加密。请保管自己的开发档案和导出文件。

- `owner.key` 仅供本机命令使用。打开页面的一次性票据会从地址移除，网页会话在进程停止时失效。
- `local-author.pk8` 和 `author.spki` 在第一次打包时生成。前者只能由当前用户读取，不要复制、打印或提交。各开发档案各自建立信任。
- `applications/<身份摘要>/` 下保存身份、安装与回执记录及独立的内容文件。旧单应用开发档案上的已保存草稿从管理页单独导出。安装记录损坏时先保留原件，避免删除后重新初始化。
- `./lg reset` 默认只预览。停止实例后，`./lg reset --write` 会将完整开发目录改名保存在相邻位置。它不删除原数据。新档案不会自动信任上个档案制作的包。

## 本机验收

在当前会话的 Linux（x86_64、arm64）或 macOS（arm64） 本机准备 Git、.NET 10 SDK、Node.js 24+ 和 npm、Python 3.11+、Lean 4.24.0 与 Lake、Chrome 或 Chromium。浏览器不在常用位置时，用 `CHROME_BIN` 指向可执行文件。macOS 上优先使用已指定的浏览器，默认查找「应用程序」里的 Chrome 或 Chromium。首次运行要能恢复 NuGet 和 npm 锁定依赖。若机器限制并行构建，可设置 `DOTNET_PROCESSOR_COUNT=1`。

从干净检出的仓库根目录运行以下命令。只使用隔离的测试档案和合成数据。

```sh
bash build/verify.sh
```

也可运行 `./lg verify --write`。未加 `--write` 时仅预览。完整检查在构建前核对[本机看板渲染器](../build/third-party/vmap/v0.7.2/README.md)。其他架构（含 Intel Mac）可以按[仓库约定](../AGENTS.md)分项检查。

两个系统都检查文件权限、独立控制台和看板渲染。macOS 不覆盖 Linux 的 procfs 兼容路径及受限目录的符号链接保护。Linux 不覆盖 macOS 受信的 `/tmp` 符号链接。具体项目见[证据范围](m1-verification.md#复核)。

读取 `artifacts/verification/result.json`，确认 `pass` 为真、`execution` 为 `local`，核对 `os`、`architecture` 和 `revision`。若 `dirty` 为真，结果还包含未提交的内容。各组证据和未覆盖项分别见 `steps` 和 `outsideScope`。原始报告留在本机。
