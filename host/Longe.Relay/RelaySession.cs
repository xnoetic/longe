using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Longe.Relay;

public sealed record RelayFrameOptions(
    bool ControlAuth = false,
    bool AllowCompression = true,
    int CompressionThresholdBytes = RelayProtocol.CompressionThresholdBytes);

public sealed record RelayDecryptedFrame(
    byte[] Payload,
    bool ControlAuth,
    bool Compressed,
    ulong Sequence);

internal sealed record RelayDerivedKeys(
    byte[] KeyI2R,
    byte[] KeyR2I,
    byte[] ConfirmR,
    byte[] ConfirmI,
    byte[] TranscriptHi,
    byte[] TranscriptFull,
    byte[] ConfirmationTagR,
    byte[] ConfirmationTagI) : IDisposable
{
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(KeyI2R);
        CryptographicOperations.ZeroMemory(KeyR2I);
        CryptographicOperations.ZeroMemory(ConfirmR);
        CryptographicOperations.ZeroMemory(ConfirmI);
    }
}

/// <summary>
/// R-3. Shared deterministic key schedule & EC P-256 helpers using only System.Security.Cryptography.
/// </summary>
internal static class RelayHandshakeCrypto
{
    internal static ECDiffieHellman CreateEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    internal static ECDiffieHellman CreateFromPrivateKey(ReadOnlySpan<byte> d, ReadOnlySpan<byte> uncompressedPub)
    {
        var (x, y) = ParseUncompressedPoint(uncompressedPub);
        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = d.ToArray(),
            Q = new ECPoint { X = x, Y = y }
        });
    }

    internal static byte[] ExportUncompressedPoint(ECDiffieHellman key)
    {
        var p = key.ExportParameters(false);
        if (p.Q.X is not { Length: 32 } x || p.Q.Y is not { Length: 32 } y)
            throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Unexpected P-256 public key coordinates.");
        var result = new byte[RelayProtocol.PublicKeyBytes];
        result[0] = 0x04;
        x.CopyTo(result, 1);
        y.CopyTo(result, 33);
        return result;
    }

    internal static ECDiffieHellman ImportPeerPublicKey(ReadOnlySpan<byte> uncompressed)
    {
        var (x, y) = ParseUncompressedPoint(uncompressed);
        try
        {
            return ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y }
            });
        }
        catch (CryptographicException ex)
        {
            throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Invalid P-256 peer public key.", ex);
        }
    }

    private static (byte[] X, byte[] Y) ParseUncompressedPoint(ReadOnlySpan<byte> uncompressed)
    {
        if (uncompressed.Length != RelayProtocol.PublicKeyBytes || uncompressed[0] != 0x04)
            throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Peer public key must be a 65-byte uncompressed P-256 point.");
        return (uncompressed.Slice(1, 32).ToArray(), uncompressed.Slice(33, 32).ToArray());
    }

    internal static byte[] ComputeTranscriptHi(ReadOnlySpan<byte> hiInit, ReadOnlySpan<byte> epkR, ReadOnlySpan<byte> nonceR)
    {
        var buf = new byte[RelayProtocol.TranscriptLabel.Length + RelayProtocol.HiInitBytes + 2 + RelayProtocol.PublicKeyBytes + RelayProtocol.NonceBytes];
        var offset = 0;
        RelayProtocol.TranscriptLabel.CopyTo(buf.AsSpan(offset)); offset += RelayProtocol.TranscriptLabel.Length;
        hiInit.CopyTo(buf.AsSpan(offset)); offset += RelayProtocol.HiInitBytes;
        buf[offset++] = RelayProtocol.MsgHiResp;
        buf[offset++] = RelayProtocol.Version;
        epkR.CopyTo(buf.AsSpan(offset)); offset += RelayProtocol.PublicKeyBytes;
        nonceR.CopyTo(buf.AsSpan(offset));
        return SHA256.HashData(buf);
    }

    internal static RelayDerivedKeys Derive(
        ECDiffieHellman localEcdh,
        ReadOnlySpan<byte> peerEpk,
        ReadOnlySpan<byte> pairingCodeBytes,
        ReadOnlySpan<byte> hiInit,
        ReadOnlySpan<byte> epkR,
        ReadOnlySpan<byte> nonceR)
    {
        RelayProtocol.EnsureEntropyBytes(pairingCodeBytes);
        byte[]? dhShared = null;
        byte[]? ikm = null;
        byte[]? prk = null;
        try
        {
            using var peer = ImportPeerPublicKey(peerEpk);
            dhShared = localEcdh.DeriveRawSecretAgreement(peer.PublicKey);
            if (dhShared.Length != 32)
                throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Unexpected ECDH shared secret size.");

            var transcriptHi = ComputeTranscriptHi(hiInit, epkR, nonceR);
            ikm = new byte[dhShared.Length + 2 + pairingCodeBytes.Length];
            dhShared.CopyTo(ikm, 0);
            BinaryPrimitives.WriteUInt16BigEndian(ikm.AsSpan(dhShared.Length, 2), (ushort)pairingCodeBytes.Length);
            pairingCodeBytes.CopyTo(ikm.AsSpan(dhShared.Length + 2));

            prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, transcriptHi);
            var kI2R = HKDF.Expand(HashAlgorithmName.SHA256, prk, RelayProtocol.AeadKeyBytes, RelayProtocol.InfoKeyI2R);
            var kR2I = HKDF.Expand(HashAlgorithmName.SHA256, prk, RelayProtocol.AeadKeyBytes, RelayProtocol.InfoKeyR2I);
            if (CryptographicOperations.FixedTimeEquals(kI2R, kR2I))
                throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Directional keys must be distinct.");
            var confirmR = HKDF.Expand(HashAlgorithmName.SHA256, prk, RelayProtocol.ConfirmTagBytes, RelayProtocol.InfoConfirmR);
            var confirmI = HKDF.Expand(HashAlgorithmName.SHA256, prk, RelayProtocol.ConfirmTagBytes, RelayProtocol.InfoConfirmI);

            var cr = HMACSHA256.HashData(confirmR, transcriptHi);
            var ciInput = new byte[transcriptHi.Length + cr.Length];
            transcriptHi.CopyTo(ciInput, 0);
            cr.CopyTo(ciInput, transcriptHi.Length);
            var ci = HMACSHA256.HashData(confirmI, ciInput);

            var fullInput = new byte[RelayProtocol.TranscriptFullLabel.Length + transcriptHi.Length + cr.Length + ci.Length];
            var off = 0;
            RelayProtocol.TranscriptFullLabel.CopyTo(fullInput.AsSpan(off)); off += RelayProtocol.TranscriptFullLabel.Length;
            transcriptHi.CopyTo(fullInput.AsSpan(off)); off += transcriptHi.Length;
            cr.CopyTo(fullInput.AsSpan(off)); off += cr.Length;
            ci.CopyTo(fullInput.AsSpan(off));
            var transcriptFull = SHA256.HashData(fullInput);

            return new RelayDerivedKeys(kI2R, kR2I, confirmR, confirmI, transcriptHi, transcriptFull, cr, ci);
        }
        catch (CryptographicException ex)
        {
            throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "ECDH key agreement failed.", ex);
        }
        finally
        {
            if (dhShared != null) CryptographicOperations.ZeroMemory(dhShared);
            if (ikm != null) CryptographicOperations.ZeroMemory(ikm);
            if (prk != null) CryptographicOperations.ZeroMemory(prk);
        }
    }

    internal static byte[] BuildHiInit(ReadOnlySpan<byte> epkI, ReadOnlySpan<byte> nonceI)
    {
        var msg = new byte[RelayProtocol.HiInitBytes];
        msg[0] = RelayProtocol.MsgHiInit;
        msg[1] = RelayProtocol.Version;
        epkI.CopyTo(msg.AsSpan(2));
        nonceI.CopyTo(msg.AsSpan(2 + RelayProtocol.PublicKeyBytes));
        return msg;
    }

    internal static byte[] BuildHiResp(ReadOnlySpan<byte> epkR, ReadOnlySpan<byte> nonceR, ReadOnlySpan<byte> cr)
    {
        var msg = new byte[RelayProtocol.HiRespBytes];
        msg[0] = RelayProtocol.MsgHiResp;
        msg[1] = RelayProtocol.Version;
        epkR.CopyTo(msg.AsSpan(2));
        nonceR.CopyTo(msg.AsSpan(2 + RelayProtocol.PublicKeyBytes));
        cr.CopyTo(msg.AsSpan(2 + RelayProtocol.PublicKeyBytes + RelayProtocol.NonceBytes));
        return msg;
    }

    internal static byte[] BuildOkInit(ReadOnlySpan<byte> ci)
    {
        var msg = new byte[RelayProtocol.OkInitBytes];
        msg[0] = RelayProtocol.MsgOkInit;
        msg[1] = RelayProtocol.Version;
        ci.CopyTo(msg.AsSpan(2));
        return msg;
    }

    internal static byte[] BuildControlNotice(byte reason, ReadOnlySpan<byte> responderNonce, ReadOnlySpan<byte> transcriptFull, ReadOnlySpan<byte> revocationKey)
    {
        if (reason is not (RelayProtocol.NoticeReplaced or RelayProtocol.NoticeRevoked))
            throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Unsupported control notice reason.");
        if (responderNonce.Length != RelayProtocol.NonceBytes || transcriptFull.Length != RelayProtocol.ConfirmTagBytes)
            throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Invalid session binding length.");
        if (revocationKey.Length < RelayProtocol.MinPairingCodeBytes)
            throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode, "Revocation key must be >= 16 bytes.");

        var proof = ComputeRevocationProof(reason, responderNonce, transcriptFull, revocationKey);
        var msg = new byte[RelayProtocol.ControlNoticeBytes];
        msg[0] = RelayProtocol.MsgControlNotice;
        msg[1] = RelayProtocol.Version;
        msg[2] = reason;
        responderNonce.CopyTo(msg.AsSpan(3));
        proof.CopyTo(msg.AsSpan(3 + RelayProtocol.NonceBytes));
        return msg;
    }

    internal static byte[] ComputeRevocationProof(byte reason, ReadOnlySpan<byte> responderNonce, ReadOnlySpan<byte> transcriptFull, ReadOnlySpan<byte> revocationKey)
    {
        var input = new byte[RelayProtocol.RevocationProofLabel.Length + 1 + RelayProtocol.NonceBytes + RelayProtocol.ConfirmTagBytes];
        var off = 0;
        RelayProtocol.RevocationProofLabel.CopyTo(input.AsSpan(off)); off += RelayProtocol.RevocationProofLabel.Length;
        input[off++] = reason;
        responderNonce.CopyTo(input.AsSpan(off)); off += RelayProtocol.NonceBytes;
        transcriptFull.CopyTo(input.AsSpan(off));
        return HMACSHA256.HashData(revocationKey, input);
    }
}

