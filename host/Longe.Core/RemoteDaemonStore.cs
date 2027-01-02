using System.Security.Cryptography;

namespace Longe.Core;

/// <summary>R-105, R-107 (D-141). Host long-term public identity stored in host-identity-v1.json (0600); private key lives in IDeviceSecret.</summary>
public sealed record RemoteHostIdentityRecord(
    string HostId,
    string HostName,
    string PublicKeySpkiBase64,
    string Fingerprint,
    DateTimeOffset CreatedAtUtc);

/// <summary>R-105 (D-141). Persisted daemon listener configuration.</summary>
public sealed record RemoteDaemonConfigRecord(
    bool Enabled,
    string HostName,
    string ListenAddress,
    string? AdvertiseAddress,
    string? PublicUrl,
    bool BehindTlsProxy,
    bool BrowserUntrustedEnabled,
    string? TlsCertPath,
    string? TlsKeyPath)
{
    public static RemoteDaemonConfigRecord Default => new(
        Enabled: false,
        HostName: SanitizeHostName(Environment.MachineName),
        ListenAddress: "127.0.0.1:" + RemoteDaemonPolicy.DefaultPort,
        AdvertiseAddress: null,
        PublicUrl: null,
        BehindTlsProxy: false,
        BrowserUntrustedEnabled: true,
        TlsCertPath: null,
        TlsKeyPath: null);

    public static string SanitizeHostName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Longe Host";
        var cleaned = new string(name.Trim().Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return cleaned.Length > 0 ? cleaned : "Longe Host";
    }
}

/// <summary>R-107 (D-141). Persistent paired device entry in remote-devices-v2.json (tombstones never physically deleted).</summary>
public sealed record RemoteDaemonDeviceRecord(
    string DeviceId,
    string DeviceName,
    string PublicKeySpkiBase64,
    string PublicKeyFingerprint,
    string Role,
    string[]? AllowedWorkspaces,
    string? MaxMode,
    string TlsMode,
    long Generation,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastActiveUtc,
    string State,
    DateTimeOffset? RevokedAtUtc = null,
    string? RevokeReason = null,
    bool EverHadFullMaxMode = false)
{
    public RemoteDaemonAccessMode EffectiveMaxMode =>
        RemoteDaemonPolicy.NormalizeCap(RemoteDaemonPolicy.ParseOptionalAccessMode(MaxMode));

    public RemoteDeviceRole ParsedRole =>
        RemoteDaemonPolicy.ParseRole(Role) ?? RemoteDeviceRole.Viewer;

    public RemoteTlsMode ParsedTlsMode =>
        RemoteDaemonPolicy.ParseTlsMode(TlsMode) ?? RemoteTlsMode.Pinned;

    public RemoteDeviceLedgerState ParsedState =>
        RemoteDaemonPolicy.ParseLedgerState(State) ?? RemoteDeviceLedgerState.Revoked;

    public bool HasEverHadFull =>
        EverHadFullMaxMode || string.Equals(MaxMode, "full", StringComparison.Ordinal);

    public RemoteDaemonDeviceModel ToPolicyModel(bool workspaceAllowed = true) => new(
        DeviceId,
        Generation,
        ParsedRole,
        RemoteDaemonPolicy.ParseOptionalAccessMode(MaxMode),
        workspaceAllowed,
        ParsedState);
}

/// <summary>R-107 (D-141). On-disk ledger root stored atomically at remote-devices-v2.json (0600).</summary>
public sealed record RemoteDaemonLedgerState(
    long SchemaVersion,
    RemoteDaemonConfigRecord Config,
    long EmergencyGeneration,
    RemoteDaemonDeviceRecord[] Devices)
{
    public static RemoteDaemonLedgerState Default => new(2, RemoteDaemonConfigRecord.Default, 0, []);
}

