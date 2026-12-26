using System.Security.Cryptography;
using System.Text;

namespace Longe.Relay;

/// <summary>
/// relayE2E/v1 (D-104, #244) protocol constants, error codes, high-entropy pairing codes,
/// URL fragment handling and HKDF-SHA256 routing token derivation.
/// </summary>
public static class RelayProtocol
{
    public const byte Version = 0x01;

    public const byte MsgHiInit = 0x01;
    public const byte MsgHiResp = 0x02;
    public const byte MsgOkInit = 0x03;
    public const byte MsgFrameData = 0x10;
    public const byte MsgControlNotice = 0x20;

    public const byte DirectionI2R = 0x01;
    public const byte DirectionR2I = 0x02;

    public const byte FlagCompressed = 0x01;
    public const byte FlagControlAuth = 0x02;
    public const byte ReservedFlagMask = 0xFC;

    public const byte NoticeReplaced = 0x01;
    public const byte NoticeRevoked = 0x02;

    public const int MinPairingCodeBytes = 16; // >= 128-bit entropy (D-104, R-1)
    public const int DefaultPairingCodeBytes = 32; // 256-bit default
    public const int MaxPairingCodeBytes = 64;
    public const int RoutingTokenBytes = 16; // 128-bit (R-2)
    public const int PublicKeyBytes = 65; // Uncompressed SEC1 P-256: 0x04 || X(32) || Y(32)
    public const int NonceBytes = 16;
    public const int ConfirmTagBytes = 32;
    public const int AeadKeyBytes = 32;
    public const int AeadIvBytes = 12;
    public const int AeadTagBytes = 16;
    public const int FrameHeaderBytes = 12;
    public const int HiInitBytes = 2 + PublicKeyBytes + NonceBytes; // 83
    public const int HiRespBytes = 2 + PublicKeyBytes + NonceBytes + ConfirmTagBytes; // 115
    public const int OkInitBytes = 2 + ConfirmTagBytes; // 34
    public const int ControlNoticeBytes = 3 + NonceBytes + ConfirmTagBytes; // 51

    public const ulong MaxFrameSeq = 0xFFFF_FFFFUL; // 2^32 - 1 ceiling (R-4)
    public const int CompressionThresholdBytes = 1024;
    public const int DefaultMaxCiphertextBytes = 1024 * 1024; // 1 MiB (R-6)
    public const int DefaultMaxDecompressedBytes = 4 * 1024 * 1024; // 4 MiB (R-6)

    internal static readonly byte[] RoutingSalt = "longe-relay-e2e/v1/routing"u8.ToArray();
    internal static readonly byte[] TranscriptLabel = "longe-relay-e2e/v1/transcript"u8.ToArray();
    internal static readonly byte[] TranscriptFullLabel = "longe-relay-e2e/v1/transcript-full"u8.ToArray();
    internal static readonly byte[] InfoKeyI2R = "longe-relay-e2e/v1/k_i2r"u8.ToArray();
    internal static readonly byte[] InfoKeyR2I = "longe-relay-e2e/v1/k_r2i"u8.ToArray();
    internal static readonly byte[] InfoConfirmR = "longe-relay-e2e/v1/confirm_r"u8.ToArray();
    internal static readonly byte[] InfoConfirmI = "longe-relay-e2e/v1/confirm_i"u8.ToArray();
    internal static readonly byte[] RevocationSalt = "longe-relay-e2e/v1/revocation"u8.ToArray();
    internal static readonly byte[] RevocationInfo = "pairing-replaced"u8.ToArray();
    internal static readonly byte[] RevocationProofLabel = "longe-relay-e2e/v1/pairing-replaced"u8.ToArray();
    internal static readonly byte[] IvPrefixI2R = [0x49, 0x32, 0x52, 0x01]; // "I2R\x01"
    internal static readonly byte[] IvPrefixR2I = [0x52, 0x32, 0x49, 0x02]; // "R2I\x02"

