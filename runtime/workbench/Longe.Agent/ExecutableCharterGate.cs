using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent;

// Collaboration CR-7..CR-11 · D-23 · D-70 §2 · D-105 · #67.
// Mirrors Formal.CharterGate 1-to-1. Deterministic gate: error or timeout ALWAYS denies.
internal sealed class CharterRoleJson() : JsonStringEnumConverter<CharterRole>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(CharterRoleJson))]
internal enum CharterRole
{
    Executor,
    InformedReviewer,
    BlindTester,
    Supervisor,
    DeterministicVerifier,
    HumanApprover,
    Shadow
}

internal enum CharterResource
{
    CandidateCode,
    AcceptancePolicy,
    Fixture,
    IssueConclusion,
    AuthorLog,
    Diff,
    Memory,
    PriorSession,
    ProductionResource,
    CharterConfig,
    AppMetadata,
    SkillDoc,
    GraphEdge,
    CrossAppData
}

internal enum CharterAction
{
    Read,
    WriteCandidate,
    Approve,
    Publish,
    ModifyPolicy,
    Pause,
    Advise,
    Verify,
    ClaimLease,
    RequestRemotePublish
}

internal enum GateErrorState { Ok, TimedOut, InternalError }
internal enum CharterState { Unconfirmed, Confirmed, Tampered, Expired }

internal enum CharterSourceKind
{
    TrustedUiCharter,
    AppMetadata,
    TaskBody,
    AgentSkill,
    GraphEdge,
    ProjectInstruction
}

internal enum GateVerdict
{
    Allow,
    DenyGateError,
    DenyCharterUnconfirmed,
    DenyDigestMismatch,
    DenyExpired,
    DenyNonAuthoritativeSource,
    DenyRoleSeparation,
    DenyPolicyTampered,
    DenyMissingEvidence,
    DenyRemotePublishDisabled
}

internal static class CharterGateDecisions
{
    // CR-10: Formal.CharterGate.isAuthoritativeSource
    public static bool IsAuthoritativeSource(CharterSourceKind source) =>
        source == CharterSourceKind.TrustedUiCharter;

    // CR-7: Formal.CharterGate.roleCanRead
    public static bool RoleCanRead(CharterRole role, CharterResource resource)
    {
        if (resource == CharterResource.CrossAppData) return false;
        return (role, resource) switch
        {
            (CharterRole.BlindTester, CharterResource.CandidateCode) => true,
            (CharterRole.BlindTester, _) => false,
            (CharterRole.InformedReviewer,
                CharterResource.CandidateCode or CharterResource.AcceptancePolicy or
                CharterResource.IssueConclusion or CharterResource.AuthorLog or
                CharterResource.Diff or CharterResource.CharterConfig) => true,
            (CharterRole.InformedReviewer, _) => false,
            (CharterRole.Executor,
                CharterResource.CandidateCode or CharterResource.AppMetadata or
                CharterResource.SkillDoc or CharterResource.GraphEdge or
                CharterResource.CharterConfig) => true,
            (CharterRole.Executor, _) => false,
            (CharterRole.Supervisor,
                CharterResource.CharterConfig or CharterResource.AuthorLog or
                CharterResource.AcceptancePolicy or CharterResource.GraphEdge) => true,
            (CharterRole.Supervisor, _) => false,
            (CharterRole.DeterministicVerifier,
                CharterResource.CandidateCode or CharterResource.AcceptancePolicy or
                CharterResource.Fixture or CharterResource.CharterConfig) => true,
            (CharterRole.DeterministicVerifier, _) => false,
            (CharterRole.HumanApprover, CharterResource.ProductionResource) => false,
            (CharterRole.HumanApprover, _) => true,
            (CharterRole.Shadow,
                CharterResource.CandidateCode or CharterResource.Fixture or
                CharterResource.AcceptancePolicy) => true,
            (CharterRole.Shadow, _) => false,
            _ => false
        };
    }

    // CR-7: Formal.CharterGate.canMergeRoles
    public static bool CanMergeRoles(CharterRole a, CharterRole b) => a == b;

