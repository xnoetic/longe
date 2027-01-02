using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Relay;

namespace Longe.Host;

// =============================================================================
// DTOs for /remote/v1/* and /api/daemon/* (all registered in HostJsonContext)
// =============================================================================

internal sealed record RemotePingPayload(string Protocol, string HostId, string Hfp);

internal sealed record RemotePairHelloInput(string EpkC, string NC, string HelloMac);

internal sealed record RemotePairHelloResponse(
    string HostId,
    string HostPub,
    string EpkH,
    string NH,
    string ConfirmH,
    string HostSig,
    string TlsMode);

internal sealed record RemotePairFinishInput(string ConfirmC, string Nonce, string Ciphertext);

internal sealed record RemotePairFinishEnvelope(
    string DeviceName,
    string DevicePubSpkiBase64,
    string PopSig);

internal sealed record RemotePairFinishResponse(
    string Status,
    string? DeviceId = null,
    long? SessionGen = null,
    string? Role = null,
    string? MaxMode = null,
    string? TlsMode = null,
    string? HostSig = null);

internal sealed record RemoteAuthChallengeInput(string DeviceId);

internal sealed record RemoteAuthChallengeResponse(
    string HostId,
    string ChallengeId,
    string ChallengeNonce,
    long SessionGen,
    string TlsMode,
    DateTimeOffset ExpiresAtUtc,
    string HostSig);

internal sealed record RemoteAuthVerifyInput(
    string ChallengeId,
    string DeviceId,
    long SessionGen,
    string ClientNonce,
    string DeviceSig);

internal sealed record RemoteAuthVerifyResponse(
    string SessionToken,
    long SessionGen,
    string Role,
    string MaxMode,
    string[]? AllowedWorkspaces,
    DateTimeOffset ExpiresAtUtc);

internal sealed record RemoteCapabilityProjection(
    bool CanReadWorkbench,
    bool CanMutateWorkbench,
    bool CanChangeAccessToAcceptEdits,
    bool CanChangeAccessToFull,
    bool CanApprove,
    bool CanApproveSandboxRelax,
    bool CanContinueInBackground,
    string[] DeniedReasons);

internal sealed record RemoteHostView(
    string Protocol,
    string HostId,
    string HostName,
    string Hfp,
    string DeviceId,
    string DeviceName,
    string Role,
    string MaxMode,
    long SessionGen,
    string TlsMode,
    string[]? AllowedWorkspaces,
    RemoteCapabilityProjection Capabilities,
    string[] AvailableModels,
    ActiveTaskSummary[] ActiveTasks);

internal sealed record RemoteDaemonActiveSessionView(
    string DeviceId,
    string DeviceName,
    string Role,
    string MaxMode,
    long SessionGen,
    DateTimeOffset ConnectedAtUtc,
    DateTimeOffset ExpiresAtUtc);

internal sealed record RemoteDaemonPendingPairingView(
    string PairingId,
    string State,
    string Role,
    string MaxMode,
    string TlsMode,
    bool RequireConfirm,
    string? PendingDeviceName,
    string? PendingDeviceFingerprint,
    DateTimeOffset ExpiresAtUtc);

internal sealed record RemoteDaemonStatusView(
    bool Enabled,
    string ListenerState,
    string? FaultCode,
    int? BoundPort,
    string? PublishedOrigin,
    long CliAdminEpoch,
    RemoteDaemonConfigRecord Config,
    RemoteHostIdentityRecord? HostIdentity,
    long EmergencyGeneration,
    RemoteDaemonDeviceRecord[] Devices,
    RemoteDaemonActiveSessionView[] ActiveSessions,
    RemoteDaemonPendingPairingView? PendingPairing,
    RemoteDaemonNotice[] Notices,
    RemoteDaemonCompromisedResultView? Compromised = null);

internal sealed record RemoteDaemonEnableInput(
    bool Confirmed,
    string? HostName = null,
    string? ListenAddress = null,
    string? AdvertiseAddress = null,
    bool ClearAdvertiseAddress = false,
    string? PublicUrl = null,
    bool ClearPublicUrl = false,
    bool? BehindTlsProxy = null,
    bool? BrowserUntrustedEnabled = null,
    string? TlsCertPath = null,
    string? TlsKeyPath = null,
    bool ClearTlsFiles = false);

internal sealed record RemoteDaemonDisableInput(bool Confirmed);

internal sealed record RemoteDaemonPairInput(
    string? Role = null,
    string? MaxMode = null,
    string[]? AllowedWorkspaces = null,
    bool Browser = false,
    bool RequireConfirm = false);

internal sealed record RemoteDaemonPairTicketView(
    string PairingId,
    string? Uri,
    string? BrowserUri,
    string Fragment,
    string CodeBase32,
    string Hfp,
    string TlsMode,
    string Role,
    string MaxMode,
    bool RequireConfirm,
    DateTimeOffset ExpiresAtUtc,
    string? RiskWarning = null);

internal sealed record RemoteDaemonPairConfirmInput(bool Approve);

internal sealed record RemoteDaemonDeviceUpdateInput(
    string? Role = null,
    string? MaxMode = null,
    string[]? AllowedWorkspaces = null,
    bool ReplaceWorkspaces = false,
    bool Confirmed = false);

internal sealed record RemoteDaemonRevokePreviewView(
    RemoteDaemonDeviceRecord Target,
    bool EverHadFullMaxMode,
    RemoteDaemonDeviceRecord[] FollowUpDevices,
    string CompromisedWarning);

internal sealed record RemotePreservedCommandView(
    string Id, string Command, DateTimeOffset StartedAtUtc, string Status, string Scope, bool Running);
internal sealed record RemotePreservedCommandsView(RemotePreservedCommandView[] Commands);

internal sealed record RemoteDaemonRevokeInput(
    string[]? AlsoRevokeIds = null,
    bool Compromised = false,
    bool Confirmed = false);

internal sealed record RemoteDaemonDisconnectAllInput(bool Confirmed);

internal sealed record RemoteDaemonCompromisedResultView(
    string[] RevokedDeviceIds,
    long CliAdminEpoch,
    RemoteHostIdentityRecord NewHostIdentity,
    string Warning,
    string CliAdminKey);

// =============================================================================
// Shared Crypto Primitives for Pairing & Challenge-Response (Server & Client)
// =============================================================================

internal static class RemoteDaemonCrypto
{
    private static readonly byte[] PairHelloSalt = "longe-daemon/v1/pair-hello"u8.ToArray();
    private static readonly byte[] PairHandshakeSalt = "longe-daemon/v1/pair-handshake"u8.ToArray();

    public static byte[] ExportRawUncompressedP256(ECDiffieHellman ecdh)
    {
        var p = ecdh.ExportParameters(false);
        var raw = new byte[65];
        raw[0] = 0x04;
        CopyPadded32(p.Q.X!, raw.AsSpan(1, 32));
        CopyPadded32(p.Q.Y!, raw.AsSpan(33, 32));
        return raw;
    }

