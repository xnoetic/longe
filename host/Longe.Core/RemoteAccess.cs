using System.Security.Cryptography;
using System.Text;

namespace Longe.Core;

/// <summary>R-52 (D-104, #247). Distinct caller origin; RemoteTunnel never reuses local ui/lg authority.</summary>
public enum RemoteCallerKind { LocalUi, LocalLg, RemoteTunnel }

/// <summary>R-53. Requested access mode for a request; remote sessions are capped at Ask.</summary>
public enum RemoteAccessMode { ReadOnly, Ask, AutoEdit, FullAccess }

/// <summary>R-52. Capability classification matching Formal.RemoteAccess.</summary>
public enum RemoteCapability
{
    ReadState,
    ReadSessions,
    SendMessage,
    ApproveConfirmedCard,
    TerminalHub,
    DeveloperPack,
    AppInstall,
    AppUninstall,
    EditModelKey,
    AddFolderGrant,
    RemoteSettingsAdmin
}

/// <summary>R-51..R-54. Pure authorization decision matching Formal.RemoteAccess.</summary>
public enum RemoteDecision
{
    Allow,
    AllowConfirmed,
    DenyDisabled,
    DenyRevoked,
    DenyCapability,
    DenyModeEscalation,
    DenyNeedsConfirmation
}

/// <summary>R-54. Persistent paired remote device ledger entry.</summary>
public sealed record RemoteDeviceRecord(
    string DeviceId,
    string DeviceName,
    string PublicKeyFingerprint,
    long Generation,
    DateTimeOffset LastActiveUtc,
    bool Revoked);

/// <summary>R-52/R-54. Explicit runtime identity attached to every request arriving over relayE2E/v1.</summary>
public sealed record RemoteTunnelIdentity(string DeviceId, long SessionGen, bool Active = true);

/// <summary>R-53. Structured confirmation card binding target version and canonical payload SHA-256 hash.</summary>
public sealed record RemoteConfirmationCard(
    string CardId,
    string DeviceId,
    long SessionGen,
    string Action,
    string TargetVersion,
    string PayloadHash,
    DateTimeOffset ExpiresUtc,
    bool Confirmed = false,
    bool Consumed = false);

/// <summary>R-51..R-54. Pure policy core matching Formal.RemoteAccess 1-to-1.</summary>
public static class RemoteAccessPolicy
{
    public const string RestrictedBanner = "远端连接 · 受限能力";

    public static bool IsForbiddenForRemote(RemoteCapability cap) => cap is
        RemoteCapability.TerminalHub or
        RemoteCapability.DeveloperPack or
        RemoteCapability.AppInstall or
        RemoteCapability.AppUninstall or
        RemoteCapability.EditModelKey or
        RemoteCapability.AddFolderGrant or
        RemoteCapability.RemoteSettingsAdmin;

    public static RemoteAccessMode EffectiveMode(RemoteCallerKind caller, RemoteAccessMode requested) =>
        caller == RemoteCallerKind.RemoteTunnel && requested is RemoteAccessMode.FullAccess or RemoteAccessMode.AutoEdit
            ? RemoteAccessMode.Ask
            : requested;

    public static bool IsDeviceLive(IReadOnlyList<RemoteDeviceRecord> devices, RemoteTunnelIdentity session) =>
        session.Active && devices.Any(d =>
            string.Equals(d.DeviceId, session.DeviceId, StringComparison.Ordinal) &&
            !d.Revoked &&
            d.Generation == session.SessionGen);

    public static RemoteDecision Authorize(
        bool enabled,
        RemoteCallerKind caller,
        RemoteCapability cap,
        RemoteAccessMode requestedMode,
        bool hasSideEffect,
        bool cardConfirmed,
        bool targetVersionMatch,
        bool payloadHashMatch,
        RemoteTunnelIdentity session,
        IReadOnlyList<RemoteDeviceRecord> devices)
    {
        if (caller is RemoteCallerKind.LocalUi or RemoteCallerKind.LocalLg)
            return RemoteDecision.Allow;

        if (!enabled) return RemoteDecision.DenyDisabled;
        if (!IsDeviceLive(devices, session)) return RemoteDecision.DenyRevoked;
        if (IsForbiddenForRemote(cap)) return RemoteDecision.DenyCapability;
        if (requestedMode == RemoteAccessMode.FullAccess) return RemoteDecision.DenyModeEscalation;
        if (hasSideEffect)
            return cardConfirmed && targetVersionMatch && payloadHashMatch
                ? RemoteDecision.AllowConfirmed
                : RemoteDecision.DenyNeedsConfirmation;
        return RemoteDecision.Allow;
    }