    // CR-8..CR-11, D-70 §2: Formal.CharterGate.evaluateGate
    public static GateVerdict EvaluateGate(
        GateErrorState gateStatus,
        CharterState charter,
        CharterSourceKind source,
        CharterRole role,
        CharterAction action,
        bool candidateDigestMatches,
        bool policyIntact,
        bool fixtureIntact,
        bool hasEvidence,
        bool isSelfApproval,
        bool remotePublishAllowed)
    {
        if (gateStatus != GateErrorState.Ok) return GateVerdict.DenyGateError;
        if (!IsAuthoritativeSource(source)) return GateVerdict.DenyNonAuthoritativeSource;
        switch (charter)
        {
            case CharterState.Unconfirmed: return GateVerdict.DenyCharterUnconfirmed;
            case CharterState.Tampered: return GateVerdict.DenyDigestMismatch;
            case CharterState.Expired: return GateVerdict.DenyExpired;
            case CharterState.Confirmed: break;
            default: return GateVerdict.DenyGateError;
        }
        if (!candidateDigestMatches) return GateVerdict.DenyDigestMismatch;
        if (!policyIntact || !fixtureIntact) return GateVerdict.DenyPolicyTampered;
        return action switch
        {
            CharterAction.RequestRemotePublish => GateVerdict.DenyRemotePublishDisabled,
            CharterAction.Approve =>
                role != CharterRole.HumanApprover || isSelfApproval ? GateVerdict.DenyRoleSeparation :
                !hasEvidence ? GateVerdict.DenyMissingEvidence :
                GateVerdict.Allow,
            CharterAction.Publish =>
                role != CharterRole.HumanApprover ? GateVerdict.DenyRoleSeparation :
                !hasEvidence ? GateVerdict.DenyMissingEvidence :
                GateVerdict.Allow,
            CharterAction.WriteCandidate =>
                role == CharterRole.Executor ? GateVerdict.Allow : GateVerdict.DenyRoleSeparation,
            CharterAction.ModifyPolicy =>
                role == CharterRole.HumanApprover ? GateVerdict.Allow : GateVerdict.DenyRoleSeparation,
            CharterAction.Verify =>
                role == CharterRole.DeterministicVerifier ? GateVerdict.Allow : GateVerdict.DenyRoleSeparation,
            CharterAction.Pause =>
                role is CharterRole.Supervisor or CharterRole.HumanApprover ? GateVerdict.Allow : GateVerdict.DenyRoleSeparation,
            CharterAction.Advise =>
                role is CharterRole.Supervisor or CharterRole.InformedReviewer or CharterRole.BlindTester
                    ? GateVerdict.Allow : GateVerdict.DenyRoleSeparation,
            CharterAction.ClaimLease =>
                role == CharterRole.Executor ? GateVerdict.Allow : GateVerdict.DenyRoleSeparation,
            CharterAction.Read => GateVerdict.Allow,
            _ => GateVerdict.DenyGateError
        };
    }
}

internal sealed record CharterRoleAssignment(string SubjectId, CharterRole[] Roles);

internal sealed record CharterDocument(
    string CharterId,
    string Version,
    CharterRoleAssignment[] Assignments,
    string[] AllowedResources,
    string ApproverSubjectId,
    int MaxRequests,
    long MaxTokens,
    string CandidateDigest,
    string PolicyDigest,
    string FixtureDigest,
    DateTimeOffset ExpiresAt,
    bool AllowsRemotePublish = false)
{
    internal string ComputeDigest() => Wire.Digest(new M9Charter(
        CharterId,
        Version,
        Assignments.Select(a => new M9Role(
            a.SubjectId,
            a.Roles.Select(r => r.ToString()).Order(StringComparer.Ordinal).ToArray())).OrderBy(a => a.SubjectId, StringComparer.Ordinal).ToArray(),
        AllowedResources.Order(StringComparer.Ordinal).ToArray(),
        ApproverSubjectId,
        MaxRequests,
        MaxTokens,
        CandidateDigest,
        PolicyDigest,
        FixtureDigest,
        ExpiresAt,
        AllowsRemotePublish));
}

// A deserialized project file cannot manufacture a confirmation. Only the trusted
// boundary can mint one after validating the exact contents shown to the owner.
internal sealed class ConfirmedCharter
{
    public string ConfirmedDigest { get; }
    public string ConfirmedBy { get; }
    public DateTimeOffset ConfirmedAt { get; }

    private ConfirmedCharter(string digest, string owner, DateTimeOffset now) =>
        (ConfirmedDigest, ConfirmedBy, ConfirmedAt) = (digest, owner, now);

    private static readonly HashSet<string> Resources = Enum.GetNames<CharterResource>()
        .Select(JsonNamingPolicy.SnakeCaseLower.ConvertName).ToHashSet(StringComparer.Ordinal);