    public static ECDiffieHellman ImportRawUncompressedP256(ReadOnlySpan<byte> raw)
    {
        if (raw.Length != 65 || raw[0] != 0x04)
            throw new CryptographicException("Invalid uncompressed P-256 public key.");
        var ec = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = raw.Slice(1, 32).ToArray(),
                Y = raw.Slice(33, 32).ToArray()
            }
        };
        return ECDiffieHellman.Create(ec);
    }

    private static void CopyPadded32(byte[] coord, Span<byte> dest)
    {
        if (coord.Length > 32) throw new CryptographicException("Invalid P-256 coordinate length.");
        dest.Clear();
        coord.CopyTo(dest[(32 - coord.Length)..]);
    }

    public static byte[] ComputeHelloMac(
        ReadOnlySpan<byte> pairingCodeBytes,
        ReadOnlySpan<byte> epkC,
        ReadOnlySpan<byte> nC,
        string hfp,
        string tlsBinding)
    {
        var helloKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, pairingCodeBytes.ToArray(), 32, PairHelloSalt, []);
        try
        {
            var input = RemoteDaemonPolicy.EncodeCanonical(
                "longe-daemon/v1/pair-hello"u8.ToArray(),
                epkC.ToArray(),
                nC.ToArray(),
                Encoding.UTF8.GetBytes(hfp),
                Encoding.UTF8.GetBytes(tlsBinding));
            return HMACSHA256.HashData(helloKey, input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(helloKey);
        }
    }

    public static byte[] ComputePairTranscriptHash(
        string hostId,
        string hfp,
        string tlsMode,
        string tlsBinding,
        ReadOnlySpan<byte> epkC,
        ReadOnlySpan<byte> nC,
        ReadOnlySpan<byte> epkH,
        ReadOnlySpan<byte> nH)
    {
        var transcript = RemoteDaemonPolicy.EncodeCanonical(
            "longe-daemon/v1/pair-transcript"u8.ToArray(),
            Encoding.UTF8.GetBytes(hostId),
            Encoding.UTF8.GetBytes(hfp),
            Encoding.UTF8.GetBytes(tlsMode),
            Encoding.UTF8.GetBytes(tlsBinding),
            epkC.ToArray(),
            nC.ToArray(),
            epkH.ToArray(),
            nH.ToArray());
        return SHA256.HashData(transcript);
    }

    public static (byte[] ConfirmH, byte[] ConfirmC, byte[] AeadKey) DerivePairHandshakeSecrets(
        ReadOnlySpan<byte> ecdhSharedSecret,
        ReadOnlySpan<byte> pairingCodeBytes,
        ReadOnlySpan<byte> transcriptHash)
    {
        var ikm = new byte[ecdhSharedSecret.Length + pairingCodeBytes.Length];
        ecdhSharedSecret.CopyTo(ikm);
        pairingCodeBytes.CopyTo(ikm.AsSpan(ecdhSharedSecret.Length));
        var confirmHKey = Array.Empty<byte>();
        var confirmCKey = Array.Empty<byte>();
        try
        {
            var infoH = RemoteDaemonPolicy.EncodeCanonical("confirm_h"u8.ToArray(), transcriptHash.ToArray());
            var infoC = RemoteDaemonPolicy.EncodeCanonical("confirm_c"u8.ToArray(), transcriptHash.ToArray());
            var infoAead = RemoteDaemonPolicy.EncodeCanonical("aead"u8.ToArray(), transcriptHash.ToArray());
            confirmHKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, PairHandshakeSalt, infoH);
            confirmCKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, PairHandshakeSalt, infoC);
            var aeadKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, PairHandshakeSalt, infoAead);
            var confirmH = HMACSHA256.HashData(confirmHKey, transcriptHash);
            var confirmC = HMACSHA256.HashData(confirmCKey, transcriptHash);
            return (confirmH, confirmC, aeadKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(confirmHKey);
            CryptographicOperations.ZeroMemory(confirmCKey);
        }
    }

    public static byte[] BuildPairHelloHostSigInput(ReadOnlySpan<byte> transcriptHash) =>
        RemoteDaemonPolicy.EncodeCanonical("longe-daemon-pair-hello/v1"u8.ToArray(), transcriptHash.ToArray());

    public static byte[] BuildPairPopSigInput(string hostId, string hfp, ReadOnlySpan<byte> transcriptHash) =>
        RemoteDaemonPolicy.EncodeCanonical(
            "longe-daemon-pop/v1"u8.ToArray(),
            Encoding.UTF8.GetBytes(hostId),
            Encoding.UTF8.GetBytes(hfp),
            transcriptHash.ToArray());

    public static byte[] BuildPairFinishHostSigInput(
        string hostId, string deviceId, long sessionGen, string role, string maxMode, string tlsMode) =>
        RemoteDaemonPolicy.EncodeCanonicalUtf8(
            "longe-daemon-pair-finish/v1", hostId, deviceId, sessionGen.ToString(), role, maxMode, tlsMode);

    public static byte[] BuildHostChallengeTranscript(
        string hostId, string deviceId, long sessionGen, string challengeId, string challengeNonce, string tlsBinding) =>
        RemoteDaemonPolicy.EncodeCanonicalUtf8(
            "longe-daemon-host-auth/v1", hostId, deviceId, sessionGen.ToString(), challengeId, challengeNonce, tlsBinding);

    public static byte[] BuildDeviceChallengeTranscript(
        string hostId, string deviceId, long sessionGen, string challengeId, string challengeNonce,
        string clientNonce, string tlsBinding) =>
        RemoteDaemonPolicy.EncodeCanonicalUtf8(
            "longe-daemon-device-auth/v1", hostId, deviceId, sessionGen.ToString(),
            challengeId, challengeNonce, clientNonce, tlsBinding);

    public static (byte[] Nonce, byte[] CiphertextWithTag) EncryptEnvelope(
        ReadOnlySpan<byte> aeadKey, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ct = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(aeadKey, 16);
        aes.Encrypt(nonce, plaintext, ct, tag, aad);
        var combined = new byte[ct.Length + tag.Length];
        ct.CopyTo(combined, 0);
        tag.CopyTo(combined, ct.Length);
        return (nonce, combined);
    }

    public static byte[] DecryptEnvelope(
        ReadOnlySpan<byte> aeadKey, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertextWithTag, ReadOnlySpan<byte> aad)
    {
        if (nonce.Length != 12 || ciphertextWithTag.Length < 16)
            throw new CryptographicException("Invalid AES-GCM envelope.");
        var ctLen = ciphertextWithTag.Length - 16;
        var plaintext = new byte[ctLen];
        using var aes = new AesGcm(aeadKey, 16);
        aes.Decrypt(nonce, ciphertextWithTag[..ctLen], ciphertextWithTag[ctLen..], plaintext, aad);
        return plaintext;
    }

    public static string FormatGroupedBase32(string rawBase32)
    {
        var sb = new StringBuilder(rawBase32.Length + rawBase32.Length / 4);
        for (var i = 0; i < rawBase32.Length; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append('-');
            sb.Append(rawBase32[i]);
        }
        return sb.ToString();
    }
}

// =============================================================================
// Active Stream Hook (for <100ms revocation / drain / operator notice broadcast)
// =============================================================================

internal interface IRemoteActiveStream
{
    string StreamId { get; }
    string DeviceId { get; }
    long SessionGen { get; }
    RemoteDeviceRole Role { get; }
    Task NotifyAndCloseAsync(string code, string reason);
    Task TrySendNoticeAsync(RemoteDaemonNotice notice);
}

internal sealed record LiveRemoteSession(
    string SessionToken,
    string DeviceId,
    string DeviceName,
    long SessionGen,
    RemoteDeviceRole Role,
    RemoteDaemonAccessMode MaxMode,
    string[]? AllowedWorkspaces,
    RemoteTlsMode TlsMode,
    DateTimeOffset ConnectedAtUtc,
    DateTimeOffset ExpiresAtUtc);

// =============================================================================
// Main Service Orchestrating Listener, Pairing, Challenges, Sessions & Streams
// =============================================================================

internal sealed class RemoteDaemonService : IAsyncDisposable
{
    private const int MaxChallenges = 256;
    private const int MaxSessions = 256;
    internal const string CompromisedWarningText =
        "按失窃处理会吊销全部设备、作废 CLI 管理凭据并更换主机身份，但无法清除攻击者已植入本机系统的程序；请同时检查本机并到模型提供方作废旧密钥。";

    private sealed class ActivePairingSlot
    {
        public required string PairingId { get; init; }
        public byte[]? PairingCodeBytes;
        public required RemoteDeviceRole Role { get; init; }
        public required RemoteDaemonAccessMode MaxMode { get; init; }
        public string[]? AllowedWorkspaces { get; init; }
        public required RemoteTlsMode TlsMode { get; init; }
        public required bool RequireConfirm { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public required RemotePairingSlotModel Model;

        // Current ephemeral handshake material (zeroed on terminal state or re-hello)
        public byte[]? TranscriptHash;
        public byte[]? ConfirmCExpected;
        public byte[]? AeadKey;

        // Cached finish result for idempotent replay within original 10-min TTL
        public RemotePairFinishResponse? CachedFinishResponse;
        public (string DeviceName, string DevicePubSpkiBase64, string DeviceFingerprint)? PendingConfirmDevice;

        public void ZeroSecrets()
        {
            if (PairingCodeBytes is not null)
            {
                CryptographicOperations.ZeroMemory(PairingCodeBytes);
                PairingCodeBytes = null;
            }
            ZeroHandshakeSecrets();
        }

        public void ZeroHandshakeSecrets()
        {
            if (TranscriptHash is not null) { CryptographicOperations.ZeroMemory(TranscriptHash); TranscriptHash = null; }
            if (ConfirmCExpected is not null) { CryptographicOperations.ZeroMemory(ConfirmCExpected); ConfirmCExpected = null; }
            if (AeadKey is not null) { CryptographicOperations.ZeroMemory(AeadKey); AeadKey = null; }
        }
    }

    private sealed record ActiveChallenge(
        string ChallengeId,
        string DeviceId,
        long SessionGen,
        string Nonce,
        RemoteTlsMode TlsMode,
        string TlsBinding,
        DateTimeOffset ExpiresAtUtc,
        bool Consumed);

    private sealed class FixedWindowLimiter(TimeProvider clock, int maxPerMinute)
    {
        private readonly Lock gate = new();
        private readonly Dictionary<string, (long MinuteBucket, int Count)> buckets = new(StringComparer.Ordinal);

        public bool TryAcquire(string key)
        {
            var bucket = clock.GetUtcNow().ToUnixTimeSeconds() / 60;
            lock (gate)
            {
                if (buckets.Count > 1024)
                {
                    foreach (var k in buckets.Where(p => p.Value.MinuteBucket < bucket).Select(p => p.Key).ToArray())
                        buckets.Remove(k);
                }
                if (buckets.TryGetValue(key, out var entry) && entry.MinuteBucket == bucket)
                {
                    if (entry.Count >= maxPerMinute) return false;
                    buckets[key] = (bucket, entry.Count + 1);
                    return true;
                }
                buckets[key] = (bucket, 1);
                return true;
            }
        }
    }

    private readonly RemoteDaemonStore store;
    private readonly RemoteHostIdentityManager identity;
    private readonly TimeProvider clock;
    private readonly Func<string[]>? availableModelsProvider;
    private readonly Func<ActiveTaskSummary[]>? activeTasksProvider;
    private readonly Action<WebApplication, RemoteDaemonService>? extraRouteMapper;
    private readonly Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk;
    private readonly Func<bool>? rotateCliAdminKey;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly RemoteWorkbenchDispatcher? workbenchDispatcher;
    private readonly RemoteStreamHub? streamHub;
    private readonly Lock sync = new();
    private readonly Dictionary<string, ActiveChallenge> challenges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LiveRemoteSession> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IRemoteActiveStream> streams = new(StringComparer.Ordinal);
    private readonly FixedWindowLimiter globalLimiter;
    private readonly FixedWindowLimiter deviceLimiter;
    private readonly FixedWindowLimiter directIpLimiter;