    public static IReadOnlyList<RemoteDeviceRecord> RevokeDevice(IReadOnlyList<RemoteDeviceRecord> devices, string deviceId) =>
        devices.Select(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)
            ? d with { Revoked = true, Generation = d.Generation + 1 }
            : d).ToArray();

    public static IReadOnlyList<RemoteDeviceRecord> EmergencyDisconnect(IReadOnlyList<RemoteDeviceRecord> devices) =>
        devices.Select(d => d with { Revoked = true, Generation = d.Generation + 1 }).ToArray();

    public static (int Status, string Code) ToHttpError(RemoteDecision decision) => decision switch
    {
        RemoteDecision.DenyDisabled => (403, "REMOTE_ACCESS_DISABLED"),
        RemoteDecision.DenyRevoked => (403, "REMOTE_DEVICE_REVOKED"),
        RemoteDecision.DenyCapability => (403, "REMOTE_CAPABILITY_FORBIDDEN"),
        RemoteDecision.DenyModeEscalation => (403, "REMOTE_CAPABILITY_FORBIDDEN"),
        RemoteDecision.DenyNeedsConfirmation => (403, "REMOTE_CONFIRMATION_REQUIRED"),
        _ => (403, "DENIED")
    };

    public static string HashPayloadSha256(ReadOnlySpan<byte> payload) =>
        Convert.ToHexStringLower(SHA256.HashData(payload));

    public static string HashPayloadSha256(string utf8) =>
        HashPayloadSha256(Encoding.UTF8.GetBytes(utf8));
}

/// <summary>On-disk state for personal desktop remote access (mode 0600, no plaintext pairing secret kept after pairing).</summary>
public sealed record RemoteAccessState(
    bool Enabled,
    string? RelayUrl,
    long EmergencyGeneration,
    RemoteDeviceRecord[] Devices)
{
    public static RemoteAccessState Default => new(false, null, 0, []);
}

/// <summary>
/// R-51..R-54. Thread-safe profile-backed ledger for personal remote access switch, paired devices,
/// monotonic revocation generations, and one-shot bound confirmation cards.
/// </summary>
public sealed class RemoteAccessStore
{
    public const string FileName = "remote-access-v1.json";

    private readonly string home;
    private readonly TimeProvider clock;
    private readonly StorageHealth? storage;
    private readonly Lock sync = new();
    private RemoteAccessState state;
    private readonly Dictionary<string, RemoteConfirmationCard> cards = new(StringComparer.Ordinal);

    public RemoteAccessStore(string home, TimeProvider? clock = null, StorageHealth? storage = null)
    {
        this.home = home;
        this.clock = clock ?? TimeProvider.System;
        this.storage = storage;
        state = LoadInitial();
    }

    private RemoteAccessState LoadInitial()
    {
        try
        {
            if (!File.Exists(Path.Combine(home, FileName))) return RemoteAccessState.Default;
            return DevelopmentProfile.Load<RemoteAccessState>(home, FileName, 1024 * 1024);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            // Fail closed: unreadable state disables remote access and clears live devices.
            return RemoteAccessState.Default;
        }
    }

    private void PersistLocked(RemoteAccessState next)
    {
        bool Write()
        {
            DevelopmentProfile.Store(home, FileName, next);
            return true;
        }
        if (storage != null) storage.Save(Write);
        else Write();
        state = next;
    }

    public RemoteAccessState Read()
    {
        lock (sync) return state with { Devices = [.. state.Devices] };
    }

    public RemoteAccessState SetEnabled(bool enabled, string? relayUrl = null)
    {
        lock (sync)
        {
            var nextUrl = relayUrl ?? state.RelayUrl;
            var next = state with { Enabled = enabled, RelayUrl = nextUrl };
            PersistLocked(next);
            return next with { Devices = [.. next.Devices] };
        }
    }

    public RemoteDeviceRecord RegisterPairedDevice(string deviceName, string publicKeyFingerprint, string? preferredDeviceId = null)
    {
        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 80)
            throw new HostError("BAD_INPUT", 400);
        if (string.IsNullOrWhiteSpace(publicKeyFingerprint) || publicKeyFingerprint.Length > 128)
            throw new HostError("BAD_INPUT", 400);