/// <summary>R-3. Initiator side of the ephemeral P-256 ECDH + pairingCode three-step handshake.</summary>
public sealed class RelayInitiatorHandshake : IDisposable
{
    private readonly ECDiffieHellman ecdh;
    private readonly byte[] pairingCodeBytes;
    private readonly byte[] epkI;
    private readonly byte[] nonceI;
    private readonly byte[] hiInit;
    private bool consumed;
    private bool disposed;

    public RelayInitiatorHandshake(string pairingCode)
        : this(RelayProtocol.DecodePairingCode(pairingCode), null, null) { }

    internal RelayInitiatorHandshake(byte[] pairingCodeBytes, ECDiffieHellman? fixedKey, byte[]? fixedNonce)
    {
        RelayProtocol.EnsureEntropyBytes(pairingCodeBytes);
        this.pairingCodeBytes = (byte[])pairingCodeBytes.Clone();
        ecdh = fixedKey ?? RelayHandshakeCrypto.CreateEphemeral();
        epkI = RelayHandshakeCrypto.ExportUncompressedPoint(ecdh);
        nonceI = fixedNonce is { Length: RelayProtocol.NonceBytes } ? (byte[])fixedNonce.Clone() : RandomNumberGenerator.GetBytes(RelayProtocol.NonceBytes);
        hiInit = RelayHandshakeCrypto.BuildHiInit(epkI, nonceI);
    }