    private RemoteDaemonListenerState listenerState = RemoteDaemonListenerState.Disabled;
    private string? faultCode;
    private RemoteDaemonServer? server;
    private ActivePairingSlot? pairingSlot;
    private long cliAdminEpoch = 1;

    internal RemoteDaemonService(
        RemoteDaemonStore store,
        RemoteHostIdentityManager identity,
        TimeProvider? clock = null,
        Func<string[]>? availableModelsProvider = null,
        Func<ActiveTaskSummary[]>? activeTasksProvider = null,
        Action<WebApplication, RemoteDaemonService>? extraRouteMapper = null,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk = null,
        bool enforceAskOnlyCap = false,
        int streamQueueCapacity = RemoteStreamLimits.MaxPendingQueueFrames,
        RearviewLedger? rearview = null,
        Func<bool>? rotateCliAdminKey = null,
        int maxGlobalPerMinute = 2000,
        int maxPerDevicePerMinute = 300,
        int maxPerIpPerMinute = 600)
    {
        this.store = store;
        this.identity = identity;
        this.clock = clock ?? TimeProvider.System;
        this.availableModelsProvider = availableModelsProvider;
        this.activeTasksProvider = activeTasksProvider;
        this.extraRouteMapper = extraRouteMapper;
        this.borrowDesk = borrowDesk;
        this.rotateCliAdminKey = rotateCliAdminKey;
        if (borrowDesk is not null)
        {
            workbenchDispatcher = new RemoteWorkbenchDispatcher(borrowDesk, this, enforceAskOnlyCap, rearview);
            streamHub = new RemoteStreamHub(this, workbenchDispatcher, borrowDesk, streamQueueCapacity);
        }
        globalLimiter = new(this.clock, maxGlobalPerMinute);
        deviceLimiter = new(this.clock, maxPerDevicePerMinute);
        directIpLimiter = new(this.clock, maxPerIpPerMinute);

        this.store.OnCircuitTripped += HandleCircuitTripped;
        this.store.OnOperatorNotice += HandleOperatorNotice;
    }

    public RemoteDaemonStore Store => store;
    public RemoteHostIdentityManager Identity => identity;
    public TimeProvider Clock => clock;
    internal RemoteWorkbenchDispatcher? WorkbenchDispatcher => workbenchDispatcher;
    internal RemoteStreamHub? StreamHub => streamHub;
    public int? BoundPort { get { lock (sync) return server?.BoundPort; } }
    public string? ActiveCertSpkiSha256 { get { lock (sync) return server?.CertSpkiSha256; } }
    public long CliAdminEpoch { get { lock (sync) return cliAdminEpoch; } }

    public RemoteDaemonListenerState ListenerState
    {
        get { lock (sync) return listenerState; }
    }

    internal string[] ActiveEndpointRoutes()
    {
        lock (sync) return server?.GetMappedRoutes() ?? [];
    }

    public void RegisterStream(IRemoteActiveStream stream) => streams[stream.StreamId] = stream;
    public void UnregisterStream(string streamId) => streams.TryRemove(streamId, out _);

    // Raised while the ledger holds its lock. Everything else takes the service lock first and the ledger
    // lock second, so the cleanup must run elsewhere. Requests and frames already check IsCircuitOpen.
    private void HandleCircuitTripped() => _ = Task.Run(CutAfterCircuitTripped);

    private void CutAfterCircuitTripped()
    {
        List<IRemoteActiveStream> toClose;
        lock (sync)
        {
            pairingSlot?.ZeroSecrets();
            pairingSlot = null;
            challenges.Clear();
            sessions.Clear();
            toClose = streams.Values.ToList();
        }
        foreach (var s in toClose)
        {
            _ = s.NotifyAndCloseAsync("STORAGE_PAUSED", "主机存储已暂停写入，远端连接已切断。");
        }
    }

    private void HandleOperatorNotice(RemoteDaemonNotice notice)
    {
        foreach (var s in streams.Values)
        {
            if (s.Role == RemoteDeviceRole.Operator &&
                !string.Equals(s.DeviceId, notice.DeviceId, StringComparison.Ordinal))
            {
                _ = s.TrySendNoticeAsync(notice);
            }
        }
    }

    public RemoteDaemonStatusView Status()
    {
        var ledger = store.Read();
        var pubId = identity.TryReadPublic();
        var now = clock.GetUtcNow();
        lock (sync)
        {
            PruneExpiredLocked(now);
            var activeViews = sessions.Values
                .Where(s => s.ExpiresAtUtc > now)
                .OrderBy(s => s.ConnectedAtUtc)
                .Select(s => new RemoteDaemonActiveSessionView(
                    s.DeviceId, s.DeviceName, RemoteDaemonPolicy.FormatRole(s.Role),
                    RemoteDaemonPolicy.FormatAccessMode(s.MaxMode), s.SessionGen, s.ConnectedAtUtc, s.ExpiresAtUtc))
                .ToArray();

            RemoteDaemonPendingPairingView? pendingView = null;
            if (pairingSlot is { } slot && !RemoteDaemonPolicy.IsPairingTerminal(slot.Model.State))
            {
                pendingView = new RemoteDaemonPendingPairingView(
                    slot.PairingId,
                    slot.Model.State.ToString(),
                    RemoteDaemonPolicy.FormatRole(slot.Role),
                    RemoteDaemonPolicy.FormatAccessMode(slot.MaxMode),
                    RemoteDaemonPolicy.FormatTlsMode(slot.TlsMode),
                    slot.RequireConfirm,
                    slot.PendingConfirmDevice?.DeviceName,
                    slot.PendingConfirmDevice?.DeviceFingerprint,
                    slot.ExpiresAtUtc);
            }

            return new RemoteDaemonStatusView(
                Enabled: ledger.Config.Enabled,
                ListenerState: listenerState.ToString(),
                FaultCode: faultCode,
                BoundPort: server?.BoundPort,
                PublishedOrigin: GetPrimaryPublishedOriginLocked(ledger.Config),
                CliAdminEpoch: cliAdminEpoch,
                Config: ledger.Config,
                HostIdentity: pubId,
                EmergencyGeneration: ledger.EmergencyGeneration,
                Devices: ledger.Devices,
                ActiveSessions: activeViews,
                PendingPairing: pendingView,
                Notices: store.RecentNotices());
        }
    }

    // Enable, disable, compromised reset and shutdown each stop and start the listener in several steps.
    private sealed class LifecycleTurn(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private async Task<LifecycleTurn> EnterLifecycleAsync(CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        return new LifecycleTurn(lifecycle);
    }

    /// <summary>Auto-start listener on boot if remote-devices-v2.json has Enabled == true.</summary>
    public async Task StartIfEnabledAsync(CancellationToken ct = default)
    {
        using var turn = await EnterLifecycleAsync(ct);
        var ledger = store.Read();
        if (!ledger.Config.Enabled || store.IsCircuitOpen) return;
        await StartListenerAsync(ledger.Config, ct);
    }

    public async Task<RemoteDaemonStatusView> EnableAsync(RemoteDaemonEnableInput input, CancellationToken ct = default)
    {
        if (!input.Confirmed) throw new HostError("DENIED", 403);
        using var turn = await EnterLifecycleAsync(ct);
        var patch = new RemoteDaemonConfigPatch(
            HostName: input.HostName,
            ListenAddress: input.ListenAddress,
            AdvertiseAddress: input.AdvertiseAddress,
            ClearAdvertiseAddress: input.ClearAdvertiseAddress,
            PublicUrl: input.PublicUrl,
            ClearPublicUrl: input.ClearPublicUrl,
            BehindTlsProxy: input.BehindTlsProxy,
            BrowserUntrustedEnabled: input.BrowserUntrustedEnabled,
            TlsCertPath: input.TlsCertPath,
            TlsKeyPath: input.TlsKeyPath,
            ClearTlsFiles: input.ClearTlsFiles);

        var next = store.SetEnabled(true, patch);
        identity.EnsureIdentity(next.Config.HostName);

        // If already listening with changed config, drain and restart cleanly.
        if (ListenerState == RemoteDaemonListenerState.Listening)
            await StopListenerAsync(revokeSessions: false, ct);

        await StartListenerAsync(next.Config, ct);
        return Status();
    }

    /// <summary>R-105 / Spec 3.4: Gracefully drain and stop listener while PRESERVING all paired devices.</summary>
    public async Task<RemoteDaemonStatusView> DisableAsync(bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed) throw new HostError("DENIED", 403);
        using var turn = await EnterLifecycleAsync(ct);
        store.SetEnabled(false);
        await StopListenerAsync(revokeSessions: true, ct);
        return Status();
    }

    private async Task StartListenerAsync(RemoteDaemonConfigRecord cfg, CancellationToken ct)
    {
        RemoteDaemonStore.ValidateConfig(cfg, requireActiveChecks: true);
        lock (sync)
        {
            if (listenerState == RemoteDaemonListenerState.Listening) return;
            if (!RemoteDaemonPolicy.IsListenerTransitionValid(listenerState, RemoteDaemonListenerState.Starting))
                throw new HostError("UNAVAILABLE", 409);
            listenerState = RemoteDaemonListenerState.Starting;
            faultCode = null;
        }

        RemoteDaemonServer? created = null;
        try
        {
            identity.EnsureIdentity(cfg.HostName);
            created = RemoteDaemonServer.Create(this, cfg, extraRouteMapper);
            await created.StartAsync(ct);
            lock (sync)
            {
                server = created;
                listenerState = RemoteDaemonListenerState.Listening;
                faultCode = null;
            }
        }
        catch (Exception ex)
        {
            if (created is not null)
                try { await created.DisposeAsync(); } catch { }
            lock (sync)
            {
                server = null;
                listenerState = RemoteDaemonListenerState.Faulted;
                faultCode = ex is HostError he ? he.Code : "DAEMON_LISTEN_FAILED";
            }
            if (ex is HostError) throw;
            throw new HostError("DAEMON_LISTEN_FAILED", 503, ex.Message);
        }
    }

