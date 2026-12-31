using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

// M15-11 (#339 Part 2), Workbench R-65, Shiye R-21 / R-22, Host R-94.
// Workbench Agent tool `typeset_manuscript`:
// - Exposed ONLY to Longe Agent when the session holds an active write grant for a Shiye manuscript (`ms_...`).
// - Calls the EXACT same Host file-based relay (`ApplicationCenter.TypesetManuscriptAsync`) used by Shiye UI.
// - Enforces <= 20 typeset calls per turn, respects user Stop cancellation, records `formatVersion` in turn
//   evidence (`Note.Typeset`), emits in-place action hints (`login` / `consent`) when blocked, and can await
//   pending diff cards from the same turn so accepting diff cards triggers automatic re-typeset without extra prompts.
// - NEVER publishes and NEVER grants consent on behalf of the user.

public sealed record ExternalManuscriptTypesetIssue(
    string VolumeId,
    string VolumeTitle,
    string Volume,
    int Line,
    string Code,
    string Message,
    string Fix);

public sealed record ExternalManuscriptTypesetStatus(
    bool Ready,
    bool AccountSignedIn,
    bool AccountSlotConsented,
    bool ManuscriptConsented,
    string DestinationOrigin,
    string? AccountDisplayName,
    string? BlockingCode,
    string? BlockingMessage);

public sealed record ExternalManuscriptTypesetResult(
    bool Ok,
    string ManuscriptId,
    string ManuscriptDigest,
    string FormatVersion,
    string FormatMarkdown,
    string CheckedAt,
    string DestinationOrigin,
    ExternalManuscriptTypesetIssue[] Issues,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    ExternalManuscriptTypesetStatus? Status = null,
    bool Stale = false);

public sealed record TypesetEvidenceRecord(
    string ManuscriptId,
    bool Ok,
    string FormatVersion,
    string ManuscriptDigest,
    int IssueCount,
    int AttemptNumber,
    string? BlockingCode = null,
    string? BlockingAction = null,
    string? BlockingMessage = null,
    string? DestinationOrigin = null,
    bool Stale = false);

internal sealed record ManuscriptTypesetArgs(string ManuscriptId, bool WaitForPendingWrites = false);

internal sealed record ManuscriptTypesetToolSuccess(
    bool Ok,
    bool Passed,
    string ManuscriptId,
    string ManuscriptDigest,
    string FormatVersion,
    string? FormatSpec,
    int IssueCount,
    ExternalManuscriptTypesetIssue[] Issues,
    int AttemptNumber,
    int RemainingInTurn,
    string Note);

internal sealed record ManuscriptTypesetToolFailure(
    bool Ok,
    string Code,
    string Message,
    string ManuscriptId,
    string? BlockingAction = null,
    string? DestinationOrigin = null,
    int AttemptNumber = 0);

internal static class ManuscriptTypesetTool
{
    internal const string ToolName = "typeset_manuscript";
    internal const int MaxTypesetsPerTurn = 20;

    internal static bool IsManuscriptId(string? id) =>
        id is { Length: > 3 and <= 80 } &&
        id.StartsWith("ms_", StringComparison.Ordinal) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static JsonObject Schema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = ToolName,
            ["description"] = "把已授权写入的拾页书稿经 Longe 宿主按文件代发到灯下试排，返回灯下最新格式说明版本、问题清单与摘要。单轮最多 20 次；仅用于试排检查，绝不能代替用户发布。提交差异卡后可带 waitForPendingWrites=true 等待用户确认差异卡并自动复试。",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("manuscriptId"),
                ["properties"] = new JsonObject
                {
                    ["manuscriptId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "目标书稿稳定编号（以 ms_ 开头，必须与当前写入授权容器一致）"
                    },
                    ["waitForPendingWrites"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "可选。设为 true 时，若本轮还有待用户确认的书稿差异卡，先等待用户全部处理后再自动试排"
                    }
                }
            }
        }
    };

    internal static bool TryParse(ToolCall call, out ManuscriptTypesetArgs? parsed, out string? error)
    {
        parsed = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "typeset_manuscript 参数必须是 JSON 对象。";
                return false;
            }
            string? manuscriptId = null;
            bool wait = false;
            foreach (var prop in root.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "manuscriptId":
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            error = "manuscriptId 必须是字符串。";
                            return false;
                        }
                        manuscriptId = prop.Value.GetString();
                        break;
                    case "waitForPendingWrites":
                        if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            error = "waitForPendingWrites 必须是布尔值。";
                            return false;
                        }
                        wait = prop.Value.GetBoolean();
                        break;
                    default:
                        error = $"typeset_manuscript 不支持未知参数 {prop.Name}。";
                        return false;
                }
            }
            if (!IsManuscriptId(manuscriptId))
            {
                error = "manuscriptId 必须是以 ms_ 开头的有效书稿稳定编号。";
                return false;
            }
            parsed = new ManuscriptTypesetArgs(manuscriptId!, wait);
            return true;
        }
        catch (JsonException)
        {
            error = "typeset_manuscript 参数不是合法的 JSON。";
            return false;
        }
    }
}