    public byte[] CreateHello()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return (byte[])hiInit.Clone();
    }

    public (byte[] OkMessage, RelayE2ESession Session) AcceptResponderHello(
        ReadOnlySpan<byte> hiResp,
        int maxCiphertextBytes = RelayProtocol.DefaultMaxCiphertextBytes,
        int maxDecompressedBytes = RelayProtocol.DefaultMaxDecompressedBytes,
        byte[]? revocationKey = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (consumed) throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Handshake already completed.");
        consumed = true;
        try
        {
            if (hiResp.Length != RelayProtocol.HiRespBytes || hiResp[0] != RelayProtocol.MsgHiResp || hiResp[1] != RelayProtocol.Version)
                throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Malformed HI_RESP message.");

            var epkR = hiResp.Slice(2, RelayProtocol.PublicKeyBytes);
            var nonceR = hiResp.Slice(2 + RelayProtocol.PublicKeyBytes, RelayProtocol.NonceBytes);
            var crWire = hiResp.Slice(2 + RelayProtocol.PublicKeyBytes + RelayProtocol.NonceBytes, RelayProtocol.ConfirmTagBytes);

            using var derived = RelayHandshakeCrypto.Derive(ecdh, epkR, pairingCodeBytes, hiInit, epkR, nonceR);
            if (!CryptographicOperations.FixedTimeEquals(derived.ConfirmationTagR, crWire))
                throw new RelayE2EException(RelayErrorCodes.ConfirmationMismatch, "Responder confirmation tag mismatch.");

            var ok = RelayHandshakeCrypto.BuildOkInit(derived.ConfirmationTagI);
            var effectiveRevoke = revocationKey != null
                ? (byte[])revocationKey.Clone()
                : RelayProtocol.DeriveRevocationKey(pairingCodeBytes);
            var session = new RelayE2ESession(
                RelayRole.Initiator,
                (byte[])derived.KeyI2R.Clone(),
                (byte[])derived.KeyR2I.Clone(),
                nonceI.ToArray(),
                nonceR.ToArray(),
                derived.TranscriptHi,
                derived.TranscriptFull,
                effectiveRevoke,
                maxCiphertextBytes,
                maxDecompressedBytes);
            return (ok, session);
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ecdh.Dispose();
        CryptographicOperations.ZeroMemory(pairingCodeBytes);
    }
}