    private async Task StopListenerAsync(bool revokeSessions, CancellationToken ct)
    {
        RemoteDaemonServer? activeSrv;
        IRemoteActiveStream[] activeStreams;
        lock (sync)
        {
            if (listenerState == RemoteDaemonListenerState.Disabled) return;
            if (listenerState == RemoteDaemonListenerState.Listening)
                listenerState = RemoteDaemonListenerState.Draining;
            pairingSlot?.ZeroSecrets();
            pairingSlot = null;
            challenges.Clear();
            if (revokeSessions) sessions.Clear();
            activeSrv = server;
            server = null;
            activeStreams = streams.Values.ToArray();
        }

        // Fixed Draining order: block new challenges/connections first, notify streams, bounded drain, release socket.
        if (activeStreams.Length > 0)
        {
            using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            try
            {
                await Task.WhenAll(activeStreams.Select(s =>
                    s.NotifyAndCloseAsync("REMOTE_ACCESS_DISABLED", "远程守护监听正在关闭。")))
                    .WaitAsync(drainCts.Token);
            }
            catch (OperationCanceledException) { }
        }

        if (activeSrv is not null)
        {
            try { await activeSrv.DisposeAsync(); } catch { }
        }

        lock (sync)
        {
            listenerState = RemoteDaemonListenerState.Disabled;
            faultCode = null;
        }
    }

    // =========================================================================
    // Pairing Ticket Management (Host Owner Local Control)
    // =========================================================================

    public RemoteDaemonPairTicketView CreatePairing(RemoteDaemonPairInput? input)
    {
        var req = input ?? new RemoteDaemonPairInput();
        var role = req.Role is null
            ? RemoteDeviceRole.Viewer
            : (RemoteDaemonPolicy.ParseRole(req.Role) ?? throw new HostError("BAD_INPUT", 400));
        var ledger = store.Read();
        if (!ledger.Config.Enabled || ListenerState != RemoteDaemonListenerState.Listening || store.IsCircuitOpen)
            throw new HostError("REMOTE_ACCESS_DISABLED", 403);

        var hasPublicHttps = !string.IsNullOrEmpty(ledger.Config.PublicUrl) &&
                             (ledger.Config.BehindTlsProxy || ledger.Config.TlsCertPath is not null);

        RemoteTlsMode tlsMode;
        if (req.Browser)
        {
            if (hasPublicHttps)
                tlsMode = RemoteTlsMode.Public;
            else
            {
                if (!ledger.Config.BrowserUntrustedEnabled)
                    throw new HostError("REMOTE_UNTRUSTED_DISABLED", 403, "主机已关闭自签证书浏览器接入。");
                tlsMode = RemoteTlsMode.Untrusted;
            }
        }
        else
        {
            tlsMode = hasPublicHttps ? RemoteTlsMode.Public : RemoteTlsMode.Pinned;
        }

        RemoteDaemonAccessMode maxMode;
        if (req.MaxMode is not null)
        {
            var parsedCap = RemoteDaemonPolicy.ParseOptionalAccessMode(req.MaxMode);
            if (parsedCap is null or RemoteDaemonAccessMode.Plan)
                throw new HostError("BAD_INPUT", 400, "设备档位上限必须为 ask、acceptEdits 或 full。");
            maxMode = parsedCap.Value;
        }
        else
        {
            // Spec 3.2 & #425: default full; path C (untrusted) defaults to ask.
            maxMode = tlsMode == RemoteTlsMode.Untrusted
                ? RemoteDaemonAccessMode.Ask
                : RemoteDaemonAccessMode.Full;
        }

        var allowedWorkspaces = RemoteDaemonStore.NormalizeWorkspaces(req.AllowedWorkspaces);
        var idRec = identity.EnsureIdentity(ledger.Config.HostName);
        var advertise = ResolveAdvertiseEndpoint(ledger.Config);
        var code = RelayProtocol.GeneratePairingCode(RelayProtocol.DefaultPairingCodeBytes);
        var codeBytes = RelayProtocol.DecodePairingCode(code);
        var codeBase32 = RemoteDaemonCrypto.FormatGroupedBase32(RelayProtocol.EncodeCrockfordBase32(codeBytes));
        var pairingId = "pair-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var expires = clock.GetUtcNow().Add(RemoteDaemonPolicy.PairingTtl);

        lock (sync)
        {
            // Single active pairing slot: supersede and zero any prior slot immediately.
            pairingSlot?.ZeroSecrets();
            pairingSlot = new ActivePairingSlot
            {
                PairingId = pairingId,
                PairingCodeBytes = codeBytes,
                Role = role,
                MaxMode = maxMode,
                AllowedWorkspaces = allowedWorkspaces,
                TlsMode = tlsMode,
                RequireConfirm = req.RequireConfirm,
                ExpiresAtUtc = expires,
                Model = new RemotePairingSlotModel(RemotePairingSlotState.Pending, 0, req.RequireConfirm, null, null, 0)
            };
        }

        var tlsModeStr = RemoteDaemonPolicy.FormatTlsMode(tlsMode);
        var fragment = RelayProtocol.BuildPairingFragment(code);
        string? clientUri = tlsMode == RemoteTlsMode.Untrusted
            ? null
            : $"longe://pair?addr={Uri.EscapeDataString(advertise)}&tls={tlsModeStr}&hfp={idRec.Fingerprint}{fragment}";

        string? browserUri = tlsMode switch
        {
            RemoteTlsMode.Public =>
                $"{RemoteDaemonPolicy.NormalizeHttpsOrigin(ledger.Config.PublicUrl)}/{fragment}&hfp={idRec.Fingerprint}",
            RemoteTlsMode.Untrusted =>
                $"https://{advertise}/{fragment}&hfp={idRec.Fingerprint}&tls=untrusted",
            _ => null
        };

        string? riskWarning = tlsMode == RemoteTlsMode.Untrusted
            ? "自签证书浏览器模式可能连到冒充的主机，请人工核对浏览器显示的证书指纹，并建议改用客户端或 VPN。新设备默认上限为 ask。"
            : null;

        return new RemoteDaemonPairTicketView(
            PairingId: pairingId,
            Uri: clientUri,
            BrowserUri: browserUri,
            Fragment: fragment,
            CodeBase32: codeBase32,
            Hfp: idRec.Fingerprint,
            TlsMode: tlsModeStr,
            Role: RemoteDaemonPolicy.FormatRole(role),
            MaxMode: RemoteDaemonPolicy.FormatAccessMode(maxMode),
            RequireConfirm: req.RequireConfirm,
            ExpiresAtUtc: expires,
            RiskWarning: riskWarning);
    }

    public void CancelPairing(string pairingId)
    {
        lock (sync)
        {
            if (pairingSlot is not null && string.Equals(pairingSlot.PairingId, pairingId, StringComparison.Ordinal))
            {
                pairingSlot.Model = RemoteDaemonPolicy.PairingCancel(pairingSlot.Model);
                pairingSlot.ZeroSecrets();
            }
        }
    }

    public RemoteDaemonStatusView ConfirmPairing(string pairingId, bool approve)
    {
        // Register while holding the service lock: a replaced, expired or cancelled ticket must never
        // leave a paired device behind. Lock order is always service, then ledger.
        lock (sync)
        {
            var slot = pairingSlot;
            if (slot is null || !string.Equals(slot.PairingId, pairingId, StringComparison.Ordinal))
                throw new HostError("NOT_FOUND", 404);
            ExpireSlotIfNeededLocked(slot);
            if (slot.Model.State != RemotePairingSlotState.AwaitingConfirm)
                throw new HostError("PAIR_UNAVAILABLE", 409);
            if (!approve)
            {
                var (rejected, _) = RemoteDaemonPolicy.PairingOwnerConfirm(slot.Model, approved: false, persisted: false);
                slot.Model = rejected;
                slot.ZeroSecrets();
                return Status();
            }
            if (slot.PendingConfirmDevice is not { } pending) throw new HostError("PAIR_UNAVAILABLE", 409);

            var reply = RegisterFromSlotLocked(slot, pending.DeviceName, pending.DevicePubSpkiBase64, pending.DeviceFingerprint);
            slot.Model = slot.Model with { DeviceId = reply.DeviceId };
            var (next, _) = RemoteDaemonPolicy.PairingOwnerConfirm(slot.Model, approved: true, persisted: true);
            slot.Model = next;
            slot.CachedFinishResponse = reply;
            slot.ZeroSecrets();
        }
        return Status();
    }

    // =========================================================================
    // Remote Protocol Handlers (/remote/v1/*)
    // =========================================================================

    public RemotePingPayload Ping(IPAddress? remoteIp)
    {
        CheckRateLimit(remoteIp, deviceId: null);
        var cfg = store.Read().Config;
        var idRec = identity.EnsureIdentity(cfg.HostName);
        return new RemotePingPayload(RemoteDaemonPolicy.ProtocolVersion, idRec.HostId, idRec.Fingerprint);
    }