    private const string CrockfordAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const string Base64UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>R-1. Generate CSPRNG pairing code with >= 128-bit entropy in canonical unpadded base64url.</summary>
    public static string GeneratePairingCode(int byteLength = DefaultPairingCodeBytes, bool base32 = false)
    {
        if (byteLength is < MinPairingCodeBytes or > MaxPairingCodeBytes)
            throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode,
                $"Pairing code entropy must be between {MinPairingCodeBytes} and {MaxPairingCodeBytes} bytes.");
        Span<byte> bytes = stackalloc byte[byteLength];
        try
        {
            do
            {
                RandomNumberGenerator.Fill(bytes);
                if (base32) return EncodeCrockfordBase32(bytes);
                var text = EncodeBase64Url(bytes);
                // R-1. Never issue a base64url code that could be read as Crockford.
                if (!LooksLikeBase32WithSeparators(text) &&
                    !(text.Length >= 26 && text.All(c => CrockfordAlphabet.Contains(c))))
                    return text;
            } while (true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>R-1. Strictly decode canonical unpadded base64url or Crockford Base32 pairing code (>= 128-bit).</summary>
    public static byte[] DecodePairingCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 140)
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Pairing code is empty or too long.");

        if (code.Contains('-') && LooksLikeBase32WithSeparators(code))
            return DecodeCrockfordBase32Strict(code);

        if (IsBase64UrlChars(code))
        {
            // R-1. Preserve the original strict 16/32-byte encodings, and support
            // all other canonical Crockford lengths generated by the public API.
            if (code.Length >= 26 && code.All(c => CrockfordAlphabet.Contains(c)))
            {
                if (TryDecodeCrockfordBase32Strict(code, out var bytes))
                {
                    EnsureEntropyBytes(bytes);
                    return bytes;
                }
                if (code.Length is 26 or 52)
                    throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Invalid Crockford Base32 pairing code.");
            }
            return DecodeBase64UrlStrict(code);
        }

        if (IsPureCrockfordChars(code.Replace("-", "", StringComparison.Ordinal)))
            return DecodeCrockfordBase32Strict(code);

        throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Pairing code contains invalid characters.");
    }

    /// <summary>R-1. Build a URL fragment (#pair=...) so the pairing secret is never sent to web servers.</summary>
    public static string BuildPairingFragment(string code)
    {
        var raw = DecodePairingCode(code);
        CryptographicOperations.ZeroMemory(raw);
        return "#pair=" + code;
    }

    /// <summary>R-1. Parse #pair=... strictly from the URL fragment; reject query strings (?pair=).</summary>
    public static string ParsePairingFragment(string? urlOrHash)
    {
        if (string.IsNullOrEmpty(urlOrHash))
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Missing pairing fragment.");
        var hashIndex = urlOrHash.IndexOf('#');
        if (hashIndex < 0)
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Pairing code must be passed in URL fragment (#pair=...).");
        var fragment = urlOrHash[(hashIndex + 1)..];
        string? value = null;
        foreach (var part in fragment.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("pair=", StringComparison.Ordinal))
            {
                if (value != null)
                    throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Duplicate pair parameter in fragment.");
                value = part[5..];
            }
        }
        if (string.IsNullOrEmpty(value))
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Missing pair value in URL fragment.");
        var decoded = DecodePairingCode(value);
        CryptographicOperations.ZeroMemory(decoded);
        return value;
    }