/// <summary>R-3. Responder side of the ephemeral P-256 ECDH + pairingCode three-step handshake.</summary>
public sealed class RelayResponderHandshake : IDisposable
{
    private readonly ECDiffieHellman ecdh;
    private readonly byte[] pairingCodeBytes;
    private readonly byte[] epkR;
    private readonly byte[] nonceR;
    private RelayDerivedKeys? pendingKeys;
    private byte[]? peerNonceI;
    private bool responded;
    private bool completed;
    private bool disposed;

    public RelayResponderHandshake(string pairingCode)
        : this(RelayProtocol.DecodePairingCode(pairingCode), null, null) { }

    internal RelayResponderHandshake(byte[] pairingCodeBytes, ECDiffieHellman? fixedKey, byte[]? fixedNonce)
    {
        RelayProtocol.EnsureEntropyBytes(pairingCodeBytes);
        this.pairingCodeBytes = (byte[])pairingCodeBytes.Clone();
        ecdh = fixedKey ?? RelayHandshakeCrypto.CreateEphemeral();
        epkR = RelayHandshakeCrypto.ExportUncompressedPoint(ecdh);
        nonceR = fixedNonce is { Length: RelayProtocol.NonceBytes } ? (byte[])fixedNonce.Clone() : RandomNumberGenerator.GetBytes(RelayProtocol.NonceBytes);
    }