    public RemotePairHelloResponse PairHello(RemotePairHelloInput input, HttpRequest request)
    {
        CheckRateLimit(request.HttpContext.Connection.RemoteIpAddress, deviceId: null);
        if (input is null || string.IsNullOrWhiteSpace(input.EpkC) ||
            string.IsNullOrWhiteSpace(input.NC) || string.IsNullOrWhiteSpace(input.HelloMac))
            throw new HostError("BAD_INPUT", 400);

        byte[] epkC, nC, providedMac;
        try
        {
            epkC = Convert.FromBase64String(input.EpkC);
            nC = Convert.FromBase64String(input.NC);
            providedMac = Convert.FromBase64String(input.HelloMac);
        }
        catch (FormatException)
        {
            throw new HostError("BAD_INPUT", 400);
        }
        if (epkC.Length != 65 || epkC[0] != 0x04 || nC.Length is < 16 or > 64 || providedMac.Length != 32)
            throw new HostError("BAD_INPUT", 400);

        var ledger = store.Read();
        if (!ledger.Config.Enabled || store.IsCircuitOpen)
            throw new HostError("REMOTE_ACCESS_DISABLED", 403);
        var idRec = identity.EnsureIdentity(ledger.Config.HostName);

        lock (sync)
        {
            if (listenerState != RemoteDaemonListenerState.Listening)
                throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            var slot = pairingSlot;
            if (slot is null) throw new HostError("PAIR_UNAVAILABLE", 403);
            ExpireSlotIfNeededLocked(slot);
            if (RemoteDaemonPolicy.IsPairingTerminal(slot.Model.State) || slot.PairingCodeBytes is null)
                throw new HostError("PAIR_UNAVAILABLE", 403);

            // Validate origin and compute server-side tlsBinding strictly from the ticket's recorded TlsMode.
            var tlsBinding = ValidateOriginAndComputeTlsBindingLocked(slot.TlsMode, ledger.Config, request);

            // Verify helloMac FIRST: invalid helloMac NEVER changes slot state or increments failCount!
            var expectedMac = RemoteDaemonCrypto.ComputeHelloMac(slot.PairingCodeBytes, epkC, nC, idRec.Fingerprint, tlsBinding);
            var macOk = CryptographicOperations.FixedTimeEquals(expectedMac, providedMac);
            CryptographicOperations.ZeroMemory(expectedMac);
            if (!macOk)
            {
                slot.Model = RemoteDaemonPolicy.PairingHello(slot.Model, helloMacValid: false);
                throw new HostError("PAIR_UNAVAILABLE", 403);
            }

            // Valid helloMac: perform ephemeral P-256 ECDH + HKDF.
            using var hostEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var clientPeer = RemoteDaemonCrypto.ImportRawUncompressedP256(epkC);
            var epkH = RemoteDaemonCrypto.ExportRawUncompressedP256(hostEcdh);
            var nH = RandomNumberGenerator.GetBytes(32);
            var ecdhSecret = hostEcdh.DeriveRawSecretAgreement(clientPeer.PublicKey);

            var tlsModeStr = RemoteDaemonPolicy.FormatTlsMode(slot.TlsMode);
            var transcriptHash = RemoteDaemonCrypto.ComputePairTranscriptHash(
                idRec.HostId, idRec.Fingerprint, tlsModeStr, tlsBinding, epkC, nC, epkH, nH);
            var (confirmH, confirmC, aeadKey) = RemoteDaemonCrypto.DerivePairHandshakeSecrets(
                ecdhSecret, slot.PairingCodeBytes, transcriptHash);
            CryptographicOperations.ZeroMemory(ecdhSecret);

            var hostSig = identity.SignBase64(RemoteDaemonCrypto.BuildPairHelloHostSigInput(transcriptHash));

            slot.ZeroHandshakeSecrets();
            slot.Model = RemoteDaemonPolicy.PairingHello(slot.Model, helloMacValid: true);
            slot.TranscriptHash = transcriptHash;
            slot.ConfirmCExpected = confirmC;
            slot.AeadKey = aeadKey;

            return new RemotePairHelloResponse(
                HostId: idRec.HostId,
                HostPub: idRec.PublicKeySpkiBase64,
                EpkH: Convert.ToBase64String(epkH),
                NH: Convert.ToBase64String(nH),
                ConfirmH: Convert.ToBase64String(confirmH),
                HostSig: hostSig,
                TlsMode: tlsModeStr);
        }
    }

    public RemotePairFinishResponse PairFinish(RemotePairFinishInput input, HttpRequest request)
    {
        CheckRateLimit(request.HttpContext.Connection.RemoteIpAddress, deviceId: null);
        if (input is null || string.IsNullOrWhiteSpace(input.ConfirmC) ||
            string.IsNullOrWhiteSpace(input.Nonce) || string.IsNullOrWhiteSpace(input.Ciphertext))
            throw new HostError("BAD_INPUT", 400);

        byte[] confirmC, nonce, ciphertext;
        try
        {
            confirmC = Convert.FromBase64String(input.ConfirmC);
            nonce = Convert.FromBase64String(input.Nonce);
            ciphertext = Convert.FromBase64String(input.Ciphertext);
        }
        catch (FormatException)
        {
            throw new HostError("BAD_INPUT", 400);
        }

        var finishDigest = RemoteDaemonPolicy.Sha256Hex(
            RemoteDaemonPolicy.EncodeCanonicalUtf8("pair-finish", input.ConfirmC, input.Nonce, input.Ciphertext));
        var ledger = store.Read();
        if (!ledger.Config.Enabled || store.IsCircuitOpen)
            throw new HostError("REMOTE_ACCESS_DISABLED", 403);
        var idRec = identity.EnsureIdentity(ledger.Config.HostName);

        ActivePairingSlot slot;
        RemotePairFinishEnvelope? envelope = null;
        string? deviceFingerprint = null;

        lock (sync)
        {
            if (listenerState != RemoteDaemonListenerState.Listening)
                throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            if (pairingSlot is null) throw new HostError("PAIR_UNAVAILABLE", 403);
            slot = pairingSlot;

            // Check expiry (even completed cached replay expires at original 10-min TTL).
            if (clock.GetUtcNow() >= slot.ExpiresAtUtc)
            {
                slot.Model = RemoteDaemonPolicy.PairingExpire(slot.Model);
                slot.ZeroSecrets();
                throw new HostError("PAIR_UNAVAILABLE", 403);
            }

            // Validate origin against ticket's TlsMode.
            _ = ValidateOriginAndComputeTlsBindingLocked(slot.TlsMode, ledger.Config, request);

            // Idempotent replay for AwaitingConfirm or Completed with matching finishDigest!
            if (slot.Model.State == RemotePairingSlotState.AwaitingConfirm)
            {
                if (string.Equals(slot.Model.FinishDigest, finishDigest, StringComparison.Ordinal))
                    return new RemotePairFinishResponse(Status: "awaitingConfirm");
                throw new HostError("PAIR_UNAVAILABLE", 403);
            }
            if (slot.Model.State == RemotePairingSlotState.Completed)
            {
                if (string.Equals(slot.Model.FinishDigest, finishDigest, StringComparison.Ordinal) &&
                    slot.CachedFinishResponse is not null)
                    return slot.CachedFinishResponse;
                throw new HostError("PAIR_UNAVAILABLE", 403);
            }

            if (slot.Model.State != RemotePairingSlotState.Handshaking ||
                slot.ConfirmCExpected is null || slot.AeadKey is null || slot.TranscriptHash is null)
                throw new HostError("PAIR_UNAVAILABLE", 403);

            var confirmValid = confirmC.Length == 32 &&
                CryptographicOperations.FixedTimeEquals(confirmC, slot.ConfirmCExpected);
            var popValid = false;

            if (confirmValid)
            {
                try
                {
                    var plaintext = RemoteDaemonCrypto.DecryptEnvelope(slot.AeadKey, nonce, ciphertext, slot.TranscriptHash);
                    try
                    {
                        envelope = JsonSerializer.Deserialize(plaintext, HostJsonContext.Strict.RemotePairFinishEnvelope);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plaintext);
                    }

                    if (envelope is not null &&
                        RemoteDaemonStore.ValidName(envelope.DeviceName) &&
                        !string.IsNullOrWhiteSpace(envelope.DevicePubSpkiBase64) &&
                        !string.IsNullOrWhiteSpace(envelope.PopSig))
                    {
                        var pubBytes = Convert.FromBase64String(envelope.DevicePubSpkiBase64);
                        var popBytes = Convert.FromBase64String(envelope.PopSig);
                        var popInput = RemoteDaemonCrypto.BuildPairPopSigInput(idRec.HostId, idRec.Fingerprint, slot.TranscriptHash);
                        if (RemoteHostIdentityManager.VerifySignature(envelope.DevicePubSpkiBase64, popInput, popBytes))
                        {
                            deviceFingerprint = RemoteDaemonPolicy.Sha256Hex(pubBytes);
                            popValid = true;
                        }
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
                {
                    popValid = false;
                }
            }

            if (!confirmValid || !popValid || envelope is null || deviceFingerprint is null)
            {
                var (next, outcome) = RemoteDaemonPolicy.PairingFinish(
                    slot.Model, confirmValid, popValid, persisted: false, finishDigest, "");
                slot.Model = next;
                if (outcome.Kind == RemotePairingFinishOutcomeKind.FailedClosed)
                {
                    slot.ZeroSecrets();
                    throw new HostError("PAIR_FAILED_CLOSED", 403);
                }
                throw new HostError("PAIR_INVALID", 403);
            }

            if (slot.RequireConfirm)
            {
                var (next, _) = RemoteDaemonPolicy.PairingFinish(
                    slot.Model, confirmValid: true, popSigValid: true, persisted: false, finishDigest, "pending");
                slot.Model = next;
                slot.PendingConfirmDevice = (envelope.DeviceName.Trim(), envelope.DevicePubSpkiBase64, deviceFingerprint);
                slot.ZeroHandshakeSecrets();
                return new RemotePairFinishResponse(Status: "awaitingConfirm");
            }

            // Persist the device first. Only then is the slot completed and its secret cleared.
            var reply = RegisterFromSlotLocked(slot, envelope.DeviceName.Trim(), envelope.DevicePubSpkiBase64, deviceFingerprint);
            var (completed, _) = RemoteDaemonPolicy.PairingFinish(
                slot.Model, confirmValid: true, popSigValid: true, persisted: true, finishDigest, reply.DeviceId!);
            slot.Model = completed;
            slot.CachedFinishResponse = reply;
            slot.ZeroSecrets();
            return reply;
        }
    }

    private RemotePairFinishResponse RegisterFromSlotLocked(
        ActivePairingSlot slot, string deviceName, string publicKeySpkiBase64, string fingerprint)
    {
        var record = store.RegisterPairedDevice(deviceName, publicKeySpkiBase64, fingerprint,
            slot.Role, slot.MaxMode, slot.TlsMode, slot.AllowedWorkspaces);
        var idRec = identity.EnsureIdentity(store.Read().Config.HostName);
        var hostSig = identity.SignBase64(RemoteDaemonCrypto.BuildPairFinishHostSigInput(
            idRec.HostId, record.DeviceId, record.Generation, record.Role,
            RemoteDaemonPolicy.FormatAccessMode(record.EffectiveMaxMode), record.TlsMode));
        return new RemotePairFinishResponse(
            Status: "completed",
            DeviceId: record.DeviceId,
            SessionGen: record.Generation,
            Role: record.Role,
            MaxMode: RemoteDaemonPolicy.FormatAccessMode(record.EffectiveMaxMode),
            TlsMode: record.TlsMode,
            HostSig: hostSig);
    }

    public RemoteAuthChallengeResponse AuthChallenge(RemoteAuthChallengeInput input, HttpRequest request)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.DeviceId))
            throw new HostError("BAD_INPUT", 400);
        var deviceId = input.DeviceId.Trim();
        CheckRateLimit(request.HttpContext.Connection.RemoteIpAddress, deviceId);

