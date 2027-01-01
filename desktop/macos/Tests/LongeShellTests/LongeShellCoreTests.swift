import Testing
import Foundation
@testable import LongeShellCore

@Suite("LongeShellCore P1 Security & Lifecycle Tests")
struct LongeShellCoreTests {
    @Test("A-34 dual entry paths: --apps flag and Option key cold launch")
    func entryModeDualPaths() {
        #expect(EntryMode.resolve(arguments: ["Longe"], optionKeyHeld: false) == .home)
        #expect(EntryMode.resolve(arguments: ["Longe", "--apps"], optionKeyHeld: false) == .apps)
        #expect(EntryMode.resolve(arguments: ["Longe"], optionKeyHeld: true) == .apps)
        #expect(EntryMode.home.pageURL(port: 44444, ticket: "ab").absoluteString == "http://127.0.0.1:44444/apps?home#ticket=ab")
        #expect(EntryMode.apps.pageURL(port: 44444, ticket: "ab").absoluteString == "http://127.0.0.1:44444/apps#ticket=ab")
    }

    @Test("R-62 environment whitelist strips LONGE_DEV_*, DOTNET_*, ASPNETCORE_*")
    func environmentScrub() {
        let dirty = [
            "HOME": "/Users/alice",
            "PATH": "/usr/bin:/bin",
            "LONGE_DEV_HOME": "/tmp/dev",
            "LONGE_DEV_PORT": "17310",
            "DOTNET_ENVIRONMENT": "Development",
            "ASPNETCORE_ENVIRONMENT": "Development",
            "LONGE_TEST_FILE": "/tmp/x",
            "API_SECRET": "must-drop"
        ]
        let clean = ShellEnvironment.scrub(dirty)
        #expect(clean["HOME"] == "/Users/alice")
        #expect(clean["PATH"] == "/usr/bin:/bin")
        #expect(clean["LONGE_DEV_HOME"] == nil)
        #expect(clean["LONGE_DEV_PORT"] == nil)
        #expect(clean["DOTNET_ENVIRONMENT"] == nil)
        #expect(clean["ASPNETCORE_ENVIRONMENT"] == nil)
        #expect(clean["LONGE_TEST_FILE"] == nil)
        #expect(clean["API_SECRET"] == nil)
    }

    @Test("R-65 NavigationGate covers main frame, subframe srcdoc, blob downloads, https, file:, foreign and dead ports")
    func navigationGateRules() {
        let gate = NavigationGate(port: 54321)
        #expect(gate.decide(url: URL(string: "http://127.0.0.1:54321/apps?home"), isMainFrame: true) == .allow)
        #expect(gate.decide(url: URL(string: "about:srcdoc"), isMainFrame: false) == .allow)
        #expect(gate.decide(url: URL(string: "about:blank"), isMainFrame: false) == .allow)
        #expect(gate.decide(url: URL(string: "https://example.com"), isMainFrame: false) == .cancel)
        #expect(gate.decide(url: URL(string: "https://example.com"), isMainFrame: true) == .openExternally)
        #expect(gate.decide(url: URL(string: "blob:http://127.0.0.1:54321/export-1"), isMainFrame: true, shouldDownload: true) == .download)
        #expect(gate.decide(url: URL(string: "blob:http://127.0.0.1:54321/export-1"), isMainFrame: true, shouldDownload: false) == .cancel)
        #expect(gate.decide(url: URL(string: "file:///etc/passwd"), isMainFrame: true) == .cancel)
        #expect(gate.decide(url: URL(string: "http://127.0.0.1:17310/apps"), isMainFrame: true) == .cancel)
        #expect(gate.decide(url: URL(string: "javascript:alert(1)"), isMainFrame: true) == .cancel)

        #expect(gate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:54321/apps?view=v1#ticket=abc")))
        #expect(!gate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:17310/apps?view=v1")))
        #expect(!gate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:54321/other?view=v1")))

        gate.invalidatePort()
        #expect(gate.decide(url: URL(string: "http://127.0.0.1:54321/apps"), isMainFrame: true) == .cancel)
        #expect(gate.cancelledNavigations >= 6)
    }