    public byte[] AcceptInitiatorHello(ReadOnlySpan<byte> hiInit)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (responded) throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Responder hello already emitted.");
        responded = true;
        if (hiInit.Length != RelayProtocol.HiInitBytes || hiInit[0] != RelayProtocol.MsgHiInit || hiInit[1] != RelayProtocol.Version)
        {
            Dispose();
            throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Malformed HI_INIT message.");
        }
        var epkI = hiInit.Slice(2, RelayProtocol.PublicKeyBytes);
        peerNonceI = hiInit.Slice(2 + RelayProtocol.PublicKeyBytes, RelayProtocol.NonceBytes).ToArray();
        try
        {
            pendingKeys = RelayHandshakeCrypto.Derive(ecdh, epkI, pairingCodeBytes, hiInit, epkR, nonceR);
            return RelayHandshakeCrypto.BuildHiResp(epkR, nonceR, pendingKeys.ConfirmationTagR);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public RelayE2ESession AcceptInitiatorOk(
        ReadOnlySpan<byte> okInit,
        int maxCiphertextBytes = RelayProtocol.DefaultMaxCiphertextBytes,
        int maxDecompressedBytes = RelayProtocol.DefaultMaxDecompressedBytes,
        byte[]? revocationKey = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!responded || completed || pendingKeys == null || peerNonceI == null)
            throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Unexpected OK_INIT state.");
        completed = true;
        try
        {
            if (okInit.Length != RelayProtocol.OkInitBytes || okInit[0] != RelayProtocol.MsgOkInit || okInit[1] != RelayProtocol.Version)
                throw new RelayE2EException(RelayErrorCodes.HandshakeFailed, "Malformed OK_INIT message.");
            var ciWire = okInit.Slice(2, RelayProtocol.ConfirmTagBytes);
            if (!CryptographicOperations.FixedTimeEquals(pendingKeys.ConfirmationTagI, ciWire))
                throw new RelayE2EException(RelayErrorCodes.ConfirmationMismatch, "Initiator confirmation tag mismatch.");

            var effectiveRevoke = revocationKey != null
                ? (byte[])revocationKey.Clone()
                : RelayProtocol.DeriveRevocationKey(pairingCodeBytes);
            return new RelayE2ESession(
                RelayRole.Responder,
                (byte[])pendingKeys.KeyR2I.Clone(),
                (byte[])pendingKeys.KeyI2R.Clone(),
                peerNonceI,
                nonceR.ToArray(),
                pendingKeys.TranscriptHi,
                pendingKeys.TranscriptFull,
                effectiveRevoke,
                maxCiphertextBytes,
                maxDecompressedBytes);
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pendingKeys?.Dispose();
        pendingKeys = null;
        ecdh.Dispose();
        CryptographicOperations.ZeroMemory(pairingCodeBytes);
    }
}

/// <summary>
/// R-4..R-7. Established bidirectional AES-256-GCM relayE2E session.
/// Thread-safe, strictly monotone frame sequence, fail-closed on any violation,
/// CRIME/BREACH defense (auth/control frames never compressed) and one-shot n_r-bound revocation proof.
/// </summary>
public sealed class RelayE2ESession : IDisposable
{
    private readonly object sync = new();
    private readonly RelayRole role;
    private readonly byte sendDir;
    private readonly byte recvDir;
    private readonly byte[] sendPrefix;
    private readonly byte[] recvPrefix;
    private readonly byte[] sendKey;
    private readonly byte[] recvKey;
    private readonly byte[] revocationKey;
    private readonly byte[] initiatorNonce;
    private readonly byte[] responderNonce;
    private readonly byte[] transcriptHi;
    private readonly byte[] transcriptFull;
    private readonly int maxCiphertextBytes;
    private readonly int maxDecompressedBytes;
    private readonly AesGcm sendGcm;
    private readonly AesGcm recvGcm;
    private ulong nextSendSeq;
    private ulong nextRecvSeq;
    private bool noticeConsumed;
    private bool closed;
    private RelayCloseReason closeReason;

    internal RelayE2ESession(
        RelayRole role,
        byte[] sendKey,
        byte[] recvKey,
        byte[] initiatorNonce,
        byte[] responderNonce,
        byte[] transcriptHi,
        byte[] transcriptFull,
        byte[] revocationKey,
        int maxCiphertextBytes,
        int maxDecompressedBytes)
    {
        if (maxCiphertextBytes is <= RelayProtocol.AeadTagBytes or > RelayProtocol.DefaultMaxCiphertextBytes)
            throw new ArgumentOutOfRangeException(nameof(maxCiphertextBytes));
        if (maxDecompressedBytes is <= 0 or > RelayProtocol.DefaultMaxDecompressedBytes)
            throw new ArgumentOutOfRangeException(nameof(maxDecompressedBytes));

        if (revocationKey.Length < RelayProtocol.MinPairingCodeBytes)
            throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode, "Revocation key must be >= 16 bytes.");

        this.role = role;
        sendDir = role == RelayRole.Initiator ? RelayProtocol.DirectionI2R : RelayProtocol.DirectionR2I;
        recvDir = role == RelayRole.Initiator ? RelayProtocol.DirectionR2I : RelayProtocol.DirectionI2R;
        sendPrefix = role == RelayRole.Initiator ? RelayProtocol.IvPrefixI2R : RelayProtocol.IvPrefixR2I;
        recvPrefix = role == RelayRole.Initiator ? RelayProtocol.IvPrefixR2I : RelayProtocol.IvPrefixI2R;
        this.sendKey = sendKey;
        this.recvKey = recvKey;
        this.initiatorNonce = (byte[])initiatorNonce.Clone();
        this.responderNonce = (byte[])responderNonce.Clone();
        this.transcriptHi = (byte[])transcriptHi.Clone();
        this.transcriptFull = (byte[])transcriptFull.Clone();
        this.revocationKey = revocationKey;
        this.maxCiphertextBytes = maxCiphertextBytes;
        this.maxDecompressedBytes = maxDecompressedBytes;
        sendGcm = new AesGcm(this.sendKey, RelayProtocol.AeadTagBytes);
        recvGcm = new AesGcm(this.recvKey, RelayProtocol.AeadTagBytes);
    }

