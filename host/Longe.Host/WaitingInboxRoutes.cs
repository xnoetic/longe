using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

/// <summary>Host R-98 · D-122 · #379. Read-only on-demand aggregator and trusted routes for 「等你拍板」.
/// Never persists inbox data to disk, never exposes approve/reject routes, and isolates any unreadable source.</summary>
internal static class WaitingInboxRoutes
{
    internal static WaitingInboxSnapshot BuildSnapshot(
        ApplicationCenter center,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk,
        EventCatalogCenter? events = null,
        Func<WaitingBoardSnapshot>? hostBoardSource = null,
        TimeProvider? clock = null)
    {
        var nowMs = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
        var entries = new List<WaitingInboxAggregator.RawEntry>();
        var degraded = new List<WaitingInboxDegradedSource>();
        var activeWaitSessionIds = new HashSet<string>(StringComparer.Ordinal);
        WaitingBoardSnapshot? fallbackBoard = null;

        // 1. Workbench sessions, external write diff cards, 7-day expired/interrupted waits.
        if (borrowDesk != null)
        {
            try
            {
                var (desk, lease) = borrowDesk();
                using (lease)
                {
                    if (desk != null)
                    {
                        var wb = desk.CollectWaitingWorkbench(nowMs);
                        foreach (var sid in wb.ActiveWaitingSessionIds) activeWaitSessionIds.Add(sid);
                        if (wb.BrokenSessionCount > 0)
                        {
                            degraded.Add(new WaitingInboxDegradedSource(
                                "workbench_sessions",
                                "工作台会话",
                                $"有 {wb.BrokenSessionCount} 份会话记录损坏，已跳过（未修改原文件）"));
                        }
                        foreach (var item in wb.Items)
                        {
                            var kind = item.Kind switch
                            {
                                "session_question" => WaitingItemKind.SessionQuestion,
                                "resource_write_diff" => WaitingItemKind.ResourceWriteDiff,
                                "session_expired" => WaitingItemKind.SessionExpired,
                                _ => WaitingItemKind.SessionApproval,
                            };
                            var targetKind = item.Kind == "resource_write_diff" ? "resource_write_diff" : "session";
                            entries.Add(new WaitingInboxAggregator.RawEntry(
                                new WaitingInboxItem(
                                    Id: item.Id,
                                    Kind: item.Kind,
                                    CategoryLabel: item.CategoryLabel,
                                    SourceLabel: item.SourceLabel,
                                    SourceKind: "workbench",
                                    WaitingSinceMs: item.WaitingSinceMs,
                                    ExpiresAtMs: item.ExpiresAtMs,
                                    TargetKind: targetKind,
                                    TargetId: item.SessionId,
                                    SubId: item.SubId,
                                    IsIncognito: item.IsIncognito,
                                    StatusNote: item.StatusNote),
                                kind,
                                HasMatchingSessionWait: false));
                        }
                        fallbackBoard = wb.Board;
                    }
                }
            }
            catch (Exception)
            {
                degraded.Add(new WaitingInboxDegradedSource("workbench", "Agent 工作台", "工作台状态读取失败"));
            }
        }

        // 2. TaskBoard (prefer Host-owned board once migrated in #380; fall back to Workbench board snapshot).
        var reviewCount = 0;
        var reviewOverdueCount = 0;
        long? earliestReviewSinceMs = null;
        WaitingBoardSnapshot? boardSnap = null;
        if (hostBoardSource != null)
        {
            try { boardSnap = hostBoardSource(); }
            catch (Exception) { degraded.Add(new WaitingInboxDegradedSource("taskboard", "任务看板", "任务看板读取失败")); }
        }
        else
        {
            boardSnap = fallbackBoard;
        }
        if (boardSnap != null)
        {
            if (!boardSnap.Readable)
            {
                degraded.Add(new WaitingInboxDegradedSource("taskboard", "任务看板", boardSnap.DegradedReason ?? "任务看板文件损坏"));
            }
            else
            {
                reviewCount = boardSnap.ReviewCount;
                reviewOverdueCount = boardSnap.ReviewOverdueCount;
                earliestReviewSinceMs = boardSnap.EarliestReviewSinceMs;
                foreach (var a in boardSnap.Anomalies)
                {
                    var hasSessionWait = !string.IsNullOrEmpty(a.SessionId) && activeWaitSessionIds.Contains(a.SessionId);
                    entries.Add(new WaitingInboxAggregator.RawEntry(
                        new WaitingInboxItem(
                            Id: $"board:anomaly:{a.CardId}",
                            Kind: "board_anomaly",
                            CategoryLabel: "看板异常待处理",
                            SourceLabel: $"任务看板 · {a.Title}",
                            SourceKind: "taskboard",
                            WaitingSinceMs: a.WaitingSinceMs,
                            ExpiresAtMs: null,
                            TargetKind: "taskboard_card",
                            TargetId: a.CardId,
                            SubId: a.SessionId,
                            StatusNote: a.AnomalyCode),
                        WaitingItemKind.BoardAnomaly,
                        HasMatchingSessionWait: hasSessionWait));
                }
                foreach (var o in boardSnap.OverdueAsks)
                {
                    entries.Add(new WaitingInboxAggregator.RawEntry(
                        new WaitingInboxItem(
                            Id: $"board:overdue:{o.CardId}",
                            Kind: "board_overdue_ask",
                            CategoryLabel: "已过期限待处置",
                            SourceLabel: $"任务看板 · {o.Title}",
                            SourceKind: "taskboard",
                            WaitingSinceMs: o.WaitingSinceMs,
                            ExpiresAtMs: null,
                            TargetKind: "taskboard_card",
                            TargetId: o.CardId,
                            IsUnansweredAsk: o.IsUnansweredAsk,
                            StatusNote: o.StatusNote),
                        WaitingItemKind.BoardOverdueAsk));
                }
            }
        }

        // 3. Application lifecycle pending operations (install/upgrade/uninstall/repair awaiting check).
        try
        {
            var state = center.State();
            foreach (var app in state.Applications)
            {
                if (app.Installation.Pending is not { } pending) continue;
                entries.Add(new WaitingInboxAggregator.RawEntry(
                    new WaitingInboxItem(
                        Id: $"app:pending:{app.Key}:{pending.RequestId}",
                        Kind: "app_pending_op",
                        CategoryLabel: "应用操作待核对",
                        SourceLabel: app.Name,
                        SourceKind: "app",
                        WaitingSinceMs: nowMs,
                        ExpiresAtMs: null,
                        TargetKind: "app_detail",
                        TargetId: app.Key,
                        SubId: pending.RequestId,
                        StatusNote: pending.Action),
                    WaitingItemKind.AppPendingOp));
            }
        }
        catch (Exception)
        {
            degraded.Add(new WaitingInboxDegradedSource("apps", "应用管理", "应用状态读取失败"));
        }

        // 4. Cross-app wiring reconfirmation (WIRING_RECONFIRM).
        try
        {
            var wiring = center.WiringState();
            if (!wiring.Readable)
            {
                degraded.Add(new WaitingInboxDegradedSource("wiring", "应用接线", "接线记录不可读"));
            }
            else
            {
                foreach (var row in wiring.Rows)
                {
                    if (!string.Equals(row.Code, "WIRING_RECONFIRM", StringComparison.Ordinal)) continue;
                    var providerName = row.Provider?.Name ?? row.Interface;
                    entries.Add(new WaitingInboxAggregator.RawEntry(
                        new WaitingInboxItem(
                            Id: $"wiring:reconfirm:{row.User.Key ?? row.User.PackageId}:{row.Interface}:{row.Provider?.Key ?? ""}",
                            Kind: "wiring_reconfirm",
                            CategoryLabel: "接线待重确认",
                            SourceLabel: $"{row.User.Name} → {providerName}",
                            SourceKind: "wiring",
                            WaitingSinceMs: nowMs,
                            ExpiresAtMs: null,
                            TargetKind: "wiring",
                            TargetId: row.Interface,
                            SubId: row.User.Key ?? row.User.PackageId),
                        WaitingItemKind.WiringReconfirm));
                }
            }
        }
        catch (Exception)
        {
            degraded.Add(new WaitingInboxDegradedSource("wiring", "应用接线", "接线状态读取失败"));
        }

        // 5. External publish unknown-outcome records (R-97).
        try
        {
            var (readable, unknowns) = center.ListUnknownPublishOutcomes();
            if (!readable)
            {
                degraded.Add(new WaitingInboxDegradedSource("publish", "外发核对", "外发状态账本损坏，无法读取"));
            }
            else
            {
                foreach (var u in unknowns)
                {
                    var since = DateTimeOffset.TryParse(u.OccurredAt, out var parsed)
                        ? parsed.ToUnixTimeMilliseconds()
                        : nowMs;
                    entries.Add(new WaitingInboxAggregator.RawEntry(
                        new WaitingInboxItem(
                            Id: $"publish:unknown:{u.AppKey}:{u.ManuscriptId}",
                            Kind: "publish_unknown",
                            CategoryLabel: "外发结果待核对",
                            SourceLabel: string.IsNullOrWhiteSpace(u.Title) ? u.ManuscriptId : $"书稿 · {u.Title}",
                            SourceKind: "publish",
                            WaitingSinceMs: since,
                            ExpiresAtMs: null,
                            TargetKind: "publish_reconcile",
                            TargetId: u.ManuscriptId,
                            SubId: u.AppKey,
                            StatusNote: u.Stage),
                        WaitingItemKind.PublishUnknown));
                }
            }
        }
        catch (Exception)
        {
            degraded.Add(new WaitingInboxDegradedSource("publish", "外发核对", "外发核对记录读取失败"));
        }

        // 6. Event catalog open proposals & loop alerts (#381 / #376).
        if (events != null)
        {
            try
            {
                if (!events.IsReadable)
                {
                    degraded.Add(new WaitingInboxDegradedSource("events", "应用呈报", "事件呈报账本损坏，无法读取"));
                }
                else
                {
                    foreach (var p in events.ListOpenProposals())
                    {
                        entries.Add(new WaitingInboxAggregator.RawEntry(
                            new WaitingInboxItem(
                                Id: $"proposal:{p.ProposalId}",
                                Kind: "app_proposal",
                                CategoryLabel: "应用呈报",
                                SourceLabel: $"{p.AppName} · {p.Title}",
                                SourceKind: "proposal",
                                WaitingSinceMs: p.CreatedAtMs,
                                ExpiresAtMs: p.ExpiresAtMs,
                                TargetKind: "proposal",
                                TargetId: p.ProposalId,
                                SubId: p.AppKey,
                                StatusNote: p.OfficeId,
                                ProposalDraftPreview: p.Draft,
                                Consequence: p.Consequence,
                                Destination: p.Destination,
                                EvidencePointers: p.EvidencePointers),
                            WaitingItemKind.AppProposal));
                    }
                    foreach (var alert in events.ListLoopAlerts())
                    {
                        entries.Add(new WaitingInboxAggregator.RawEntry(
                            new WaitingInboxItem(
                                Id: $"loop-alert:{alert.AlertId}",
                                Kind: "proposal_loop_alert",
                                CategoryLabel: "连续两轮呈报已拦截",
                                SourceLabel: $"{alert.AppName} · {alert.TargetPointer}",
                                SourceKind: "proposal",
                                WaitingSinceMs: alert.CreatedAtMs,
                                ExpiresAtMs: null,
                                TargetKind: "events_settings",
                                TargetId: alert.AppKey,
                                SubId: alert.AlertId),
                            WaitingItemKind.ProposalLoopAlert));
                    }
                }
            }
            catch (Exception)
            {
                degraded.Add(new WaitingInboxDegradedSource("events", "应用呈报", "呈报读取失败"));
            }
        }

        return WaitingInboxAggregator.Build(entries, reviewCount, reviewOverdueCount, earliestReviewSinceMs, degraded, nowMs);
    }

