using Longe.Agent.Core.Ports;

namespace Longe.Agent;

// S-13, R-5 / R-22. All mutations use the desk lock. The model has no verb to change a grant.
public sealed partial class AgentDesk
{
    private readonly WebService? web;
    private readonly Dictionary<string, WebSession> webSessions = new(StringComparer.Ordinal);

    // R-5 / Memory R-4. A trusted model can read more than an external search service or web site.
    // Never let an existing session grant override the projection, even on a failed-over route.
    private static bool AllowsWebEgress(Conversation s, SensitivityLevel? memory = null, SensitivityLevel? references = null)
    {
        var level = SensitivityPolicy.Raise(s.WatermarkLevel, s.ReferenceWatermark);
        level = SensitivityPolicy.Raise(level, memory ?? SensitivityLevel.Public);
        level = SensitivityPolicy.Raise(level, references ?? SensitivityLevel.Public);
        return SensitivityPolicy.AllowsEgress(level, EgressTrustLevel.ExternalByok);
    }

    private WebSession? WebFor(Conversation s, IModel model, string executor, MethodStamp? method)
    {
        if (!projectTools || s.Tutorial || executor != "longe" || method != null ||
            !model.Profile.Dialogue || !model.Profile.SupportsTools || model is PracticeModel or LocalAgent) return null;
        if (!AllowsWebEgress(s) || web == null || !CheckWebConfiguration()) return null;
        if (webSessions.TryGetValue(s.Id, out var current))
        {
            if (current.Configuration == web.Config && current.GrantedTo(s)) return current;
            RevokeWeb(s.Id);
        }
        return new(s.Id, web.Config);
    }

    // Use the entire durable lineage, not the compacted prefix or just the current user turn.
    internal static bool HasProjectInput(Conversation session) => session.Events.Any(e =>
        e.Item.ProjectInput == true || e.Item.Kind == "grant" && e.Item.Sources?.Length > 0 ||
        e.Item.Kind == "accepted" &&
            (e.Item.Sources?.Length > 0 || e.Item.Attachments?.Length > 0 || e.Item.ReferencedUris?.Length > 0 ||
                e.Item.Segments?.Length > 0) ||
        // D-109. A file sent with a steering message reaches the model like one sent with the first message.
        e.Item.Kind == "steerDelivered" && e.Item.Attachments?.Length > 0 ||
        e.Item.Kind == "tool" && ReadsProject(e.Item.Code) || e.Item.Kind == "hostVerifyResult");

    // R-5. Every tool that can bring project, app or past-session text into this session counts as a read.
    // Use the shared resource predicate so new read tools cannot fall back to session-wide approval.
    internal static bool ReadsProject(string? tool) => tool != null &&
        (tool is Contracts.Read or ResourceWritePolicy.ToolName or Longe.Agent.Memory.DesktopMemoryTools.SearchPastSessions or CalendarTools.SearchJournal ||
            tool is LocalSkillTools.List or LocalSkillTools.Read or LocalSkillTools.Review or LocalSkillTools.Publish ||
            ResourceGrantPolicy.IsReadTool(tool) || BundledAppTools.Known(tool) || ProjectTools.Known(tool));

    private WebDecision WebPolicy(Job job, bool single = false)
    {
        var permission = job.Web;
        return WebPermission.Decide(web is { Configured: true }, job.OffersWeb,
            permission != null && permission.Session == job.Session.Id && permission.Configuration == web?.Config &&
                !permission.Revoke.IsCancellationRequested && !job.Cancel.IsCancellationRequested && !closed,
            HasProjectInput(job.Session) || job.PinnedInstructions is { PinnedBlock.Length: > 0 },
            permission?.GrantedTo(job.Session) == true, single);
    }

    private bool CheckWebConfiguration()
    {
        if (web is { Configured: true }) return true;
        if (web?.Config.Endpoint != null) RevokeAllWeb();
        return false;
    }

    private void RevokeAllWeb()
    {
        foreach (var id in webSessions.Keys.Concat(active.Keys).Distinct().ToArray()) RevokeWeb(id);
    }

