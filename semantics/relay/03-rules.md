# 零知识中继加密通道：规则与威胁模型

[词表](01-glossary.md) · [场景](02-scenarios.md) · [验收](06-acceptance.md) · [裁定 D-104](../decisions.md)

实现只使用平台标准密码学与压缩原语：`.NET` 侧仅用 `System.Security.Cryptography` 与 `System.IO.Compression.DeflateStream`；浏览器/Node 侧仅用 WebCrypto `SubtleCrypto`、`crypto.getRandomValues` 与 `CompressionStream('deflate-raw')` / `DecompressionStream('deflate-raw')`。严禁手写自创加密算法。

## 规则表

| 编号 | 判定与拒绝 | 待证明或验证的性质 | 形式化 |
| --- | --- | --- | --- |
| R-1 配对码熵下限 | `pairingCode` 必须由 CSPRNG 生成，规范解码后至少 `16` 字节（`128-bit`，至多 `64` 字节防 DoS）。纯大写且可按 Crockford 规范往返的 26 字符及以上编码按 Base32 处理，生成时排除两种编码歧义。仅接受无填充 base64url（严格往返）或 Crockford Base32（去除 `-` 后大写严格往返）。低熵短码、非规范填充、非法字符一律硬拒，代码 `INVALID_PAIRING_CODE` 或 `LOW_ENTROPY_PAIRING_CODE`。`#pair=...` 解析只读 URL fragment，绝不读 query 或 path。若未来引入手输 6–8 位短码，必须独立升级为标准 PAKE（CPace / SPAKE2），不得复用静态 HKDF 路由令牌。 | 任意 `< 128-bit` 输入均被拒；同一熵在 base64url 与 Crockford Base32 下解码字节与 `routingToken` 逐字节一致。 | 否，跨语言字节级向量与负例验证 |
| R-2 路由令牌 | `routingToken = HKDF-SHA256(ikm=pairingCodeBytes, salt="longe-relay-e2e/v1/routing", info="", L=16)`。对中继暴露 32 位小写十六进制表示。 | 相同配对码得到相同令牌；不同配对码不同；无法由固定 salt 离线暴力枚举 ≥ 128-bit 随机码。 | 否，跨语言向量验证 |
| R-3 临时 ECDH 握手与确认 | 生产接口不接受外部传入的帧计数器、临时私钥或固定随机数。双方各自生成临时 NIST P-256 密钥对（65 字节未压缩 SEC1 公钥 `0x04 \|\| X \|\| Y`）与 16 字节 CSPRNG Nonce。消息格式：`HI_INIT = 0x01 \|\| 0x01 \|\| epk_i(65) \|\| n_i(16)`（83 字节），`HI_RESP = 0x02 \|\| 0x01 \|\| epk_r(65) \|\| n_r(16) \|\| cr(32)`（115 字节），`OK_INIT = 0x03 \|\| 0x01 \|\| ci(32)`（34 字节）。`transcript_hi = SHA256("longe-relay-e2e/v1/transcript" \|\| HI_INIT \|\| 0x02 \|\| 0x01 \|\| epk_r \|\| n_r)`；`ikm = dhShared(32) \|\| uint16BE(pairingCodeBytes.length) \|\| pairingCodeBytes`；`prk = HKDF-Extract(transcript_hi, ikm)`；`k_i2r = Expand(prk, "longe-relay-e2e/v1/k_i2r", 32)`，`k_r2i = Expand(prk, "longe-relay-e2e/v1/k_r2i", 32)`，`k_confirm_r = Expand(prk, "longe-relay-e2e/v1/confirm_r", 32)`，`k_confirm_i = Expand(prk, "longe-relay-e2e/v1/confirm_i", 32)`。`cr = HMAC-SHA256(k_confirm_r, transcript_hi)`，`ci = HMAC-SHA256(k_confirm_i, transcript_hi \|\| cr)`，`transcript_full = SHA256("longe-relay-e2e/v1/transcript-full" \|\| transcript_hi \|\| cr \|\| ci)`。恒定时间校验 `cr`/`ci`；校验失败立刻清零密钥并报 `HANDSHAKE_FAILED` 或 `CONFIRMATION_MISMATCH`。 | `k_i2r != k_r2i`；错配配对码、篡改公钥/Nonce、伪造 `cr`/`ci` 均在建链前拒连。 | 否，跨语言字节级向量与负例验证 |
| R-4 双向独立 AEAD 与帧序上限 | `FRAME_DATA = 0x10 \|\| version(0x01) \|\| dir(0x01=I2R, 0x02=R2I) \|\| flags(1) \|\| seqBE(8) \|\| ciphertext \|\| tag(16)`。12 字节明文头即为 AAD。96-bit AES-256-GCM IV 为 `prefix(4) \|\| seqBE(8)`（`I2R` 前缀 `"I2R\x01"`，`R2I` 前缀 `"R2I\x02"`）。两端同一方向按提交顺序串行处理，关闭后中止未交付的帧。双向各持独立密钥与独立从 `0` 起始的 64-bit 单调帧序。`MAX_FRAME_SEQ = 0xFFFF_FFFF`（`2^32 - 1`）：触及上限前（`seq >= MAX_FRAME_SEQ`）拒绝发送与接收，报 `REKEY_REQUIRED` 并立刻关闭会话清零密钥。 | `(key, nonce)` 永不复用；任意修改版本/方向/标志/帧序/密文/标签均 GCM 验证失败。 | 否，跨语言字节级向量与边界测试 |
| R-5 严格单调与 fail-closed | 接收端只接受 `direction == expectedPeerDir`、`version == 0x01`、无未定义标志位（`flags & 0xFC == 0`）且 `seq == expectedRecvSeq` 的帧。长度不足（`< 28` 字节）、重放（`seq < expected`）、跳号/乱序（`seq > expected`）、截断或验签失败一律永久关闭会话、清零密钥并抛出对应错误码。 | 单次异常后后续任何帧（哪怕序号合法）均被拒收。 | 否，跨语言负例测试 |
| R-6 CRIME/BREACH 防护与解压双限 | `FLAG_CONTROL_AUTH = 0x02` 标志位用于认证凭据/控制头帧；严禁同时设置 `FLAG_COMPRESSED = 0x01`。发送端遇到 `controlAuth` 或 `allowCompression = false` 禁止压缩；接收端遇到 `flags & 0x03 == 0x03` 立刻 fail-closed 并报 `COMPRESSION_FORBIDDEN_ON_AUTH_FRAME`。业务帧仅使用无状态单帧原始 deflate（RFC 1951，无跨帧字典，仅 `len >= 1024` 且压缩后更小时启用）。默认硬上限：`MAX_CIPHERTEXT_FRAME_BYTES = 1 MiB`（解密前拦截），`MAX_DECOMPRESSED_BYTES = 4 MiB`（流式解压期间拦截，绝不无界展开）。 | 含认证头帧永不带压缩标志；超大密文与压缩炸弹均在不耗尽内存的前提下被 fail-closed 拦截。 | 否，跨语言负例测试 |
| R-7 防重放替换/吊销证明 | `MSG_CONTROL_NOTICE = 0x20 \|\| 0x01 \|\| reason(0x01=replaced, 0x02=revoked) \|\| n_r(16) \|\| proof(32)`（51 字节）。签发密钥默认由旧配对码派生 `k_replace = HKDF-SHA256(ikm=pairingCodeBytes, salt="longe-relay-e2e/v1/revocation", info="pairing-replaced", L=32)`，亦支持显式传入独立 `revocationKey`（≥ 16 字节）。`proof = HMAC-SHA256(key, "longe-relay-e2e/v1/pairing-replaced" \|\| reason \|\| n_r \|\| transcript_full)`。接收端恒定时间核对 `n_r`、`proof` 及尚未消费；通过后一次性标记消费、销毁密钥并断连。未通过则报 `INVALID_REVOCATION_PROOF` 并忽略该伪造/重放帧，**不得断开当前健康会话**。 | 绑定存活旧会话响应端 `n_r` 与 `transcript_full`，旧会话证明重放至新会话或重复投递均被拒且健康连接不断。 | 否，跨语言向量与负例测试 |
| R-8 隧道非目标与 D-21 红线 | 加密通道仅隔绝不可信中继读取明文与篡改帧；不隐藏帧大小与到达时序元数据，不替代端侧设备身份认证、能力收窄（`#247`）或成员权限校验。严禁在未经单独授权的情况下部署或上线任何公网中继服务（D-21），所有开发验证在 `127.0.0.1` 本机环回、零容器完成。 | 环回模拟中继抓包零明文业务字段；`LoopbackRelayServer` 拒绑定非回环地址。 | 否，环回抓包测试验证 |

