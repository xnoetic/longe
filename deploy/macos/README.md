# macOS 桌面应用包装配、由里到外签名与 Sparkle 2 更新脚本

本目录仅在本机装配、校验和做 `127.0.0.1` 回环更新/撤回演练（遵循 D-20、D-21、D-103）。**脚本默认绝不上传 R2、不发布 GitHub Releases、不新建或吊销开发者证书、不写入任何私钥。**

- `longe-host.entitlements`：`Helpers/longe-host` 一期最小权限（仅 `com.apple.security.cs.allow-jit`，不使用 `--deep`）。外壳二进制 `MacOS/Longe` 保持零 entitlements。
- `assemble_and_sign.py`：
  - 代码目录（`MacOS/`、`Helpers/`、`Frameworks/`）严格只放 Mach-O，托管程序集与静态资源放 `Resources/runtime/`、`Resources/web/`、`Resources/bundled-apps/`（避免签名落扩展属性导致 Sparkle 增量补丁拒收）。
  - 按文件魔数识别全部 Mach-O（含 `libe_sqlite3.dylib` 与随附运行时 dylib），由里到外逐个签名：先 `Frameworks/`，再 `Resources/runtime/`，再 `Helpers/longe-host`，再 `MacOS/Longe`，最后整个 `Longe.app`。
  - SDK 自带的启动器默认在自己旁边找 `Longe.Host.dll`。装配时把里面的路径改为 `../Resources/runtime/Longe.Host.dll`，再签名。
  - 临时签名没有 Team ID，系统的库校验会拒绝包内所有动态库。所以只在临时签名时，Host 多带一项 `disable-library-validation`，外壳不启用强化运行时。正式签名不变。
  - 检查 `Info.plist` 钉住 Sparkle ≥ `2.9.6`、`SUVerifyUpdateBeforeExtraction=true`、`SURequireSignedFeed=true`、`SUEnableSystemProfiling=false`。
  - 本机无有效 Developer ID 证书时（`0 valid identities found`）显式使用 ad-hoc 签名（`-`），Apple Developer ID 签名与公证必须如实记入 `outsideScope`，绝不伪造回执。
- `generate_appcast.py`：
  - 机械比较前后版本的契约范围（`supportedContracts`）与试验接口集合（`experimentalInterfaces`）。一旦检测到契约收紧/变化或试验接口删除/变更，自动写入 `<sparkle:minimumAutoupdateVersion>` 阻止退出时静默装包（D-103 §9 #2）。写的是构建号，因为 Sparkle 拿它和 `CFBundleVersion` 比。后面的兼容版本沿用这个标记，跳过破坏性版本的用户仍会看到确认。
  - `SURequireSignedFeed` 要求签名写在清单里，只有 Sparkle 的 `sign_update` 会写，每次改动清单后都要重签。脚本自己不签清单，输出 `feedNeedsSigning`。
  - 支持 `withdraw --build <build>` 撤下坏版本条目用于回退演练。
  - 更新源域名按 D-103 §9 #5 预留新子域名（`longe-updates.xnoetic.com`）。旧 Worker 和它占用的 `updates.xnoetic.com` 已按 D-126 删除。
