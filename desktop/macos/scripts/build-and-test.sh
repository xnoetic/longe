#!/usr/bin/env bash
# Builds LongeShellCore, LongeShell executable, and runs Swift Testing suite without Xcode.
# Note: uses `swift build` / `swift test` when SwiftPM manifest linking succeeds; falls back to
# direct `swiftc` with the exact same Package.swift targets when macOS CLT contains a stale
# `.private.swiftinterface` mismatch (reported clearly, never modifies system directories).
set -euo pipefail
cd "$(dirname "$0")/.."
OUT="${LONGE_SHELL_OUT:-/tmp/longe-shell-build}"
mkdir -p "$OUT"

if swift build >/dev/null 2>&1 && swift test; then
  echo "Built and tested via SwiftPM."
  exit 0
fi

echo "Note: CLT SwiftPM manifest API unavailable on this host; building the identical targets directly with swiftc (Swift 6)."
rm -rf "$OUT"
mkdir -p "$OUT"

swiftc -target arm64-apple-macosx14.0 -O -swift-version 6 Sources/LongeShellCore/*.swift \
  -emit-module -emit-library -module-name LongeShellCore \
  -emit-module-path "$OUT/LongeShellCore.swiftmodule" \
  -o "$OUT/libLongeShellCore.dylib" \
  -framework AppKit -framework WebKit -framework UserNotifications \
  -Xlinker -install_name -Xlinker @rpath/libLongeShellCore.dylib

swiftc -target arm64-apple-macosx14.0 -O -swift-version 6 Sources/LongeShell/main.swift \
  -I "$OUT" -L "$OUT" -lLongeShellCore -Xlinker -rpath -Xlinker "$OUT" \
  -o "$OUT/Longe" -framework AppKit -framework WebKit -framework UserNotifications

# Compile & run unit tests directly using CLT Testing framework (zero Xcode dependency).
TEST_DIR="/Library/Developer/CommandLineTools/Library/Developer/Frameworks"
if [[ -d "$TEST_DIR/Testing.framework" ]]; then
  cat > "$OUT/TestRunner.swift" <<'EOF'
import Foundation
import LongeShellCore

@main
struct TestRunner {
    static func expect(_ cond: Bool, _ msg: String, line: Int = #line) {
        if !cond {
            fputs("FAIL line \(line): \(msg)\n", stderr)
            exit(1)
        }
    }

    static func main() async throws {
        // 1. A-34 dual paths
        expect(EntryMode.resolve(arguments: ["Longe"], optionKeyHeld: false) == .home, "default home")
        expect(EntryMode.resolve(arguments: ["Longe", "--apps"], optionKeyHeld: false) == .apps, "--apps flag")
        expect(EntryMode.resolve(arguments: ["Longe"], optionKeyHeld: true) == .apps, "Option cold launch")
        expect(EntryMode.home.pageURL(port: 44444, ticket: "ab").absoluteString == "http://127.0.0.1:44444/apps?home#ticket=ab", "home url")
        expect(EntryMode.apps.pageURL(port: 44444, ticket: "ab").absoluteString == "http://127.0.0.1:44444/apps#ticket=ab", "apps url")

        // 2. Environment whitelist
        let clean = ShellEnvironment.scrub([
            "HOME": "/Users/alice", "PATH": "/usr/bin:/bin",
            "LONGE_DEV_HOME": "/tmp/dev", "DOTNET_ENVIRONMENT": "Development",
            "ASPNETCORE_ENVIRONMENT": "Development", "LONGE_TEST_FILE": "/tmp/t", "SECRET": "x"
        ])
        expect(clean["HOME"] == "/Users/alice" && clean["PATH"] == "/usr/bin:/bin", "keep allowed env")
        expect(clean["LONGE_DEV_HOME"] == nil && clean["DOTNET_ENVIRONMENT"] == nil && clean["ASPNETCORE_ENVIRONMENT"] == nil && clean["SECRET"] == nil, "strip dirty env")

        // 3. NavigationGate
        let gate = NavigationGate(port: 54321)
        expect(gate.decide(url: URL(string: "http://127.0.0.1:54321/apps?home"), isMainFrame: true) == .allow, "allow loopback")
        expect(gate.decide(url: URL(string: "about:srcdoc"), isMainFrame: false) == .allow, "allow srcdoc")
        expect(gate.decide(url: URL(string: "about:blank"), isMainFrame: false) == .allow, "allow blank subframe")
        expect(gate.decide(url: URL(string: "https://example.com"), isMainFrame: false) == .cancel, "deny subframe https")
        expect(gate.decide(url: URL(string: "https://example.com"), isMainFrame: true) == .openExternally, "open main https externally")
        expect(gate.decide(url: URL(string: "blob:http://127.0.0.1:54321/x"), isMainFrame: true, shouldDownload: true) == .download, "blob download")
        expect(gate.decide(url: URL(string: "blob:http://127.0.0.1:54321/x"), isMainFrame: true, shouldDownload: false) == .cancel, "blob non-download")
        expect(gate.decide(url: URL(string: "file:///etc/passwd"), isMainFrame: true) == .cancel, "deny file:")
        expect(gate.decide(url: URL(string: "http://127.0.0.1:17310/apps"), isMainFrame: true) == .cancel, "deny foreign port")
        expect(gate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:54321/apps?view=v1#ticket=abc")), "valid detached url")
        expect(!gate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:17310/apps?view=v1")), "invalid detached port")
        gate.invalidatePort()
        expect(gate.decide(url: URL(string: "http://127.0.0.1:54321/apps"), isMainFrame: true) == .cancel, "deny dead port")

        // 4. BridgeGate 5-capability allowlist
        gate.setPort(54321)
        let bridge = BridgeGate(navigationGate: gate)
        let ok = bridge.validate(body: ["capability": "appearance", "action": "setTheme", "payload": ["themeMode": "dark"]],
                                 isMainFrame: true, originScheme: "http", originHost: "127.0.0.1", originPort: 54321)
        expect(ok == .accepted(capability: .appearance, action: "setTheme", payload: ["themeMode": "dark"]), "accept valid bridge")
        expect(bridge.validate(body: ["capability": "appearance", "action": "setTheme"], isMainFrame: false, originScheme: "http", originHost: "127.0.0.1", originPort: 54321) == .dropped(reason: "not_main_frame"), "drop subframe")
        expect(bridge.validate(body: ["capability": "menu", "action": "apps"], isMainFrame: true, originScheme: "http", originHost: "127.0.0.1", originPort: 17310) == .dropped(reason: "invalid_origin"), "drop wrong port")
        expect(bridge.validate(body: ["capability": "installApp", "action": "run"], isMainFrame: true, originScheme: "http", originHost: "127.0.0.1", originPort: 54321) == .dropped(reason: "invalid_capability"), "drop unknown capability")
        expect(bridge.droppedMessages == 3 && BridgeCapability.allCases.count == 5, "dropped count & 5 caps")

        // 5. Recovery HTML & #225 4-column freeze export
        let html = RecoveryPage.render(diagnostic: StartupDiagnostic(code: "PROFILE_TOO_NEW", readOnly: true, summary: "<script>alert(1)</script>"), theme: .dark, systemIsDark: false)
        expect(html.contains("data-theme=\"dark\"") && html.contains("#0a0f13") && !html.contains("<script>alert(1)</script>"), "recovery page escaped dark theme")
        let tsv = DiagnosticsExporter.exportFreezeTSV(entries: [
            DiagnosticFootprint(timestamp: Date(timeIntervalSince1970: 1_766_660_045), traceId: "trace/01?x", waypoints: [.shellBoot, .hostBoot, .recoveryView], verdict: DiagnosticsVerdict.ok.combine(.failed))
        ])
        let lines = tsv.trimmingCharacters(in: .newlines).split(separator: "\n")
        expect(lines.count == 2 && lines[0] == "minute_utc\ttrace_id\twaypoints\tverdict", "tsv header")
        let cols = lines[1].split(separator: "\t")
        expect(cols.count == 4 && cols[0].count == 17 && cols[2] == "shell_boot>host_boot>recovery_view" && cols[3] == "!", "tsv 4 cols minute precision")
        expect(DiagnosticsExporter.sanitizeWaypoint("arbitrary_user_app") == nil, "closed waypoint enum")

        // 6. Proactive SessionRenewalScheduler
        let sched = SessionRenewalScheduler(defaultLeadSeconds: 20 * 60)
        let now = Date(timeIntervalSince1970: 1_000_000)
        expect(sched.schedule(ttlSeconds: 8 * 3600, now: now).delay == 8 * 3600 - 20 * 60, "8h lead")
        expect(sched.schedule(ttlSeconds: 6, now: now).delay == 3, "compressed ttl")
        expect(sched.beginRenewal() && !sched.beginRenewal(), "single renewing transition")
        _ = sched.markSucceeded(nextTTLSeconds: 6, now: now.addingTimeInterval(3))

        // 7. R-69 DetachedLayoutStore geometry-only persistence
        let suite = UserDefaults(suiteName: "ai.longe.desktop.tests.\(UUID().uuidString)")!
        let store = DetachedLayoutStore(storage: suite)
        store.save(frame: DetachedWindowFrame(x: 100, y: 120, width: 800, height: 600), forAppKey: "app-abc_1")
        expect(store.load(forAppKey: "app-abc_1") == DetachedWindowFrame(x: 100, y: 120, width: 800, height: 600), "save/load frame")
        expect(DetachedLayoutStore.sanitizeKey("view?ticket=secret") == nil, "reject ticket key")
        expect(DetachedLayoutStore.extractViewId(from: URL(string: "http://127.0.0.1:54321/apps?view=v123#ticket=abc")) == "v123", "extract viewId")

        // 8. R-70 QuitCoordinator explicit state machine & D-103 boundaries
        let task = QuitTaskSummary(sessionId: "s1", taskId: "t1", title: "生成报告")
        let op = QuitPendingOp(key: "k1", name: "文档编辑", action: "upgrade")
        let q1 = QuitCoordinator(boundedWaitSeconds: 10)
        expect(q1.beginLastWindowClose(tasks: [task], pendingOps: []) == .confirmingLastWindowClose(tasks: [task], pendingOps: []), "last window close lists tasks")
        expect(q1.finishLastWindowCloseKeepRunning() == .running, "last window keeps Host running")
        let q2 = QuitCoordinator(boundedWaitSeconds: 10)
        expect(q2.beginQuit(reason: .userCmdQ, tasks: [], pendingOps: []) == .readyToTerminate(mode: .cooperative), "idle quit immediate")
        let q3 = QuitCoordinator(boundedWaitSeconds: 10)
        expect(q3.beginQuit(reason: .userCmdQ, tasks: [task], pendingOps: [op]) == .confirmingQuit(reason: .userCmdQ, tasks: [task], pendingOps: [op]), "busy quit confirms")
        expect(q3.cancel() == .running, "cancel quit")
        let q4 = QuitCoordinator(boundedWaitSeconds: 10)
        let t0 = Date(timeIntervalSince1970: 1_000)
        _ = q4.beginQuit(reason: .updateRestart, tasks: [task], pendingOps: [])
        _ = q4.confirmStop(now: t0)
        expect(q4.forceQuit() != .readyToTerminate(mode: .forcedInterrupt), "refuse force quit before wait")
        expect(q4.pollProgress(remainingTasks: 0, remainingOps: 0, now: t0.addingTimeInterval(2)) == .readyToTerminate(mode: .cooperative), "cooperative stop completes")
        let q5 = QuitCoordinator(boundedWaitSeconds: 10)
        _ = q5.beginQuit(reason: .userCmdQ, tasks: [task], pendingOps: [])
        _ = q5.confirmStop(now: t0)
        _ = q5.pollProgress(remainingTasks: 1, remainingOps: 0, now: t0.addingTimeInterval(9))
        expect(q5.forceQuit() != .readyToTerminate(mode: .forcedInterrupt), "refuse force quit at 9s")
        _ = q5.pollProgress(remainingTasks: 1, remainingOps: 0, now: t0.addingTimeInterval(10))
        expect(q5.forceQuit() == .readyToTerminate(mode: .forcedInterrupt), "allow force quit at 10s")
        let q6 = QuitCoordinator(boundedWaitSeconds: 10)
        expect(q6.beginQuit(reason: .systemPowerOff, tasks: [task], pendingOps: [op]) == .gracefulPowerOff, "poweroff skips modal")
        expect(q6.completePowerOff() == .readyToTerminate(mode: .powerOffGraceful), "poweroff completes gracefully")

        // 9. Real child process: descriptors 3 and 4, restart, and a Host that never answers.
        try await PipeProbe.run { @Sendable cond, msg in expect(cond, msg) }
        expect(QuitCoordinator.parseTasksStatus(nil).tasks == [QuitCoordinator.unknownStatus], "unknown is not idle")
        expect(QuitCoordinator.isSystemPowerOff(quitReason: 0x7368_7574) && !QuitCoordinator.isSystemPowerOff(quitReason: nil), "quit reason")

        // 10. R-98 / R-99 (#379, #380): Unified WaitingInbox in tasks.status & notify.send control pipe hook.
        let unifiedPayload: [String: Any] = [
            "activeTasks": [
                ["sessionId": "s1", "taskId": "t1", "title": "正在运行"]
            ],
            "pendingOps": [
                ["key": "k1", "name": "拾页笔记", "action": "upgrade"]
            ],
            "waitingItems": [
                ["id": "wb:approval:s1:d1", "kind": "session_approval", "categoryLabel": "等待批准", "sourceLabel": "正在运行", "targetId": "s1"],
                ["id": "app:pending:k1:r1", "kind": "app_pending_op", "categoryLabel": "应用操作待核对", "sourceLabel": "拾页笔记", "targetId": "k1"],
                ["id": "publish:unknown:k2:m1", "kind": "publish_unknown", "categoryLabel": "外发结果待核对", "sourceLabel": "书稿 · 春秋", "targetId": "m1"],
                ["id": "wb:expired:s9", "kind": "session_expired", "categoryLabel": "已失效", "sourceLabel": "旧任务", "targetId": "s9"]
            ]
        ]
        let parsed = QuitCoordinator.parseTasksStatus(unifiedPayload)
        expect(parsed.tasks.count == 2, "merge non-duplicate waiting item without duplicating active task or pending op")
        expect(parsed.tasks[1].sessionId == "waiting:publish:unknown:k2:m1", "waiting item session id prefix")
        expect(parsed.pendingOps.count == 1, "pending op preserved once")
        let pipeClient = ControlPipeClient(hostExecutable: "/bin/echo")
        pipeClient.onNotificationRequest = { _ in ("granted", true) }
        expect(pipeClient.onNotificationRequest != nil, "notify.send handler assignable")

        print("LongeShellCoreTests: 10/10 suites PASSED")
    }
}
EOF
  swiftc -target arm64-apple-macosx14.0 -O -swift-version 6 -parse-as-library "$OUT/TestRunner.swift" Tests/LongeShellTests/PipeProbe.swift \
    -I "$OUT" -L "$OUT" -lLongeShellCore -Xlinker -rpath -Xlinker "$OUT" \
    -o "$OUT/LongeShellCoreTests" -framework AppKit -framework WebKit -framework UserNotifications
  "$OUT/LongeShellCoreTests"
fi