    public RelayRole Role => role;
    public byte[] InitiatorNonce => (byte[])initiatorNonce.Clone();
    public byte[] ResponderNonce => (byte[])responderNonce.Clone();
    public byte[] TranscriptHi => (byte[])transcriptHi.Clone();
    public byte[] TranscriptFull => (byte[])transcriptFull.Clone();

    public bool IsClosed
    {
        get { lock (sync) return closed; }
    }

    public RelayCloseReason CloseReason
    {
        get { lock (sync) return closeReason; }
    }

    public ulong NextSendSeq
    {
        get { lock (sync) return nextSendSeq; }
    }

    public ulong NextRecvSeq
    {
        get { lock (sync) return nextRecvSeq; }
    }

    // Internal test hooks for vector generation and verifying the 2^32 - 1 ceiling without 4 billion frames.
    internal void SetCountersForTest(ulong sendSeq, ulong recvSeq)
    {
        lock (sync)
        {
            nextSendSeq = sendSeq;
            nextRecvSeq = recvSeq;
        }
    }

    internal byte[] GetSendKeyCopyForTest()
    {
        lock (sync) return (byte[])sendKey.Clone();
    }

    internal byte[] GetRecvKeyCopyForTest()
    {
        lock (sync) return (byte[])recvKey.Clone();
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, RelayFrameOptions? options = null)
    {
        options ??= new RelayFrameOptions();
        return EncryptCore(plaintext, options.ControlAuth, options.AllowCompression, options.CompressionThresholdBytes, forceCompress: false);
    }

    internal byte[] EncryptForceCompressForTest(ReadOnlySpan<byte> plaintext, bool controlAuth = false) =>
        EncryptCore(plaintext, controlAuth, allowCompression: true, threshold: 0, forceCompress: true);

    private byte[] EncryptCore(ReadOnlySpan<byte> plaintext, bool controlAuth, bool allowCompression, int threshold, bool forceCompress)
    {
        lock (sync)
        {
            if (closed)
                throw new RelayE2EException(RelayErrorCodes.SessionClosed, "Session is closed.");
            if (nextSendSeq >= RelayProtocol.MaxFrameSeq)
            {
                FailClosedLocked(RelayCloseReason.RekeyRequired);
                throw new RelayE2EException(RelayErrorCodes.RekeyRequired, "Frame sequence ceiling (2^32 - 1) reached; re-handshake required.");
            }
            if (plaintext.Length > maxDecompressedBytes)
            {
                throw new RelayE2EException(RelayErrorCodes.DecompressionLimitExceeded, "Plaintext exceeds frame limit.");
            }
            // R-6. CRIME/BREACH protection: control/auth frames MUST NEVER be compressed.
            if (controlAuth && forceCompress)
                throw new RelayE2EException(RelayErrorCodes.CompressionForbiddenOnAuthFrame, "Control/auth frames must never be compressed.");

            byte flags = 0;
            byte[] body;
            if (controlAuth)
            {
                flags |= RelayProtocol.FlagControlAuth;
                body = plaintext.ToArray();
            }
            else if (allowCompression && (forceCompress || plaintext.Length >= threshold))
            {
                var compressed = CompressStatelessRawDeflate(plaintext);
                if (forceCompress || compressed.Length < plaintext.Length)
                {
                    flags |= RelayProtocol.FlagCompressed;
                    body = compressed;
                }
                else
                {
                    body = plaintext.ToArray();
                }
            }
            else
            {
                body = plaintext.ToArray();
            }

            if (body.Length + RelayProtocol.AeadTagBytes > maxCiphertextBytes)
                throw new RelayE2EException(RelayErrorCodes.CiphertextLimitExceeded, "Encrypted frame exceeds maximum ciphertext size.");

            var seq = nextSendSeq;
            var frame = new byte[RelayProtocol.FrameHeaderBytes + body.Length + RelayProtocol.AeadTagBytes];
            var aad = frame.AsSpan(0, RelayProtocol.FrameHeaderBytes);
            aad[0] = RelayProtocol.MsgFrameData;
            aad[1] = RelayProtocol.Version;
            aad[2] = sendDir;
            aad[3] = flags;
            BinaryPrimitives.WriteUInt64BigEndian(aad.Slice(4, 8), seq);

            Span<byte> iv = stackalloc byte[RelayProtocol.AeadIvBytes];
            BuildIv(sendPrefix, seq, iv);

            var cipher = frame.AsSpan(RelayProtocol.FrameHeaderBytes, body.Length);
            var tag = frame.AsSpan(RelayProtocol.FrameHeaderBytes + body.Length, RelayProtocol.AeadTagBytes);
            sendGcm.Encrypt(iv, body, cipher, tag, aad);
            nextSendSeq = seq + 1;
            return frame;
        }
    }