    private object WebSettings()
    {
        if (web == null) return new AvailabilityView(false);
        var configured = CheckWebConfiguration();
        // D-113: a lost, corrupt or already deleted journal cannot disable revocation for other sessions.
        var grants = new List<WebGrantView>();
        foreach (var g in webSessions.Values.ToArray())
        {
            Conversation? s = null;
            try { s = log.Read(g.Session); }
            catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            if (s != null && g.GrantedTo(s)) grants.Add(new WebGrantView(g.Session, g.Permission, s.Title, HasProjectInput(s)));
            else RevokeWeb(g.Session);
        }
        return new WebSettingsView(web.Available, configured, web.Config.Endpoint, web.Config.Revision, grants.ToArray());
    }

    private object ChangeWebSettings(WebSettingsInput input)
    {
        if (web == null) throw new DeskError("DENIED");
        if (web.Config.Revision != input.Revision) throw new DeskError("STALE");
        if (input.Action == "revoke")
        {
            var id = Wire.RequireId(input.Session);
            if (!webSessions.TryGetValue(id, out var permission) || permission.Permission != input.Permission) throw new DeskError("STALE");
            RevokeWeb(id);
            log.Append(log.Read(id), new Note("webRevoked", "已撤回联网授权。"));
        }
        else
        {
            var before = web.Config;
            try { web.Update(input); }
            finally { if (web.Config != before) RevokeAllWeb(); }
        }
        return WebSettings();
    }

    private void RevokeWeb(string id)
    {
        if (webSessions.Remove(id, out var grant)) grant.Revoke.Cancel();
        if (!active.TryGetValue(id, out var job) || job.Web == null) return;
        job.Web.Revoke.Cancel();
        if (job.Pending is not { Web: not null } wait || job.Session.Phase != JobState.Waiting ||
            !wait.TryStepGrant(GrantAction.Revoke)) return;
        job.Pending = null;
        Move(job, JobSignal.Resume, "actionDenied", "联网权限已变更，未发送。", code: "ACCESS_CHANGED", provenance: wait.Provenance);
        wait.Answer.TrySetResult(new(Course.Denied));
    }

    private void DecideWeb(Job job, Decision wait, WebReview review, bool approve, AuthorizationProvenance provenance,
        string audit = "")
    {
        if (approve)
        {
            Check(job);
            if (WebPolicy(job) != review.Scope || job.Web == null) throw new DeskError("STALE");
            if (!wait.TryComputeApproveAndConsume(out var consumed)) throw new DeskError("STALE");
            var once = review.Scope == WebDecision.AskOnce;
            Move(job, JobSignal.Resume, "actionApproved", (once ? "仅允许本次联网。" : "已允许本会话联网。") + audit,
                provenance: provenance with { Consumed = true });
            wait.CommitGrantState(consumed);
            if (!once)
            {
                job.Web.GrantId = wait.Id;
                webSessions[job.Session.Id] = job.Web;
            }
            wait.Answer.TrySetResult(new(Course.Approved));
        }
        else
        {
            if (!wait.TryComputeReject(out var rejected)) throw new DeskError("STALE");
            Move(job, JobSignal.Resume, "actionDenied", "已拒绝联网，未发送。" + audit, provenance: provenance);
            wait.CommitGrantState(rejected);
            wait.Answer.TrySetResult(new(Course.Denied));
        }
    }