/// <summary>R-107 / Spec 5.2. Non-blocking local &amp; online-operator audit notice (device connect/pair/widen/revoke/compromised).</summary>
public sealed record RemoteDaemonNotice(
    string Id,
    string Kind,
    string DeviceId,
    string DeviceName,
    string Role,
    string MaxMode,
    DateTimeOffset AtUtc,
    string? Detail = null)
{
    /// <summary>The sentence every surface shows: local settings, the command line and other connected devices.</summary>
    public string Message
    {
        get
        {
            var permission = $"{(Role == "viewer" ? "查看者" : "操作者")}，上限「{MaxMode switch
            {
                "plan" => "只做计划", "ask" => "逐次确认", "acceptEdits" => "允许编辑", "full" => "完全访问", _ => MaxMode
            }}」";
            var text = Kind switch
            {
                "devicePaired" => $"设备「{DeviceName}」已配对（{permission}）",
                "deviceConnected" => $"设备「{DeviceName}」已连接（{permission}）",
                "deviceRevoked" => $"设备「{DeviceName}」已被吊销",
                "devicePermissionWidened" or "deviceMaxModeWidened" => $"设备「{DeviceName}」的权限已放宽（现为{permission}）",
                "compromisedReset" => "已完成失窃处理",
                _ => $"设备「{DeviceName}」有新的变动"
            };
            return Detail is null ? text + "。" : $"{text}：{Detail.TrimEnd('。')}。";
        }
    }
}