    @Test("R-66 BridgeGate enforces main-frame, origin, and strict 5-capability allowlist")
    func bridgeGateRules() {
        let nav = NavigationGate(port: 54321)
        let bridge = BridgeGate(navigationGate: nav)

        let ok = bridge.validate(
            body: ["capability": "appearance", "action": "setTheme", "payload": ["themeMode": "dark"]],
            isMainFrame: true, originScheme: "http", originHost: "127.0.0.1", originPort: 54321
        )
        #expect(ok == .accepted(capability: .appearance, action: "setTheme", payload: ["themeMode": "dark"]))

        // Sandboxed subframe denied & counted.
        let sub = bridge.validate(
            body: ["capability": "appearance", "action": "setTheme"],
            isMainFrame: false, originScheme: "http", originHost: "127.0.0.1", originPort: 54321
        )
        #expect(sub == .dropped(reason: "not_main_frame"))

        // Foreign port denied & counted.
        let badOrigin = bridge.validate(
            body: ["capability": "menu", "action": "apps"],
            isMainFrame: true, originScheme: "http", originHost: "127.0.0.1", originPort: 17310
        )
        #expect(badOrigin == .dropped(reason: "invalid_origin"))

        // Unauthorized capability (e.g. install / picker / fs) denied & counted.
        let badCap = bridge.validate(
            body: ["capability": "installApp", "action": "run"],
            isMainFrame: true, originScheme: "http", originHost: "127.0.0.1", originPort: 54321
        )
        #expect(badCap == .dropped(reason: "invalid_capability"))
        #expect(bridge.droppedMessages == 3)
        #expect(BridgeCapability.allCases.count == 5)
    }

    @Test("R-67 Recovery page & #225 4-column freeze export omit seconds, paths and local correlation IDs")
    func recoveryAndFreezeDiagnostics() {
        let html = RecoveryPage.render(
            diagnostic: StartupDiagnostic(code: "PROFILE_TOO_NEW", readOnly: true, summary: "<script>alert(1)</script>"),
            theme: .dark,
            systemIsDark: false
        )
        #expect(html.contains("data-theme=\"dark\""))
        #expect(html.contains("#0a0f13"))
        #expect(html.contains("PROFILE_TOO_NEW"))
        #expect(!html.contains("<script>alert(1)</script>"))
        #expect(html.contains("export-diagnostics"))

        // Seconds (45) must be stripped strictly to minute UTC.
        let sampleDate = Date(timeIntervalSince1970: 1_766_660_045) // 2025-12-25T10:54:05Z -> check format
        let tsv = DiagnosticsExporter.exportFreezeTSV(entries: [
            DiagnosticFootprint(timestamp: sampleDate, traceId: "trace/01?secret=x",
                                waypoints: [.shellBoot, .hostBoot, .recoveryView],
                                verdict: DiagnosticsVerdict.ok.combine(.failed))
        ])
        let lines = tsv.trimmingCharacters(in: .newlines).split(separator: "\n")
        #expect(lines.count == 2)
        #expect(lines[0] == "minute_utc\ttrace_id\twaypoints\tverdict")
        let cols = lines[1].split(separator: "\t")
        #expect(cols.count == 4)
        #expect(cols[0].hasSuffix("Z"))
        #expect(cols[0].count == 17) // YYYY-MM-DDTHH:MMZ (zero seconds)
        #expect(cols[2] == "shell_boot>host_boot>recovery_view")
        #expect(cols[3] == "!")
        #expect(DiagnosticsExporter.sanitizeWaypoint("arbitrary_user_app") == nil)
    }

    @Test("R-68 SessionRenewalScheduler scales compressed TTL and never waits for 401")
    func sessionRenewalScheduler() {
        let scheduler = SessionRenewalScheduler(defaultLeadSeconds: 20 * 60)
        let now = Date(timeIntervalSince1970: 1_000_000)
        // Normal 8 h session -> renew 20 min early (460 min).
        let normal = scheduler.schedule(ttlSeconds: 8 * 3600, now: now)
        #expect(normal.delay == 8 * 3600 - 20 * 60)
        #expect(!scheduler.isDue(now: now.addingTimeInterval(10)))
        #expect(scheduler.isDue(now: now.addingTimeInterval(normal.delay)))

        // Compressed 6 s TTL test fixture -> renew at 3 s (50% of TTL).
        let compressed = scheduler.schedule(ttlSeconds: 6, now: now)
        #expect(compressed.delay == 3)
        #expect(scheduler.beginRenewal())
        #expect(!scheduler.beginRenewal()) // duplicate blocked while renewing
        _ = scheduler.markSucceeded(nextTTLSeconds: 6, now: now.addingTimeInterval(3))
        if case .scheduled = scheduler.phase {
            // ok
        } else {
            Issue.record("Expected scheduled phase after successful renewal")
        }
    }

