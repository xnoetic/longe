using System.Security.Cryptography;

namespace Longe.Agent.Core.Crypto;

/// <summary>
/// M18 (#428, D-138, R-8). Pure AES-256-GCM envelope blob (per-entry random 32-byte DEK wrapped by 32-byte KEK).
/// Shared between Longe.Worker.Secrets.EnvelopeSecretVault and Longe.Agent.HeadlessEnvelopeSecretStore.
/// </summary>
public sealed record AesGcmEnvelopeBlob(
    byte[] WrappedDek,
    byte[] DekNonce,
    byte[] DekTag,
    byte[] Ciphertext,
    byte[] PayloadNonce,
    byte[] PayloadTag);

public static class AesGcmEnvelopeCipher
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    public static AesGcmEnvelopeBlob Encrypt(
        ReadOnlySpan<byte> kek,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad)
    {
        if (kek.Length != KeySize)
            throw new ArgumentException("AES-256 KEK must be exactly 32 bytes.", nameof(kek));

        var dek = RandomNumberGenerator.GetBytes(KeySize);
        var dekNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var dekTag = new byte[TagSize];
        var wrappedDek = new byte[KeySize];

        var payloadNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var payloadTag = new byte[TagSize];
        var ciphertext = new byte[plaintext.Length];

        try
        {
            using (var kekGcm = new AesGcm(kek, TagSize))
                kekGcm.Encrypt(dekNonce, dek, wrappedDek, dekTag, aad);

            using (var dekGcm = new AesGcm(dek, TagSize))
                dekGcm.Encrypt(payloadNonce, plaintext, ciphertext, payloadTag, aad);

            return new AesGcmEnvelopeBlob(wrappedDek, dekNonce, dekTag, ciphertext, payloadNonce, payloadTag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public static byte[] Decrypt(
        ReadOnlySpan<byte> kek,
        AesGcmEnvelopeBlob blob,
        ReadOnlySpan<byte> aad)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (kek.Length != KeySize)
            throw new ArgumentException("AES-256 KEK must be exactly 32 bytes.", nameof(kek));
        if (blob.WrappedDek.Length != KeySize || blob.DekNonce.Length != NonceSize || blob.DekTag.Length != TagSize ||
            blob.PayloadNonce.Length != NonceSize || blob.PayloadTag.Length != TagSize)
            throw new CryptographicException("Invalid envelope blob field length.");

        var dek = new byte[KeySize];
        var plaintext = new byte[blob.Ciphertext.Length];
        try
        {
            using (var kekGcm = new AesGcm(kek, TagSize))
                kekGcm.Decrypt(blob.DekNonce, blob.WrappedDek, blob.DekTag, dek, aad);

            using (var dekGcm = new AesGcm(dek, TagSize))
                dekGcm.Decrypt(blob.PayloadNonce, blob.Ciphertext, blob.PayloadTag, plaintext, aad);

            var result = plaintext;
            plaintext = [];
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            if (plaintext.Length > 0)
                CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Parses a 32-byte KEK from raw 32 bytes, 64-char hex, or Base64 encoding.</summary>
    public static bool TryParseKeyMaterial(ReadOnlySpan<byte> raw, out byte[] key)
    {
        key = [];
        if (raw.Length == KeySize)
        {
            key = raw.ToArray();
            return true;
        }
        var text = System.Text.Encoding.UTF8.GetString(raw).Trim();
        if (text.Length == 64)
        {
            var allHex = true;
            foreach (var ch in text)
            {
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                {
                    allHex = false;
                    break;
                }
            }
            if (allHex)
            {
                key = Convert.FromHexString(text);
                return key.Length == KeySize;
            }
        }
        try
        {
            var decoded = Convert.FromBase64String(text);
            if (decoded.Length == KeySize)
            {
                key = decoded;
                return true;
            }
            CryptographicOperations.ZeroMemory(decoded);
        }
        catch (FormatException) { }
        return false;
    }
}
