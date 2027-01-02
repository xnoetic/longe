using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Ports;

// D-88, D-90, R-1..R-14. Desktop Host adapters implementing the 6 decoupled Longe.Agent.Core ports
// over Longe.Agent's existing single-user local components with zero regression.

/// <summary>
/// Port 1 adapter: wraps desktop Host <see cref="IStorageGate"/> into <see cref="IStorageGatePort"/>.
/// </summary>
internal sealed class DesktopStorageGateAdapter(IStorageGate inner) : IStorageGatePort
{
    private readonly IStorageGate inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public StorageGateState State =>
        !inner.AllowsChange && !inner.AllowsRequest ? StorageGateState.Paused :
        !inner.AllowsAutomatic || !inner.AllowsChange ? StorageGateState.Degraded :
        StorageGateState.Open;

    public bool IsPaused => !inner.AllowsChange && !inner.AllowsRequest;

    public StorageGateDecision CheckWrite(string operation)
    {
        var allowed = string.Equals(operation, "submit_turn", StringComparison.Ordinal)
            ? inner.AllowsRequest
            : inner.AllowsChange;

        return allowed
            ? new StorageGateDecision(Allowed: true, State: State)
            : new StorageGateDecision(
                Allowed: false,
                State: State,
                ReasonCode: StorageRules.Code,
                Message: "本机存储闸门已暂停写入保护（Host R-26/R-27）。");
    }

    public bool ReportWriteFailure(Exception error, string domain) => inner.Report(error, domain);
}

/// <summary>
/// Port 2 adapter: wraps desktop <see cref="IDeviceSecret"/> (macOS Keychain / Linux Secret Service)
/// behind write-only blind <see cref="ISecretVaultPort"/> with buffer zeroization (R-8).
/// </summary>
internal sealed class DesktopSecretVaultAdapter(Func<SecretScope, IDeviceSecret> resolver) : ISecretVaultPort
{
    private readonly Func<SecretScope, IDeviceSecret> resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    private readonly ConcurrentDictionary<string, HashSet<string>> trackedSlots = new(StringComparer.Ordinal);
    private readonly object trackLock = new();

    private static string ScopePrefix(string tenantId, string accountId) => $"{tenantId}\0{accountId}";