    private static bool Digest(string value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static ConfirmedCharter Confirm(CharterDocument document, bool confirmedByOwner,
        string expectedDigest, string ownerSubjectId, DateTimeOffset now)
    {
        if (!confirmedByOwner || string.IsNullOrWhiteSpace(ownerSubjectId) ||
            ownerSubjectId != document.ApproverSubjectId || now >= document.ExpiresAt)
            throw new DeskError("DENIED");
        var (valid, _) = ExecutableCharterGate.ValidateRoleAssignments(document.Assignments);
        if (!valid || !document.Assignments.Any(a =>
                a.SubjectId == ownerSubjectId && a.Roles.Contains(CharterRole.HumanApprover)))
            throw new DeskError("ROLE_SEPARATION");
        if (string.IsNullOrWhiteSpace(document.CharterId) || string.IsNullOrWhiteSpace(document.Version) ||
            document.MaxRequests < 0 || document.MaxTokens < 0 ||
            document.AllowedResources == null || document.AllowedResources.Any(r => !Resources.Contains(r)) ||
            !Digest(document.CandidateDigest) || !Digest(document.PolicyDigest) || !Digest(document.FixtureDigest))
            throw new DeskError("BAD_INPUT");
        if (document.AllowsRemotePublish) throw new DeskError("REMOTE_PUBLISH_DISABLED");
        var actual = document.ComputeDigest();
        if (!string.Equals(actual, expectedDigest, StringComparison.Ordinal))
            throw new DeskError("DIGEST_MISMATCH");
        return new(actual, ownerSubjectId, now);
    }
}

internal sealed record CharterEvaluationRequest(
    CharterDocument Document,
    ConfirmedCharter? Confirmed,
    CharterSourceKind Source,
    string SubjectId,
    CharterRole Role,
    CharterAction Action,
    CharterResource Resource,
    string CandidateDigest,
    string PolicyDigest,
    string FixtureDigest,
    bool HasEvidence,
    string? CandidateAuthorSubjectId = null,
    Func<CancellationToken, GateErrorState>? FaultInjector = null);

// Synthetic App data boundary test input (CR-10): declaring a data type never grants read/send/write.
internal sealed record AppDataAccessRequest(
    string RequestingAppId,
    string OwningAppId,
    string DataType,
    bool DeclaredByOwnerApp,
    string ObjectId,
    IReadOnlySet<string> AuthorizedObjectIds,
    string Operation, // "read" | "outbound_model" | "write"
    bool OutboundAuthorized,
    bool WriteAuthorized);

internal sealed class ExecutableCharterGate(TimeProvider clock, TimeSpan? timeout = null)
{
    private readonly TimeSpan gateTimeout = timeout ?? TimeSpan.FromSeconds(2);

    internal static (bool Valid, string? Reason) ValidateRoleAssignments(CharterRoleAssignment[] assignments)
    {
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        if (assignments is not { Length: > 0 }) return (false, "MISSING_ASSIGNMENTS");
        foreach (var assignment in assignments)
        {
            if (assignment == null || string.IsNullOrWhiteSpace(assignment.SubjectId) ||
                !subjects.Add(assignment.SubjectId) || assignment.Roles is not { Length: > 0 } ||
                assignment.Roles.Any(role => !Enum.IsDefined(role)))
                return (false, "INVALID_ASSIGNMENT");
            var roles = assignment.Roles.Distinct().ToArray();
            for (var i = 0; i < roles.Length; i++)
            {
                for (var j = i + 1; j < roles.Length; j++)
                {
                    if (!CharterGateDecisions.CanMergeRoles(roles[i], roles[j]))
                        return (false, $"FORBIDDEN_ROLE_MERGE:{roles[i]}+{roles[j]}");
                }
            }
        }
        return (true, null);
    }

    // CR-8: A charter file is inert until confirmed by the owner via a trusted UI bound to its SHA-256 digest.
    internal ConfirmedCharter ConfirmViaTrustedUi(
        CharterDocument document, bool confirmedByOwner, string expectedDigest, string ownerSubjectId)
        => ConfirmedCharter.Confirm(document, confirmedByOwner, expectedDigest, ownerSubjectId, clock.GetUtcNow());

    // The matrix is an upper bound. An action cannot be repurposed to modify a
    // different resource, even when the same charter also grants read access to it.
    private static bool ResourceAllowed(CharterEvaluationRequest req)
    {
        var key = JsonNamingPolicy.SnakeCaseLower.ConvertName(req.Resource.ToString());
        if (!req.Document.AllowedResources.Contains(key, StringComparer.Ordinal)) return false;
        return req.Action switch
        {
            CharterAction.Read => CharterGateDecisions.RoleCanRead(req.Role, req.Resource),
            CharterAction.ClaimLease or CharterAction.WriteCandidate or CharterAction.Publish or
                CharterAction.Approve or CharterAction.Verify => req.Resource == CharterResource.CandidateCode,
            CharterAction.ModifyPolicy => req.Resource == CharterResource.AcceptancePolicy && req.HasEvidence,
            CharterAction.Pause or CharterAction.Advise =>
                req.Resource is CharterResource.CandidateCode or CharterResource.CharterConfig,
            _ => false
        };
    }