    public RelayDecryptedFrame Decrypt(ReadOnlySpan<byte> wireFrame)
    {
        lock (sync)
        {
            if (closed)
                throw new RelayE2EException(RelayErrorCodes.SessionClosed, "Session is closed.");

            if (wireFrame.Length < RelayProtocol.FrameHeaderBytes + RelayProtocol.AeadTagBytes)
            {
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Truncated encrypted frame.");
            }
            var cipherAndTagLen = wireFrame.Length - RelayProtocol.FrameHeaderBytes;
            if (cipherAndTagLen > maxCiphertextBytes)
            {
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.CiphertextLimitExceeded, "Encrypted frame exceeds maximum ciphertext bytes.");
            }

            var aad = wireFrame.Slice(0, RelayProtocol.FrameHeaderBytes);
            if (aad[0] != RelayProtocol.MsgFrameData || aad[1] != RelayProtocol.Version || aad[2] != recvDir)
            {
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Unexpected frame header, version, or direction.");
            }

            var flags = aad[3];
            if ((flags & RelayProtocol.ReservedFlagMask) != 0)
            {
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Reserved frame flag bit set.");
            }
            var isCompressed = (flags & RelayProtocol.FlagCompressed) != 0;
            var isControlAuth = (flags & RelayProtocol.FlagControlAuth) != 0;
            // R-6. Reject auth/control frames marked compressed before decryption.
            if (isCompressed && isControlAuth)
            {
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.CompressionForbiddenOnAuthFrame, "Control/auth frame with compression flag rejected.");
            }

