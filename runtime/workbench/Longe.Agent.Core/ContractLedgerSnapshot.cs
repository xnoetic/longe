using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core;

// #64, R-5, R-10.
// Host-projected authoritative contract & unresolved ledger snapshot shared by:
// - intra-turn segmented checkpoints (TurnCheckpointRecord)
// - session compaction (ActiveWorkSnapshot / ActiveWorkCompactor).
// Handoff and external executor replay (R-59) receive the block inside that summary text.
// Mirrored 1-to-1 by Formal.HarnessProtocol.evaluateContractProjection & effectiveVerifyPass.

[JsonConverter(typeof(ContractProjectionVerdictJson))]
public enum ContractProjectionVerdict
{
    ProjectAuthoritative,
    ProjectEmpty,
    BlockedRevoked,
    BlockedEgress
}

public sealed class ContractProjectionVerdictJson()
    : JsonStringEnumConverter<ContractProjectionVerdict>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(ContractVerifyStatusJson))]
public enum ContractVerifyStatus
{
    Passed,
    Missing,
    Failed,
    Bypassed
}

public sealed class ContractVerifyStatusJson()
    : JsonStringEnumConverter<ContractVerifyStatus>(JsonNamingPolicy.CamelCase, false);

public sealed record ContractVerifyItem(
    string Command,
    ContractVerifyStatus Status,
    string? Detail = null);

public sealed record UnresolvedDefectAnchor(
    string Path,
    string LineOrSymbol,
    string Category,
    string Summary);

public sealed record ContractLedgerSnapshot(
    long CapturedAtSeq,
    string? BaseRevision = null,
    long? PlanSeq = null,
    ContractVerifyItem[]? VerifyCommands = null,
    string[]? UnverifiedModifiedFiles = null,
    string[]? OutOfScopeTouchedFiles = null,
    string[]? OpenOperations = null,
    UnresolvedDefectAnchor[]? UnresolvedDefects = null,
    SensitivityLevel Sensitivity = SensitivityLevel.Public)
{
    [JsonIgnore]
    public bool HasActiveContract => PlanSeq.HasValue || (VerifyCommands is { Length: > 0 });

    [JsonIgnore]
    public bool HasUnverifiedWrites =>
        (UnverifiedModifiedFiles is { Length: > 0 }) || (OutOfScopeTouchedFiles is { Length: > 0 });

    [JsonIgnore]
    public bool HasUnresolvedDefects =>
        (UnresolvedDefects is { Length: > 0 }) || (OpenOperations is { Length: > 0 });

    [JsonIgnore]
    public bool HasAnyState => HasActiveContract || HasUnverifiedWrites || HasUnresolvedDefects;
}

public static class ContractProjectionDecisions
{
    // #64: Formal.HarnessProtocol.evaluateContractProjection
    public static ContractProjectionVerdict EvaluateContractProjection(
        bool hasActiveContract,
        bool hasUnverifiedWrites,
        bool hasUnresolvedDefects,
        bool grantValid,
        bool egressAllowed,
        bool summarizerClaimedPass)
    {
        _ = summarizerClaimedPass;
        if (!grantValid) return ContractProjectionVerdict.BlockedRevoked;
        if (!egressAllowed) return ContractProjectionVerdict.BlockedEgress;
        if (hasActiveContract || hasUnverifiedWrites || hasUnresolvedDefects)
            return ContractProjectionVerdict.ProjectAuthoritative;
        return ContractProjectionVerdict.ProjectEmpty;
    }

    // #64: Formal.HarnessProtocol.effectiveVerifyPass
    // Model summarizer prose can NEVER turn a host-unverified check into a pass.
    public static bool EffectiveVerifyPass(bool hostVerified, bool summarizerClaimedPass)
    {
        _ = summarizerClaimedPass;
        return hostVerified;
    }
}

public static class ContractLedgerRenderer
{
    public const string Heading = "## Authoritative Contract & Unresolved Ledger (Host-Projected, Read-Only)";

    public const int DefaultMaxChars = 1600;
    private const int MaxItemsPerGroup = 10;
    private const string TruncationMark = "\n- （权威账本块按预算截断）";