public sealed record RemoteDaemonConfigPatch(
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

/// <summary>
/// R-105..R-107 (D-141, #425). Thread-safe profile-backed atomic ledger for M18 personal remote daemon.
/// Preserves remote-access-v1.json (read-only tombstone import on first boot), supports disable without
/// revoking devices, tracks everHadFullMaxMode for compromised follow-up revocation, and trips an immediate
/// in-memory circuit breaker on STORAGE_PAUSED.
/// </summary>
public sealed class RemoteDaemonStore
{
    public const string FileName = "remote-devices-v2.json";
    public const string HostIdentityFileName = "host-identity-v1.json";
    public const int MaxDevices = 256;
    private const int MaxNotices = 64;
    private static readonly TimeSpan ConnectNoticeDedupeWindow = TimeSpan.FromSeconds(60);

    private readonly string home;
    private readonly TimeProvider clock;
    private readonly StorageHealth? storage;
    private readonly Lock sync = new();
    private readonly List<RemoteDaemonNotice> notices = [];
    private readonly Dictionary<string, DateTimeOffset> lastConnectNoticeUtc = new(StringComparer.Ordinal);
    private RemoteDaemonLedgerState state;
    private bool unavailable;

    public event Action? OnCircuitTripped;
    public event Action<RemoteDaemonNotice>? OnOperatorNotice;

    public RemoteDaemonStore(string home, TimeProvider? clock = null, StorageHealth? storage = null)
    {
        this.home = home;
        this.clock = clock ?? TimeProvider.System;
        this.storage = storage;
        state = LoadInitial();
    }

    public string Home => home;

    public bool IsCircuitOpen
    {
        get { lock (sync) return unavailable; }
    }

    private RemoteDaemonLedgerState LoadInitial()
    {
        try
        {
            var v2Path = Path.Combine(home, FileName);
            if (File.Exists(v2Path))
            {
                var saved = DevelopmentProfile.Load<RemoteDaemonLedgerState>(home, FileName, 2 * 1024 * 1024);
                ValidateLedger(saved);
                return saved;
            }

            // Read-only import of revoked tombstones/generations from remote-access-v1.json (never modifies v1).
            var v1Path = Path.Combine(home, RemoteAccessStore.FileName);
            if (File.Exists(v1Path))
            {
                try
                {
                    var v1 = DevelopmentProfile.Load<RemoteAccessState>(home, RemoteAccessStore.FileName, 1024 * 1024);
                    var migrated = v1.Devices
                        .Where(d => d != null && d.Revoked && ValidName(d.DeviceId) && ValidName(d.DeviceName))
                        .Select(d => new RemoteDaemonDeviceRecord(
                            DeviceId: d.DeviceId,
                            DeviceName: d.DeviceName,
                            PublicKeySpkiBase64: "",
                            PublicKeyFingerprint: d.PublicKeyFingerprint,
                            Role: "viewer",
                            AllowedWorkspaces: null,
                            MaxMode: "ask",
                            TlsMode: "pinned",
                            Generation: Math.Max(1, d.Generation),
                            PairedAtUtc: d.LastActiveUtc,
                            LastActiveUtc: d.LastActiveUtc,
                            State: "Revoked",
                            RevokedAtUtc: d.LastActiveUtc,
                            RevokeReason: "OwnerRevoked",
                            EverHadFullMaxMode: false))
                        .ToArray();
                    return RemoteDaemonLedgerState.Default with
                    {
                        EmergencyGeneration = Math.Max(0, v1.EmergencyGeneration),
                        Devices = migrated
                    };
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or HostError)
                {
                    // Corrupted v1 must not break fresh v2 bootstrap; keep fail-closed defaults.
                }
            }

            return RemoteDaemonLedgerState.Default;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or HostError)
        {
            // Never overwrite a damaged v2 ledger and lose revocations.
            unavailable = true;
            return RemoteDaemonLedgerState.Default;
        }
    }

    private static void ValidateLedger(RemoteDaemonLedgerState saved)
    {
        if (saved.SchemaVersion != 2 || saved.Config is null || saved.Devices is null ||
            saved.Devices.Length > MaxDevices || saved.EmergencyGeneration is < 0 or long.MaxValue)
            throw new InvalidDataException("Invalid remote-devices-v2 schema.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in saved.Devices)
        {
            if (d is null || !ValidName(d.DeviceId) || !ValidName(d.DeviceName) ||
                d.Generation is <= 0 or long.MaxValue ||
                RemoteDaemonPolicy.ParseRole(d.Role) is null ||
                RemoteDaemonPolicy.ParseTlsMode(d.TlsMode) is null ||
                RemoteDaemonPolicy.ParseLedgerState(d.State) is null ||
                !ids.Add(d.DeviceId))
                throw new InvalidDataException("Invalid device entry in remote-devices-v2.");
        }
    }

    public static bool ValidName(string? value) =>
        value is { Length: > 0 and <= 80 } && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.Format or
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator);

    private void PersistLocked(RemoteDaemonLedgerState next)
    {
        if (unavailable) throw new HostError("STORAGE_PAUSED", 503);
        bool Write()
        {
            DevelopmentProfile.Store(home, FileName, next);
            return true;
        }
        try
        {
            if (storage != null) storage.Save(Write);
            else Write();
            state = next;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HostError)
        {
            // Disk failure immediately trips in-memory circuit breaker and revokes live volatile access.
            state = next with
            {
                Config = next.Config with { Enabled = false },
                Devices = next.Devices.Select(d => d with
                {
                    State = "Revoked",
                    Generation = d.Generation + 1,
                    RevokedAtUtc = d.RevokedAtUtc ?? clock.GetUtcNow(),
                    RevokeReason = d.RevokeReason ?? "EmergencyDisconnect"
                }).ToArray()
            };
            unavailable = true;
            OnCircuitTripped?.Invoke();
            throw new HostError("STORAGE_PAUSED", 503);
        }
    }

    public RemoteDaemonLedgerState Read()
    {
        lock (sync) return state with { Devices = [.. state.Devices] };
    }

    public RemoteDaemonDeviceRecord? FindDevice(string deviceId)
    {
        lock (sync) return state.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
    }

    public bool IsDeviceLive(string deviceId, long sessionGen)
    {
        lock (sync)
        {
            if (unavailable || !state.Config.Enabled) return false;
            var d = state.Devices.FirstOrDefault(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal));
            return d is not null && d.ParsedState == RemoteDeviceLedgerState.Active && d.Generation == sessionGen;
        }
    }

    public RemoteDaemonDeviceModel[] SnapshotPolicyModels(Func<RemoteDaemonDeviceRecord, bool>? workspacePredicate = null)
    {
        lock (sync)
        {
            return state.Devices.Select(d => d.ToPolicyModel(workspacePredicate?.Invoke(d) ?? true)).ToArray();
        }
    }

    /// <summary>R-105 / Spec 3.4: disable ONLY disables listening and PRESERVES all paired devices.</summary>
    public RemoteDaemonLedgerState SetEnabled(bool enabled, RemoteDaemonConfigPatch? patch = null)
    {
        lock (sync)
        {
            var cfg = state.Config;
            if (patch != null)
            {
                var hostName = patch.HostName is not null ? RemoteDaemonConfigRecord.SanitizeHostName(patch.HostName) : cfg.HostName;
                var listen = patch.ListenAddress is not null ? patch.ListenAddress.Trim() : cfg.ListenAddress;
                var advertise = patch.ClearAdvertiseAddress ? null : (patch.AdvertiseAddress is not null ? patch.AdvertiseAddress.Trim() : cfg.AdvertiseAddress);
                var publicUrl = patch.ClearPublicUrl ? null : (patch.PublicUrl is not null ? patch.PublicUrl.Trim() : cfg.PublicUrl);
                var behindProxy = patch.BehindTlsProxy ?? cfg.BehindTlsProxy;
                var browserUntrusted = patch.BrowserUntrustedEnabled ?? cfg.BrowserUntrustedEnabled;
                var certPath = patch.ClearTlsFiles ? null : (patch.TlsCertPath ?? cfg.TlsCertPath);
                var keyPath = patch.ClearTlsFiles ? null : (patch.TlsKeyPath ?? cfg.TlsKeyPath);
                cfg = new RemoteDaemonConfigRecord(enabled, hostName, listen, advertise, publicUrl,
                    behindProxy, browserUntrusted, certPath, keyPath);
            }
            else
            {
                cfg = cfg with { Enabled = enabled };
            }

            ValidateConfig(cfg, enabled);
            var next = state with { Config = cfg };
            PersistLocked(next);
            return next with { Devices = [.. next.Devices] };
        }
    }

    public static void ValidateConfig(RemoteDaemonConfigRecord cfg, bool requireActiveChecks)
    {
        if (!RemoteDaemonPolicy.TryParseHostPort(cfg.ListenAddress, allowWildcard: true, out var listenHost, out _))
            throw new HostError("BAD_INPUT", 400, "Invalid listenAddress.");
        if (cfg.AdvertiseAddress is not null &&
            !RemoteDaemonPolicy.TryParseHostPort(cfg.AdvertiseAddress, allowWildcard: false, out _, out _))
            throw new HostError("BAD_INPUT", 400, "Invalid advertiseAddress (0.0.0.0 is forbidden).");
        if (cfg.PublicUrl is not null && RemoteDaemonPolicy.NormalizeHttpsOrigin(cfg.PublicUrl) is null)
            throw new HostError("BAD_INPUT", 400, "publicUrl must be an https:// origin.");
        if (cfg.BehindTlsProxy)
        {
            if (!RemoteDaemonPolicy.IsLoopbackHost(listenHost))
                throw new HostError("REMOTE_PROXY_NON_LOOPBACK", 400, "Behind-TLS-proxy mode requires a loopback listen address.");
            if (requireActiveChecks && string.IsNullOrEmpty(cfg.PublicUrl))
                throw new HostError("BAD_INPUT", 400, "Behind-TLS-proxy mode requires --public-url.");
        }
        if ((cfg.TlsCertPath is null) != (cfg.TlsKeyPath is null))
            throw new HostError("BAD_INPUT", 400, "Both tlsCertPath and tlsKeyPath must be provided together.");
        if (cfg.TlsCertPath is not null && requireActiveChecks && string.IsNullOrEmpty(cfg.PublicUrl))
            throw new HostError("BAD_INPUT", 400, "External TLS certificate requires --public-url.");
    }

    public RemoteDaemonDeviceRecord RegisterPairedDevice(
        string deviceName,
        string publicKeySpkiBase64,
        string publicKeyFingerprint,
        RemoteDeviceRole role,
        RemoteDaemonAccessMode maxMode,
        RemoteTlsMode tlsMode,
        string[]? allowedWorkspaces = null)
    {
        if (!ValidName(deviceName) || string.IsNullOrWhiteSpace(publicKeySpkiBase64) ||
            publicKeyFingerprint is not { Length: 64 } || !publicKeyFingerprint.All(char.IsAsciiHexDigitLower))
            throw new HostError("BAD_INPUT", 400);

        var normalizedCap = RemoteDaemonPolicy.NormalizeCap(maxMode);
        var sanitizedWs = NormalizeWorkspaces(allowedWorkspaces);

        RemoteDaemonDeviceRecord record;
        RemoteDaemonNotice notice;
        lock (sync)
        {
            if (unavailable || !state.Config.Enabled)
                throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            if (state.Devices.Length >= MaxDevices)
                throw new HostError("REMOTE_DEVICE_LIMIT", 409);

            var now = clock.GetUtcNow();
            var id = "dev-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            record = new RemoteDaemonDeviceRecord(
                DeviceId: id,
                DeviceName: deviceName.Trim(),
                PublicKeySpkiBase64: publicKeySpkiBase64,
                PublicKeyFingerprint: publicKeyFingerprint,
                Role: RemoteDaemonPolicy.FormatRole(role),
                AllowedWorkspaces: sanitizedWs,
                MaxMode: RemoteDaemonPolicy.FormatAccessMode(normalizedCap),
                TlsMode: RemoteDaemonPolicy.FormatTlsMode(tlsMode),
                Generation: 1,
                PairedAtUtc: now,
                LastActiveUtc: now,
                State: "Active",
                RevokedAtUtc: null,
                RevokeReason: null,
                EverHadFullMaxMode: normalizedCap == RemoteDaemonAccessMode.Full);

            PersistLocked(state with { Devices = [.. state.Devices, record] });
            notice = RecordNoticeLocked("devicePaired", record.DeviceId, record.DeviceName, record.Role,
                RemoteDaemonPolicy.FormatAccessMode(normalizedCap), now);
        }

        OnOperatorNotice?.Invoke(notice);
        return record;
    }

    public (RemoteDaemonDeviceRecord Updated, bool MaxModeWidened) UpdateDevice(
        string deviceId,
        RemoteDeviceRole? role = null,
        RemoteDaemonAccessMode? maxMode = null,
        string[]? allowedWorkspaces = null,
        bool replaceWorkspaces = false,
        bool confirmed = false)
    {
        // A list without the replace flag used to be dropped silently, leaving the old range in force.
        if (allowedWorkspaces is not null && !replaceWorkspaces) throw new HostError("BAD_INPUT", 400);
        RemoteDaemonDeviceRecord updated;
        bool widened;
        RemoteDaemonNotice? broadcast = null;

        lock (sync)
        {
            var idx = Array.FindIndex(state.Devices, d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (idx < 0) throw new HostError("NOT_FOUND", 404);
            var existing = state.Devices[idx];
            if (existing.ParsedState == RemoteDeviceLedgerState.Revoked)
                throw new HostError("REMOTE_DEVICE_REVOKED", 409);

            var nextRole = role ?? existing.ParsedRole;
            var prevCap = existing.EffectiveMaxMode;
            var nextCap = maxMode.HasValue ? RemoteDaemonPolicy.NormalizeCap(maxMode.Value) : prevCap;
            widened = RemoteDaemonPolicy.ModeRank(nextCap) > RemoteDaemonPolicy.ModeRank(prevCap);
            var nextWs = replaceWorkspaces ? NormalizeWorkspaces(allowedWorkspaces) : existing.AllowedWorkspaces;
            var roleWidened = existing.ParsedRole == RemoteDeviceRole.Viewer && nextRole == RemoteDeviceRole.Operator;
            var workspacesWidened = existing.AllowedWorkspaces is { } before &&
                (nextWs is null || nextWs.Except(before, StringComparer.Ordinal).Any());
            // Judged against the record held under this lock, so two racing edits cannot widen unconfirmed.
            if ((widened || roleWidened || workspacesWidened) && !confirmed)
                throw new HostError("DENIED", 403, "放宽设备角色、档位上限或项目范围须显式确认。");

            updated = existing with
            {
                Role = RemoteDaemonPolicy.FormatRole(nextRole),
                MaxMode = RemoteDaemonPolicy.FormatAccessMode(nextCap),
                AllowedWorkspaces = nextWs,
                Generation = existing.Generation + 1,
                EverHadFullMaxMode = existing.HasEverHadFull || nextCap == RemoteDaemonAccessMode.Full
            };

            var copy = state.Devices.ToArray();
            copy[idx] = updated;
            PersistLocked(state with { Devices = copy });

            if (roleWidened || workspacesWidened)
            {
                string[] changes =
                [
                    .. roleWidened ? ["角色由只读改为可操作"] : Array.Empty<string>(),
                    .. widened ? [$"上限从 {RemoteDaemonPolicy.FormatAccessMode(prevCap)} 放宽至 {updated.MaxMode}"] : Array.Empty<string>(),
                    .. workspacesWidened ? [nextWs is null ? "项目范围扩大为全部项目" : $"项目范围扩大为 {nextWs.Length} 个项目"] : Array.Empty<string>()
                ];
                broadcast = RecordNoticeLocked("devicePermissionWidened", updated.DeviceId, updated.DeviceName,
                    updated.Role, updated.MaxMode!, clock.GetUtcNow(), string.Join("；", changes));
            }
            else if (widened)
            {
                broadcast = RecordNoticeLocked("deviceMaxModeWidened", updated.DeviceId, updated.DeviceName,
                    updated.Role, updated.MaxMode!, clock.GetUtcNow(),
                    $"上限从 {RemoteDaemonPolicy.FormatAccessMode(prevCap)} 放宽至 {updated.MaxMode}");
            }
        }

        if (broadcast != null) OnOperatorNotice?.Invoke(broadcast);
        return (updated, widened);
    }

    /// <summary>R-107 / Spec 5.2: When revoking a device that ever held full maxMode, list active devices paired at or after it.</summary>
    public RemoteDaemonDeviceRecord[] GetFollowUpDevicesAfter(string deviceId)
    {
        lock (sync)
        {
            var target = state.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (target is null || !target.HasEverHadFull) return [];
            return state.Devices
                .Where(d => !string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal) &&
                            d.ParsedState == RemoteDeviceLedgerState.Active &&
                            d.PairedAtUtc >= target.PairedAtUtc)
                .OrderBy(d => d.PairedAtUtc)
                .ToArray();
        }
    }

    public (RemoteDaemonLedgerState State, string[] RevokedIds) RevokeDevice(string deviceId, string[]? alsoRevokeIds = null)
    {
        lock (sync)
        {
            var target = state.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (target is null) throw new HostError("NOT_FOUND", 404);
            if (target.ParsedState == RemoteDeviceLedgerState.Revoked)
                throw new HostError("REMOTE_DEVICE_REVOKED", 409);

            var revokeSet = new HashSet<string>(StringComparer.Ordinal) { deviceId };
            if (alsoRevokeIds != null)
            {
                foreach (var extra in alsoRevokeIds)
                    if (!string.IsNullOrWhiteSpace(extra)) revokeSet.Add(extra.Trim());
            }

            var now = clock.GetUtcNow();
            var revokedActual = new List<string>();
            var copy = state.Devices.Select(d =>
            {
                if (!revokeSet.Contains(d.DeviceId) || d.ParsedState == RemoteDeviceLedgerState.Revoked)
                    return d;
                revokedActual.Add(d.DeviceId);
                return d with
                {
                    State = "Revoked",
                    Generation = d.Generation + 1,
                    RevokedAtUtc = now,
                    RevokeReason = "OwnerRevoked"
                };
            }).ToArray();

            var next = state with { Devices = copy };
            PersistLocked(next);
            RecordNoticeLocked("deviceRevoked", target.DeviceId, target.DeviceName, target.Role,
                RemoteDaemonPolicy.FormatAccessMode(target.EffectiveMaxMode), now,
                revokedActual.Count > 1 ? $"一并吊销 {revokedActual.Count} 台设备" : null);
            return (next with { Devices = [.. next.Devices] }, revokedActual.ToArray());
        }
    }

    public (RemoteDaemonLedgerState State, string[] RevokedIds) EmergencyDisconnect()
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            var revokedIds = new List<string>();
            var copy = state.Devices.Select(d =>
            {
                if (d.ParsedState == RemoteDeviceLedgerState.Active) revokedIds.Add(d.DeviceId);
                return d with
                {
                    State = "Revoked",
                    Generation = d.Generation + 1,
                    RevokedAtUtc = d.RevokedAtUtc ?? now,
                    RevokeReason = d.RevokeReason ?? "EmergencyDisconnect"
                };
            }).ToArray();
            var next = state with
            {
                EmergencyGeneration = state.EmergencyGeneration + 1,
                Devices = copy
            };
            PersistLocked(next);
            return (next with { Devices = [.. next.Devices] }, revokedIds.ToArray());
        }
    }

    public void TouchDevice(string deviceId, long sessionGen)
    {
        lock (sync)
        {
            if (unavailable || !state.Config.Enabled) return;
            var idx = Array.FindIndex(state.Devices, d =>
                string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal) &&
                d.ParsedState == RemoteDeviceLedgerState.Active &&
                d.Generation == sessionGen);
            if (idx < 0) return;
            var now = clock.GetUtcNow();
            if (now - state.Devices[idx].LastActiveUtc < TimeSpan.FromSeconds(10)) return;
            var copy = state.Devices.ToArray();
            copy[idx] = copy[idx] with { LastActiveUtc = now };
            PersistLocked(state with { Devices = copy });
        }
    }

    public void RecordDeviceConnected(RemoteDaemonDeviceRecord device)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (lastConnectNoticeUtc.TryGetValue(device.DeviceId, out var prev) &&
                now - prev < ConnectNoticeDedupeWindow)
                return;
            lastConnectNoticeUtc[device.DeviceId] = now;
            RecordNoticeLocked("deviceConnected", device.DeviceId, device.DeviceName, device.Role,
                RemoteDaemonPolicy.FormatAccessMode(device.EffectiveMaxMode), now);
        }
    }

    public void RecordCompromisedReset(string newHostId, string newFingerprint)
    {
        lock (sync)
        {
            RecordNoticeLocked("compromisedReset", "", "本机守护", "operator", "ask", clock.GetUtcNow(),
                $"已吊销全部设备并更换主机身份（{newHostId} / {newFingerprint[..12]}）。此操作无法清除已植入系统的程序，请检查主机并到模型提供方处作废旧密钥。");
        }
    }

    public RemoteDaemonNotice[] RecentNotices()
    {
        lock (sync) return [.. notices];
    }

    public bool DismissNotice(string id)
    {
        lock (sync) return notices.RemoveAll(n => string.Equals(n.Id, id, StringComparison.Ordinal)) > 0;
    }

    private RemoteDaemonNotice RecordNoticeLocked(string kind, string deviceId, string deviceName,
        string role, string maxMode, DateTimeOffset atUtc, string? detail = null)
    {
        var notice = new RemoteDaemonNotice(
            "ntc-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
            kind, deviceId, deviceName, role, maxMode, atUtc, detail);
        notices.Add(notice);
        if (notices.Count > MaxNotices) notices.RemoveRange(0, notices.Count - MaxNotices);
        return notice;
    }

    /// <summary>null means every project. An explicit empty list is refused instead of silently meaning "all".</summary>
    internal static string[]? NormalizeWorkspaces(string[]? workspaces)
    {
        if (workspaces is null) return null;
        var clean = workspaces
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w => w.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return clean.Length == 0 ? throw new HostError("BAD_INPUT", 400) : clean;
    }
}
