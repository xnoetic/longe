using System.Text.RegularExpressions;
using Longe.LocalStorage;

namespace Longe.Agent;

// Workbench R-5, R-6, R-63, S-28 (#46).
[System.Text.Json.Serialization.JsonConverter(typeof(TransferProgressStateJson))]
public enum TransferProgressState
{
    NotStarted,
    Partial,
    Complete
}

internal sealed class TransferProgressStateJson() :
    System.Text.Json.Serialization.JsonStringEnumConverter<TransferProgressState>(System.Text.Json.JsonNamingPolicy.CamelCase, false);

internal sealed record TransferScopePayload(string Root, string Identity);
internal sealed record TransferBindingPayload(string Actor, string WorkspaceScope, string TaskId, string Operation,
    string Target, string RootIdentity, string Parent, string BaseVersion, string BeforeDigest, string AfterDigest);

public static class M3TransferRules
{
    public static TransferProgressState ComputeProgress(int approved, int total) =>
        total == 0 || approved == 0 ? TransferProgressState.NotStarted :
        approved < total ? TransferProgressState.Partial :
        TransferProgressState.Complete;

    public static string FormatProgressLabel(int approved, int total) => ComputeProgress(approved, total) switch
    {
        TransferProgressState.NotStarted => total == 0 ? "无候选" : $"未开始（0/{total}）",
        TransferProgressState.Partial => $"部分完成（{approved}/{total}）",
        _ => $"全部完成（{approved}/{total}）"
    };
}

public sealed record TransferPermissions(
    bool ReadLocal,
    bool SendToModel,
    bool WriteFiles = false,
    bool RunVerification = false);

public sealed record TransferCandidateInput(string Target, string Content, string[]? SourceCitations = null);

public sealed record TransferPreviewRequest(
    string WorkspaceRoot,
    string SemanticPackage,
    string[] Files,
    TransferCandidateInput[] Candidates,
    TransferPermissions Permissions,
    bool DiscoverInstructions = false,
    string? CurrentDir = null,
    string[]? ForeignWorkspaceMarkers = null,
    string? TaskId = null);

public sealed record TransferDiffRow(string Mark, string Text);