    public Task SetSecretAsync(SecretScope scope, ReadOnlyMemory<byte> secretUtf8, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        var buffer = secretUtf8.ToArray();
        try
        {
            var deviceSecret = resolver(scope);
            deviceSecret.Save(buffer);
            lock (trackLock)
            {
                var key = ScopePrefix(scope.TenantId, scope.AccountId);
                if (!trackedSlots.TryGetValue(key, out var slots))
                    trackedSlots[key] = slots = new HashSet<string>(StringComparer.Ordinal);
                slots.Add(scope.Slot);
            }
            return Task.CompletedTask;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public Task DeleteSecretAsync(SecretScope scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        resolver(scope).Clear();
        lock (trackLock)
        {
            if (trackedSlots.TryGetValue(ScopePrefix(scope.TenantId, scope.AccountId), out var slots))
                slots.Remove(scope.Slot);
        }
        return Task.CompletedTask;
    }

    public Task DeleteScopeAsync(string tenantId, string accountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string[] slotsToClear;
        var key = ScopePrefix(tenantId, accountId);
        lock (trackLock)
        {
            if (!trackedSlots.TryRemove(key, out var slots))
                return Task.CompletedTask;
            slotsToClear = [..slots];
        }

        foreach (var slot in slotsToClear)
            resolver(new SecretScope(tenantId, accountId, slot)).Clear();
        return Task.CompletedTask;
    }

    public Task<bool> HasSecretAsync(SecretScope scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope.Validate();
        var deviceSecret = resolver(scope);
        if (!deviceSecret.Available) return Task.FromResult(false);

        byte[]? bytes = null;
        try
        {
            bytes = deviceSecret.Resolve();
            return Task.FromResult(bytes.Length > 0);
        }
        catch (DeskError e) when (e.Code == "NO_CREDENTIAL")
        {
            return Task.FromResult(false);
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task<T> UseSecretAsync<T>(SecretScope scope, Func<string, Task<T>> blindAction, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(blindAction);
        scope.Validate();

        var bytes = resolver(scope).Resolve();
        try
        {
            var secret = Wire.Utf8.GetString(bytes);
            return await blindAction(secret).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

/// <summary>
/// Port 3 adapter: wraps desktop embedded <see cref="SkillCatalog"/> behind <see cref="ISkillSourcePort"/> (R-4, R-13, R-14).
/// </summary>
internal sealed class DesktopSkillSourceAdapter : ISkillSourcePort
{
    private readonly SkillCatalogSnapshot snapshot;

    internal DesktopSkillSourceAdapter(SkillCatalog catalog, long revision = 1)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var descriptors = catalog.Skills.Select(s => new SkillPackageDescriptor(
            Id: s.Id,
            Name: s.Label,
            Version: s.Version,
            Description: s.Description,
            TriggerMode: SkillTriggerMode.Manual,
            Content: s.Body,
            ContentSha256: CoreDigest.Sha256Hex(s.Body),
            ByteLength: CoreDigest.Utf8ByteCount(s.Body))).ToArray();

        snapshot = new SkillCatalogSnapshot(
            Revision: revision,
            Digest: catalog.Revision,
            Skills: descriptors);
    }

    public Task<SkillCatalogSnapshot> GetCatalogAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(snapshot);
    }

    public SkillSelectionValidationResult ValidateSelection(
        long submittedRevision,
        string? submittedDigest,
        IReadOnlyList<string> selectedSkillIds) =>
        SkillCatalogValidator.Validate(snapshot, submittedRevision, submittedDigest, selectedSkillIds);
}

/// <summary>
/// Port 4b desktop adapter: projects desktop project-diff cold review evidence while preserving
/// watermark checks and zero-history/zero-memory isolation (D-85, D-90 Q3).
/// </summary>
internal sealed class DesktopColdReviewPackageExtractor : IColdReviewPackageExtractor
{
    public ColdReviewMode Mode => ColdReviewMode.DesktopProjectDiff;

    public ColdReviewExtractionResult Extract(ColdReviewExtractionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var effectiveWatermark = request.SessionWatermark;
        foreach (var tool in request.CurrentTurnToolOutputs)
            effectiveWatermark = SensitivityPolicy.Raise(effectiveWatermark, tool.Sensitivity);

        if (!SensitivityPolicy.AllowsEgress(effectiveWatermark, request.ReviewerModelMaxSensitivity))
        {
            return new ColdReviewExtractionResult(
                Mode: Mode,
                ServerPackage: null,
                FormattedPrompt: string.Empty,
                BlockedByWatermark: true,
                BlockReason: $"桌面冷复核敏感水位 {effectiveWatermark} 超出目标复核模型上限 {request.ReviewerModelMaxSensitivity}。");
        }

        var sb = new StringBuilder();
        sb.AppendLine("## 原始目标与约束");
        sb.AppendLine(request.TurnQuestion);
        sb.AppendLine();
        sb.AppendLine("## 待复核改动与结论");
        sb.AppendLine(request.ConclusionUnderReview);
        foreach (var tool in request.CurrentTurnToolOutputs)
        {
            sb.AppendLine();
            sb.AppendLine($"### [{tool.ToolCallId}] {tool.ToolName}");
            sb.AppendLine("```");
            sb.AppendLine(tool.RawOutput);
            sb.AppendLine("```");
        }

        return new ColdReviewExtractionResult(
            Mode: Mode,
            ServerPackage: null,
            FormattedPrompt: sb.ToString().TrimEnd(),
            BlockedByWatermark: false);
    }
}

/// <summary>
/// Port 6 desktop adapter: maps every desktop <see cref="AgentDesk.Invoke"/> surface operation and
/// trust origin to explicit <see cref="OperationActorKind"/> + <see cref="AgentOperationKind"/> so
/// authorization is backed by <see cref="DefaultOperationWhitelistAuthorizer"/> instead of a raw boolean (D-88, R-1).
/// </summary>
internal static class DesktopOperationPolicy
{
    internal static bool TryMap(
        string operation,
        bool trusted,
        out OperationActorKind actor,
        out AgentOperationKind mappedOperation)
    {
        actor = trusted ? OperationActorKind.DesktopHostOnly : OperationActorKind.AccountDataPlane;

        AgentOperationKind? resolved = (trusted, operation) switch
        {
            // Sandboxed workbench app page operations -> AccountDataPlane owner whitelist.
            (false, "list") => AgentOperationKind.SessionList,
            (false, "reference") => AgentOperationKind.SessionRead,
            (false, "search") => AgentOperationKind.SessionSearch,
            (false, "find") => AgentOperationKind.SessionSearch,
            (false, "files") => AgentOperationKind.SessionRead,
            (false, "organize") => AgentOperationKind.SessionArchive,
            (false, "organization") => AgentOperationKind.SessionArchive,
            (false, "fork") => AgentOperationKind.SessionFork,
            (false, "create") => AgentOperationKind.SessionCreate,
            (false, "snapshot") => AgentOperationKind.SessionRead,
            (false, "skills") => AgentOperationKind.SessionRead,
            (false, "draft") => AgentOperationKind.SessionSaveDraft,
            (false, "attach") => AgentOperationKind.AttachmentUpload,
            (false, "detach") => AgentOperationKind.AttachmentErase,
            (false, "attachment") => AgentOperationKind.AttachmentRead,
            (false, "erase") => AgentOperationKind.AttachmentErase,
            (false, "lookup") => AgentOperationKind.SessionRead,
            (false, "submit" or "void" or "steer") => AgentOperationKind.SessionSubmitTurn,
            (false, "stop") => AgentOperationKind.SessionStop,
            (false, "answer") => AgentOperationKind.InterviewAnswer,
            (false, "output") => AgentOperationKind.SessionRead,
            (false, "compress") => AgentOperationKind.SessionSubmitTurn,
            (false, "reconcile") => AgentOperationKind.SessionRead,
            (false, "reattach") => AgentOperationKind.SessionRead,
            (false, "materialCard") => AgentOperationKind.SessionRead,
            (false, "resourceState") => AgentOperationKind.SessionRead,
            (false, "resourceWriteState") => AgentOperationKind.SessionRead,
            (false, "noteReferences") => AgentOperationKind.SessionRead,
            (false, "coldReviewStop") => AgentOperationKind.SessionStop,
            (false, "attributeDeviation") => AgentOperationKind.SessionSaveDraft,
            (false, "liupeiJob") => AgentOperationKind.SessionSaveDraft,
            (false, "triageColdReview") => AgentOperationKind.ColdReviewTrigger,
            (false, "memoryList") => AgentOperationKind.MemoryList,
            (false, "memorySave") => AgentOperationKind.MemoryWrite,
            (false, "memoryDelete") => AgentOperationKind.MemoryDelete,
            (false, "memoryMaintain") => AgentOperationKind.MemoryWrite,
            (false, "taskBoard") => AgentOperationKind.SessionSubmitTurn,
            (false, "leadState") => AgentOperationKind.SessionRead,
            (false, "legionState") => AgentOperationKind.SessionRead,
            (false, "externalAgUiList") => AgentOperationKind.SessionRead,

            // Trusted desktop Host shell operations -> DesktopHostOnly whitelist (host controls + owner approvals).
            (true, "resolveReference") => AgentOperationKind.SessionRead,
            (true, "preview") => AgentOperationKind.SessionRead,
            (true, "review") => AgentOperationKind.DecisionApproveOrReject,
            (true, "decide") => AgentOperationKind.DecisionApproveOrReject,
            (true, "coldReviewPreview") => AgentOperationKind.ColdReviewTrigger,
            (true, "coldReviewStart") => AgentOperationKind.ColdReviewTrigger,
            (true, "background" or "stopBackground") => AgentOperationKind.DesktopTerminalAccess,
            (true, "hostVerifyPreview") => AgentOperationKind.DesktopTerminalAccess,
            (true, "hostVerify") => AgentOperationKind.DesktopTerminalAccess,
            (true, "liupeiIrreversiblePreview") => AgentOperationKind.DecisionApproveOrReject,
            (true, "liupeiIrreversibleConfirm") => AgentOperationKind.DecisionApproveOrReject,
            (true, "leadConfigure") => AgentOperationKind.DecisionApproveOrReject,
            (true, "leadDispatch") => AgentOperationKind.DecisionApproveOrReject,
            (true, "leadStop") => AgentOperationKind.SessionStop,
            (true, "externalAgUiRegister") => AgentOperationKind.DesktopProviderLocalEdit,
            (true, "externalAgUiSend") => AgentOperationKind.DecisionApproveOrReject,
            (true, "externalAgUiStop") => AgentOperationKind.SessionStop,
            (true, "legionScan") => AgentOperationKind.SessionRead,
            (true, "legionConfirm") => AgentOperationKind.DecisionApproveOrReject,
            (true, "legionVerify") => AgentOperationKind.DesktopTerminalAccess,
            (true, "legionAdopt") => AgentOperationKind.DecisionApproveOrReject,
            (true, "normsCheckupPreview") => AgentOperationKind.ColdReviewTrigger,
            (true, "normsCheckupStart") => AgentOperationKind.ColdReviewTrigger,
            (true, "resourceProviders") => AgentOperationKind.SessionRead,
            (true, "resourceContainers") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "resourceGrant") => AgentOperationKind.DecisionApproveOrReject,
            (true, "resourceRevoke") => AgentOperationKind.DecisionApproveOrReject,
            (true, "resourceStatus") => AgentOperationKind.SessionRead,
            (true, "taskBoardAuth") => AgentOperationKind.DecisionApproveOrReject,
            (true, "resourceWriteProviders") => AgentOperationKind.SessionRead,
            (true, "resourceWriteContainers") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "resourceWriteGrant") => AgentOperationKind.DecisionApproveOrReject,
            (true, "resourceWriteRevoke") => AgentOperationKind.DecisionApproveOrReject,
            (true, "resourceWriteStatus") => AgentOperationKind.SessionRead,
            (true, "resourceWriteCard") => AgentOperationKind.SessionRead,
            (true, "resourceWriteDecide") => AgentOperationKind.DecisionApproveOrReject,
            (true, "resourceWriteReconcile") => AgentOperationKind.SessionRead,
            (true, "access") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "practice") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "picker") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "publication") => AgentOperationKind.SessionRead,
            (true, "project") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "worktreePreview") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "worktreeChoice") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "folder") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "material") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "artifact") => AgentOperationKind.SessionRead,
            (true, "select") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "grant") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "revoke") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "editor") => AgentOperationKind.DesktopProjectDirectoryGrant,
            (true, "webSettings") => AgentOperationKind.DesktopProviderLocalEdit,
            (true, "webSettingsChange") => AgentOperationKind.DesktopSecretLocalEdit,
            (true, "providers") => AgentOperationKind.DesktopProviderLocalEdit,
            (true, "provider") => AgentOperationKind.DesktopProviderLocalEdit,
            (true, "connection") => AgentOperationKind.DesktopProviderLocalEdit,
            (true, "credential") => AgentOperationKind.DesktopSecretLocalEdit,
            (true, "handoff") => AgentOperationKind.SelectLogicalModelAlias,
            (true, "route") => AgentOperationKind.SelectLogicalModelAlias,
            (true, "nod") => AgentOperationKind.SelectLogicalModelAlias,
            (true, "suggest") => AgentOperationKind.DesktopTerminalAccess,
            _ => null
        };

        if (resolved is null)
        {
            mappedOperation = default;
            return false;
        }

        mappedOperation = resolved.Value;
        return true;
    }

    /// <summary>
    /// M18 (D-141, Workbench R-73..R-75, #426): Explicit default-deny operation mapping for remote direct callers.
    /// Includes <c>void</c> in the remote whitelist; strictly excludes host-only verbs (picker, project, providers,
    /// credential, connection, webSettings, editor, background, suggest, etc.).
    /// </summary>
    internal static bool TryMapRemote(
        string operation,
        bool isOperator,
        out OperationActorKind actor,
        out AgentOperationKind mappedOperation)
    {
        actor = isOperator ? OperationActorKind.RemoteOperator : OperationActorKind.RemoteViewer;
        AgentOperationKind? resolved = operation switch
        {
            // Pure-read query allowlist (9 verbs)
            "list" => AgentOperationKind.SessionList,
            "snapshot" => AgentOperationKind.SessionRead,
            "lookup" => AgentOperationKind.SessionRead,
            "search" => AgentOperationKind.SessionSearch,
            "files" => AgentOperationKind.SessionRead,
            "attachment" => AgentOperationKind.AttachmentRead,
            "materialCard" => AgentOperationKind.SessionRead,
            "memoryList" => AgentOperationKind.MemoryList,
            "output" => AgentOperationKind.SessionRead,

            // Operator command allowlist (17 verbs + decide for #427)
            "create" => AgentOperationKind.SessionCreate,
            "fork" => AgentOperationKind.SessionFork,
            "organize" => AgentOperationKind.SessionArchive,
            "draft" => AgentOperationKind.SessionSaveDraft,
            "attach" => AgentOperationKind.AttachmentUpload,
            "detach" => AgentOperationKind.AttachmentErase,
            "erase" => AgentOperationKind.AttachmentErase,
            "submit" or "void" or "steer" => AgentOperationKind.SessionSubmitTurn,
            "stop" => AgentOperationKind.SessionStop,
            "answer" => AgentOperationKind.InterviewAnswer,
            "route" => AgentOperationKind.SelectLogicalModelAlias,
            "access" => AgentOperationKind.DecisionApproveOrReject,
            "compress" => AgentOperationKind.SessionSubmitTurn,
            "memorySave" => AgentOperationKind.MemoryWrite,
            "memoryDelete" => AgentOperationKind.MemoryDelete,
            "decide" => AgentOperationKind.DecisionApproveOrReject,
            _ => null
        };
        if (resolved is null)
        {
            mappedOperation = default;
            return false;
        }
        mappedOperation = resolved.Value;
        return true;
    }
}
