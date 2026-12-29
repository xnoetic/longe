using System.Security.Cryptography;
using System.Text;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-28 / R-5 / R-6 / R-63 (#46). Full lifecycle tests on two isolated workspaces P and Q
// sharing identical relative document names.
public sealed class M3TransferTests
{
    private static string MakeTempWorkspace(string name, string rulesText, string? decisionsText = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"longe-m3-xfer-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "semantics"));
        File.WriteAllText(Path.Combine(root, "semantics", "rules.md"), rulesText, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "semantics", "notes.md"), "# 补充说明\n\n待完善。\n", new UTF8Encoding(false));
        if (decisionsText != null)
            File.WriteAllText(Path.Combine(root, "semantics", "decisions.md"), decisionsText, new UTF8Encoding(false));
        return root;
    }

    private static string HashFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static TransferPermissions AllReadWriteVerify =>
        new(ReadLocal: true, SendToModel: false, WriteFiles: true, RunVerification: true);

    private static void SafeDelete(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void S28_PermissionsEnforcedAndNoReadOrWriteWithoutGrant()
    {
        var p = MakeTempWorkspace("perm", "# 规则 P\n\n主动卸载后不自动装回。\n");
        try
        {
            var svc = new M3TransferService();
            var rulesPath = Path.Combine(p, "semantics", "rules.md");
            var before = HashFile(rulesPath);

            // Missing local read permission -> DENIED before reading anything.
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() => svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n首次未装可安装；主动卸载后不自动装回。\n")],
                new(ReadLocal: false, SendToModel: false, WriteFiles: false, RunVerification: false)))).Code);

            // This flow has no model route: any send request is refused.
            Assert.Equal("NO_ROUTE", Assert.Throws<DeskError>(() => svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n首次未装可安装；主动卸载后不自动装回。\n")],
                new(ReadLocal: true, SendToModel: true, WriteFiles: false, RunVerification: false)))).Code);

            // Read-only preview works, write & verify remain denied.
            var view = svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n首次未装可安装；主动卸载后不自动装回。\n")],
                new(ReadLocal: true, SendToModel: false, WriteFiles: false, RunVerification: false)));
            var c = Assert.Single(view.Candidates);
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() => svc.ApproveCandidate(new(
                view.TransferId, [c.CandidateId], c.Binding, view.WorkspaceScope,
                c.Target, c.BaseVersion, c.BeforeDigest, c.AfterDigest, WritePermission: true))).Code);
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() => svc.RunVerification(view.TransferId)).Code);
            Assert.Equal(before, HashFile(rulesPath));
            Assert.Equal(0, view.WriteCount);
            Assert.Equal(0, view.VerifyCount);
        }
        finally { SafeDelete(p); }
    }

    [Fact]
    public void S28_D24_AutoDiscoveredLinkSkippedAndExplicitMaterialLinkRejected()
    {
        var p = MakeTempWorkspace("d24", "# 规则 P\n\n主动卸载后不自动装回。\n");
        var secret = Path.Combine(Path.GetTempPath(), $"longe-m3-secret-{Guid.NewGuid():N}.md");
        try
        {
            File.WriteAllText(secret, "SECRET-SHOULD-NEVER-BE-READ");
            var autoLink = Path.Combine(p, "AGENTS.md");
            var namedLink = Path.Combine(p, "semantics", "linked.md");
            File.CreateSymbolicLink(autoLink, secret);
            File.CreateSymbolicLink(namedLink, secret);

            var svc = new M3TransferService();
            var preview = svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n区分首次未装与主动卸载。\n")],
                AllReadWriteVerify,
                DiscoverInstructions: true));
            Assert.Contains(preview.SkippedLinks, s => s.EndsWith("AGENTS.md", StringComparison.Ordinal));
            Assert.DoesNotContain(preview.SelectedFiles, s => s.Contains("AGENTS.md", StringComparison.Ordinal));

            Assert.Equal("BAD_PATH", Assert.Throws<DeskError>(() => svc.Preview(new(
                p, "semantics", ["semantics/linked.md"],
                [new("semantics/rules.md", "# 规则 P\n\n区分首次未装与主动卸载。\n")],
                AllReadWriteVerify))).Code);
        }
        finally { SafeDelete(p); if (File.Exists(secret)) File.Delete(secret); }
    }

    [Fact]
    public void S28_AntiContaminationBlocksPracticeLiteralsAndForeignWorkspaceText()
    {
        var p = MakeTempWorkspace("contam-p", "# 规则 P\n\n主动卸载后不自动装回。\n", "# 裁定\n\nD-5：卸载保留数据且不自动装回。\n");
        var q = MakeTempWorkspace("contam-q", "# 规则 Q\n\n会议之间至少留空 5 分钟。\n");
        try
        {
            var svc = new M3TransferService();
            foreach (var badText in new[]
            {
                "# 规则 P\n\n两场之间至少留空 10 分钟。\n",
                "# 规则 P\n\n参考 会议室练习 docs/turnaround.md。\n",
                "# 规则 P\n\n依据 D-0123456789abcdef。\n"
            })
            {
                Assert.Equal("PRACTICE_CONTAMINATION", Assert.Throws<DeskError>(() => svc.Preview(new(
                    p, "semantics", ["semantics/rules.md", "semantics/decisions.md"],
                    [new("semantics/rules.md", badText)],
                    AllReadWriteVerify))).Code);
            }

            Assert.Equal("CROSS_WORKSPACE", Assert.Throws<DeskError>(() => svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n会议之间至少留空 5 分钟。\n")],
                AllReadWriteVerify,
                ForeignWorkspaceMarkers: ["会议之间至少留空 5 分钟"]))).Code);

            // Clean method transfer reusing existing D-5 succeeds and surfaces D-5.
            var ok = svc.Preview(new(
                p, "semantics", ["semantics/rules.md", "semantics/decisions.md"],
                [new("semantics/rules.md", "# 规则 P\n\n区分首次未装与主动卸载（引用 D-5）。\n")],
                AllReadWriteVerify,
                ForeignWorkspaceMarkers: ["会议之间至少留空 5 分钟"]));
            Assert.Contains("D-5", ok.ReusedDecisionIds);
            Assert.NotEmpty(ok.ExistingEquivalentRules);
            Assert.Equal(0, ok.WriteCount);
        }
        finally { SafeDelete(p); SafeDelete(q); }
    }

    [Fact]
    public void S28_D22_PreservesBomCrlfTrailingNewlineAndRejectsMixedLinesAndBatch()
    {
        var p = MakeTempWorkspace("d22", "placeholder");
        try
        {
            var target = Path.Combine(p, "semantics", "rules.md");
            var originalBytes = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes("# 规则 P\r\n主动卸载后不自动装回"))
                .ToArray(); // BOM + CRLF + NO trailing newline
            File.WriteAllBytes(target, originalBytes);

            var svc = new M3TransferService();
            Assert.Equal("MIXED_LINES", Assert.Throws<DeskError>(() => svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\r\n第一行\n第二行")],
                AllReadWriteVerify))).Code);

            var preview = svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [
                    new("semantics/rules.md", "# 规则 P\n区分首次未装与主动卸载。\n"),
                    new("semantics/notes.md", "# 补充说明\n\n已补反例。\n")
                ],
                AllReadWriteVerify));
            var c1 = preview.Candidates[0];
            var c2 = preview.Candidates[1];
            Assert.Contains("UTF-8 BOM", c1.Format);
            Assert.Contains("CRLF", c1.Format);
            Assert.Contains("末尾无换行", c1.Format);

            // Batch approval rejected with zero writes.
            Assert.Equal("BATCH_REJECTED", Assert.Throws<DeskError>(() => svc.ApproveCandidate(new(
                preview.TransferId, [c1.CandidateId, c2.CandidateId], c1.Binding, preview.WorkspaceScope,
                c1.Target, c1.BaseVersion, c1.BeforeDigest, c1.AfterDigest, true))).Code);
            Assert.Equal(originalBytes, File.ReadAllBytes(target));

            // Defining meaning and accepting plan NEVER write files.
            var afterMeaning = svc.DefineMeaning(preview.TransferId);
            Assert.True(afterMeaning.MeaningDefined);
            Assert.Equal(0, afterMeaning.WriteCount);
            var afterPlan = svc.AcceptPlan(preview.TransferId);
            Assert.True(afterPlan.PlanAccepted);
            Assert.Equal(0, afterPlan.WriteCount);
            Assert.Equal(originalBytes, File.ReadAllBytes(target));

            // Approve strictly ONE candidate -> partial (1/2), exact BOM + CRLF + no trailing newline preserved.
            var partial = svc.ApproveCandidate(new(
                preview.TransferId, [c1.CandidateId], c1.Binding, preview.WorkspaceScope,
                c1.Target, c1.BaseVersion, c1.BeforeDigest, c1.AfterDigest, true));
            Assert.Equal(TransferProgressState.Partial, partial.Progress);
            Assert.Equal("部分完成（1/2）", partial.ProgressLabel);
            Assert.Equal(1, partial.WriteCount);
            Assert.Single(partial.Receipts);
            var written = File.ReadAllBytes(target);
            Assert.True(written.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            var writtenText = Encoding.UTF8.GetString(written[3..]);
            Assert.Equal("# 规则 P\r\n区分首次未装与主动卸载。", writtenText);

            // Second candidate stays untouched.
            Assert.Equal("# 补充说明\n\n待完善。\n", File.ReadAllText(Path.Combine(p, "semantics", "notes.md")));

            // Re-approving published candidate is idempotent (still 1 write).
            var replay = svc.ApproveCandidate(new(
                preview.TransferId, [c1.CandidateId], c1.Binding, preview.WorkspaceScope,
                c1.Target, c1.BaseVersion, c1.BeforeDigest, c1.AfterDigest, true));
            Assert.Equal(1, replay.WriteCount);
        }
        finally { SafeDelete(p); }
    }

    [Fact]
    public void S28_CancelRejectDriftV7ToV8RevokeAndTwoSameNameWorkspaces()
    {
        var p = MakeTempWorkspace("iso-p", "# 规则 P\n\n初稿 v7。\n");
        var q = MakeTempWorkspace("iso-q", "# 规则 Q\n\n会议之间至少留空 5 分钟。\n");
        try
        {
            var pRules = Path.Combine(p, "semantics", "rules.md");
            var qRules = Path.Combine(q, "semantics", "rules.md");
            var qHashInitial = HashFile(qRules);
            var svc = new M3TransferService();

            // Cancel leaves bytes identical.
            var vCancel = svc.Preview(new(p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n取消稿。\n")], AllReadWriteVerify));
            var cancelled = svc.Cancel(vCancel.TransferId);
            Assert.True(cancelled.Cancelled);
            Assert.Equal("# 规则 P\n\n初稿 v7。\n", File.ReadAllText(pRules));

            // Reject leaves bytes identical.
            var vReject = svc.Preview(new(p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n拒绝稿。\n")], AllReadWriteVerify));
            var rCand = vReject.Candidates[0];
            var rejected = svc.RejectCandidate(vReject.TransferId, rCand.CandidateId, "不同意改动");
            Assert.Equal("rejected", rejected.Candidates[0].State);
            Assert.Equal(0, rejected.WriteCount);
            Assert.Equal("# 规则 P\n\n初稿 v7。\n", File.ReadAllText(pRules));

            // Drift v7 -> v8: old approval does ZERO writes and flags recompute.
            var vDrift = svc.Preview(new(p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n基于 v7 的候选。\n")], AllReadWriteVerify));
            var dCand = vDrift.Candidates[0];
            File.WriteAllText(pRules, "# 规则 P\n\n外部修改 v8。\n", new UTF8Encoding(false));
            var driftHash = HashFile(pRules);
            var staleView = svc.ApproveCandidate(new(
                vDrift.TransferId, [dCand.CandidateId], dCand.Binding, vDrift.WorkspaceScope,
                dCand.Target, dCand.BaseVersion, dCand.BeforeDigest, dCand.AfterDigest, true));
            Assert.Equal("stale", staleView.Candidates[0].State);
            Assert.True(staleView.Candidates[0].NeedsRecompute);
            Assert.Equal("CHANGED", staleView.Candidates[0].ErrorCode);
            Assert.Equal(0, staleView.WriteCount);
            Assert.Equal(driftHash, HashFile(pRules));

            // Recompute against v8, approve, and verify receipt + disk hash.
            var recomputed = svc.RecomputeCandidate(vDrift.TransferId, dCand.CandidateId, "# 规则 P\n\n基于 v8 核对后的规则。\n");
            var rc = recomputed.Candidates[0];
            Assert.Equal("review", rc.State);
            var done = svc.ApproveCandidate(new(
                vDrift.TransferId, [rc.CandidateId], rc.Binding, recomputed.WorkspaceScope,
                rc.Target, rc.BaseVersion, rc.BeforeDigest, rc.AfterDigest, true));
            Assert.Equal(1, done.WriteCount);
            var verified = svc.RunVerification(vDrift.TransferId);
            Assert.Equal(1, verified.VerifyCount);
            Assert.Equal(verified.Receipts[0].VerifiedDiskDigest, HashFile(pRules));

            // Revoke blocks future approval with zero writes.
            var vRevoke = svc.Preview(new(p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "# 规则 P\n\n撤权后不应写入。\n")], AllReadWriteVerify));
            var rvCand = vRevoke.Candidates[0];
            var pHashBeforeRevoke = HashFile(pRules);
            svc.Revoke(vRevoke.TransferId);
            Assert.Equal("DENIED", Assert.Throws<DeskError>(() => svc.ApproveCandidate(new(
                vRevoke.TransferId, [rvCand.CandidateId], rvCand.Binding, vRevoke.WorkspaceScope,
                rvCand.Target, rvCand.BaseVersion, rvCand.BeforeDigest, rvCand.AfterDigest, true))).Code);
            Assert.Equal(pHashBeforeRevoke, HashFile(pRules));

            // Project Q remained completely untouched byte-for-byte throughout.
            Assert.Equal(qHashInitial, HashFile(qRules));
        }
        finally { SafeDelete(p); SafeDelete(q); }
    }

    [Fact]
    public void S28_DiffAlignsInsertedLinesAndOldPreviewsAreDropped()
    {
        var p = MakeTempWorkspace("diff", "一\n二\n三\n");
        try
        {
            var svc = new M3TransferService();
            TransferSessionView Preview() => svc.Preview(new(
                p, "semantics", ["semantics/rules.md"],
                [new("semantics/rules.md", "一\n新\n二\n三\n")], AllReadWriteVerify));
            var first = Preview();
            var changed = first.Candidates[0].DiffRows.Where(r => r.Mark != "").ToArray();
            Assert.Equal(new TransferDiffRow("+", "新"), Assert.Single(changed));

            for (var i = 0; i < M3TransferService.MaxSessions; i++) Preview();
            Assert.Equal("NOT_FOUND", Assert.Throws<DeskError>(() => svc.Get(first.TransferId)).Code);
        }
        finally { SafeDelete(p); }
    }
}