public sealed record TransferCandidateView(
    string CandidateId,
    string Target,
    bool Exists,
    string Format,
    string BaseVersion,
    string BeforeDigest,
    string AfterDigest,
    string Binding,
    string OriginalText,
    string CandidateText,
    string[] SourceCitations,
    TransferDiffRow[] DiffRows,
    string State,
    bool NeedsRecompute,
    string? ReceiptId,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record TransferApproveRequest(
    string TransferId,
    string[] CandidateIds,
    string ExpectedBinding,
    string ExpectedWorkspaceScope,
    string ExpectedTarget,
    string ExpectedBaseVersion,
    string ExpectedBeforeDigest,
    string ExpectedAfterDigest,
    bool WritePermission);

public sealed record TransferReceipt(
    string ReceiptId,
    string TransferId,
    string WorkspaceScope,
    string TaskId,
    string CandidateId,
    string Target,
    string BeforeDigest,
    string AfterDigest,
    string Format,
    string VerifiedDiskDigest,
    DateTimeOffset PublishedAt);

public sealed record TransferSessionView(
    string TransferId,
    string TaskId,
    string WorkspaceRoot,
    string WorkspaceScope,
    string SemanticPackage,
    string[] SelectedFiles,
    string[] SkippedLinks,
    string[] ReusedDecisionIds,
    string[] ExistingEquivalentRules,
    bool MeaningDefined,
    bool PlanAccepted,
    bool Revoked,
    bool Cancelled,
    TransferPermissions Permissions,
    TransferProgressState Progress,
    string ProgressLabel,
    int ApprovedCount,
    int TotalCount,
    int ReadCount,
    int WriteCount,
    int VerifyCount,
    TransferCandidateView[] Candidates,
    TransferReceipt[] Receipts);

/// <summary>
/// S-28 / R-5 / R-6 / R-63 (#46). Bridges the offline meeting-room exercise to a real project
/// workspace with D-24 link rules, separate permissions, practice-answer
/// anti-contamination, D-22 single UTF-8 document preservation, external drift protection
/// (v7 -> v8), partial completion reporting, revocation, and full P/Q workspace isolation.
/// </summary>
public sealed partial class M3TransferService
{
    private static readonly string[] PracticeForbiddenTokens =
    [
        "10 分钟",
        "10分钟",
        "会议室练习",
        "会议室规则",
        "生效决议 D-",
        "docs/turnaround.md",
        "空就能订"
    ];

    [GeneratedRegex(@"\bD-[0-9a-f]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SyntheticDecisionIdRegex();

    [GeneratedRegex(@"\bD-\d+\b", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectDecisionIdRegex();

    private sealed class CandidateSlot
    {
        public required string CandidateId { get; init; }
        public required string Target { get; init; }
        public required ProjectFile File { get; set; }
        public required DocumentBytes Bytes { get; set; }
        public required string Binding { get; set; }
        public required string[] SourceCitations { get; init; }
        public required TransferDiffRow[] DiffRows { get; set; }
        public string State { get; set; } = "review"; // review | published | rejected | stale
        public bool NeedsRecompute { get; set; }
        public TransferReceipt? Receipt { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
    }

    private sealed class TransferSession
    {
        public required string TransferId { get; init; }
        public required string TaskId { get; init; }
        public required string WorkspaceRoot { get; init; }
        public required string WorkspaceScope { get; init; }
        public required string SemanticPackage { get; init; }
        public required string[] SelectedFiles { get; init; }
        public required string[] SkippedLinks { get; init; }
        public required string[] ReusedDecisionIds { get; init; }
        public required string[] ExistingEquivalentRules { get; init; }
        public required string[] ForeignWorkspaceMarkers { get; init; }
        public required TransferPermissions Permissions { get; init; }
        public bool MeaningDefined { get; set; }
        public bool PlanAccepted { get; set; }
        public bool Revoked { get; set; }
        public bool Cancelled { get; set; }
        public int ReadCount { get; set; }
        public int WriteCount { get; set; }
        public int VerifyCount { get; set; }
        public List<CandidateSlot> Candidates { get; } = [];
        public List<TransferReceipt> Receipts { get; } = [];
    }

    private readonly object sync = new();
    private readonly Dictionary<string, TransferSession> sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();
    internal const int MaxSessions = 32;
    private readonly TimeProvider time;

    public M3TransferService(TimeProvider? clock = null)
    {
        time = clock ?? TimeProvider.System;
    }

    private static string ComputeBinding(
        string workspaceScope, string taskId, string candidateId, ProjectFile file, string afterDigest) =>
        Wire.Digest(new TransferBindingPayload("local-owner", workspaceScope, taskId, candidateId, file.Name,
            file.RootIdentity, file.Parent, file.Version, file.Digest, afterDigest));

    private static (string? Code, string? Message) CheckContamination(
        string originalText, string candidateText, string[] foreignMarkers)
    {
        foreach (var token in PracticeForbiddenTokens)
        {
            if (candidateText.Contains(token, StringComparison.Ordinal) &&
                !originalText.Contains(token, StringComparison.Ordinal))
            {
                return ("PRACTICE_CONTAMINATION",
                    $"候选内容混入了练习字面量「{token}」，已拒绝。迁移的只能是找反例的方法。");
            }
        }
        foreach (Match match in SyntheticDecisionIdRegex().Matches(candidateText))
        {
            var id = match.Value;
            if (!originalText.Contains(id, StringComparison.Ordinal))
            {
                return ("PRACTICE_CONTAMINATION",
                    $"候选内容混入了练习合成编号「{id}」，请复用目标项目既有裁定编号。");
            }
        }
        foreach (var marker in foreignMarkers)
        {
            if (!string.IsNullOrWhiteSpace(marker) &&
                candidateText.Contains(marker, StringComparison.Ordinal) &&
                !originalText.Contains(marker, StringComparison.Ordinal))
            {
                return ("CROSS_WORKSPACE",
                    $"候选内容包含其他工作区的专有文本「{marker}」，已拒绝跨工作区写入。");
            }
        }
        return (null, null);
    }

    private static TransferDiffRow[] BuildDiffRows(string before, string after)
    {
        var a = before.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var b = after.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var rows = new List<TransferDiffRow>();
        int head = 0, tailA = a.Length, tailB = b.Length;
        while (head < tailA && head < tailB && a[head] == b[head]) rows.Add(new("", a[head++]));
        while (tailA > head && tailB > head && a[tailA - 1] == b[tailB - 1]) { tailA--; tailB--; }
        int n = tailA - head, m = tailB - head;
        // Longest common subsequence over the changed middle. A very large middle is shown as one replacement.
        if ((long)n * m <= 4_000_000)
        {
            var length = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    length[i, j] = a[head + i] == b[head + j]
                        ? length[i + 1, j + 1] + 1
                        : Math.Max(length[i + 1, j], length[i, j + 1]);
            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[head + x] == b[head + y]) { rows.Add(new("", a[head + x])); x++; y++; }
                else if (y == m || x < n && length[x + 1, y] >= length[x, y + 1]) rows.Add(new("-", a[head + x++]));
                else rows.Add(new("+", b[head + y++]));
            }
        }
        else
        {
            for (var i = head; i < tailA; i++) rows.Add(new("-", a[i]));
            for (var i = head; i < tailB; i++) rows.Add(new("+", b[i]));
        }
        for (var i = tailA; i < a.Length; i++) rows.Add(new("", a[i]));
        return [.. rows];
    }

    private TransferSessionView ToView(TransferSession s)
    {
        var approved = s.Candidates.Count(c => c.State == "published");
        var total = s.Candidates.Count;
        var progress = M3TransferRules.ComputeProgress(approved, total);
        return new TransferSessionView(
            s.TransferId,
            s.TaskId,
            s.WorkspaceRoot,
            s.WorkspaceScope,
            s.SemanticPackage,
            s.SelectedFiles,
            s.SkippedLinks,
            s.ReusedDecisionIds,
            s.ExistingEquivalentRules,
            s.MeaningDefined,
            s.PlanAccepted,
            s.Revoked,
            s.Cancelled,
            s.Permissions,
            progress,
            M3TransferRules.FormatProgressLabel(approved, total),
            approved,
            total,
            s.ReadCount,
            s.WriteCount,
            s.VerifyCount,
            s.Candidates.Select(c => new TransferCandidateView(
                c.CandidateId,
                c.Target,
                c.File.Exists,
                c.Bytes.Format,
                c.File.Version,
                c.File.Digest,
                Wire.Hash(c.Bytes.Data),
                c.Binding,
                c.Bytes.Original,
                c.Bytes.Proposed,
                c.SourceCitations,
                c.DiffRows,
                c.State,
                c.NeedsRecompute,
                c.Receipt?.ReceiptId,
                c.ErrorCode,
                c.ErrorMessage)).ToArray(),
            [.. s.Receipts]);
    }

    private TransferSession GetLocked(string transferId) =>
        sessions.TryGetValue(transferId, out var s) ? s : throw new DeskError("NOT_FOUND");

    public TransferSessionView Preview(TransferPreviewRequest req)
    {
        // R-63. Never touch the filesystem without explicit local-read permission.
        if (!req.Permissions.ReadLocal) throw new DeskError("DENIED");
        // No model is wired into this flow. Refuse instead of recording a send that never happens.
        if (req.Permissions.SendToModel)
            throw new DeskError("NO_ROUTE");
        if (string.IsNullOrWhiteSpace(req.SemanticPackage)) throw new DeskError("BAD_INPUT");
        var semPkg = ProjectFile.Relative(req.SemanticPackage);
        if (req.Candidates.Length is < 1 or > 8) throw new DeskError("BAD_INPUT");

        var root = ProjectFile.RootPath(req.WorkspaceRoot);
        var scope = Wire.Digest(new TransferScopePayload(root, LocalPathProbe.Inspect(root).Identity));

        // Reuse ProjectSelection.Prepare for strict D-24 rules:
        // - auto-discovered links are skipped and listed in Skipped
        // - explicitly named material files that are links throw BAD_PATH
        var selection = ProjectSelection.Prepare(
            new ProjectInput(
                Session: Wire.Id(),
                Root: root,
                Files: req.Files,
                Target: null,
                Current: req.CurrentDir ?? semPkg,
                UserInstructions: null,
                Discover: req.DiscoverInstructions),
            model: "offline",
            workspace: scope,
            now: time.GetUtcNow());

        var readCount = selection.Materials.Length;
        var reusedIds = new HashSet<string>(StringComparer.Ordinal);
        var equivalentRules = new List<string>();
        foreach (var material in selection.Materials)
        {
            foreach (Match m in ProjectDecisionIdRegex().Matches(material.Text))
                reusedIds.Add(m.Value);
            foreach (var line in material.Parts)
            {
                if (line.Contains("主动卸载", StringComparison.Ordinal) || line.Contains("不自动装回", StringComparison.Ordinal))
                    equivalentRules.Add($"{material.Source.Name}: {line.Trim()}");
            }
        }

        var foreign = req.ForeignWorkspaceMarkers ?? [];
        var taskId = string.IsNullOrWhiteSpace(req.TaskId) ? Wire.Id() : req.TaskId;
        var transferId = Wire.Id();
        var session = new TransferSession
        {
            TransferId = transferId,
            TaskId = taskId,
            WorkspaceRoot = root,
            WorkspaceScope = scope,
            SemanticPackage = semPkg,
            SelectedFiles = selection.Materials.Select(m => m.Source.Name).ToArray(),
            SkippedLinks = selection.Skipped,
            ReusedDecisionIds = reusedIds.Order(StringComparer.Ordinal).ToArray(),
            ExistingEquivalentRules = equivalentRules.Distinct(StringComparer.Ordinal).ToArray(),
            ForeignWorkspaceMarkers = foreign,
            Permissions = req.Permissions,
            ReadCount = readCount,
        };

        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in req.Candidates)
        {
            var relTarget = ProjectFile.Relative(candidate.Target);
            if (!seenTargets.Add(relTarget)) throw new DeskError("BAD_INPUT");
            var targetFile = ProjectFile.Read(root, relTarget, missing: true);
            session.ReadCount++;
            var originalBytes = targetFile.Exists ? targetFile.Bytes : null;
            var docBytes = DocumentBytes.Prepare(originalBytes, candidate.Content);
            var (contamCode, contamMsg) = CheckContamination(docBytes.Original, docBytes.Proposed, foreign);
            if (contamCode != null) throw new DeskError(contamCode);

            var afterDigest = Wire.Hash(docBytes.Data);
            var candidateId = Wire.Id();
            var binding = ComputeBinding(scope, taskId, candidateId, targetFile, afterDigest);
            session.Candidates.Add(new CandidateSlot
            {
                CandidateId = candidateId,
                Target = relTarget,
                File = targetFile,
                Bytes = docBytes,
                Binding = binding,
                SourceCitations = candidate.SourceCitations ?? session.ReusedDecisionIds,
                DiffRows = BuildDiffRows(docBytes.Original, docBytes.Proposed),
            });
        }

        lock (sync)
        {
            // In-memory previews only. Drop the oldest so an open window cannot grow this without bound.
            while (order.Count >= MaxSessions) sessions.Remove(order.Dequeue());
            order.Enqueue(transferId);
            sessions[transferId] = session;
            return ToView(session);
        }
    }

    public TransferSessionView Get(string transferId)
    {
        lock (sync) return ToView(GetLocked(transferId));
    }

    // R-63: Defining meaning and accepting plan NEVER write files.
    public TransferSessionView DefineMeaning(string transferId)
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            if (s.Revoked || s.Cancelled) throw new DeskError("DENIED");
            s.MeaningDefined = true;
            return ToView(s);
        }
    }

    public TransferSessionView AcceptPlan(string transferId)
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            if (s.Revoked || s.Cancelled) throw new DeskError("DENIED");
            s.PlanAccepted = true;
            return ToView(s);
        }
    }

    public TransferSessionView Cancel(string transferId)
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            s.Cancelled = true;
            return ToView(s);
        }
    }

    public TransferSessionView Revoke(string transferId)
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            s.Revoked = true;
            return ToView(s);
        }
    }

    public TransferSessionView RejectCandidate(string transferId, string candidateId, string reason = "")
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            var slot = s.Candidates.FirstOrDefault(c => c.CandidateId == candidateId) ?? throw new DeskError("NOT_FOUND");
            if (slot.State == "published") throw new DeskError("STALE");
            slot.State = "rejected";
            slot.ErrorCode = "USER_REJECTED";
            slot.ErrorMessage = string.IsNullOrWhiteSpace(reason) ? "已拒绝，文件没有改动。" : reason;
            return ToView(s);
        }
    }

    public TransferSessionView RecomputeCandidate(string transferId, string candidateId, string newContent)
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            if (s.Revoked || s.Cancelled) throw new DeskError("DENIED");
            var slot = s.Candidates.FirstOrDefault(c => c.CandidateId == candidateId) ?? throw new DeskError("NOT_FOUND");
            if (slot.State == "published") throw new DeskError("STALE");
            var fresh = ProjectFile.Read(s.WorkspaceRoot, slot.Target, missing: true);
            s.ReadCount++;
            var docBytes = DocumentBytes.Prepare(fresh.Exists ? fresh.Bytes : null, newContent);
            var (contamCode, contamMsg) = CheckContamination(docBytes.Original, docBytes.Proposed, s.ForeignWorkspaceMarkers);
            if (contamCode != null) throw new DeskError(contamCode);

            var afterDigest = Wire.Hash(docBytes.Data);
            slot.File = fresh;
            slot.Bytes = docBytes;
            slot.Binding = ComputeBinding(s.WorkspaceScope, s.TaskId, slot.CandidateId, fresh, afterDigest);
            slot.DiffRows = BuildDiffRows(docBytes.Original, docBytes.Proposed);
            slot.State = "review";
            slot.NeedsRecompute = false;
            slot.ErrorCode = null;
            slot.ErrorMessage = null;
            return ToView(s);
        }
    }

    public TransferSessionView ApproveCandidate(TransferApproveRequest req)
    {
        // D-22 / R-63: Strict single-document approval. Batch requests are always rejected.
        if (req.CandidateIds == null || req.CandidateIds.Length != 1)
            throw new DeskError("BATCH_REJECTED");
        var candidateId = req.CandidateIds[0];

        lock (sync)
        {
            var s = GetLocked(req.TransferId);
            if (s.Revoked || s.Cancelled || !s.Permissions.WriteFiles || !req.WritePermission)
                throw new DeskError("DENIED");
            var slot = s.Candidates.FirstOrDefault(c => c.CandidateId == candidateId) ?? throw new DeskError("NOT_FOUND");
            if (slot.State == "published") return ToView(s); // Idempotent replay: zero extra write.
            if (slot.State == "rejected") throw new DeskError("STALE");

            var afterDigest = Wire.Hash(slot.Bytes.Data);
            var expectedBinding = ComputeBinding(s.WorkspaceScope, s.TaskId, slot.CandidateId, slot.File, afterDigest);
            if (req.ExpectedWorkspaceScope != s.WorkspaceScope ||
                req.ExpectedTarget != slot.Target ||
                req.ExpectedBaseVersion != slot.File.Version ||
                req.ExpectedBeforeDigest != slot.File.Digest ||
                req.ExpectedAfterDigest != afterDigest ||
                req.ExpectedBinding != expectedBinding)
                throw new DeskError("STALE");

            var (contamCode, _) = CheckContamination(slot.Bytes.Original, slot.Bytes.Proposed, s.ForeignWorkspaceMarkers);
            if (contamCode != null) throw new DeskError(contamCode);

            // Drift check before touching disk (catches external v7 -> v8 edit).
            var current = ProjectFile.Read(s.WorkspaceRoot, slot.Target, missing: true);
            if (current.Version != slot.File.Version)
            {
                slot.State = "stale";
                slot.NeedsRecompute = true;
                slot.ErrorCode = "CHANGED";
                slot.ErrorMessage = "预览之后文件已被改动，这次批准没有写入。请按当前版本重算差异后再确认。";
                return ToView(s);
            }

            var file = slot.File;
            var expectation = file.Entry == null
                ? AtomicFileTargetExpectation.Missing
                : AtomicFileTargetExpectation.Existing(file.Entry, path =>
                    File.GetLastWriteTimeUtc(path).Ticks == file.Modified &&
                    Wire.Hash(Wire.Read(path, 256 * 1024)) == file.Digest);
            var capture = new AtomicFilePublicationCapture();
            try
            {
                AtomicFile.WriteAsync(file.Path, (stream, ct) =>
                {
                    if (LocalPathProbe.Inspect(Path.GetDirectoryName(file.Path)!).Identity != file.Parent ||
                        LocalPathProbe.Inspect(file.Root).Identity != file.RootIdentity)
                        throw new DeskError("CHANGED");
                    return stream.WriteAsync(slot.Bytes.Data, ct);
                }, AtomicFilePermissions.PreserveExisting, expectation, capture).AsTask().GetAwaiter().GetResult();
            }
            catch (AtomicFileExpectationException)
            {
                slot.State = "stale";
                slot.NeedsRecompute = true;
                slot.ErrorCode = "CHANGED";
                slot.ErrorMessage = "写入前复核发现文件已被改动，没有写入。请按当前版本重算差异后再确认。";
                return ToView(s);
            }

            var diskDigest = Wire.Hash(Wire.Read(file.Path, 256 * 1024));
            if (diskDigest != afterDigest) throw new DeskError("RESULT_UNKNOWN");

            var receipt = new TransferReceipt(
                Wire.Id(), s.TransferId, s.WorkspaceScope, s.TaskId, slot.CandidateId,
                slot.Target, file.Digest, afterDigest, slot.Bytes.Format, diskDigest, time.GetUtcNow());
            slot.State = "published";
            slot.NeedsRecompute = false;
            slot.Receipt = receipt;
            slot.ErrorCode = null;
            slot.ErrorMessage = null;
            s.WriteCount++;
            s.Receipts.Add(receipt);
            return ToView(s);
        }
    }

    public TransferSessionView RunVerification(string transferId)
    {
        lock (sync)
        {
            var s = GetLocked(transferId);
            if (s.Revoked || s.Cancelled || !s.Permissions.RunVerification)
                throw new DeskError("DENIED");
            s.VerifyCount++;
            foreach (var slot in s.Candidates)
            {
                var current = ProjectFile.Read(s.WorkspaceRoot, slot.Target, missing: true);
                s.ReadCount++;
                var expected = slot.State == "published" ? Wire.Hash(slot.Bytes.Data) : slot.File.Digest;
                if (current.Digest != expected)
                {
                    slot.ErrorCode = "CHANGED";
                    slot.ErrorMessage = "磁盘文件与预期摘要不一致。";
                }
            }
            return ToView(s);
        }
    }
}