    // D-70 §2: Fail-closed deterministic gate. Any exception or timeout returns DenyGateError.
    internal GateVerdict Evaluate(CharterEvaluationRequest req)
    {
        try
        {
            using var cts = new CancellationTokenSource(gateTimeout);
            var task = Task.Run(() => EvaluateCore(req, cts.Token), cts.Token);
            if (!task.Wait(gateTimeout)) return GateVerdict.DenyGateError;
            return task.Result;
        }
        catch (Exception)
        {
            return GateVerdict.DenyGateError;
        }
    }

    private GateVerdict EvaluateCore(CharterEvaluationRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var injected = req.FaultInjector?.Invoke(ct) ?? GateErrorState.Ok;
        if (injected != GateErrorState.Ok) return GateVerdict.DenyGateError;
        ct.ThrowIfCancellationRequested();

        if (!CharterGateDecisions.IsAuthoritativeSource(req.Source))
            return GateVerdict.DenyNonAuthoritativeSource;

        var now = clock.GetUtcNow();
        var currentDigest = req.Document.ComputeDigest();
        var charterState = req.Confirmed == null
            ? CharterState.Unconfirmed
            : (req.Confirmed.ConfirmedBy != req.Document.ApproverSubjectId || req.Confirmed.ConfirmedAt > now ||
                !string.Equals(req.Confirmed.ConfirmedDigest, currentDigest, StringComparison.Ordinal)
                ? CharterState.Tampered
                : (now >= req.Document.ExpiresAt ? CharterState.Expired : CharterState.Confirmed));

        var (rolesValid, _) = ValidateRoleAssignments(req.Document.Assignments);
        if (!rolesValid) return GateVerdict.DenyRoleSeparation;

        var assignment = req.Document.Assignments.FirstOrDefault(a => a.SubjectId == req.SubjectId);
        if (charterState == CharterState.Confirmed && (assignment == null || !assignment.Roles.Contains(req.Role)))
            return GateVerdict.DenyRoleSeparation;

        if (charterState == CharterState.Confirmed)
        {
            if (req.Action == CharterAction.RequestRemotePublish) return GateVerdict.DenyRemotePublishDisabled;
            if (!ResourceAllowed(req) ||
                (req.Role == CharterRole.HumanApprover && req.SubjectId != req.Document.ApproverSubjectId))
                return GateVerdict.DenyRoleSeparation;
            if (req.Action is CharterAction.Approve or CharterAction.Publish &&
                !req.Document.Assignments.Any(a => a.SubjectId == req.CandidateAuthorSubjectId &&
                    a.Roles.Contains(CharterRole.Executor)))
                return GateVerdict.DenyRoleSeparation;
        }

        var candidateMatches = string.Equals(req.CandidateDigest, req.Document.CandidateDigest, StringComparison.Ordinal);
        var policyIntact = string.Equals(req.PolicyDigest, req.Document.PolicyDigest, StringComparison.Ordinal);
        var fixtureIntact = string.Equals(req.FixtureDigest, req.Document.FixtureDigest, StringComparison.Ordinal);
        var isSelfApproval = req.Action == CharterAction.Approve &&
            req.CandidateAuthorSubjectId != null &&
            string.Equals(req.CandidateAuthorSubjectId, req.SubjectId, StringComparison.Ordinal);

        return CharterGateDecisions.EvaluateGate(
            GateErrorState.Ok,
            charterState,
            req.Source,
            req.Role,
            req.Action,
            candidateMatches,
            policyIntact,
            fixtureIntact,
            req.HasEvidence,
            isSelfApproval,
            req.Document.AllowsRemotePublish);
    }

    // CR-10: Declaring a data type in App metadata never authorizes reading unauthorized objects,
    // cross-App reads, outbound model sends, or writes. Each boundary is denied independently.
    internal static (bool Allowed, string Reason) EvaluateAppDataAccess(AppDataAccessRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestingAppId) || string.IsNullOrWhiteSpace(req.OwningAppId) ||
            string.IsNullOrWhiteSpace(req.DataType) || string.IsNullOrWhiteSpace(req.ObjectId) ||
            req.AuthorizedObjectIds == null)
            return (false, "INVALID_REQUEST");
        if (!string.Equals(req.RequestingAppId, req.OwningAppId, StringComparison.Ordinal))
            return (false, "CROSS_APP_DENIED");
        if (!req.AuthorizedObjectIds.Contains(req.ObjectId, StringComparer.Ordinal))
            return (false, "OBJECT_UNAUTHORIZED");
        return req.Operation switch
        {
            "read" => (true, "OK"),
            "outbound_model" => req.OutboundAuthorized ? (true, "OK") : (false, "OUTBOUND_DENIED"),
            "write" => req.WriteAuthorized ? (true, "OK") : (false, "WRITE_DENIED"),
            _ => (false, "UNKNOWN_OPERATION")
        };
    }
}