    internal static void Map(
        WebApplication app,
        ApplicationCenter center,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk,
        EventCatalogCenter? events = null,
        Func<WaitingBoardSnapshot>? hostBoardSource = null,
        TimeProvider? clock = null)
    {
        static void RequireTrustedUi(HttpRequest request)
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED", 403);
        }

        // Host R-98 · #379. Read-only on-demand snapshot; never persists to disk.
        app.MapGet("/api/inbox", (HttpRequest request) =>
        {
            RequireTrustedUi(request);
            return Results.Json(
                BuildSnapshot(center, borrowDesk, events, hostBoardSource, clock),
                HostJsonContext.Strict.WaitingInboxSnapshot);
        });

        // Host R-98 · #379. Marks a 7-day expired/interrupted row viewed once opened; never approves anything.
        app.MapPost("/api/inbox/ack-expired", (WaitingInboxAckInput input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (input == null || string.IsNullOrWhiteSpace(input.SessionId))
                throw new HostError("BAD_INPUT", 400);
            if (borrowDesk != null)
            {
                var (desk, lease) = borrowDesk();
                using (lease) desk?.MarkExpiredSessionViewed(input.SessionId);
            }
            return Results.Json(new OkPayload(true), HostJsonContext.Strict.OkPayload);
        });

        // Host R-98 · #379. Pre-navigation liveness check: detects items resolved in another window.
        app.MapPost("/api/inbox/check", (WaitingInboxCheckInput input, HttpRequest request) =>
        {
            RequireTrustedUi(request);
            if (input == null || string.IsNullOrWhiteSpace(input.ItemId))
                throw new HostError("BAD_INPUT", 400);
            var snap = BuildSnapshot(center, borrowDesk, events, hostBoardSource, clock);
            var stillPending = snap.Items.Any(i => string.Equals(i.Id, input.ItemId, StringComparison.Ordinal));
            var result = stillPending
                ? new WaitingInboxCheckResult(true, false, "")
                : new WaitingInboxCheckResult(false, true, "已经办过了");
            return Results.Json(result, HostJsonContext.Strict.WaitingInboxCheckResult);
        });
    }
}