## 零知识威胁模型

- **中继可信度**：完全不可信（honest-but-curious 与主动恶意攻击者）。可观测 `routingToken`、密文帧长度与时序；可丢弃、重放、乱序、篡改、注入旧会话通知帧。
- **防护目标**：机密性、完整性、方向隔离、严格帧序、防离线短码爆破 MITM（D-104 ≥ 128-bit 熵）、防 CRIME/BREACH 长度侧信道、防压缩炸弹内存 DoS、防重放旧替换通知踢线 DoS。
- **不在防护范围内**：流量分析（包长/时序）、已失陷终端本身、以及未经宿主端侧策略收窄的合法远端指令（由 `#247` 与 [宿主规则](../host/03-rules.md) 承接）。

## 统一错误码

`INVALID_PAIRING_CODE`、`LOW_ENTROPY_PAIRING_CODE`、`HANDSHAKE_FAILED`、`CONFIRMATION_MISMATCH`、`FRAME_INVALID`、`FRAME_OUT_OF_ORDER`、`FRAME_INTEGRITY_FAILED`、`REKEY_REQUIRED`、`COMPRESSION_FORBIDDEN_ON_AUTH_FRAME`、`CIPHERTEXT_LIMIT_EXCEEDED`、`DECOMPRESSION_LIMIT_EXCEEDED`、`INVALID_REVOCATION_PROOF`、`SESSION_CLOSED`。
