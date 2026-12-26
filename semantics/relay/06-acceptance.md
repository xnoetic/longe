# 零知识中继加密通道：验收样例

[词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md)

| 编号 | 规则 | 场景与期望 | 对应测试 |
| --- | --- | --- | --- |
| A-1 | R-1 | CSPRNG 生成的 base64url（≥ 22 字符）与 Crockford Base32（≥ 26 字符）解码出相同 `≥ 16` 字节并导出相同 `routingToken`；`#pair=` 仅从 URL fragment 读取，拒绝 `?pair=`。 | `Longe.Relay.Tests` + `tests/relay/relay-e2e.test.mjs` |
| A-2 | R-1 | 6–8 位短码、12 字节 base64url、非规范填充、非法字符均硬拒收。 | 同上 |
| A-3 | R-2, R-3 | 固定 P-256 私钥与 Nonce 的向量下，`.NET` 与 WebCrypto 逐字节一致输出 `HI_INIT`、`HI_RESP`、`transcript_hi`、`dhShared`、`k_i2r`、`k_r2i`（两者不等）、`cr`、`ci`、`OK_INIT`、`transcript_full`。 | 同上 |
| A-4 | R-3 | 错配配对码、伪造 `cr`、伪造 `ci`、非法公钥点均拒连并销毁密钥。 | 同上 |
| A-5 | R-4, R-5 | 双向非压缩、控制认证与单帧压缩向量字节级完全一致；异步并发的请求和响应按各自提交顺序传输，关闭后不再交付排队中的数据。重放旧帧、跳号、乱序、错方向、篡改 AAD/密文/标签、截断均立刻 fail-closed 关断。 | 同上 |
| A-6 | R-4 | 帧序号到达 `2^32 - 1` 前拒绝加密与解密，返回 `REKEY_REQUIRED` 并关断会话。 | 同上 |
| A-7 | R-6 | 业务入口收到认证消息、令牌或凭据头（含 X-Longe-Client）时自动改用非压缩控制帧。控制/认证帧带压缩标志在发送端与接收端均被拒（`COMPRESSION_FORBIDDEN_ON_AUTH_FRAME`）；超大密文与压缩炸弹在流式解压上限处被拦截且不耗尽内存。 | 同上 |
| A-8 | R-7 | 绑定存活旧会话 `n_r` 与 `transcript_full` 的替换/吊销证明（派生密钥与独立 `revocationKey`）跨语言逐字节一致，仅对该会话一次性有效，包括并发投递。关闭后拒绝再签发通知，独立密钥不足 16 字节时拒绝建链；旧证明重放至新会话或二次提交被拒且健康连接不断。 | 同上 |
| A-9 | R-8 | `.NET` 与 WebCrypto 通过 `127.0.0.1` 环回模拟中继跑通 HTTP 请求/响应、大载荷压缩往返与多块 SSE 流，抓取中继层全部信封核验零明文业务路径、认证头、提示词与 SSE 内容。 | `Longe.Relay.Tests` 跨语言环回压测 |
| A-10 | R-8 | 环回模拟中继拒绝绑定非 `127.0.0.1` 地址（D-21）。 | `Longe.Relay.Tests` |