public sealed partial class AgentDesk
{
    private readonly List<(string SessionId, string ContainerId, TaskCompletionSource<bool> Signal)> pendingWriteWaiters = [];

    private static readonly TimeSpan PendingWriteRecheck = TimeSpan.FromSeconds(2);

    private void NotifyPendingWriteWaiters(string sessionId, string? containerId = null)
    {
        List<TaskCompletionSource<bool>> toWake = [];
        lock (resourceWriteSync)
        {
            for (var i = pendingWriteWaiters.Count - 1; i >= 0; i--)
            {
                var w = pendingWriteWaiters[i];
                if (w.SessionId == sessionId && (containerId == null || w.ContainerId == containerId))
                {
                    toWake.Add(w.Signal);
                    pendingWriteWaiters.RemoveAt(i);
                }
            }
        }
        foreach (var tcs in toWake) tcs.TrySetResult(true);
    }

    private (int Pending, int Applied, int RejectedOrVoided) CurrentTurnWriteCardCounts(string sessionId, string taskId, string containerId)
    {
        lock (resourceWriteSync)
        {
            if (!resourceWriteCards.TryGetValue(sessionId, out var list)) return (0, 0, 0);
            int pending = 0, applied = 0, other = 0;
            foreach (var c in list)
            {
                if (c.TaskId != taskId || c.ContainerId != containerId) continue;
                if (c.Status == ResourceWriteCardStatus.Pending) pending++;
                else if (c.Status == ResourceWriteCardStatus.Applied) applied++;
                else other++;
            }
            return (pending, applied, other);
        }
    }