    // Fence-safe sanitization (aligned with postmortem 005): collapse newlines and escape angle brackets
    // so arbitrary command/path/summary strings cannot escape XML/markdown fences or inject sibling headings.
    public static string Sanitize(string? text, int maxChars = 160)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxChars));
        var prevSpace = false;
        foreach (var rune in text.Trim().EnumerateRunes())
        {
            if (sb.Length >= maxChars) break;
            if (rune.Value is '\r' or '\n' or '\t' or ' ')
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (Rune.IsControl(rune)) continue;
            prevSpace = false;
            if (rune.Value == '<') sb.Append('‹');
            else if (rune.Value == '>') sb.Append('›');
            else sb.Append(rune);
        }
        var s = sb.ToString().TrimEnd();
        return text.Trim().Length > maxChars && s.Length > 0 ? s + "…" : s;
    }

    public static ContractLedgerSnapshot? FilterForBoundary(
        ContractLedgerSnapshot? snapshot,
        long redactedThroughSeq,
        long throughSeq)
    {
        if (snapshot is null) return null;
        if (snapshot.CapturedAtSeq <= redactedThroughSeq || snapshot.CapturedAtSeq > throughSeq)
            return null;
        return snapshot;
    }

    public static string RenderBlock(
        ContractLedgerSnapshot? snapshot,
        bool grantValid = true,
        bool egressAllowed = true,
        bool summarizerClaimedPass = false,
        int maxChars = DefaultMaxChars)
    {
        if (snapshot is null) return "";
        var verdict = ContractProjectionDecisions.EvaluateContractProjection(
            snapshot.HasActiveContract,
            snapshot.HasUnverifiedWrites,
            snapshot.HasUnresolvedDefects,
            grantValid,
            egressAllowed,
            summarizerClaimedPass);
        if (verdict != ContractProjectionVerdict.ProjectAuthoritative)
            return "";

        var lines = new List<string> { Heading };
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.BaseRevision))
            metaParts.Add($"base={Sanitize(snapshot.BaseRevision, 40)}");
        if (snapshot.PlanSeq is { } planSeq)
            metaParts.Add($"plan=#{planSeq}");
        if (metaParts.Count > 0)
            lines.Add($"- 契约基线：{string.Join(" · ", metaParts)}");

        // Open items come first. Neither the per-group cap nor the budget may hide them behind passed commands.
        var unresolved = (snapshot.VerifyCommands ?? []).Where(c => c.Status != ContractVerifyStatus.Passed)
            .OrderBy(c => c.Status switch
            {
                ContractVerifyStatus.Failed => 0,
                ContractVerifyStatus.Missing => 1,
                _ => 2
            }).ToArray();
        AppendCommands(unresolved, "条未通过的验证命令");

        if (snapshot.OutOfScopeTouchedFiles is { Length: > 0 } oos)
        {
            var listed = string.Join("、", oos.Take(MaxItemsPerGroup).Select(p => Sanitize(p, 96)));
            var extra = oos.Length > MaxItemsPerGroup ? $" 等 {oos.Length} 项" : "";
            lines.Add($"- 触碰不碰范围：{listed}{extra}");
        }

        if (snapshot.UnverifiedModifiedFiles is { Length: > 0 } unv)
        {
            var listed = string.Join("、", unv.Take(MaxItemsPerGroup).Select(p => Sanitize(p, 96)));
            var extra = unv.Length > MaxItemsPerGroup ? $" 等 {unv.Length} 项" : "";
            lines.Add($"- 已改未验文件：{listed}{extra}");
        }

        if (snapshot.OpenOperations is { Length: > 0 } ops)
        {
            var listed = string.Join("、", ops.Take(MaxItemsPerGroup).Select(o => Sanitize(o, 64)));
            var extra = ops.Length > MaxItemsPerGroup ? $" 等 {ops.Length} 项" : "";
            lines.Add($"- 待核对操作：{listed}{extra}");
        }

        if (snapshot.UnresolvedDefects is { Length: > 0 } defs)
        {
            foreach (var d in defs.Take(MaxItemsPerGroup))
            {
                lines.Add($"- 未消重错 [{Sanitize(d.Category, 32)}] {Sanitize(d.Path, 80)}:{Sanitize(d.LineOrSymbol, 32)} — {Sanitize(d.Summary, 100)}");
            }
            if (defs.Length > MaxItemsPerGroup)
                lines.Add($"- （另有 {defs.Length - MaxItemsPerGroup} 条未消重错省略）");
        }

        AppendCommands((snapshot.VerifyCommands ?? []).Where(c => c.Status == ContractVerifyStatus.Passed).ToArray(),
            "条已通过的验证命令");

        // The heading and the truncation mark always fit together, so a cut block never reads as complete.
        if (maxChars < Heading.Length + TruncationMark.Length) return "";
        var sb = new StringBuilder(lines[0]);
        for (var i = 1; i < lines.Count; i++)
        {
            var reserve = i == lines.Count - 1 ? 0 : TruncationMark.Length;
            if (sb.Length + 1 + lines[i].Length + reserve > maxChars)
            {
                sb.Append(TruncationMark);
                break;
            }
            sb.Append('\n').Append(lines[i]);
        }
        return sb.ToString();

        void AppendCommands(ContractVerifyItem[] items, string omittedUnit)
        {
            foreach (var item in items.Take(MaxItemsPerGroup))
            {
                var passed = ContractProjectionDecisions.EffectiveVerifyPass(
                    item.Status == ContractVerifyStatus.Passed, summarizerClaimedPass);
                var tag = item.Status switch
                {
                    ContractVerifyStatus.Passed when passed => "PASSED",
                    ContractVerifyStatus.Failed => "FAILED",
                    ContractVerifyStatus.Bypassed => "BYPASSED",
                    _ => "MISSING"
                };
                var detail = string.IsNullOrWhiteSpace(item.Detail) ? "" : $"（{Sanitize(item.Detail, 96)}）";
                lines.Add($"- 验证命令 [{tag}]：{Sanitize(item.Command, 140)}{detail}");
            }
            if (items.Length > MaxItemsPerGroup)
                lines.Add($"- （另有 {items.Length - MaxItemsPerGroup} {omittedUnit}省略）");
        }
    }
}