        lock (sync)
        {
            var now = clock.GetUtcNow();
            var id = string.IsNullOrWhiteSpace(preferredDeviceId)
                ? "dev-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))
                : preferredDeviceId.Trim();
            var existing = state.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, id, StringComparison.Ordinal));
            var record = new RemoteDeviceRecord(
                id,
                deviceName.Trim(),
                publicKeyFingerprint.Trim(),
                existing == null ? 1 : existing.Generation + 1,
                now,
                Revoked: false);
            var list = existing == null
                ? [.. state.Devices, record]
                : state.Devices.Select(d => string.Equals(d.DeviceId, id, StringComparison.Ordinal) ? record : d).ToArray();
            PersistLocked(state with { Devices = list });
            return record;
        }
    }

    public void TouchDevice(string deviceId, long sessionGen)
    {
        lock (sync)
        {
            var idx = Array.FindIndex(state.Devices, d =>
                string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal) &&
                !d.Revoked && d.Generation == sessionGen);
            if (idx < 0) return;
            var updated = state.Devices.ToArray();
            updated[idx] = updated[idx] with { LastActiveUtc = clock.GetUtcNow() };
            PersistLocked(state with { Devices = updated });
        }
    }

    public RemoteAccessState RevokeDevice(string deviceId)
    {
        lock (sync)
        {
            var nextDevices = RemoteAccessPolicy.RevokeDevice(state.Devices, deviceId).ToArray();
            foreach (var cid in cards.Where(p => string.Equals(p.Value.DeviceId, deviceId, StringComparison.Ordinal))
                         .Select(p => p.Key).ToArray())
                cards.Remove(cid);
            var next = state with { Devices = nextDevices };
            PersistLocked(next);
            return next with { Devices = [.. next.Devices] };
        }
    }

    public RemoteAccessState EmergencyDisconnect()
    {
        lock (sync)
        {
            var nextDevices = RemoteAccessPolicy.EmergencyDisconnect(state.Devices).ToArray();
            cards.Clear();
            var next = state with
            {
                Enabled = false,
                EmergencyGeneration = state.EmergencyGeneration + 1,
                Devices = nextDevices
            };
            PersistLocked(next);
            return next with { Devices = [.. next.Devices] };
        }
    }

    public RemoteConfirmationCard CreatePendingCard(string deviceId, long sessionGen, string action, string targetVersion, string payloadHash)
    {
        lock (sync)
        {
            var card = new RemoteConfirmationCard(
                "card-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
                deviceId,
                sessionGen,
                action,
                targetVersion,
                payloadHash,
                clock.GetUtcNow().AddMinutes(5),
                Confirmed: false,
                Consumed: false);
            cards[card.CardId] = card;
            return card;
        }
    }

    public RemoteConfirmationCard? ConfirmCard(string cardId, string targetVersion, string payloadHash)
    {
        lock (sync)
        {
            if (!cards.TryGetValue(cardId, out var card)) return null;
            if (card.Consumed || clock.GetUtcNow() >= card.ExpiresUtc) return null;
            if (!string.Equals(card.TargetVersion, targetVersion, StringComparison.Ordinal) ||
                !string.Equals(card.PayloadHash, payloadHash, StringComparison.Ordinal))
                return null;
            var updated = card with { Confirmed = true };
            cards[cardId] = updated;
            return updated;
        }
    }

    public RemoteDecision AuthorizeRemote(
        RemoteTunnelIdentity identity,
        RemoteCapability capability,
        RemoteAccessMode requestedMode,
        bool hasSideEffect = false,
        string? cardId = null,
        string? targetVersion = null,
        string? payloadHash = null)
    {
        lock (sync)
        {
            var confirmed = false;
            var versionMatch = false;
            var hashMatch = false;
            RemoteConfirmationCard? matchedCard = null;
            if (hasSideEffect && !string.IsNullOrEmpty(cardId) && cards.TryGetValue(cardId, out var card))
            {
                if (!card.Consumed &&
                    clock.GetUtcNow() < card.ExpiresUtc &&
                    string.Equals(card.DeviceId, identity.DeviceId, StringComparison.Ordinal) &&
                    card.SessionGen == identity.SessionGen)
                {
                    confirmed = card.Confirmed;
                    versionMatch = targetVersion != null && string.Equals(card.TargetVersion, targetVersion, StringComparison.Ordinal);
                    hashMatch = payloadHash != null && string.Equals(card.PayloadHash, payloadHash, StringComparison.Ordinal);
                    matchedCard = card;
                }
            }
            var decision = RemoteAccessPolicy.Authorize(
                state.Enabled,
                RemoteCallerKind.RemoteTunnel,
                capability,
                requestedMode,
                hasSideEffect,
                confirmed,
                versionMatch,
                hashMatch,
                identity,
                state.Devices);
            if (decision == RemoteDecision.AllowConfirmed && matchedCard != null)
                cards[matchedCard.CardId] = matchedCard with { Consumed = true };
            return decision;
        }
    }
}