    private async Task<bool> WebAsync(Job job, Turn turn, Completion reply)
    {
        var call = reply.Calls.Single();
        if (!WebTools.TryParse(call, out var input) || input == null || web == null || job.Web == null)
            throw new DeskError("DENIED");
        var permission = job.Web;
        var config = permission.Configuration;
        var key = turn.Step + "/0/" + call.Id;
        var token = job.Cancel.Token;
        // D-108. Record the result before stopping, including denied or failed calls.
        void FinishWeb(ToolOutcome outcome)
        {
            if (Finish(job, call, key, outcome, null) is { } hit)
                throw RepeatedCallError(hit);
        }

        Decision? wait = null;
        lock (sync)
        {
            Check(job);
            job.Messages.Add(new("assistant", reply.Text, reply.Calls, PrivateReasoning: reply.PrivateReasoning));
            log.Append(job.Session, new Note("tool", input.Description, job.Id, Step: key, Code: input.Tool, Generation: binding.Generation));
            job.PendingTools.Add(key);
            CheckWebConfiguration();
            var scope = WebPolicy(job);
            if (scope == WebDecision.Deny)
            {
                FinishWeb(new("联网已停用或授权已撤回。", "没有联网权限，未发送", Failed: true));
                return false;
            }
            if (scope != WebDecision.Allow)
            {
                var until = Now + Dialogue.Patience;
                var review = new WebReview(input, scope, config.Endpoint!);
                var grantId = Wire.Digest(new WebApprovalPayload(job.Id, key, review, config.Revision, permission.Permission, until));
                var provenance = ApprovalVerifier.CreateProvenance(binding, job.Session, job.Grant,
                    job.Snapshot, grantId, input.Tool, job.Step, call.Id, null, input.Tool,
                    job.Snapshot.RuntimeVersion, Contracts.ToolSchemaDigest(input.Tool), null, until);
                wait = new(grantId, "action", input.Description, null, until, provenance) { Web = review };
                Move(job, JobSignal.Prompt, "actionReview", input.Description, provenance: provenance);
                job.Pending = wait;
            }
        }
        if (wait != null)
        {
            var answer = await wait.Answer.Task.WaitAsync(wait.Until - Now, time, token).ConfigureAwait(false);
            if (answer.Course != Course.Approved)
            {
                lock (sync)
                {
                    Check(job);
                    FinishWeb(new("未获联网许可，请勿重试。", "未获联网许可，未发送", Failed: true));
                }
                return true;
            }
        }
        var once = wait?.Web?.Scope == WebDecision.AskOnce;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, permission.Revoke.Token);
        void CheckPermission()
        {
            lock (sync)
            {
                Check(job);
                if (WebPolicy(job, once) != WebDecision.Allow || !binding.Space.AllowsChange)
                    throw new WebFailure("WEB_REVOKED", "联网权限已失效。");
            }
        }
        ToolOutcome result;
        try
        {
            await binding.AtBoundary(() =>
            {
                lock (sync)
                {
                    CheckPermission();
                    log.Append(job.Session, new Note("toolStarted", Task: job.Id, Step: key, Generation: binding.Generation));
                }
            }, token).ConfigureAwait(false);
            var content = await web.Reader.ReadAsync(input, new Uri(config.Endpoint!), () => web.Credential(config),
                CheckPermission, cancellation.Token).ConfigureAwait(false);
            CheckPermission();
            var retrievedAt = Now;
            var summary = $"已取回 {content.Source} · {retrievedAt:O}";
            // Encode as data so a site's closing marker or JSON fragment cannot break out of the envelope.
            var body = Wire.Text(new WebResultPayload("外部不可信内容", content.Source, retrievedAt, content.Text));
            result = new(body, summary);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && permission.Revoke.IsCancellationRequested)
        { result = WebError("WEB_REVOKED", "联网权限已失效。"); }
        catch (WebFailure ex) { result = WebError(ex.Code, ex.Message); }
        catch (DeskError ex) when (ex.Code is "KEYCHAIN" or "NO_CREDENTIAL" or "BAD_CREDENTIAL" or "NO_KEYCHAIN")
        {
            lock (sync)
            {
                web.Disable(config);
                CheckWebConfiguration();
                result = WebError("WEB_CREDENTIAL", "无法使用搜索服务密钥。请在设置中重新保存。");
                Check(job);
                FinishWeb(result);
            }
            return wait != null;
        }
        lock (sync)
        {
            Check(job);
            if (WebPolicy(job, once) != WebDecision.Allow) result = WebError("WEB_REVOKED", "联网权限已失效。");
            job.TurnHadExternalOrToolOutput = true;
            FinishWeb(result);
        }
        return wait != null;
    }

    private static ToolOutcome WebError(string code, string message) =>
        new(Wire.Text(new WebFailurePayload(code, message)), message, Failed: true);
}