            var seq = BinaryPrimitives.ReadUInt64BigEndian(aad.Slice(4, 8));
            if (seq >= RelayProtocol.MaxFrameSeq)
            {
                FailClosedLocked(RelayCloseReason.RekeyRequired);
                throw new RelayE2EException(RelayErrorCodes.RekeyRequired, "Peer frame sequence reached ceiling (2^32 - 1).");
            }
            if (seq != nextRecvSeq)
            {
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.FrameOutOfOrder, $"Expected frame seq {nextRecvSeq}, got {seq}.");
            }

            Span<byte> iv = stackalloc byte[RelayProtocol.AeadIvBytes];
            BuildIv(recvPrefix, seq, iv);

            var cipherLen = cipherAndTagLen - RelayProtocol.AeadTagBytes;
            var cipher = wireFrame.Slice(RelayProtocol.FrameHeaderBytes, cipherLen);
            var tag = wireFrame.Slice(RelayProtocol.FrameHeaderBytes + cipherLen, RelayProtocol.AeadTagBytes);
            var plain = new byte[cipherLen];
            try
            {
                recvGcm.Decrypt(iv, cipher, tag, plain, aad);
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plain);
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.FrameIntegrityFailed, "Frame authentication failed.", ex);
            }

            byte[] output;
            if (isCompressed)
            {
                try
                {
                    output = DecompressStatelessRawDeflateBounded(plain, maxDecompressedBytes);
                }
                catch
                {
                    CryptographicOperations.ZeroMemory(plain);
                    FailClosedLocked(RelayCloseReason.ProtocolFailure);
                    throw;
                }
                CryptographicOperations.ZeroMemory(plain);
            }
            else if (plain.Length > maxDecompressedBytes)
            {
                CryptographicOperations.ZeroMemory(plain);
                FailClosedLocked(RelayCloseReason.ProtocolFailure);
                throw new RelayE2EException(RelayErrorCodes.DecompressionLimitExceeded, "Plaintext frame exceeds maximum decoded size.");
            }
            else
            {
                output = plain;
            }

            nextRecvSeq = seq + 1;
            return new RelayDecryptedFrame(output, isControlAuth, isCompressed, seq);
        }
    }

    /// <summary>R-7. Create a one-shot replacement/revocation notice bound to THIS live session's responder nonce n_r and transcript_full.</summary>
    public byte[] CreateControlNotice(byte reason, ReadOnlySpan<byte> overrideRevocationKey = default)
    {
        lock (sync)
        {
            if (closed)
                throw new RelayE2EException(RelayErrorCodes.SessionClosed, "Session is closed.");
            var key = overrideRevocationKey.IsEmpty ? revocationKey : overrideRevocationKey;
            return RelayHandshakeCrypto.BuildControlNotice(reason, responderNonce, transcriptFull, key);
        }
    }

    /// <summary>
    /// R-7. Verify and apply a one-shot replacement/revocation notice.
    /// Invalid or replayed proofs throw INVALID_REVOCATION_PROOF WITHOUT terminating a healthy live session.
    /// </summary>
    public RelayCloseReason HandleControlNotice(ReadOnlySpan<byte> notice, ReadOnlySpan<byte> overrideRevocationKey = default)
    {
        lock (sync)
        {
            if (closed)
                throw new RelayE2EException(RelayErrorCodes.SessionClosed, "Session is already closed.");
            if (noticeConsumed)
                throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Control notice already consumed.");
            if (notice.Length != RelayProtocol.ControlNoticeBytes ||
                notice[0] != RelayProtocol.MsgControlNotice ||
                notice[1] != RelayProtocol.Version)
                throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Malformed control notice.");

            var reasonByte = notice[2];
            if (reasonByte is not (RelayProtocol.NoticeReplaced or RelayProtocol.NoticeRevoked))
                throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Unknown control notice reason.");

            var nonceWire = notice.Slice(3, RelayProtocol.NonceBytes);
            var proofWire = notice.Slice(3 + RelayProtocol.NonceBytes, RelayProtocol.ConfirmTagBytes);
            if (!CryptographicOperations.FixedTimeEquals(nonceWire, responderNonce))
                throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Control notice nonce does not match live session.");

            var key = overrideRevocationKey.IsEmpty ? revocationKey : overrideRevocationKey;
            if (key.Length < RelayProtocol.MinPairingCodeBytes)
                throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode, "Revocation key must be >= 16 bytes.");
            var expected = RelayHandshakeCrypto.ComputeRevocationProof(reasonByte, responderNonce, transcriptFull, key);
            if (!CryptographicOperations.FixedTimeEquals(expected, proofWire))
                throw new RelayE2EException(RelayErrorCodes.InvalidRevocationProof, "Control notice HMAC verification failed.");

            noticeConsumed = true;
            var reason = reasonByte == RelayProtocol.NoticeReplaced ? RelayCloseReason.Replaced : RelayCloseReason.Revoked;
            FailClosedLocked(reason);
            return reason;
        }
    }

    public void Close(RelayCloseReason reason = RelayCloseReason.LocalClose)
    {
        lock (sync)
        {
            if (!closed) FailClosedLocked(reason);
        }
    }

    public void Dispose() => Close(RelayCloseReason.LocalClose);

    private void FailClosedLocked(RelayCloseReason reason)
    {
        closed = true;
        closeReason = reason;
        CryptographicOperations.ZeroMemory(sendKey);
        CryptographicOperations.ZeroMemory(recvKey);
        CryptographicOperations.ZeroMemory(revocationKey);
        sendGcm.Dispose();
        recvGcm.Dispose();
    }

    private static void BuildIv(byte[] prefix, ulong seq, Span<byte> dest)
    {
        prefix.CopyTo(dest);
        BinaryPrimitives.WriteUInt64BigEndian(dest.Slice(4, 8), seq);
    }

    private static byte[] CompressStatelessRawDeflate(ReadOnlySpan<byte> plaintext)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(plaintext);
        return output.ToArray();
    }

    private static byte[] DecompressStatelessRawDeflateBounded(byte[] compressed, int maxBytes)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var remaining = maxBytes - total;
            var toRead = Math.Min(buffer.Length, remaining + 1);
            int read;
            try
            {
                read = deflate.Read(buffer, 0, toRead);
            }
            catch (InvalidDataException ex)
            {
                throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Corrupt deflated frame.", ex);
            }
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new RelayE2EException(RelayErrorCodes.DecompressionLimitExceeded,
                    $"Decompressed frame exceeded hard limit of {maxBytes} bytes.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
