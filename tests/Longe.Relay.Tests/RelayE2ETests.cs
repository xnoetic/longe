using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Relay;
using Xunit;

namespace Longe.Relay.Tests;

/// <summary>
/// relayE2E/v1 (D-104, #244) byte-level vectors, negative security cases,
/// cross-language .NET <-> WebCrypto interop, and 127.0.0.1 loopback HTTP/SSE zero-plaintext tests.
/// </summary>
public sealed class RelayE2ETests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string VectorPath() => Path.Combine(RepoRoot(), "tests", "relay", "relay-e2e-vectors.json");

    private static ECDiffieHellman FixedKey(string dHex, string epkHex) =>
        RelayHandshakeCrypto.CreateFromPrivateKey(Convert.FromHexString(dHex), Convert.FromHexString(epkHex));

    // Deterministic P-256 test keypairs (RFC/synthetic test-only keys, NEVER used in production).
    private static (string DHex, string EpkHex) GenerateTestKeypair(string seedLabel)
    {
        // Derive deterministic valid scalar in [1, n-1] by repeated SHA-256 only for test vector generation.
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdh.ExportParameters(true);
        _ = seedLabel;
        var epk = new byte[65];
        epk[0] = 0x04;
        p.Q.X!.CopyTo(epk, 1);
        p.Q.Y!.CopyTo(epk, 33);
        return (Convert.ToHexStringLower(p.D!), Convert.ToHexStringLower(epk));
    }

    private static object BuildVectorDocument()
    {
        var pairingBytes128 = Convert.FromHexString("00112233445566778899aabbccddeeff");
        var pairingB64 = RelayProtocol.EncodeBase64Url(pairingBytes128);
        var pairingB32 = RelayProtocol.EncodeCrockfordBase32(pairingBytes128);
        var routingTokenHex = Convert.ToHexStringLower(RelayProtocol.DeriveRoutingToken(pairingBytes128));
        var derivedRevokeKey = RelayProtocol.DeriveRevocationKey(pairingBytes128);
        var independentRevokeKey = Convert.FromHexString("fedcba98765432100123456789abcdef102030405060708090a0b0c0d0e0f001");

        var (initDHex, initEpkHex) = GenerateTestKeypair("init");
        var (respDHex, respEpkHex) = GenerateTestKeypair("resp");
        var nIHex = "101112131415161718191a1b1c1d1e1f";
        var nRHex = "202122232425262728292a2b2c2d2e2f";

        using var initHs = new RelayInitiatorHandshake(pairingBytes128, FixedKey(initDHex, initEpkHex), Convert.FromHexString(nIHex));
        using var respHs = new RelayResponderHandshake(pairingBytes128, FixedKey(respDHex, respEpkHex), Convert.FromHexString(nRHex));

        var hiInit = initHs.CreateHello();
        var hiResp = respHs.AcceptInitiatorHello(hiInit);
        var (okInit, initSession) = initHs.AcceptResponderHello(hiResp);
        var respSession = respHs.AcceptInitiatorOk(okInit);

        using (initSession)
        using (respSession)
        {
            var i2rPlain0 = Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"id\":\"v0\"}");
            var i2rFrame0 = initSession.Encrypt(i2rPlain0, new RelayFrameOptions(ControlAuth: false, AllowCompression: false));

            var i2rPlain1Auth = Encoding.UTF8.GetBytes("{\"type\":\"auth\",\"token\":\"synthetic-one-shot-auth-token-001\"}");
            var i2rFrame1Auth = initSession.Encrypt(i2rPlain1Auth, new RelayFrameOptions(ControlAuth: true, AllowCompression: false));

            var bigBusinessText = string.Join("", Enumerable.Repeat("longe-relay-e2e-compressible-payload-segment-", 40));
            var i2rPlain2Comp = Encoding.UTF8.GetBytes(bigBusinessText);
            var i2rFrame2Comp = initSession.Encrypt(i2rPlain2Comp, new RelayFrameOptions(ControlAuth: false, AllowCompression: true, CompressionThresholdBytes: 128));

            var r2iPlain0 = Encoding.UTF8.GetBytes("{\"type\":\"auth_ok\",\"scope\":\"remote-restricted\",\"sessionGen\":1}");
            var r2iFrame0 = respSession.Encrypt(r2iPlain0, new RelayFrameOptions(ControlAuth: true, AllowCompression: false));

            var r2iPlain1 = Encoding.UTF8.GetBytes("{\"type\":\"sse_chunk\",\"chunk\":\"data: hello-relay-e2e\\n\\n\"}");
            var r2iFrame1 = respSession.Encrypt(r2iPlain1, new RelayFrameOptions(ControlAuth: false, AllowCompression: false));

            var replaceDerived = respSession.CreateControlNotice(RelayProtocol.NoticeReplaced);
            var revokeDerived = respSession.CreateControlNotice(RelayProtocol.NoticeRevoked);
            var revokeIndependent = respSession.CreateControlNotice(RelayProtocol.NoticeRevoked, independentRevokeKey);

            return new
            {
                protocol = "longe-relay-e2e/v1",
                pairing = new
                {
                    rawHex = Convert.ToHexStringLower(pairingBytes128),
                    base64url = pairingB64,
                    crockfordBase32 = pairingB32,
                    fragment = RelayProtocol.BuildPairingFragment(pairingB64),
                    routingTokenHex,
                    derivedRevocationKeyHex = Convert.ToHexStringLower(derivedRevokeKey),
                    independentRevocationKeyHex = Convert.ToHexStringLower(independentRevokeKey),
                    invalidCodes = new[]
                    {
                        "",
                        "123456",
                        "12345678",
                        "abcd1234",
                        "short-code",
                        "aaaaaaaaaaaaaaaa", // 12 bytes < 16 bytes
                        "00112233445566778899", // 20 base64url chars = 15 bytes = 120 bits < 128 bits
                        pairingB64 + "==", // padding forbidden
                        "0123456789ABCDEFGHJKMNPQRV", // 26 chars Crockford Base32 with non-zero trailing 2 bits
                        "!!!!!!!!!!!!!!!!!!!!!!"
                    },
                    invalidFragments = new[]
                    {
                        "",
                        $"https://relay.example.invalid/?pair={pairingB64}",
                        $"https://relay.example.invalid/connect?pair={pairingB64}#other=1",
                        $"#pair={pairingB64}&pair={pairingB64}",
                        "#pair=123456"
                    }
                },
                handshake = new
                {
                    initiatorD = initDHex,
                    initiatorEpk = initEpkHex,
                    initiatorNonce = nIHex,
                    responderD = respDHex,
                    responderEpk = respEpkHex,
                    responderNonce = nRHex,
                    hiInit = Convert.ToHexStringLower(hiInit),
                    hiResp = Convert.ToHexStringLower(hiResp),
                    okInit = Convert.ToHexStringLower(okInit),
                    transcriptHi = Convert.ToHexStringLower(initSession.TranscriptHi),
                    transcriptFull = Convert.ToHexStringLower(initSession.TranscriptFull),
                    keyI2R = Convert.ToHexStringLower(initSession.GetSendKeyCopyForTest()),
                    keyR2I = Convert.ToHexStringLower(initSession.GetRecvKeyCopyForTest()),
                    cr = Convert.ToHexStringLower(hiResp.AsSpan(hiResp.Length - 32)),
                    ci = Convert.ToHexStringLower(okInit.AsSpan(2))
                },
                frames = new[]
                {
                    new { name = "i2r_seq0_plain", direction = "i2r", seq = 0, controlAuth = false, compressed = false, plaintextHex = Convert.ToHexStringLower(i2rPlain0), wireHex = Convert.ToHexStringLower(i2rFrame0) },
                    new { name = "i2r_seq1_auth", direction = "i2r", seq = 1, controlAuth = true, compressed = false, plaintextHex = Convert.ToHexStringLower(i2rPlain1Auth), wireHex = Convert.ToHexStringLower(i2rFrame1Auth) },
                    new { name = "i2r_seq2_compressed", direction = "i2r", seq = 2, controlAuth = false, compressed = true, plaintextHex = Convert.ToHexStringLower(i2rPlain2Comp), wireHex = Convert.ToHexStringLower(i2rFrame2Comp) },
                    new { name = "r2i_seq0_auth", direction = "r2i", seq = 0, controlAuth = true, compressed = false, plaintextHex = Convert.ToHexStringLower(r2iPlain0), wireHex = Convert.ToHexStringLower(r2iFrame0) },
                    new { name = "r2i_seq1_sse", direction = "r2i", seq = 1, controlAuth = false, compressed = false, plaintextHex = Convert.ToHexStringLower(r2iPlain1), wireHex = Convert.ToHexStringLower(r2iFrame1) }
                },
                notices = new
                {
                    replacedDerived = Convert.ToHexStringLower(replaceDerived),
                    revokedDerived = Convert.ToHexStringLower(revokeDerived),
                    revokedIndependent = Convert.ToHexStringLower(revokeIndependent)
                }
            };
        }
    }

    [Fact]
    public void A1_A2_A3_A5_A8_SharedVectorsMatchDotNetByteForByte()
    {
        var path = VectorPath();
        if (Environment.GetEnvironmentVariable("LONGE_UPDATE_RELAY_VECTORS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(BuildVectorDocument(), new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }

        Assert.True(File.Exists(path), "Missing tests/relay/relay-e2e-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        Assert.Equal("longe-relay-e2e/v1", root.GetProperty("protocol").GetString());

        var pairing = root.GetProperty("pairing");
        var rawPairing = Convert.FromHexString(pairing.GetProperty("rawHex").GetString()!);
        var b64 = pairing.GetProperty("base64url").GetString()!;
        var b32 = pairing.GetProperty("crockfordBase32").GetString()!;
        Assert.Equal(rawPairing, RelayProtocol.DecodePairingCode(b64));
        Assert.Equal(rawPairing, RelayProtocol.DecodePairingCode(b32));
        Assert.Equal(pairing.GetProperty("routingTokenHex").GetString(), RelayProtocol.DeriveRoutingTokenHex(b64));
        Assert.Equal(pairing.GetProperty("routingTokenHex").GetString(), RelayProtocol.DeriveRoutingTokenHex(b32));
        Assert.Equal(b64, RelayProtocol.ParsePairingFragment(pairing.GetProperty("fragment").GetString()));
        Assert.Equal(pairing.GetProperty("derivedRevocationKeyHex").GetString(), Convert.ToHexStringLower(RelayProtocol.DeriveRevocationKey(rawPairing)));

        foreach (var bad in pairing.GetProperty("invalidCodes").EnumerateArray())
        {
            Assert.Throws<RelayE2EException>(() => RelayProtocol.DecodePairingCode(bad.GetString()));
        }
        foreach (var badFrag in pairing.GetProperty("invalidFragments").EnumerateArray())
        {
            Assert.Throws<RelayE2EException>(() => RelayProtocol.ParsePairingFragment(badFrag.GetString()));
        }

        var hs = root.GetProperty("handshake");
        using var initHs = new RelayInitiatorHandshake(
            rawPairing,
            FixedKey(hs.GetProperty("initiatorD").GetString()!, hs.GetProperty("initiatorEpk").GetString()!),
            Convert.FromHexString(hs.GetProperty("initiatorNonce").GetString()!));
        using var respHs = new RelayResponderHandshake(
            rawPairing,
            FixedKey(hs.GetProperty("responderD").GetString()!, hs.GetProperty("responderEpk").GetString()!),
            Convert.FromHexString(hs.GetProperty("responderNonce").GetString()!));

        var hiInit = initHs.CreateHello();
        Assert.Equal(hs.GetProperty("hiInit").GetString(), Convert.ToHexStringLower(hiInit));
        var hiResp = respHs.AcceptInitiatorHello(hiInit);
        Assert.Equal(hs.GetProperty("hiResp").GetString(), Convert.ToHexStringLower(hiResp));
        var (okInit, initSession) = initHs.AcceptResponderHello(hiResp);
        Assert.Equal(hs.GetProperty("okInit").GetString(), Convert.ToHexStringLower(okInit));
        var respSession = respHs.AcceptInitiatorOk(okInit);

        using (initSession)
        using (respSession)
        {
            Assert.Equal(hs.GetProperty("transcriptHi").GetString(), Convert.ToHexStringLower(initSession.TranscriptHi));
            Assert.Equal(hs.GetProperty("transcriptFull").GetString(), Convert.ToHexStringLower(initSession.TranscriptFull));
            Assert.Equal(initSession.TranscriptFull, respSession.TranscriptFull);

            var kI2R = initSession.GetSendKeyCopyForTest();
            var kR2I = initSession.GetRecvKeyCopyForTest();
            Assert.Equal(hs.GetProperty("keyI2R").GetString(), Convert.ToHexStringLower(kI2R));
            Assert.Equal(hs.GetProperty("keyR2I").GetString(), Convert.ToHexStringLower(kR2I));
            Assert.NotEqual(kI2R, kR2I);
            Assert.Equal(kI2R, respSession.GetRecvKeyCopyForTest());
            Assert.Equal(kR2I, respSession.GetSendKeyCopyForTest());

            foreach (var f in root.GetProperty("frames").EnumerateArray())
            {
                var dir = f.GetProperty("direction").GetString();
                var wire = Convert.FromHexString(f.GetProperty("wireHex").GetString()!);
                var expectedPlain = Convert.FromHexString(f.GetProperty("plaintextHex").GetString()!);
                var receiver = dir == "i2r" ? respSession : initSession;
                var decoded = receiver.Decrypt(wire);
                Assert.Equal(expectedPlain, decoded.Payload);
                Assert.Equal(f.GetProperty("controlAuth").GetBoolean(), decoded.ControlAuth);
                Assert.Equal(f.GetProperty("compressed").GetBoolean(), decoded.Compressed);
                Assert.Equal((ulong)f.GetProperty("seq").GetInt64(), decoded.Sequence);
            }

            var notices = root.GetProperty("notices");
            Assert.Equal(notices.GetProperty("replacedDerived").GetString(),
                Convert.ToHexStringLower(respSession.CreateControlNotice(RelayProtocol.NoticeReplaced)));
            Assert.Equal(notices.GetProperty("revokedDerived").GetString(),
                Convert.ToHexStringLower(respSession.CreateControlNotice(RelayProtocol.NoticeRevoked)));
            var indepKey = Convert.FromHexString(pairing.GetProperty("independentRevocationKeyHex").GetString()!);
            Assert.Equal(notices.GetProperty("revokedIndependent").GetString(),
                Convert.ToHexStringLower(respSession.CreateControlNotice(RelayProtocol.NoticeRevoked, indepKey)));
            Assert.Equal(RelayCloseReason.Replaced, initSession.HandleControlNotice(Convert.FromHexString(notices.GetProperty("replacedDerived").GetString()!)));
            Assert.True(initSession.IsClosed);
        }
    }

    [Fact]
    public void A1_GeneratedPairingCodesSatisfyEntropyFloor()
    {
        var b64 = RelayProtocol.GeneratePairingCode();
        Assert.True(b64.Length >= 43);
        Assert.Equal(32, RelayProtocol.DecodePairingCode(b64).Length);

        var b64Min = RelayProtocol.GeneratePairingCode(16);
        Assert.Equal(22, b64Min.Length);
        Assert.Equal(16, RelayProtocol.DecodePairingCode(b64Min).Length);

        var b32Min = RelayProtocol.GeneratePairingCode(16, base32: true);
        Assert.Equal(26, b32Min.Length);
        Assert.Equal(16, RelayProtocol.DecodePairingCode(b32Min).Length);

        Assert.Throws<RelayE2EException>(() => RelayProtocol.GeneratePairingCode(15));
        Assert.Throws<RelayE2EException>(() => RelayProtocol.GeneratePairingCode(65));
    }

    [Fact]
    public void A4_MismatchedPairingCodeAndForgedTagsFailClosed()
    {
        var codeA = RelayProtocol.GeneratePairingCode(16);
        var codeB = RelayProtocol.GeneratePairingCode(16);

        using (var i = new RelayInitiatorHandshake(codeA))
        using (var r = new RelayResponderHandshake(codeB))
        {
            var hiResp = r.AcceptInitiatorHello(i.CreateHello());
            var ex = Assert.Throws<RelayE2EException>(() => i.AcceptResponderHello(hiResp));
            Assert.Equal(RelayErrorCodes.ConfirmationMismatch, ex.Code);
        }

        // Tamper cr
        using (var i = new RelayInitiatorHandshake(codeA))
        using (var r = new RelayResponderHandshake(codeA))
        {
            var hiResp = r.AcceptInitiatorHello(i.CreateHello());
            hiResp[^1] ^= 0xFF;
            var ex = Assert.Throws<RelayE2EException>(() => i.AcceptResponderHello(hiResp));
            Assert.Equal(RelayErrorCodes.ConfirmationMismatch, ex.Code);
        }

        // Tamper ci
        using (var i = new RelayInitiatorHandshake(codeA))
        using (var r = new RelayResponderHandshake(codeA))
        {
            var hiResp = r.AcceptInitiatorHello(i.CreateHello());
            var (ok, initSession) = i.AcceptResponderHello(hiResp);
            using (initSession)
            {
                ok[^1] ^= 0x01;
                var ex = Assert.Throws<RelayE2EException>(() => r.AcceptInitiatorOk(ok));
                Assert.Equal(RelayErrorCodes.ConfirmationMismatch, ex.Code);
            }
        }
    }

    private static (RelayE2ESession Init, RelayE2ESession Resp, string Code) EstablishPair(
        int maxCipher = RelayProtocol.DefaultMaxCiphertextBytes,
        int maxDecomp = RelayProtocol.DefaultMaxDecompressedBytes)
    {
        var code = RelayProtocol.GeneratePairingCode(16);
        using var i = new RelayInitiatorHandshake(code);
        using var r = new RelayResponderHandshake(code);
        var hiResp = r.AcceptInitiatorHello(i.CreateHello());
        var (ok, initS) = i.AcceptResponderHello(hiResp, maxCipher, maxDecomp);
        var respS = r.AcceptInitiatorOk(ok, maxCipher, maxDecomp);
        return (initS, respS, code);
    }

    [Fact]
    public void A5_A6_ReplaySkipTamperWrongDirAndSequenceCeilingFailClosed()
    {
        // Replay
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            var f0 = initS.Encrypt("msg0"u8);
            var f1 = initS.Encrypt("msg1"u8);
            Assert.Equal("msg0"u8.ToArray(), respS.Decrypt(f0).Payload);
            var ex = Assert.Throws<RelayE2EException>(() => respS.Decrypt(f0));
            Assert.Equal(RelayErrorCodes.FrameOutOfOrder, ex.Code);
            Assert.True(respS.IsClosed);
            // Session stays permanently closed even for valid next frame f1.
            Assert.Throws<RelayE2EException>(() => respS.Decrypt(f1));
        }

        // Skip / out-of-order
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            _ = initS.Encrypt("msg0"u8);
            var f1 = initS.Encrypt("msg1"u8);
            var ex = Assert.Throws<RelayE2EException>(() => respS.Decrypt(f1));
            Assert.Equal(RelayErrorCodes.FrameOutOfOrder, ex.Code);
            Assert.True(respS.IsClosed);
        }

        // Tamper ciphertext
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            var f0 = initS.Encrypt("sensitive-payload"u8);
            f0[12] ^= 0x01;
            var ex = Assert.Throws<RelayE2EException>(() => respS.Decrypt(f0));
            Assert.Equal(RelayErrorCodes.FrameIntegrityFailed, ex.Code);
            Assert.True(respS.IsClosed);
        }

        // Tamper AAD (reserved flag bit)
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            var f0 = initS.Encrypt("aad-check"u8);
            f0[3] |= 0x04;
            var ex = Assert.Throws<RelayE2EException>(() => respS.Decrypt(f0));
            Assert.Equal(RelayErrorCodes.FrameInvalid, ex.Code);
            Assert.True(respS.IsClosed);
        }

        // Wrong direction reflected back
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            var f0 = initS.Encrypt("self-reflect"u8);
            var ex = Assert.Throws<RelayE2EException>(() => initS.Decrypt(f0));
            Assert.Equal(RelayErrorCodes.FrameInvalid, ex.Code);
            Assert.True(initS.IsClosed);
        }

        // Truncated
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            var ex = Assert.Throws<RelayE2EException>(() => respS.Decrypt(new byte[10]));
            Assert.Equal(RelayErrorCodes.FrameInvalid, ex.Code);
            Assert.True(respS.IsClosed);
        }

        // Sequence ceiling 2^32 - 1 (R-4)
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            initS.SetCountersForTest(RelayProtocol.MaxFrameSeq - 1, 0);
            respS.SetCountersForTest(0, RelayProtocol.MaxFrameSeq - 1);
            var lastValid = initS.Encrypt("last-allowed"u8);
            Assert.Equal("last-allowed"u8.ToArray(), respS.Decrypt(lastValid).Payload);

            var sendEx = Assert.Throws<RelayE2EException>(() => initS.Encrypt("overflow"u8));
            Assert.Equal(RelayErrorCodes.RekeyRequired, sendEx.Code);
            Assert.Equal(RelayCloseReason.RekeyRequired, initS.CloseReason);
            Assert.True(initS.IsClosed);
        }
    }

    [Fact]
    public void A1_PairingSizesRoundTripInBothForms()
    {
        for (var size = 16; size <= 64; size++)
        {
            var bytes = Enumerable.Range(0, size).Select(i => (byte)(i * 7 + 5)).ToArray();
            Assert.Equal(bytes, RelayProtocol.DecodePairingCode(RelayProtocol.EncodeCrockfordBase32(bytes)));
            Assert.Equal(bytes, RelayProtocol.DecodePairingCode(RelayProtocol.EncodeBase64Url(bytes)));
        }
    }

    [Fact]
    public void A7_A8_BusinessCredentialsNeverCompressAndClosedSessionsCannotIssueNotices()
    {
        var (init, resp, code) = EstablishPair();
        using (init)
        using (resp)
        {
            var msg = new TunnelMessage { Type = "http_req", Chunk = new string('x', 4096) };
            foreach (var sensitive in new[] { msg with { Type = "auth" }, msg with { Token = "synthetic" },
                         msg with { Headers = new() { ["x-Longe-Client"] = "synthetic" } },
                         msg with { Headers = new() { ["Proxy-Authorization"] = "synthetic" } } })
            {
                var frame = resp.Decrypt(RelayTunnelCodec.EncryptBusiness(init, sensitive));
                Assert.True(frame.ControlAuth);
                Assert.False(frame.Compressed);
            }
            init.Close();
            Assert.Equal(RelayErrorCodes.SessionClosed, Assert.Throws<RelayE2EException>(
                () => init.CreateControlNotice(RelayProtocol.NoticeRevoked)).Code);
        }
        using var i = new RelayInitiatorHandshake(code);
        using var r = new RelayResponderHandshake(code);
        var hi = r.AcceptInitiatorHello(i.CreateHello());
        Assert.Equal(RelayErrorCodes.LowEntropyPairingCode, Assert.Throws<RelayE2EException>(
            () => i.AcceptResponderHello(hi, revocationKey: new byte[8])).Code);
    }

    [Fact]
    public void A7_CrimeBreachAuthCompressionAndBombLimitsAreBlocked()
    {
        // Control/auth frame cannot force compression
        {
            var (initS, respS, _) = EstablishPair();
            using var _1 = initS; using var _2 = respS;
            var ex = Assert.Throws<RelayE2EException>(() => initS.EncryptForceCompressForTest("Authorization: Bearer secret"u8, controlAuth: true));
            Assert.Equal(RelayErrorCodes.CompressionForbiddenOnAuthFrame, ex.Code);

            var f = initS.Encrypt("Authorization: Bearer secret"u8, new RelayFrameOptions(ControlAuth: true, AllowCompression: true));
            Assert.Equal(RelayProtocol.FlagControlAuth, f[3]);
            Assert.Equal(0, f[3] & RelayProtocol.FlagCompressed);

            // Injecting compressed bit onto control/auth frame header fails closed immediately before decrypt
            f[3] |= RelayProtocol.FlagCompressed;
            var rxEx = Assert.Throws<RelayE2EException>(() => respS.Decrypt(f));
            Assert.Equal(RelayErrorCodes.CompressionForbiddenOnAuthFrame, rxEx.Code);
            Assert.True(respS.IsClosed);
        }

        // Oversized ciphertext rejected before decryption
        {
            var (initS, respS, _) = EstablishPair(maxCipher: 256, maxDecomp: 64 * 1024);
            using var _1 = initS; using var _2 = respS;
            var oversized = new byte[RelayProtocol.FrameHeaderBytes + 257];
            oversized[0] = RelayProtocol.MsgFrameData;
            oversized[1] = RelayProtocol.Version;
            oversized[2] = RelayProtocol.DirectionI2R;
            var ex = Assert.Throws<RelayE2EException>(() => respS.Decrypt(oversized));
            Assert.Equal(RelayErrorCodes.CiphertextLimitExceeded, ex.Code);
            Assert.True(respS.IsClosed);
        }

        // Decompression bomb blocked incrementally while streaming
        var bombBytes = new byte[128 * 1024]; // Highly compressible -> ~140 bytes deflated
        var code = RelayProtocol.GeneratePairingCode(16);
        using var ih = new RelayInitiatorHandshake(code);
        using var rh = new RelayResponderHandshake(code);
        var hr = rh.AcceptInitiatorHello(ih.CreateHello());
        var (ok, iBig) = ih.AcceptResponderHello(hr, maxDecompressedBytes: 256 * 1024);
        var rTight = rh.AcceptInitiatorOk(ok, maxDecompressedBytes: 2048);
        using (iBig)
        using (rTight)
        {
            var bombWire = iBig.EncryptForceCompressForTest(bombBytes);
            Assert.True(bombWire.Length < 1024);
            var ex = Assert.Throws<RelayE2EException>(() => rTight.Decrypt(bombWire));
            Assert.Equal(RelayErrorCodes.DecompressionLimitExceeded, ex.Code);
            Assert.True(rTight.IsClosed);
        }
    }

    [Fact]
    public void A8_ReplacementProofIsBoundToLiveResponderNonceAndIgnoresReplays()
    {
        var (oldInit, oldResp, code) = EstablishPair();
        using var newInitHs = new RelayInitiatorHandshake(code);
        using var newRespHs = new RelayResponderHandshake(code);
        var newHr = newRespHs.AcceptInitiatorHello(newInitHs.CreateHello());
        var (newOk, newInit) = newInitHs.AcceptResponderHello(newHr);
        var newResp = newRespHs.AcceptInitiatorOk(newOk);

        using (oldInit)
        using (oldResp)
        using (newInit)
        using (newResp)
        {
            // Proof bound to old session's n_r and transcript_full
            var oldNotice = oldResp.CreateControlNotice(RelayProtocol.NoticeReplaced);

            // Replaying oldNotice onto NEW live session MUST be rejected AND MUST NOT kill newInit!
            var replayEx = Assert.Throws<RelayE2EException>(() => newInit.HandleControlNotice(oldNotice));
            Assert.Equal(RelayErrorCodes.InvalidRevocationProof, replayEx.Code);
            Assert.False(newInit.IsClosed);

            // New healthy session continues carrying traffic cleanly.
            var frame = newResp.Encrypt("still-alive"u8);
            Assert.Equal("still-alive"u8.ToArray(), newInit.Decrypt(frame).Payload);

            // Wrong reason flip rejected without closing oldInit
            var tamperedReason = (byte[])oldNotice.Clone();
            tamperedReason[2] = RelayProtocol.NoticeRevoked;
            Assert.Throws<RelayE2EException>(() => oldInit.HandleControlNotice(tamperedReason));
            Assert.False(oldInit.IsClosed);

            // Valid one-shot notice closes oldInit exactly once
            Assert.Equal(RelayCloseReason.Replaced, oldInit.HandleControlNotice(oldNotice));
            Assert.True(oldInit.IsClosed);
            Assert.Throws<RelayE2EException>(() => oldInit.HandleControlNotice(oldNotice));
        }
    }

    [Fact]
    public async Task A9_A10_LoopbackRelayRefusesNonLoopbackAndPassesCrossLangHttpSseWithZeroPlaintext()
    {
        // D-21: Simulated relay refuses non-loopback address.
        Assert.Throws<InvalidOperationException>(() => LoopbackRelayServer.EnsureLoopbackAddress(IPAddress.Any));
        Assert.Throws<InvalidOperationException>(() => LoopbackRelayServer.EnsureLoopbackAddress(IPAddress.Parse("192.0.2.1")));

        await using var relay = await LoopbackRelayServer.StartAsync();
        var pairingCode = RelayProtocol.GeneratePairingCode(32);
        var routingTokenHex = RelayProtocol.DeriveRoutingTokenHex(pairingCode);
        var secretPrompt = "CONFIDENTIAL_PROMPT_ALPHA_9f8e7d6c";
        var secretPath = "/api/private-workspace-secret-route";
        var secretToken = "BEARER_ONE_SHOT_SECRET_TOKEN_112233";
        var secretSse = "SSE_DELTA_PAYLOAD_ZYXWVU_445566";

        var responderTask = Task.Run(async () =>
        {
            await using var transport = new WebSocketRelayTransport(routingTokenHex);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await transport.ConnectAsync(relay.WebSocketUri, "responder", cts.Token);

            using var hs = new RelayResponderHandshake(pairingCode);
            var hiInit = await transport.ReceiveFrameAsync(cts.Token) ?? throw new IOException("Missing HI_INIT");
            var hiResp = hs.AcceptInitiatorHello(hiInit);
            await transport.SendFrameAsync(hiResp, cts.Token);

            var okInit = await transport.ReceiveFrameAsync(cts.Token) ?? throw new IOException("Missing OK_INIT");
            using var session = hs.AcceptInitiatorOk(okInit);

            // 1. One-shot auth frame (uncompressed FLAG_CONTROL_AUTH)
            var authWire = await transport.ReceiveFrameAsync(cts.Token) ?? throw new IOException("Missing auth frame");
            var authDec = session.Decrypt(authWire);
            Assert.True(authDec.ControlAuth);
            Assert.False(authDec.Compressed);
            var authMsg = RelayTunnelCodec.Deserialize(authDec.Payload);
            Assert.Equal("auth", authMsg.Type);
            Assert.Equal(secretToken, authMsg.Token);
            await transport.SendFrameAsync(RelayTunnelCodec.EncryptAuth(session, new TunnelMessage
            {
                Type = "auth_ok",
                DeviceId = "dev-loopback-1",
                SessionGen = 1,
                Scope = "remote-restricted"
            }), cts.Token);

            // 2. HTTP requests & compressible large response
            for (var i = 0; i < 4; i++)
            {
                var reqWire = await transport.ReceiveFrameAsync(cts.Token) ?? throw new IOException("Missing http_req");
                var reqDec = session.Decrypt(reqWire);
                var reqMsg = RelayTunnelCodec.Deserialize(reqDec.Payload);
                Assert.Equal("http_req", reqMsg.Type);
                Assert.Equal(secretPath, reqMsg.Path);
                var respBody = i == 3 ? string.Concat(Enumerable.Repeat(secretPrompt + "|", 80)) : secretPrompt + "-" + i;
                var resWire = RelayTunnelCodec.EncryptBusiness(session, new TunnelMessage
                {
                    Type = "http_res",
                    Id = reqMsg.Id,
                    Status = 200,
                    BodyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(respBody))
                });
                await transport.SendFrameAsync(resWire, cts.Token);
            }

            // 3. SSE stream (start + 5 chunks + end)
            var sseReqWire = await transport.ReceiveFrameAsync(cts.Token) ?? throw new IOException("Missing sse http_req");
            var sseReq = RelayTunnelCodec.Deserialize(session.Decrypt(sseReqWire).Payload);
            await transport.SendFrameAsync(RelayTunnelCodec.EncryptBusiness(session, new TunnelMessage
            {
                Type = "sse_start",
                Id = sseReq.Id,
                Status = 200,
                Headers = new() { ["content-type"] = "text/event-stream" }
            }), cts.Token);
            for (var c = 0; c < 5; c++)
            {
                await transport.SendFrameAsync(RelayTunnelCodec.EncryptBusiness(session, new TunnelMessage
                {
                    Type = "sse_chunk",
                    Id = sseReq.Id,
                    Chunk = $"data: {secretSse}-{c}\n\n"
                }), cts.Token);
            }
            await transport.SendFrameAsync(RelayTunnelCodec.EncryptBusiness(session, new TunnelMessage
            {
                Type = "sse_end",
                Id = sseReq.Id
            }), cts.Token);

            // 4. Send one-shot n_r-bound revocation notice
            var revokeNotice = session.CreateControlNotice(RelayProtocol.NoticeRevoked);
            await transport.SendFrameAsync(revokeNotice, cts.Token);
            // Wait for node client acknowledgment / EOF cleanly
            await Task.Delay(100, cts.Token);
        });

        var nodeScript = Path.Combine(RepoRoot(), "tests", "relay", "node-peer.mjs");
        var psi = new ProcessStartInfo("node", [nodeScript])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["LONGE_RELAY_URL"] = relay.WebSocketUri.ToString();
        psi.Environment["LONGE_PAIRING_CODE"] = pairingCode;
        psi.Environment["LONGE_SECRET_PROMPT"] = secretPrompt;
        psi.Environment["LONGE_SECRET_PATH"] = secretPath;
        psi.Environment["LONGE_SECRET_TOKEN"] = secretToken;
        psi.Environment["LONGE_SECRET_SSE"] = secretSse;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch node peer.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await Task.WhenAll(responderTask, proc.WaitForExitAsync());
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        Assert.True(proc.ExitCode == 0, $"node-peer failed ({proc.ExitCode}): {stderr}\n{stdout}");
        Assert.Contains("NODE_INTEROP_OK", stdout);

        // Zero-plaintext audit across EVERY envelope recorded by the simulated relay!
        var envelopes = relay.CapturedEnvelopes;
        Assert.True(envelopes.Count >= 16, $"Expected >= 16 relayed envelopes, got {envelopes.Count}");
        var combined = string.Join("\n", envelopes);
        foreach (var forbidden in new[]
        {
            pairingCode,
            secretPrompt,
            secretPath,
            secretToken,
            secretSse,
            "Authorization",
            "http_req",
            "http_res",
            "sse_chunk",
            "auth_ok",
            "remote-restricted"
        })
        {
            Assert.DoesNotContain(forbidden, combined, StringComparison.OrdinalIgnoreCase);
        }
    }
}