    /// <summary>R-2. HKDF-SHA256(ikm=pairingCodeBytes, salt="longe-relay-e2e/v1/routing", info="", L=16).</summary>
    public static byte[] DeriveRoutingToken(ReadOnlySpan<byte> pairingCodeBytes)
    {
        EnsureEntropyBytes(pairingCodeBytes);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, pairingCodeBytes.ToArray(), RoutingTokenBytes, RoutingSalt, []);
    }

    public static byte[] DeriveRoutingToken(string pairingCode)
    {
        var raw = DecodePairingCode(pairingCode);
        try { return DeriveRoutingToken(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public static string DeriveRoutingTokenHex(string pairingCode)
    {
        var token = DeriveRoutingToken(pairingCode);
        return Convert.ToHexStringLower(token);
    }

    /// <summary>R-7. Derive dedicated pairing-replacement/revocation HMAC key from old pairing code bytes.</summary>
    public static byte[] DeriveRevocationKey(ReadOnlySpan<byte> pairingCodeBytes)
    {
        EnsureEntropyBytes(pairingCodeBytes);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, pairingCodeBytes.ToArray(), ConfirmTagBytes, RevocationSalt, RevocationInfo);
    }

    internal static void EnsureEntropyBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < MinPairingCodeBytes)
            throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode,
                $"Pairing secret must be at least {MinPairingCodeBytes} bytes (128 bits).");
        if (bytes.Length > MaxPairingCodeBytes)
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode,
                $"Pairing secret exceeds maximum length of {MaxPairingCodeBytes} bytes.");
    }

    public static string EncodeBase64Url(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return "";
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static byte[] DecodeBase64UrlStrict(string text)
    {
        if (text.Length == 0 || text.Contains('=') || !IsBase64UrlChars(text))
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Invalid base64url encoding.");
        var rem = text.Length % 4;
        if (rem == 1)
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Invalid base64url length.");
        var padded = text.Replace('-', '+').Replace('_', '/') + (rem == 0 ? "" : new string('=', 4 - rem));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(padded); }
        catch (FormatException)
        {
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Malformed base64url pairing code.");
        }
        // Reject non-canonical trailing padding bits.
        if (!string.Equals(EncodeBase64Url(bytes), text, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Non-canonical base64url pairing code.");
        }
        if (bytes.Length < MinPairingCodeBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode, "Pairing code must carry >= 128-bit entropy.");
        }
        if (bytes.Length > MaxPairingCodeBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Pairing code exceeds maximum length.");
        }
        return bytes;
    }

    public static string EncodeCrockfordBase32(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return "";
        var chars = new char[(bytes.Length * 8 + 4) / 5];
        var buffer = 0;
        var bits = 0;
        var index = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                chars[index++] = CrockfordAlphabet[(buffer >> bits) & 0x1F];
            }
        }
        if (bits > 0)
            chars[index++] = CrockfordAlphabet[(buffer << (5 - bits)) & 0x1F];
        return new string(chars, 0, index);
    }

    private static bool TryDecodeCrockfordBase32Strict(string text, out byte[] decoded)
    {
        decoded = [];
        var clean = text.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        if (clean.Length == 0) return false;
        var output = new List<byte>((clean.Length * 5) / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var ch in clean)
        {
            var val = CrockfordAlphabet.IndexOf(ch);
            if (val < 0) return false;
            buffer = (buffer << 5) | val;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        // Reject non-zero leftover padding bits.
        if (bits >= 5 || (bits > 0 && (buffer & ((1 << bits) - 1)) != 0))
            return false;
        var bytes = output.ToArray();
        if (!string.Equals(EncodeCrockfordBase32(bytes), clean, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            return false;
        }
        decoded = bytes;
        return true;
    }

    private static byte[] DecodeCrockfordBase32Strict(string text)
    {
        if (!TryDecodeCrockfordBase32Strict(text, out var bytes))
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Invalid Crockford Base32 pairing code.");
        if (bytes.Length < MinPairingCodeBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new RelayE2EException(RelayErrorCodes.LowEntropyPairingCode, "Pairing code must carry >= 128-bit entropy.");
        }
        if (bytes.Length > MaxPairingCodeBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Pairing code exceeds maximum length.");
        }
        return bytes;
    }

    private static bool IsBase64UrlChars(string s) => s.All(c => Base64UrlAlphabet.Contains(c));

    private static bool IsPureCrockfordChars(string s) =>
        s.Length > 0 && s.All(c => CrockfordAlphabet.Contains(char.ToUpperInvariant(c)));

    private static bool LooksLikeBase32WithSeparators(string s)
    {
        var parts = s.Split('-');
        return parts.Length > 1 && parts.All(p => p.Length > 0 && p.All(c => CrockfordAlphabet.Contains(char.ToUpperInvariant(c))))
            && parts.Sum(p => p.Length) >= 26 && s.All(c => !char.IsAsciiLetterLower(c) && c != '_');
    }
}

public static class RelayErrorCodes
{
    public const string InvalidPairingCode = "INVALID_PAIRING_CODE";
    public const string LowEntropyPairingCode = "LOW_ENTROPY_PAIRING_CODE";
    public const string HandshakeFailed = "HANDSHAKE_FAILED";
    public const string ConfirmationMismatch = "CONFIRMATION_MISMATCH";
    public const string FrameInvalid = "FRAME_INVALID";
    public const string FrameOutOfOrder = "FRAME_OUT_OF_ORDER";
    public const string FrameIntegrityFailed = "FRAME_INTEGRITY_FAILED";
    public const string RekeyRequired = "REKEY_REQUIRED";
    public const string CompressionForbiddenOnAuthFrame = "COMPRESSION_FORBIDDEN_ON_AUTH_FRAME";
    public const string CiphertextLimitExceeded = "CIPHERTEXT_LIMIT_EXCEEDED";
    public const string DecompressionLimitExceeded = "DECOMPRESSION_LIMIT_EXCEEDED";
    public const string InvalidRevocationProof = "INVALID_REVOCATION_PROOF";
    public const string SessionClosed = "SESSION_CLOSED";
}

public sealed class RelayE2EException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

public enum RelayRole
{
    Initiator,
    Responder
}

public enum RelayCloseReason
{
    None,
    LocalClose,
    Replaced,
    Revoked,
    ProtocolFailure,
    RekeyRequired
}