    private async Task<(bool Settled, int Applied, int RejectedOrVoided)> WaitForPendingWriteCardsAsync(
        Job job, string manuscriptId, Func<bool> stillAllowed, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!stillAllowed()) return (false, 0, 0);
            var (pending, applied, other) = CurrentTurnWriteCardCounts(job.Session.Id, job.Id, manuscriptId);
            if (pending == 0) return (true, applied, other);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (resourceWriteSync)
            {
                // Re-check inside lock before registering waiter to avoid missed wakeup.
                var nowPending = resourceWriteCards.TryGetValue(job.Session.Id, out var list) &&
                    list.Any(c => c.TaskId == job.Id && c.ContainerId == manuscriptId && c.Status == ResourceWriteCardStatus.Pending);
                if (!nowPending) continue;
                pendingWriteWaiters.Add((job.Session.Id, manuscriptId, tcs));
            }
            using var reg = token.Register(() => tcs.TrySetCanceled(token));
            // Nobody signals an expired grant or a stopped provider, so look again now and then.
            await Task.WhenAny(tcs.Task, Task.Delay(PendingWriteRecheck, token)).ConfigureAwait(false);
            lock (resourceWriteSync) pendingWriteWaiters.RemoveAll(w => ReferenceEquals(w.Signal, tcs));
        }
    }

    // M15-11 (#339 Part 2), Workbench R-65. Executes one Agent `typeset_manuscript` tool call through
    // the Host file-based relay, recording format version in evidence and in-place action hints on missing auth/consent.
    private async Task<(string Output, TypesetEvidenceRecord? Evidence, string Summary, bool Failed)> ExecuteManuscriptTypesetAsync(
        Job job, ToolCall call, string stepKey, CancellationToken token)
    {
        if (!ManuscriptTypesetTool.TryParse(call, out var args, out var parseErr))
        {
            var outJson = Wire.Text(new ManuscriptTypesetToolFailure(false, "BAD_INPUT", parseErr ?? "参数无效。", ""));
            return (outJson, null, "试排参数无效", true);
        }

        IExternalResourceBridge bridge;
        LiveResourceWriteGrant? grant;
        ExternalResourceProvider? provider;

        lock (sync)
        {
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            grant = ActiveResourceWriteGrant(job.Session, job.Executor);
            provider = grant == null ? null : LiveWriteProviderFor(grant.Meta.AppIdentity, grant.Meta.AppKey);
        }

        bool HasLiveWriteGrant()
        {
            if (closed || token.IsCancellationRequested) return false;
            lock (sync)
            {
                var live = ActiveResourceWriteGrant(job.Session, job.Executor);
                if (live == null || live.Revoked || Now >= live.Meta.Until) return false;
                if (job.Executor != "longe" || live.Meta.Executor != "longe") return false;
                if (!string.Equals(live.Meta.ResourceId, args!.ManuscriptId, StringComparison.Ordinal)) return false;
                var p = LiveWriteProviderFor(live.Meta.AppIdentity, live.Meta.AppKey);
                return live.Matches(p) && p?.Usable == true;
            }
        }

        if (!HasLiveWriteGrant())
        {
            var ev = new TypesetEvidenceRecord(args!.ManuscriptId, false, "", "", 0, job.TurnTypesetCount,
                "TYPESET_WRITE_GRANT_REQUIRED", null, "当前会话没有该书稿的有效写入授权，无法发起试排。");
            var outJson = Wire.Text(new ManuscriptTypesetToolFailure(
                false, "TYPESET_WRITE_GRANT_REQUIRED",
                "已拒绝：当前会话没有这份书稿的有效写入授权（或已撤回），不能发起试排。",
                args.ManuscriptId, null, null, job.TurnTypesetCount));
            return (outJson, ev, "缺少书稿写入授权，已拒绝试排", true);
        }

        if (job.TurnTypesetCount >= ManuscriptTypesetTool.MaxTypesetsPerTurn)
        {
            var ev = new TypesetEvidenceRecord(args!.ManuscriptId, false, "", "", 0, job.TurnTypesetCount,
                "TYPESET_TURN_LIMIT_EXCEEDED", null, "本轮试排次数已达 20 次上限。");
            var outJson = Wire.Text(new ManuscriptTypesetToolFailure(
                false, "TYPESET_TURN_LIMIT_EXCEEDED",
                "已停止：本轮试排次数已达上限（20 次），请向用户汇报现状后由用户决定是否继续。",
                args.ManuscriptId, null, null, job.TurnTypesetCount));
            return (outJson, ev, "本轮试排已达 20 次上限", true);
        }

        // Wait cleanly for pending diff cards from this turn when requested or when cards are awaiting decision.
        var (pendingBefore, _, _) = CurrentTurnWriteCardCounts(job.Session.Id, job.Id, args!.ManuscriptId);
        if (pendingBefore > 0 && args.WaitForPendingWrites)
        {
            var (settled, applied, rejected) = await WaitForPendingWriteCardsAsync(job, args.ManuscriptId, HasLiveWriteGrant, token)
                .ConfigureAwait(false);
            if (!settled || !HasLiveWriteGrant())
            {
                var ev = new TypesetEvidenceRecord(args.ManuscriptId, false, "", "", 0, job.TurnTypesetCount,
                    "TYPESET_WRITE_GRANT_REQUIRED", null, "等待期间书稿写入授权已撤回或失效，已停止复试。");
                var outJson = Wire.Text(new ManuscriptTypesetToolFailure(
                    false, "TYPESET_WRITE_GRANT_REQUIRED",
                    "写入授权在等待用户确认差异卡期间已撤回或失效，未发起试排。",
                    args.ManuscriptId, null, null, job.TurnTypesetCount));
                return (outJson, ev, "等待差异卡期间授权撤回，未复试", true);
            }
            if (applied == 0 && rejected > 0)
            {
                var ev = new TypesetEvidenceRecord(args.ManuscriptId, false, "", "", 0, job.TurnTypesetCount,
                    "CARDS_NOT_APPLIED", null, "用户未接受待决差异卡，未继续自动复试。");
                var outJson = Wire.Text(new ManuscriptTypesetToolFailure(
                    false, "CARDS_NOT_APPLIED",
                    "用户未接受本次修改差异卡，书稿未发生改动，已停止自动复试。",
                    args.ManuscriptId, null, null, job.TurnTypesetCount));
                return (outJson, ev, "用户未接受差异卡，未复试", true);
            }
        }

        var attemptIndex = job.TurnTypesetCount;
        var attemptNumber = attemptIndex + 1;
        job.TurnTypesetCount = attemptNumber;

        ExternalManuscriptTypesetResult result;
        try
        {
            result = await bridge.TypesetManuscriptAsync(
                args.ManuscriptId,
                agentHasWriteGrant: HasLiveWriteGrant(),
                agentTurnCount: attemptIndex,
                HasLiveWriteGrant,
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DeskError err)
        {
            var blockingAction = err.Code is "ACCOUNT_SIGNIN_REQUIRED" or "ACCOUNT_CONSENT_REQUIRED" ? "login"
                : err.Code == "TYPESET_CONSENT_REQUIRED" ? "consent" : null;
            var msg = DescribeTypesetError(err.Code, null);
            var ev = new TypesetEvidenceRecord(args.ManuscriptId, false, "", "", 0, attemptNumber,
                err.Code, blockingAction, msg);
            var outJson = Wire.Text(new ManuscriptTypesetToolFailure(
                false, err.Code, msg, args.ManuscriptId, blockingAction, null, attemptNumber));
            return (outJson, ev, $"第 {attemptNumber} 次试排受阻：{msg}", true);
        }

        if (!string.IsNullOrEmpty(result.ErrorCode))
        {
            var code = result.ErrorCode!;
            var blockingAction = code is "ACCOUNT_SIGNIN_REQUIRED" or "ACCOUNT_CONSENT_REQUIRED" ? "login"
                : code == "TYPESET_CONSENT_REQUIRED" ? "consent" : null;
            var msg = !string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? result.ErrorMessage!
                : DescribeTypesetError(code, result.Status?.BlockingMessage);
            var ev = new TypesetEvidenceRecord(
                args.ManuscriptId, false, "", "", 0, attemptNumber,
                code, blockingAction, msg, result.DestinationOrigin);
            var outJson = Wire.Text(new ManuscriptTypesetToolFailure(
                false, code, msg, args.ManuscriptId, blockingAction, result.DestinationOrigin, attemptNumber));
            return (outJson, ev, $"第 {attemptNumber} 次试排受阻（{code}）：{msg}", true);
        }

        var includeFormatSpec = !job.TurnTypesetFormatSeen;
        job.TurnTypesetFormatSeen = true;
        var issueCount = result.Issues?.Length ?? 0;
        var passed = result.Ok && issueCount == 0 && !result.Stale;
        var evidence = new TypesetEvidenceRecord(
            args.ManuscriptId,
            passed,
            result.FormatVersion ?? "",
            result.ManuscriptDigest ?? "",
            issueCount,
            attemptNumber,
            DestinationOrigin: result.DestinationOrigin,
            Stale: result.Stale);

        var successPayload = new ManuscriptTypesetToolSuccess(
            Ok: true,
            Passed: passed,
            ManuscriptId: args.ManuscriptId,
            ManuscriptDigest: result.ManuscriptDigest ?? "",
            FormatVersion: result.FormatVersion ?? "",
            FormatSpec: includeFormatSpec && !string.IsNullOrEmpty(result.FormatMarkdown) ? result.FormatMarkdown : null,
            IssueCount: issueCount,
            Issues: result.Issues ?? [],
            AttemptNumber: attemptNumber,
            RemainingInTurn: Math.Max(0, ManuscriptTypesetTool.MaxTypesetsPerTurn - attemptNumber),
            Note: result.Stale
                ? "试排期间书稿又改过，这份结果不是现在这一稿的。请重新试排后再下结论。"
                : passed
                ? "试排通过，未发现格式问题。本工具仅用于试排检查，不会替用户发布。"
                : $"发现 {issueCount} 处格式问题。请按灯下格式说明用 propose_resource_write 提交修改差异卡，切勿声称已发布或直接落盘。");

        var summary = result.Stale
            ? $"第 {attemptNumber} 次试排完成，但期间书稿又改过，结果不是这一稿的"
            : passed
            ? $"第 {attemptNumber} 次试排通过（格式版本 {result.FormatVersion}，0 处问题）"
            : $"第 {attemptNumber} 次试排发现 {issueCount} 处格式问题（格式版本 {result.FormatVersion}）";
        return (Wire.Text(successPayload), evidence, summary, false);
    }

    private static string DescribeTypesetError(string code, string? detail) => code switch
    {
        "ACCOUNT_SIGNIN_REQUIRED" => detail ?? "尚未登录灯下账户，请点击原处按钮登录并连接灯下账户后继续。",
        "ACCOUNT_CONSENT_REQUIRED" => detail ?? "已登录同源账户，但尚未确认允许拾页连接灯下试排，请点击原处按钮确认后继续。",
        "TYPESET_CONSENT_REQUIRED" => detail ?? "这份书稿尚未同意发到灯下试排，请点击原处按钮确认一次试排同意后继续。",
        "TYPESET_WRITE_GRANT_REQUIRED" => "当前会话没有这份书稿的写入授权，不能发起试排。",
        "TYPESET_TURN_LIMIT_EXCEEDED" => "本轮试排次数已达上限（20 次）。",
        "TYPESET_EMPTY" => "这份书稿还没有分卷，没有可试排的内容。",
        "NETWORK_RATE_LIMITED" => "灯下试排频率达到上限，请稍后再试。",
        "TYPESET_FILE_INVALID" or "TYPESET_DIGEST_MISMATCH" => "待试排临时文件未通过宿主安全核对，未发出任何网络请求。",
        "TYPESET_PUBLISH_NOT_ALLOWED" => "试排同意绝不能用于发布。",
        _ => detail ?? $"试排未完成（{code}）。"
    };
}