        var ledger = store.Read();
        if (!ledger.Config.Enabled || store.IsCircuitOpen)
            throw new HostError("REMOTE_ACCESS_DISABLED", 403);
        var device = store.FindDevice(deviceId);
        if (device is null) throw new HostError("REMOTE_SESSION_STALE", 401);
        if (device.ParsedState == RemoteDeviceLedgerState.Revoked)
            throw new HostError("REMOTE_DEVICE_REVOKED", 403);

        var idRec = identity.EnsureIdentity(ledger.Config.HostName);
        var now = clock.GetUtcNow();

        lock (sync)
        {
            if (listenerState != RemoteDaemonListenerState.Listening)
                throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            PruneExpiredLocked(now);
            if (challenges.Count >= MaxChallenges)
                throw new HostError("RATE_LIMITED", 429);

            var tlsBinding = ValidateOriginAndComputeTlsBindingLocked(device.ParsedTlsMode, ledger.Config, request);
            var challengeId = "chl-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var expiresAt = now.Add(RemoteDaemonPolicy.ChallengeTtl);

            var transcript = RemoteDaemonCrypto.BuildHostChallengeTranscript(
                idRec.HostId, device.DeviceId, device.Generation, challengeId, nonce, tlsBinding);
            var hostSig = identity.SignBase64(transcript);

            challenges[challengeId] = new ActiveChallenge(
                challengeId, device.DeviceId, device.Generation, nonce, device.ParsedTlsMode, tlsBinding, expiresAt, Consumed: false);

            return new RemoteAuthChallengeResponse(
                HostId: idRec.HostId,
                ChallengeId: challengeId,
                ChallengeNonce: nonce,
                SessionGen: device.Generation,
                TlsMode: device.TlsMode,
                ExpiresAtUtc: expiresAt,
                HostSig: hostSig);
        }
    }

    public RemoteAuthVerifyResponse AuthVerify(RemoteAuthVerifyInput input, HttpRequest request)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.ChallengeId) ||
            string.IsNullOrWhiteSpace(input.DeviceId) || string.IsNullOrWhiteSpace(input.ClientNonce) ||
            string.IsNullOrWhiteSpace(input.DeviceSig))
            throw new HostError("BAD_INPUT", 400);
        var deviceId = input.DeviceId.Trim();
        CheckRateLimit(request.HttpContext.Connection.RemoteIpAddress, deviceId);

        byte[] sigBytes;
        try { sigBytes = Convert.FromBase64String(input.DeviceSig); }
        catch (FormatException) { throw new HostError("BAD_INPUT", 400); }

        var ledger = store.Read();
        if (!ledger.Config.Enabled || store.IsCircuitOpen)
            throw new HostError("REMOTE_ACCESS_DISABLED", 403);
        var idRec = identity.EnsureIdentity(ledger.Config.HostName);
        var now = clock.GetUtcNow();

        ActiveChallenge challenge;
        RemoteDaemonDeviceRecord device;
        lock (sync)
        {
            if (listenerState != RemoteDaemonListenerState.Listening)
                throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            PruneExpiredLocked(now);

            // Atomic single-use consume of challengeId inside critical section.
            if (!challenges.TryGetValue(input.ChallengeId, out var existing) ||
                existing.Consumed || now >= existing.ExpiresAtUtc)
                throw new HostError("REMOTE_SESSION_STALE", 401);

            challenges[input.ChallengeId] = existing with { Consumed = true };
            challenge = existing;

            var found = store.FindDevice(deviceId);
            if (found is null) throw new HostError("REMOTE_SESSION_STALE", 401);
            if (found.ParsedState == RemoteDeviceLedgerState.Revoked)
                throw new HostError("REMOTE_DEVICE_REVOKED", 403);
            if (!string.Equals(challenge.DeviceId, found.DeviceId, StringComparison.Ordinal) ||
                challenge.SessionGen != found.Generation ||
                input.SessionGen != found.Generation)
                throw new HostError("REMOTE_SESSION_STALE", 401);

            // Re-validate origin & TLS binding on verify request.
            var currentBinding = ValidateOriginAndComputeTlsBindingLocked(found.ParsedTlsMode, ledger.Config, request);
            if (!string.Equals(currentBinding, challenge.TlsBinding, StringComparison.Ordinal))
                throw new HostError("REMOTE_TLS_BINDING_MISMATCH", 403);

            var devTranscript = RemoteDaemonCrypto.BuildDeviceChallengeTranscript(
                idRec.HostId, found.DeviceId, found.Generation, challenge.ChallengeId, challenge.Nonce,
                input.ClientNonce, challenge.TlsBinding);
            if (!RemoteHostIdentityManager.VerifySignature(found.PublicKeySpkiBase64, devTranscript, sigBytes))
                throw new HostError("REMOTE_SESSION_STALE", 401);

            device = found;

            if (sessions.Count >= MaxSessions)
            {
                // Evict oldest session to stay bounded.
                var oldest = sessions.Values.OrderBy(s => s.ConnectedAtUtc).FirstOrDefault();
                if (oldest is not null) sessions.Remove(oldest.SessionToken);
            }

            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var expiresAt = now.Add(RemoteDaemonPolicy.SessionTtl);
            var liveSession = new LiveRemoteSession(
                token, device.DeviceId, device.DeviceName, device.Generation,
                device.ParsedRole, device.EffectiveMaxMode, device.AllowedWorkspaces,
                device.ParsedTlsMode, now, expiresAt);
            sessions[token] = liveSession;
            // Touch & record non-blocking connect notice outside lock below.
            var response = new RemoteAuthVerifyResponse(
                SessionToken: token,
                SessionGen: device.Generation,
                Role: device.Role,
                MaxMode: RemoteDaemonPolicy.FormatAccessMode(device.EffectiveMaxMode),
                AllowedWorkspaces: device.AllowedWorkspaces,
                ExpiresAtUtc: expiresAt);

            // Do not block authentication on notice/touch.
            store.RecordDeviceConnected(device);
            store.TouchDevice(device.DeviceId, device.Generation);
            return response;
        }
    }

    public void Logout(HttpRequest request)
    {
        var token = ExtractBearerToken(request);
        if (token is null) throw new HostError("REMOTE_SESSION_STALE", 401);
        lock (sync)
        {
            if (!sessions.Remove(token))
                throw new HostError("REMOTE_SESSION_STALE", 401);
        }
    }

    /// <summary>Single session &amp; device liveness verification shared by HTTP and stream frames.</summary>
    public LiveRemoteSession AuthenticateRequest(HttpRequest request, RemoteDaemonCapability capability,
        bool workspaceAllowed = true, bool contentRestricted = false, bool executorRestricted = false)
    {
        var token = ExtractBearerToken(request) ?? throw new HostError("REMOTE_SESSION_STALE", 401);
        return AuthenticateToken(token, capability, request, workspaceAllowed, contentRestricted, executorRestricted);
    }

    public LiveRemoteSession AuthenticateToken(
        string token,
        RemoteDaemonCapability capability,
        HttpRequest? request = null,
        bool workspaceAllowed = true,
        bool contentRestricted = false,
        bool executorRestricted = false)
    {
        var ledger = store.Read();
        LiveRemoteSession? session;
        var now = clock.GetUtcNow();
        lock (sync)
        {
            if (listenerState != RemoteDaemonListenerState.Listening)
                throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            if (!sessions.TryGetValue(token, out session))
                throw new HostError("REMOTE_SESSION_STALE", 401);
            if (now >= session.ExpiresAtUtc)
            {
                sessions.Remove(token);
                throw new HostError("REMOTE_SESSION_STALE", 401);
            }
            if (request is not null)
                _ = ValidateOriginAndComputeTlsBindingLocked(session.TlsMode, ledger.Config, request);
        }

        // Delegate to single authorization gate RemoteDaemonPolicy.Authorize!
        var models = store.SnapshotPolicyModels(d =>
            !string.Equals(d.DeviceId, session.DeviceId, StringComparison.Ordinal) || workspaceAllowed);
        var decision = RemoteDaemonPolicy.Authorize(new RemoteDaemonAuthRequest(
            Enabled: ledger.Config.Enabled,
            StoragePaused: store.IsCircuitOpen,
            Caller: RemoteDaemonCallerKind.RemoteDirect,
            Capability: capability,
            ContentRestricted: contentRestricted,
            ExecutorRestricted: executorRestricted,
            StoredMode: RemoteDaemonAccessMode.Ask,
            TurnState: RemoteTurnState.LocalOnly,
            Session: new RemoteDaemonSessionModel(session.DeviceId, session.SessionGen, Active: true),
            Devices: models));

        if (!decision.Allowed)
        {
            var (status, code) = RemoteDaemonPolicy.ToHttpError(decision);
            throw new HostError(code, status);
        }
        return session;
    }

    public RemoteHostView GetHostView(LiveRemoteSession session)
    {
        var ledger = store.Read();
        var idRec = identity.EnsureIdentity(ledger.Config.HostName);
        var isOp = session.Role == RemoteDeviceRole.Operator;
        var cap = RemoteDaemonPolicy.NormalizeCap(session.MaxMode);

        var denied = new List<string>();
        if (!isOp) denied.Add("REMOTE_ROLE_FORBIDDEN");
        if (isOp && cap != RemoteDaemonAccessMode.Full) denied.Add("REMOTE_FULL_ACCESS_CLAMPED");

        var projection = new RemoteCapabilityProjection(
            CanReadWorkbench: true,
            CanMutateWorkbench: isOp,
            CanChangeAccessToAcceptEdits: isOp && RemoteDaemonPolicy.ModeLe(RemoteDaemonAccessMode.AcceptEdits, cap),
            CanChangeAccessToFull: isOp && cap == RemoteDaemonAccessMode.Full,
            CanApprove: isOp,
            CanApproveSandboxRelax: isOp && cap == RemoteDaemonAccessMode.Full,
            CanContinueInBackground: isOp && cap == RemoteDaemonAccessMode.Full,
            DeniedReasons: denied.ToArray());

        return new RemoteHostView(
            Protocol: RemoteDaemonPolicy.ProtocolVersion,
            HostId: idRec.HostId,
            HostName: ledger.Config.HostName,
            Hfp: idRec.Fingerprint,
            DeviceId: session.DeviceId,
            DeviceName: session.DeviceName,
            Role: RemoteDaemonPolicy.FormatRole(session.Role),
            MaxMode: RemoteDaemonPolicy.FormatAccessMode(cap),
            SessionGen: session.SessionGen,
            TlsMode: RemoteDaemonPolicy.FormatTlsMode(session.TlsMode),
            AllowedWorkspaces: session.AllowedWorkspaces,
            Capabilities: projection,
            AvailableModels: availableModelsProvider?.Invoke() ?? [],
            ActiveTasks: activeTasksProvider?.Invoke() ?? []);
    }

    // =========================================================================
    // Local Device Management, Revocation (<100ms cutoff) & Compromised Reset
    // =========================================================================

    public async Task<RemoteDaemonStatusView> UpdateDeviceAsync(string deviceId, RemoteDaemonDeviceUpdateInput input)
    {
        var role = input.Role is null ? (RemoteDeviceRole?)null : (RemoteDaemonPolicy.ParseRole(input.Role) ?? throw new HostError("BAD_INPUT", 400));
        RemoteDaemonAccessMode? cap = null;
        if (input.MaxMode is not null)
        {
            var parsed = RemoteDaemonPolicy.ParseOptionalAccessMode(input.MaxMode);
            if (parsed is null or RemoteDaemonAccessMode.Plan)
                throw new HostError("BAD_INPUT", 400);
            cap = parsed.Value;
        }

        var (updated, _) = store.UpdateDevice(deviceId, role, cap, input.AllowedWorkspaces,
            input.ReplaceWorkspaces, input.Confirmed);
        WithDesk(desk => desk.OnRemoteDeviceCapChanged(deviceId,
            updated.ParsedRole == RemoteDeviceRole.Operator
                ? RemoteDaemonPolicy.FormatAccessMode(updated.EffectiveMaxMode)
                : RemoteDaemonPolicy.FormatAccessMode(RemoteDaemonAccessMode.Ask)));

        // Immediately invalidate old-generation sessions & streams (<100ms); client can re-challenge without re-pairing.
        await CutDeviceConnectionsAsync([deviceId], "REMOTE_SESSION_STALE", "设备权限已变更，请按新代次重新认证。", maxGenExclusive: updated.Generation);
        return Status();
    }

    public RemoteDaemonRevokePreviewView PreviewRevoke(string deviceId)
    {
        var target = store.FindDevice(deviceId) ?? throw new HostError("NOT_FOUND", 404);
        var followUp = store.GetFollowUpDevicesAfter(deviceId);
        return new RemoteDaemonRevokePreviewView(target, target.HasEverHadFull, followUp, CompromisedWarningText);
    }

    public async Task<RemoteDaemonStatusView> RevokeDeviceAsync(string deviceId, RemoteDaemonRevokeInput? input)
    {
        if (input?.Compromised == true)
        {
            // The caller must learn whether the old CLI key is gone, and what this reset cannot undo.
            var reset = await CompromisedResetAsync(input.Confirmed);
            return Status() with { Compromised = reset };
        }
        var (_, revokedIds) = store.RevokeDevice(deviceId, input?.AlsoRevokeIds);
        NotifyWorkbenchDevicesRevoked(revokedIds);
        await CutDeviceConnectionsAsync(revokedIds, "REMOTE_DEVICE_REVOKED", "设备已被主机吊销。", maxGenExclusive: long.MaxValue);
        return Status();
    }

    public async Task<RemoteDaemonStatusView> EmergencyDisconnectAsync(bool confirmed)
    {
        if (!confirmed) throw new HostError("DENIED", 403);
        var (_, revokedIds) = store.EmergencyDisconnect();
        lock (sync)
        {
            pairingSlot?.ZeroSecrets();
            pairingSlot = null;
            challenges.Clear();
            sessions.Clear();
        }
        NotifyWorkbenchDevicesRevoked(revokedIds);
        await CutDeviceConnectionsAsync(revokedIds, "REMOTE_DEVICE_REVOKED", "主机已执行全部断开并吊销设备。", maxGenExclusive: long.MaxValue, cutAll: true);
        return Status();
    }

    /// <summary>Spec 5.2 / #425: Compromised device reset — revoke all devices, invalidate CLI admin creds, rotate host identity &amp; TLS cert.</summary>
    public async Task<RemoteDaemonCompromisedResultView> CompromisedResetAsync(bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed) throw new HostError("DENIED", 403);
        using var turn = await EnterLifecycleAsync(ct);
        var (_, revokedIds) = store.EmergencyDisconnect();
        bool wasListening;
        long newEpoch;
        lock (sync)
        {
            pairingSlot?.ZeroSecrets();
            pairingSlot = null;
            challenges.Clear();
            sessions.Clear();
            cliAdminEpoch++;
            newEpoch = cliAdminEpoch;
            wasListening = listenerState == RemoteDaemonListenerState.Listening;
        }

        NotifyWorkbenchDevicesRevoked(revokedIds);
        // The reset continues when the old CLI key cannot be removed, but the owner must be told.
        string cliAdminKey;
        try { cliAdminKey = rotateCliAdminKey?.Invoke() == true ? "rotated" : "disabled"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { cliAdminKey = "failed"; }
        await CutDeviceConnectionsAsync(revokedIds, "REMOTE_DEVICE_REVOKED", "主机按失窃处理，已吊销全部设备。", maxGenExclusive: long.MaxValue, cutAll: true);

        var cfg = store.Read().Config;
        var newId = identity.RotateIdentity(cfg.HostName);
        store.RecordCompromisedReset(newId.HostId, newId.Fingerprint);

        // If listener was running with self-signed cert, restart listener to serve the rotated hostIdentityKey cert!
        if (wasListening)
        {
            await StopListenerAsync(revokeSessions: true, ct);
            await StartListenerAsync(store.Read().Config, ct);
        }

        return new RemoteDaemonCompromisedResultView(revokedIds, newEpoch, newId,
            cliAdminKey == "failed"
                ? CompromisedWarningText + " 旧的命令行管理密钥文件 cli-admin.key 未能删除，请手动删除后重启宿主。"
                : CompromisedWarningText,
            cliAdminKey);
    }

    private void NotifyWorkbenchDevicesRevoked(IReadOnlyCollection<string> revokedIds)
    {
        if (revokedIds.Count == 0) return;
        WithDesk(desk =>
        {
            foreach (var id in revokedIds)
                desk.OnRemoteDeviceRevoked(id);
        });
    }

    public RemotePreservedCommandsView PreservedCommands()
    {
        var found = Array.Empty<RemotePreservedCommandView>();
        WithDesk(desk => found = [.. desk.ListRevokedPreservedCommands().Select(c =>
            new RemotePreservedCommandView(c.ResourceId, c.Command, c.Started, c.Status, c.Scope, c.Running))]);
        return new(found);
    }

    public async Task<RemotePreservedCommandsView> StopPreservedCommandAsync(string id)
    {
        var (desk, lease) = borrowDesk?.Invoke() ?? default;
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            if (!await desk.StopRevokedPreservedCommandAsync(id)) throw new HostError("NOT_FOUND", 404);
        }
        return PreservedCommands();
    }

    private void WithDesk(Action<AgentDesk> action)
    {
        if (borrowDesk is null) return;
        try
        {
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk is not null) action(desk);
            }
        }
        catch { }
    }

    private async Task CutDeviceConnectionsAsync(
        IReadOnlyCollection<string> deviceIds,
        string code,
        string reason,
        long maxGenExclusive,
        bool cutAll = false)
    {
        var idSet = new HashSet<string>(deviceIds, StringComparer.Ordinal);
        lock (sync)
        {
            foreach (var kv in sessions.ToArray())
            {
                if (cutAll || (idSet.Contains(kv.Value.DeviceId) && kv.Value.SessionGen < maxGenExclusive))
                    sessions.Remove(kv.Key);
            }
            foreach (var kv in challenges.ToArray())
            {
                if (cutAll || (idSet.Contains(kv.Value.DeviceId) && kv.Value.SessionGen < maxGenExclusive))
                    challenges.Remove(kv.Key);
            }
        }

        var targets = streams.Values
            .Where(s => cutAll || (idSet.Contains(s.DeviceId) && s.SessionGen < maxGenExclusive))
            .ToArray();
        if (targets.Length == 0) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        try
        {
            await Task.WhenAll(targets.Select(s => s.NotifyAndCloseAsync(code, reason))).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) { }
    }

    // =========================================================================
    // Origin, TLS Binding & Rate Limit Helpers
    // =========================================================================

    private string ValidateOriginAndComputeTlsBindingLocked(RemoteTlsMode mode, RemoteDaemonConfigRecord cfg, HttpRequest request)
    {
        var rawOrigin = request.Headers.Origin.ToString().Trim();
        switch (mode)
        {
            case RemoteTlsMode.Pinned:
                if (rawOrigin.Length > 0)
                    throw new HostError("REMOTE_ORIGIN_FORBIDDEN", 403);
                return RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, server?.CertSpkiSha256, null);

            case RemoteTlsMode.Public:
                var pubOrigin = RemoteDaemonPolicy.NormalizeHttpsOrigin(cfg.PublicUrl)
                    ?? throw new HostError("REMOTE_TLS_BINDING_MISMATCH", 403);
                if (rawOrigin.Length > 0)
                {
                    var normOrigin = RemoteDaemonPolicy.NormalizeHttpsOrigin(rawOrigin);
                    if (!string.Equals(normOrigin, pubOrigin, StringComparison.Ordinal))
                        throw new HostError("REMOTE_ORIGIN_FORBIDDEN", 403);
                }
                return RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Public, null, pubOrigin);

            case RemoteTlsMode.Untrusted:
                if (!cfg.BrowserUntrustedEnabled)
                    throw new HostError("REMOTE_UNTRUSTED_DISABLED", 403);
                if (rawOrigin.Length > 0)
                {
                    var normUntrusted = RemoteDaemonPolicy.NormalizeHttpsOrigin(rawOrigin);
                    if (normUntrusted is null || !GetPublishedOriginsLocked(cfg).Contains(normUntrusted))
                        throw new HostError("REMOTE_ORIGIN_FORBIDDEN", 403);
                    return RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Untrusted, null, normUntrusted);
                }
                // WHATWG Fetch spec: browsers omit Origin on same-origin GET (e.g. /remote/v1/host, /projects, /pending),
                // while ALWAYS sending Origin on POST and WebSocket. Require Origin on all non-GET requests;
                // on authenticated GET without Origin, verify Sec-Fetch-Site (when present) and Host against published origins.
                if (!HttpMethods.IsGet(request.Method))
                    throw new HostError("REMOTE_ORIGIN_FORBIDDEN", 403);
                var fetchSite = request.Headers["Sec-Fetch-Site"].ToString().Trim();
                if (fetchSite.Length > 0 && !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
                    throw new HostError("REMOTE_ORIGIN_FORBIDDEN", 403);
                var hostOrigin = RemoteDaemonPolicy.NormalizeHttpsOrigin("https://" + request.Host.Value);
                if (hostOrigin is null || !GetPublishedOriginsLocked(cfg).Contains(hostOrigin))
                    throw new HostError("REMOTE_ORIGIN_FORBIDDEN", 403);
                return RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Untrusted, null, hostOrigin);

            default:
                throw new HostError("BAD_INPUT", 400);
        }
    }

    private HashSet<string> GetPublishedOriginsLocked(RemoteDaemonConfigRecord cfg)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void AddAddr(string? addr)
        {
            if (addr is null) return;
            var norm = RemoteDaemonPolicy.NormalizeHttpsOrigin("https://" + addr);
            if (norm is not null) set.Add(norm);
        }
        if (cfg.PublicUrl is not null)
        {
            var norm = RemoteDaemonPolicy.NormalizeHttpsOrigin(cfg.PublicUrl);
            if (norm is not null) set.Add(norm);
        }
        AddAddr(cfg.AdvertiseAddress);
        if (server is not null && RemoteDaemonPolicy.TryParseHostPort(cfg.ListenAddress, allowWildcard: true, out var lh, out _))
        {
            if (lh is not ("0.0.0.0" or "[::]" or "::"))
                AddAddr($"{lh}:{server.BoundPort}");
            else if (cfg.AdvertiseAddress is null)
                AddAddr($"127.0.0.1:{server.BoundPort}");
        }
        return set;
    }

    private string? GetPrimaryPublishedOriginLocked(RemoteDaemonConfigRecord cfg)
    {
        if (cfg.PublicUrl is not null) return RemoteDaemonPolicy.NormalizeHttpsOrigin(cfg.PublicUrl);
        if (cfg.AdvertiseAddress is not null) return RemoteDaemonPolicy.NormalizeHttpsOrigin("https://" + cfg.AdvertiseAddress);
        return GetPublishedOriginsLocked(cfg).FirstOrDefault();
    }

    private string ResolveAdvertiseEndpoint(RemoteDaemonConfigRecord cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.AdvertiseAddress))
        {
            if (!RemoteDaemonPolicy.TryParseHostPort(cfg.AdvertiseAddress, allowWildcard: false, out var ah, out var ap))
                throw new HostError("BAD_INPUT", 400, "advertiseAddress 非法，不能使用 0.0.0.0。");
            return $"{ah}:{ap}";
        }
        if (!string.IsNullOrWhiteSpace(cfg.PublicUrl) &&
            Uri.TryCreate(cfg.PublicUrl, UriKind.Absolute, out var pubUri))
        {
            var h = pubUri.HostNameType == UriHostNameType.IPv6 && !pubUri.Host.StartsWith('[')
                ? $"[{pubUri.Host}]" : pubUri.Host.ToLowerInvariant();
            return $"{h}:{pubUri.Port}";
        }
        lock (sync)
        {
            if (server is null || !RemoteDaemonPolicy.TryParseHostPort(cfg.ListenAddress, allowWildcard: true, out var lh, out _))
                throw new HostError("BAD_INPUT", 400);
            if (lh is "0.0.0.0" or "[::]" or "::")
                throw new HostError("BAD_INPUT", 400, "监听 0.0.0.0 时必须显式指定 --advertise 地址，禁止把 0.0.0.0 写入配对链接。");
            return $"{lh}:{server.BoundPort}";
        }
    }

    private void CheckRateLimit(IPAddress? remoteIp, string? deviceId)
    {
        // Per-source limits go first: one noisy address or device must not use up the allowance of the rest.
        if (!string.IsNullOrEmpty(deviceId) && !deviceLimiter.TryAcquire("dev:" + deviceId))
            throw new HostError("RATE_LIMITED", 429);
        // Never trust X-Forwarded-For; apply direct-IP rate limit only when not behind TLS proxy.
        if (!store.Read().Config.BehindTlsProxy && remoteIp is not null &&
            !directIpLimiter.TryAcquire("ip:" + remoteIp))
            throw new HostError("RATE_LIMITED", 429);
        if (!globalLimiter.TryAcquire("global"))
            throw new HostError("RATE_LIMITED", 429);
    }

    private static string? ExtractBearerToken(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        var token = auth[7..].Trim();
        return token is { Length: 64 } && token.All(char.IsAsciiHexDigitLower) ? token : null;
    }

    private void ExpireSlotIfNeededLocked(ActivePairingSlot slot)
    {
        if (clock.GetUtcNow() >= slot.ExpiresAtUtc && !RemoteDaemonPolicy.IsPairingTerminal(slot.Model.State))
        {
            slot.Model = RemoteDaemonPolicy.PairingExpire(slot.Model);
            slot.ZeroSecrets();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        if (pairingSlot is not null) ExpireSlotIfNeededLocked(pairingSlot);
        foreach (var k in challenges.Where(p => p.Value.ExpiresAtUtc <= now || p.Value.Consumed).Select(p => p.Key).ToArray())
            challenges.Remove(k);
        foreach (var k in sessions.Where(p => p.Value.ExpiresAtUtc <= now).Select(p => p.Key).ToArray())
            sessions.Remove(k);
    }

    public async ValueTask DisposeAsync()
    {
        store.OnCircuitTripped -= HandleCircuitTripped;
        store.OnOperatorNotice -= HandleOperatorNotice;
        streamHub?.Dispose();
        using (await EnterLifecycleAsync(CancellationToken.None))
            await StopListenerAsync(revokeSessions: true, CancellationToken.None);
        identity.Dispose();
    }
}