    @Test("R-69 DetachedLayoutStore persists frame only and rejects unsafe keys")
    func detachedLayoutGeometryOnly() {
        let suite = UserDefaults(suiteName: "ai.longe.desktop.tests.\(UUID().uuidString)")!
        let store = DetachedLayoutStore(storage: suite)
        store.save(frame: DetachedWindowFrame(x: 100, y: 120, width: 800, height: 600), forAppKey: "app-abc_1")
        let loaded = store.load(forAppKey: "app-abc_1")
        #expect(loaded == DetachedWindowFrame(x: 100, y: 120, width: 800, height: 600))
        #expect(DetachedLayoutStore.sanitizeKey("view?ticket=secret") == nil)
        #expect(DetachedLayoutStore.sanitizeKey("../escape") == nil)
        #expect(DetachedLayoutStore.extractViewId(from: URL(string: "http://127.0.0.1:54321/apps?view=v123#ticket=abc")) == "v123")
        let clamped = DetachedWindowFrame(x: -50, y: -20, width: 2000, height: 2000)
            .clamped(to: NSRect(x: 0, y: 0, width: 1440, height: 900))
        #expect(clamped.width == 1440 && clamped.height == 900 && clamped.minX == 0 && clamped.minY == 0)
    }

    @Test("R-62, R-67 pipes survive descriptors 3 and 4 and a Host restart; R-70 a silent Host cannot hold a request")
    func pipeClientRestartsHost() async throws {
        try await PipeProbe.run { cond, msg in #expect(cond, Comment(rawValue: msg)) }
    }

    @Test("R-70 unknown status is never idle, and logout reasons skip the dialog")
    func quitUnknownStatus() {
        #expect(QuitCoordinator.parseTasksStatus(nil).tasks == [QuitCoordinator.unknownStatus])
        #expect(QuitCoordinator.parseTasksStatus([:]).tasks.count == 1)
        #expect(QuitCoordinator.parseTasksStatus(["activeTasks": [Any]()]).tasks.isEmpty)
        #expect(QuitCoordinator.isSystemPowerOff(quitReason: 0x7368_7574)) // 'shut'
        #expect(!QuitCoordinator.isSystemPowerOff(quitReason: 0x7175_6961)) // 'quia' = quit all
        #expect(!QuitCoordinator.isSystemPowerOff(quitReason: nil))
    }

    @Test("R-70 QuitCoordinator closes both D-77 / D-103 exit boundaries")
    func quitCoordinatorStateMachine() {
        let task = QuitTaskSummary(sessionId: "s1", taskId: "t1", title: "生成报告")
        let op = QuitPendingOp(key: "k1", name: "文档编辑", action: "upgrade")

        let q1 = QuitCoordinator(boundedWaitSeconds: 10)
        #expect(q1.beginLastWindowClose(tasks: [task], pendingOps: []) == .confirmingLastWindowClose(tasks: [task], pendingOps: []))
        #expect(q1.finishLastWindowCloseKeepRunning() == .running)

        let q2 = QuitCoordinator(boundedWaitSeconds: 10)
        #expect(q2.beginQuit(reason: .userCmdQ, tasks: [], pendingOps: []) == .readyToTerminate(mode: .cooperative))

        let q3 = QuitCoordinator(boundedWaitSeconds: 10)
        #expect(q3.beginQuit(reason: .userCmdQ, tasks: [task], pendingOps: [op]) == .confirmingQuit(reason: .userCmdQ, tasks: [task], pendingOps: [op]))
        #expect(q3.cancel() == .running)

        let q4 = QuitCoordinator(boundedWaitSeconds: 10)
        let t0 = Date(timeIntervalSince1970: 1_000)
        _ = q4.beginQuit(reason: .updateRestart, tasks: [task], pendingOps: [])
        #expect(q4.confirmStop(now: t0) == .stopping(reason: .updateRestart, startedAt: t0, remainingTasks: 1, remainingOps: 0, canForceQuit: false))
        #expect(q4.forceQuit() != .readyToTerminate(mode: .forcedInterrupt))
        #expect(q4.pollProgress(remainingTasks: 0, remainingOps: 0, now: t0.addingTimeInterval(2)) == .readyToTerminate(mode: .cooperative))

        let q5 = QuitCoordinator(boundedWaitSeconds: 10)
        _ = q5.beginQuit(reason: .userCmdQ, tasks: [task], pendingOps: [])
        _ = q5.confirmStop(now: t0)
        _ = q5.pollProgress(remainingTasks: 1, remainingOps: 0, now: t0.addingTimeInterval(9))
        #expect(q5.forceQuit() != .readyToTerminate(mode: .forcedInterrupt))
        #expect(q5.pollProgress(remainingTasks: 1, remainingOps: 0, now: t0.addingTimeInterval(10)) == .stopping(reason: .userCmdQ, startedAt: t0, remainingTasks: 1, remainingOps: 0, canForceQuit: true))
        #expect(q5.forceQuit() == .readyToTerminate(mode: .forcedInterrupt))

        let q6 = QuitCoordinator(boundedWaitSeconds: 10)
        #expect(q6.beginQuit(reason: .systemPowerOff, tasks: [task], pendingOps: [op]) == .gracefulPowerOff)
        #expect(q6.completePowerOff() == .readyToTerminate(mode: .powerOffGraceful))
    }

    @Test("R-62, R-98 (#379) tasks.status merges unified WaitingInbox items without duplicating active tasks or pending ops")
    func quitUnifiedWaitingInbox() {
        let payload: [String: Any] = [
            "activeTasks": [
                ["sessionId": "s1", "taskId": "t1", "title": "修测试", "pendingKind": "question"]
            ],
            "pendingOps": [
                ["key": "k1", "name": "拾页", "action": "upgrade"]
            ],
            "waitingItems": [
                ["id": "session:s1:w1", "kind": "session_question", "sourceLabel": "修测试", "categoryLabel": "会话提问", "targetId": "s1"],
                ["id": "app:pending:k1:r1", "kind": "app_pending_op", "sourceLabel": "拾页", "categoryLabel": "应用操作待核对", "targetId": "k1"],
                ["id": "session-expired:s2:5", "kind": "session_expired", "sourceLabel": "旧会话", "categoryLabel": "等待已超时", "targetId": "s2"],
                ["id": "publish:unknown:shiye:m1", "kind": "publish_unknown", "sourceLabel": "书稿 · 第一卷", "categoryLabel": "外发结果待核对", "targetId": "m1"],
                ["id": "wiring:reconfirm:wb:iface", "kind": "wiring_reconfirm", "sourceLabel": "工作台 → 拾页", "categoryLabel": "接线待重确认", "targetId": "iface"]
            ]
        ]
        let parsed = QuitCoordinator.parseTasksStatus(payload)
        #expect(parsed.tasks.count == 1)
        // 1 original pendingOp + 2 non-duplicate waitingItems (publish_unknown + wiring_reconfirm)
        #expect(parsed.pendingOps.count == 3)
        let summary = QuitCoordinator.formatItemsSummary(tasks: parsed.tasks, pendingOps: parsed.pendingOps)
        #expect(summary.contains("书稿 · 第一卷"))
        #expect(summary.contains("接线待重确认"))
        #expect(!summary.contains("旧会话"))
    }

    @Test("R-62, R-99 (#380) ControlPipeClient exposes notify.send callback handler")
    func controlPipeClientNotifyHook() async {
        let client = ControlPipeClient()
        actor Box { var seen: (String, String, String, String)? = nil; func set(_ v: (String, String, String, String)) { seen = v } }
        let box = Box()
        client.onNotifyRequest = { id, title, body, target in
            await box.set((id, title, body, target))
            return "granted"
        }
        let perm = await client.onNotifyRequest?("n1", "Longe", "有 2 件事等你拍板", "inbox")
        #expect(perm == "granted")
        let recorded = await box.seen
        #expect(recorded?.0 == "n1")
        #expect(recorded?.2 == "有 2 件事等你拍板")
    }
}
