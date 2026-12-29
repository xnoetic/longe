# 006 - 加密中继并发帧乱序、关闭后在途交付与双端配对和凭据边界漂移

日期：2026-12-26 | 来源：#244 / PR #254 / 50b2aced | 模块：Relay / E2E | 相关规则：Relay R-1、R-4、R-5、R-6、R-7，D-104

## 现象

在 `relayE2E/v1` 双端（`.NET` 与浏览器 WebCrypto）联调与代码复审中发现四类安全与一致性边界缺口：

1. 同一方向并发调用异步 `encrypt`/`decrypt` 时，帧序号分配与加密/发送完成次序可能交错，导致接收端收到乱序帧并触发 fail-closed 断连；会话 `close()` 之后在途异步帧仍可能继续结算。
2. 业务编解码器未把全部凭据类请求头（如 `X-Longe-Client`、`Proxy-Authorization`、`x-API-key`）与认证载荷统一标为 `FLAG_CONTROL_AUTH` 禁止压缩，存在 CRIME/BREACH 侧信道缝隙。
3. 浏览器侧 `decodePairingCode` 对 26 字符以上纯大写编码仅特判 26/52 长度，且生成 base64url 配对码时未排除与 Crockford Base32 的解析歧义；同时生产接口曾保留测试专用的原始私钥/计数器注入钩子。
4. 控制通知（吊销/替换）在并发投递时可能被重复消费，且独立 `revocationKey` 缺少 `>= 16` 字节下限校验，已关闭会话仍能签发控制通知。

## 原因

- WebCrypto 的 `SubtleCrypto` 与 `CompressionStream` 全为异步微任务，未在会话单方向建立串行队列时，多个并发调用会交错推进并越过关闭检查。
- `.NET` 与浏览器两端分别实现配对码解码和凭据头识别，测试向量此前只覆盖了固定 16/32 字节配对码和顺序单帧收发。

## 修法

提交 `50b2aced`（#244 / PR #254）在 `RelayProtocol.cs`、`RelaySession.cs`、`RelayTunnelMessages.cs` 与 `web/relay-e2e.js` 同步收紧：

- 双向加密与解密改为按提交顺序串行排队，且在关闭后立刻中止所有未交付帧并拒绝已关闭会话签发控制通知。
- 统一双端 `16..64` 字节配对码编码与无歧义生成，强制 `revocationKey >= 16` 字节，移除生产握手接口的测试注入钩子；控制通知并发投递严格单次消费。
- 扩展业务编解码器识别全部认证/凭据字段，强制标记 `FLAG_CONTROL_AUTH` 且永不压缩，同步校验密文与解压字节上限非法值。

## 防再犯

- `.NET` 回归测试：`tests/Longe.Relay.Tests/RelayE2ETests.cs`（`A1_PairingSizesRoundTripInBothForms`、`A7_A8_BusinessCredentialsNeverCompressAndClosedSessionsCannotIssueNotices`）。
- WebCrypto 与浏览器端回归：`tests/relay/relay-e2e.test.mjs` 与 `tests/browser/relay.test.mjs`（覆盖并发帧保序、关闭即止、凭据禁压缩与控制通知单次消费）。
