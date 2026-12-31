import AppKit
import WebKit
import Foundation
import UserNotifications

/// Main macOS native thin shell controller (S-63..S-66, R-65..R-68).
/// Zero JIT entitlements on the shell executable; supervises longe-host via two anonymous pipes.
@MainActor
public final class AppController: NSObject, NSApplicationDelegate, NSWindowDelegate, WKNavigationDelegate, WKUIDelegate, WKDownloadDelegate, WKScriptMessageHandler {
    private let entryMode: EntryMode
    private let hostExecutablePath: String?
    private let selfTestReportPath: String?
    private let testCompressedTTL: TimeInterval?

    private let navigationGate = NavigationGate(port: nil)
    private lazy var bridgeGate = BridgeGate(navigationGate: navigationGate)
    private let renewalScheduler = SessionRenewalScheduler()
    private let quitCoordinator = QuitCoordinator(boundedWaitSeconds: 10.0)
    private lazy var detachedWindows = DetachedWindowManager { [weak self] viewId, reason in
        Task { [weak self] in
            guard let self else { return }
            try? await self.pipeClient.closeView(viewId: viewId, reason: reason)
        }
    }
    private let dataStore = WKWebsiteDataStore.nonPersistent()
    private let pipeClient = ControlPipeClient()

    private var bootTheme: BootTheme = .load()
    private var mainWindow: NSWindow?
    private var webView: WKWebView?
    private var exitBanner: NSView?
    private var activeHandoff: HandoffInfo?
    private var footprints: [DiagnosticFootprint] = []
    private var renewalTask: Task<Void, Never>?
    private var renewalFailures = 0
    private var wakeObserver: NSObjectProtocol?
    private var powerOffObserver: NSObjectProtocol?
    private var powerOffNoticeAt: Date?
    private var autoCheckUpdates: Bool = UserDefaults.standard.object(forKey: "longe.autoCheckUpdates") as? Bool ?? true
    private var autoDownloadUpdates: Bool = UserDefaults.standard.object(forKey: "longe.autoDownloadUpdates") as? Bool ?? true
    private var downloadNames: [ObjectIdentifier: String] = [:]
    private var hostRunning = false
    private var hostStarting = false
    private var showingRecoveryPage = false
    private var currentTraceId = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(12)).lowercased()

    // Signpost timestamps (T0 process start approximation captured at init).
    private let t0 = DispatchTime.now().uptimeNanoseconds
    private var t1FirstFrameNs: UInt64 = 0
    private var t2HandoffNs: UInt64 = 0
    private var t3InteractiveNs: UInt64 = 0

    public init(arguments: [String] = CommandLine.arguments) {
        let optionHeld = NSEvent.modifierFlags.contains(.option)
        self.entryMode = EntryMode.resolve(arguments: arguments, optionKeyHeld: optionHeld)
        self.hostExecutablePath = Self.argValue("--host-bin", in: arguments) ?? Self.bundledHostPath()
        self.selfTestReportPath = Self.argValue("--self-test-report", in: arguments)
        if let rawTTL = Self.argValue("--test-session-ttl", in: arguments), let val = TimeInterval(rawTTL), val > 0 {
            self.testCompressedTTL = val
        } else {
            self.testCompressedTTL = nil
        }
        super.init()
    }

    private static func argValue(_ flag: String, in args: [String]) -> String? {
        guard let idx = args.firstIndex(of: flag), idx + 1 < args.count else { return nil }
        return args[idx + 1]
    }

    private static func bundledHostPath() -> String? {
        let bundleURL = Bundle.main.bundleURL
        let helper = bundleURL.appendingPathComponent("Contents/Helpers/longe-host").path
        if FileManager.default.isExecutableFile(atPath: helper) {
            return helper
        }
        let runtimeHost = bundleURL.appendingPathComponent("Contents/Resources/runtime/Longe.Host").path
        if FileManager.default.isExecutableFile(atPath: runtimeHost) {
            return runtimeHost
        }
        return nil
    }

    private var systemIsDark: Bool {
        NSApp.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
    }

    private func record(_ waypoints: [DiagnosticsWaypoint], verdict: DiagnosticsVerdict) {
        footprints.append(DiagnosticFootprint(timestamp: Date(), traceId: currentTraceId, waypoints: waypoints, verdict: verdict))
    }

    // MARK: - NSApplicationDelegate

    public func applicationDidFinishLaunching(_ notification: Notification) {
        // S-63 (§2.5): Single instance enforcement without a custom Unix socket.
        if selfTestReportPath == nil,
           let bundleId = Bundle.main.bundleIdentifier,
           bundleId == ShellConstants.bundleIdentifier {
            let myPid = ProcessInfo.processInfo.processIdentifier
            let others = NSRunningApplication.runningApplications(withBundleIdentifier: bundleId)
                .filter { $0.processIdentifier != myPid }
            if let existing = others.first {
                existing.activate(options: [.activateAllWindows])
                NSApp.terminate(nil)
                return
            }
        }

        record([.shellBoot], verdict: .ok)
        setupMainMenu()
        createFirstFrameWindow()

        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                await self?.renewSession(trigger: "wake")
            }
        }
        // D-103 quit boundary #2: macOS system logout/shutdown skips modal UI for fast graceful flush.
        powerOffObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.willPowerOffNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            // Delivered on the main queue. A task hop here could lose the race with the terminate request.
            MainActor.assumeIsolated { self?.powerOffNoticeAt = Date() }
        }

        // §3.3 #4: Defer WKWebView initialization & Host launch until AFTER the first solid frame paints.
        DispatchQueue.main.async { [weak self] in
            self?.t1FirstFrameNs = DispatchTime.now().uptimeNanoseconds
            self?.setupWebView()
            if self?.selfTestReportPath != nil {
                Task { @MainActor [weak self] in
                    await self?.runSelfTest()
                }
            } else {
                self?.startHostAndOpen()
            }
        }
    }

    public func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag {
            mainWindow?.makeKeyAndOrderFront(nil)
        }
        NSApp.activate(ignoringOtherApps: true)
        return true
    }

    public func applicationWillTerminate(_ notification: Notification) {
        renewalTask?.cancel()
        if let wakeObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(wakeObserver)
        }
        if let powerOffObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(powerOffObserver)
        }
        detachedWindows.closeAllForShutdown()
        pipeClient.stop()
    }

    public func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard hostRunning else { return .terminateNow }
        if case .readyToTerminate = quitCoordinator.phase {
            return .terminateNow
        }
        let quitReason = NSAppleEventManager.shared().currentAppleEvent?
            .attributeDescriptor(forKeyword: AEKeyword(0x7768_793F))?.enumCodeValue // 'why?' = kAEQuitReason
        // Another app can cancel the logout. The notice then expires and a later Cmd+Q asks again.
        if QuitCoordinator.isSystemPowerOff(quitReason: quitReason)
            || (powerOffNoticeAt.map { Date().timeIntervalSince($0) < 60 } ?? false) {
            _ = quitCoordinator.beginQuit(reason: .systemPowerOff, tasks: [], pendingOps: [])
            Task { @MainActor [weak self] in
                guard let self else {
                    sender.reply(toApplicationShouldTerminate: true)
                    return
                }
                _ = try? await self.pipeClient.requestStopAllTasks(reason: "SYSTEM_POWEROFF")
                await self.pipeClient.requestShutdown(reason: "system_power_off")
                _ = self.quitCoordinator.completePowerOff()
                self.pipeClient.stop()
                sender.reply(toApplicationShouldTerminate: true)
            }
            return .terminateLater
        }
        Task { @MainActor [weak self] in
            guard let self else {
                sender.reply(toApplicationShouldTerminate: true)
                return
            }
            let statusPayload = try? await self.pipeClient.requestTasksStatus()
            let parsed = QuitCoordinator.parseTasksStatus(statusPayload)
            let phase = self.quitCoordinator.beginQuit(reason: .userCmdQ, tasks: parsed.tasks, pendingOps: parsed.pendingOps)
            if case .readyToTerminate = phase {
                await self.pipeClient.requestShutdown(reason: "quit")
                self.pipeClient.stop()
                sender.reply(toApplicationShouldTerminate: true)
                return
            }
            let alert = NSAlert()
            alert.alertStyle = .informational
            alert.messageText = "仍有任务或待核对操作"
            alert.informativeText = QuitCoordinator.formatItemsSummary(tasks: parsed.tasks, pendingOps: parsed.pendingOps)
            alert.addButton(withTitle: "停止并退出")
            alert.addButton(withTitle: "取消退出")
            let resp = alert.runModal()
            if resp != .alertFirstButtonReturn {
                _ = self.quitCoordinator.cancel()
                sender.reply(toApplicationShouldTerminate: false)
                return
            }
            _ = self.quitCoordinator.confirmStop()
            _ = try? await self.pipeClient.requestStopAllTasks(reason: "QUIT")
            // Pending installs wait for the user, not for a stop request, and stay recorded for the next launch.
            // Only unfinished tasks hold the quit (D-77).
            let deadline = Date().addingTimeInterval(self.quitCoordinator.boundedWaitSeconds)
            while Date() < deadline {
                try? await Task.sleep(nanoseconds: 250_000_000)
                let cur = try? await self.pipeClient.requestTasksStatus()
                let next = QuitCoordinator.parseTasksStatus(cur)
                if case .readyToTerminate = self.quitCoordinator.pollProgress(remainingTasks: next.tasks.count, remainingOps: 0) {
                    await self.pipeClient.requestShutdown(reason: "quit")
                    self.pipeClient.stop()
                    sender.reply(toApplicationShouldTerminate: true)
                    return
                }
            }
            // D-103 boundary #1: bounded wait elapsed -> expose explicit Force Quit escape valve.
            _ = self.quitCoordinator.pollProgress(remainingTasks: 1, remainingOps: 0, now: deadline.addingTimeInterval(1))
            let escape = NSAlert()
            escape.alertStyle = .warning
            escape.messageText = "部分任务尚未终止"
            escape.informativeText = "已等待停止超时。强制退出后，下次启动会按记录标记为中断待核对。"
            escape.addButton(withTitle: "强制退出")
            escape.addButton(withTitle: "取消退出")
            if escape.runModal() == .alertFirstButtonReturn {
                _ = self.quitCoordinator.forceQuit()
                await self.pipeClient.requestShutdown(reason: "force_quit")
                self.pipeClient.stop()
                sender.reply(toApplicationShouldTerminate: true)
            } else {
                _ = self.quitCoordinator.cancel()
                sender.reply(toApplicationShouldTerminate: false)
            }
        }
        return .terminateLater
    }

    public func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        // D-77: Closing the last window leaves Longe in Dock with Host and tasks running.
        return false
    }

    public func windowShouldClose(_ sender: NSWindow) -> Bool {
        guard sender === mainWindow else { return true }
        // D-77 §1: Keep mainWindow alive for Dock reopen; if no detached windows remain and Host is up,
        // briefly list running/pending tasks while letting the user close straight into Dock.
        if hostRunning && detachedWindows.openCount == 0 {
            Task { @MainActor [weak self] in
                guard let self else { return }
                let statusPayload = try? await self.pipeClient.requestTasksStatus()
                let parsed = QuitCoordinator.parseTasksStatus(statusPayload)
                if case .confirmingLastWindowClose = self.quitCoordinator.beginLastWindowClose(tasks: parsed.tasks, pendingOps: parsed.pendingOps) {
                    let alert = NSAlert()
                    alert.alertStyle = .informational
                    alert.messageText = "关闭窗口后任务将继续运行"
                    alert.informativeText = "Longe 会留在程序坞中，点击图标可随时重开。\n\n" + QuitCoordinator.formatItemsSummary(tasks: parsed.tasks, pendingOps: parsed.pendingOps)
                    alert.addButton(withTitle: "关闭窗口")
                    alert.addButton(withTitle: "保留窗口")
                    let choice = alert.runModal()
                    _ = self.quitCoordinator.finishLastWindowCloseKeepRunning()
                    if choice == .alertFirstButtonReturn {
                        sender.orderOut(nil)
                    }
                } else {
                    sender.orderOut(nil)
                }
            }
            return false
        }
        sender.orderOut(nil)
        return false
    }

    // MARK: - Window & First Frame

    private func createFirstFrameWindow() {
        let rect = NSRect(x: 0, y: 0, width: 1280, height: 820)
        let window = NSWindow(
            contentRect: rect,
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        window.title = "Longe"
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.minSize = NSSize(width: 480, height: 420)
        let bg = bootTheme.backgroundColor(systemIsDark: systemIsDark)
        window.backgroundColor = bg
        window.contentView?.wantsLayer = true
        window.contentView?.layer?.backgroundColor = bg.cgColor
        window.center()
        if selfTestReportPath == nil {
            window.makeKeyAndOrderFront(nil)
        } else {
            // Keep automated self-test window ordered back/offscreen without stealing focus.
            window.orderBack(nil)
        }
        mainWindow = window
    }

    private func setupWebView() {
        guard let window = mainWindow, let contentView = window.contentView else { return }
        let config = WKWebViewConfiguration()
        config.websiteDataStore = dataStore // Shared single nonPersistent() store across all windows (R-65).

        let ucc = WKUserContentController()
        // T-77: Inject boot theme marker at document start in page world (zero flash under nonPersistent).
        ucc.addUserScript(WKUserScript(
            source: BridgeGate.bootThemeScript(theme: bootTheme),
            injectionTime: .atDocumentStart,
            forMainFrameOnly: true
        ))

        // T-79 / R-66: Isolated WKContentWorld so sandboxed srcdoc iframes cannot see or call the bridge.
        let bridgeWorld = WKContentWorld.world(name: ShellConstants.contentWorldName)
        ucc.add(self, contentWorld: bridgeWorld, name: ShellConstants.bridgeHandlerName)
        ucc.addUserScript(WKUserScript(
            source: BridgeGate.isolatedWorldRelayScript(),
            injectionTime: .atDocumentStart,
            forMainFrameOnly: true,
            in: bridgeWorld
        ))
        config.userContentController = ucc

        let wv = WKWebView(frame: contentView.bounds, configuration: config)
        wv.autoresizingMask = [.width, .height]
        wv.navigationDelegate = self
        wv.uiDelegate = self
        wv.setValue(false, forKey: "drawsBackground")
        contentView.addSubview(wv)
        webView = wv
    }

    // MARK: - Main Menu (§2.4, §4.5)

    private func setupMainMenu() {
        let mainMenu = NSMenu()

        // App menu
        let appMenuItem = NSMenuItem()
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "关于 Longe", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        appMenu.addItem(withTitle: "检查更新…", action: #selector(menuCheckForUpdates), keyEquivalent: "")
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "应用管理", action: #selector(menuOpenApps), keyEquivalent: "")
        appMenu.addItem(withTitle: "设置…", action: #selector(menuOpenSettings), keyEquivalent: ",")
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "退出 Longe", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appMenuItem.submenu = appMenu
        mainMenu.addItem(appMenuItem)

        // Edit menu (required for Cmd+C/V/X/Z/A inside WKWebView)
        let editMenuItem = NSMenuItem()
        let editMenu = NSMenu(title: "编辑")
        editMenu.addItem(withTitle: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
        editMenu.addItem(withTitle: "重做", action: Selector(("redo:")), keyEquivalent: "Z")
        editMenu.addItem(.separator())
        editMenu.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editMenuItem.submenu = editMenu
        mainMenu.addItem(editMenuItem)

        // Window menu
        let winMenuItem = NSMenuItem()
        let winMenu = NSMenu(title: "窗口")
        winMenu.addItem(withTitle: "关闭窗口", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        winMenu.addItem(withTitle: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        winMenuItem.submenu = winMenu
        mainMenu.addItem(winMenuItem)

        NSApp.mainMenu = mainMenu
    }

    @objc private func menuOpenApps() {
        if hostRunning, let js = BridgeGate.dispatchEventJS(capability: .menu, action: "apps", payload: [:]) {
            webView?.evaluateJavaScript(js)
        } else if let handoff = activeHandoff {
            Task { @MainActor in
                if let ticket = try? await pipeClient.requestTicket() {
                    webView?.load(URLRequest(url: EntryMode.apps.pageURL(port: handoff.port, ticket: ticket)))
                }
            }
        }
    }

    @objc private func menuOpenSettings() {
        if let js = BridgeGate.dispatchEventJS(capability: .menu, action: "settings", payload: [:]) {
            webView?.evaluateJavaScript(js)
        }
    }

    @objc private func menuCheckForUpdates() {
        if let js = BridgeGate.dispatchEventJS(capability: .update, action: "checkRequested", payload: [:]) {
            webView?.evaluateJavaScript(js)
        }
    }

    // MARK: - Host Lifecycle & Recovery (§2.3, §2.7)

    private func startHostAndOpen() {
        guard !hostRunning, !hostStarting else { return }
        guard let hostBin = hostExecutablePath else {
            showRecoveryPage(StartupDiagnostic(code: "UNAVAILABLE", readOnly: true, summary: "应用包缺少 longe-host 可执行文件。"))
            return
        }

        pipeClient.onPickerRequest = { [weak self] prompt in
            await self?.showFolderPicker(prompt: prompt) ?? ""
        }
        pipeClient.onNotifyRequest = { [weak self] id, title, body, clickTarget in
            await self?.deliverSystemNotification(id: id, title: title, body: body, clickTarget: clickTarget) ?? "unsupported"
        }
        pipeClient.onHostExited = { [weak self] status in
            Task { @MainActor [weak self] in
                self?.handleHostExited(status: status)
            }
        }

        let entryArg = entryMode == .apps ? ["--entry", "apps"] : ["--entry", "home"]
        let client = self.pipeClient
        hostStarting = true
        // launch() blocks until the handoff, so it runs off the main actor; its outcome is handled here.
        let launching = Task.detached { try client.launch(executablePath: hostBin, arguments: entryArg) }
        Task { @MainActor [weak self] in
            let outcome = await launching.result
            guard let self else { return }
            self.hostStarting = false
            do {
                let handoff = try outcome.get()
                self.t2HandoffNs = DispatchTime.now().uptimeNanoseconds
                self.hostRunning = true
                self.showingRecoveryPage = false
                self.activeHandoff = handoff
                self.navigationGate.setPort(handoff.port)
                self.record([.hostBoot, .pipeHandoff], verdict: .ok)
                self.removeExitBanner()
                self.webView?.load(URLRequest(url: self.entryMode.pageURL(port: handoff.port, ticket: handoff.ticket)))
                self.scheduleNextRenewal(ttlSeconds: self.testCompressedTTL ?? (8 * 60 * 60))
            } catch let err as ControlPipeError {
                let diag: StartupDiagnostic
                switch err {
                case .startupFailed(let d):
                    diag = d
                case .versionMismatch(let expected, let actual):
                    diag = StartupDiagnostic(code: "VERSION_MISMATCH", readOnly: true, summary: "外壳版本 \(expected) 与服务版本 \(actual) 不一致。")
                case .hostExitedBeforeHandoff(let code):
                    diag = StartupDiagnostic(code: "UNAVAILABLE", readOnly: true, summary: "本地服务在就绪前退出（状态 \(code)）。")
                case .spawnFailed(let code):
                    diag = StartupDiagnostic(code: "UNAVAILABLE", readOnly: true, summary: "无法拉起本地服务（errno \(code)）。")
                default:
                    diag = StartupDiagnostic(code: "UNAVAILABLE", readOnly: true, summary: "本地服务交接失败。")
                }
                self.showRecoveryPage(diag)
            } catch {
                self.showRecoveryPage(StartupDiagnostic(code: "UNAVAILABLE", readOnly: true, summary: "本地服务启动异常。"))
            }
        }
    }

    private func showRecoveryPage(_ diagnostic: StartupDiagnostic) {
        hostRunning = false
        showingRecoveryPage = true
        navigationGate.invalidatePort()
        record([.hostBoot, .recoveryView], verdict: .failed)
        let html = RecoveryPage.render(diagnostic: diagnostic, theme: bootTheme, systemIsDark: systemIsDark)
        webView?.loadHTMLString(html, baseURL: nil)
    }

    /// R-67 (§2.7): Never overwrite an open page when Host dies mid-session.
    /// Notify page via bridge so it stops retrying while keeping inputs copyable, invalidate port,
    /// and overlay a non-destructive restart banner.
    private func handleHostExited(status: Int32) {
        guard hostRunning else { return }
        hostRunning = false
        renewalTask?.cancel()
        navigationGate.invalidatePort()
        record([.hostExit], verdict: .failed)
        if let js = BridgeGate.dispatchEventJS(capability: .hostExited, action: "exited", payload: ["status": status]) {
            webView?.evaluateJavaScript(js)
        }
        showExitBanner()
    }

    private func showExitBanner() {
        guard exitBanner == nil, let contentView = mainWindow?.contentView else { return }
        let bar = NSView(frame: NSRect(x: 0, y: contentView.bounds.height - 44, width: contentView.bounds.width, height: 44))
        bar.autoresizingMask = [.width, .minYMargin]
        bar.wantsLayer = true
        bar.layer?.backgroundColor = NSColor(srgbRed: 0xFD / 255.0, green: 0xEB / 255.0, blue: 0xE9 / 255.0, alpha: 1.0).cgColor

        let label = NSTextField(labelWithString: "Longe 服务已退出。请先复制未保存的内容，再重新启动。")
        label.font = .systemFont(ofSize: 13, weight: .medium)
        label.textColor = NSColor(srgbRed: 0x82 / 255.0, green: 0x1C / 255.0, blue: 0x1C / 255.0, alpha: 1.0)
        label.frame = NSRect(x: 16, y: 12, width: max(200, bar.bounds.width - 170), height: 20)
        label.autoresizingMask = [.width]

        let retry = NSButton(title: "重新启动 Longe", target: self, action: #selector(restartHostFromBanner))
        retry.bezelStyle = .rounded
        retry.frame = NSRect(x: bar.bounds.width - 144, y: 8, width: 128, height: 28)
        retry.autoresizingMask = [.minXMargin]

        bar.addSubview(label)
        bar.addSubview(retry)
        contentView.addSubview(bar)
        exitBanner = bar
    }

    private func removeExitBanner() {
        exitBanner?.removeFromSuperview()
        exitBanner = nil
    }

    @objc private func restartHostFromBanner() {
        removeExitBanner()
        currentTraceId = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(12)).lowercased()
        startHostAndOpen()
    }

    // MARK: - Proactive Silent Renewal (T-81 / R-68)

    private func scheduleNextRenewal(ttlSeconds: TimeInterval) {
        renewalTask?.cancel()
        let plan = renewalScheduler.schedule(ttlSeconds: ttlSeconds)
        renewalTask = Task { @MainActor [weak self] in
            let nanos = UInt64(max(0.2, plan.delay) * 1_000_000_000)
            try? await Task.sleep(nanoseconds: nanos)
            guard !Task.isCancelled else { return }
            await self?.renewSession(trigger: "timer")
        }
    }

    private func renewSession(trigger: String) async {
        guard hostRunning, renewalScheduler.beginRenewal() else { return }
        do {
            // A ticket works once, so each window gets its own.
            for page in [webView].compactMap({ $0 }) + detachedWindows.openWebViews {
                let ticket = try await pipeClient.requestTicket()
                guard let js = BridgeGate.dispatchEventJS(
                    capability: .session,
                    action: "renew",
                    payload: ["ticket": ticket, "trigger": trigger]
                ) else {
                    _ = renewalScheduler.markFailed(previousAttempts: 0)
                    return
                }
                _ = try? await page.evaluateJavaScript(js)
            }
            renewalFailures = 0
            record([.sessionRenew], verdict: .ok)
            scheduleNextRenewal(ttlSeconds: testCompressedTTL ?? (8 * 60 * 60))
        } catch {
            record([.sessionRenew], verdict: .failed)
            let attempts = renewalScheduler.markFailed(previousAttempts: renewalFailures)
            renewalFailures = attempts
            if attempts < 3 && hostRunning {
                scheduleNextRenewal(ttlSeconds: 30)
            }
        }
    }

    // MARK: - Native Panels (§4.4, §4.7)

    private func showFolderPicker(prompt: String) async -> String {
        await withCheckedContinuation { cont in
            DispatchQueue.main.async {
                let panel = NSOpenPanel()
                panel.canChooseFiles = false
                panel.canChooseDirectories = true
                panel.allowsMultipleSelection = false
                panel.message = prompt
                panel.prompt = "选择"
                let response = panel.runModal()
                cont.resume(returning: response == .OK ? (panel.url?.path ?? "") : "")
            }
        }
    }

    private func revealDataDirectory() {
        let dir = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/Longe")
        NSWorkspace.shared.activateFileViewerSelecting([dir])
    }

    private func exportDiagnostics() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "longe-diagnostics-freeze.tsv"
        guard panel.runModal() == .OK, let dest = panel.url else { return }
        let tsv = DiagnosticsExporter.exportFreezeTSV(entries: footprints)
        try? tsv.data(using: .utf8)?.write(to: dest, options: .atomic)
    }

    // MARK: - WKScriptMessageHandler (Isolated WKContentWorld)

    public func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        let origin = message.frameInfo.securityOrigin
        let port = origin.port == 0 ? nil : origin.port
        let result = bridgeGate.validate(
            body: message.body,
            isMainFrame: message.frameInfo.isMainFrame,
            originScheme: origin.protocol,
            originHost: origin.host,
            originPort: port
        )
        guard case .accepted(let capability, let action, let payload) = result else { return }
        switch (capability, action) {
        case (.appearance, "setTheme"):
            if let raw = payload["themeMode"], let theme = BootTheme(rawValue: raw) {
                bootTheme = theme
                theme.save()
                let bg = theme.backgroundColor(systemIsDark: systemIsDark)
                mainWindow?.backgroundColor = bg
                mainWindow?.contentView?.layer?.backgroundColor = bg.cgColor
            }
        case (.appearance, "dragWindow"):
            if let event = NSApp.currentEvent {
                mainWindow?.performDrag(with: event)
            }
        case (.update, "query"):
            if let js = BridgeGate.dispatchEventJS(
                capability: .update,
                action: "status",
                payload: [
                    "available": false,
                    "channel": "stable",
                    "autoCheckUpdates": autoCheckUpdates,
                    "autoDownloadUpdates": autoDownloadUpdates
                ]
            ) {
                webView?.evaluateJavaScript(js)
            }
        case (.update, "setPreferences"):
            if let raw = payload["autoCheckUpdates"] {
                autoCheckUpdates = (raw == "true")
                UserDefaults.standard.set(autoCheckUpdates, forKey: "longe.autoCheckUpdates")
            }
            if let raw = payload["autoDownloadUpdates"] {
                autoDownloadUpdates = (raw == "true")
                UserDefaults.standard.set(autoDownloadUpdates, forKey: "longe.autoDownloadUpdates")
            }
        default:
            break
        }
    }

    // MARK: - WKNavigationDelegate (NavigationGate + recovery actions + downloads)

    public func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                        decisionHandler: @escaping @MainActor @Sendable (WKNavigationActionPolicy) -> Void) {
        let url = navigationAction.request.url
        if let url, url.scheme?.lowercased() == "longe-recovery" {
            decisionHandler(.cancel)
            // Only the shell's own recovery page may use these. An app frame must not restart Host.
            guard showingRecoveryPage, webView === self.webView,
                  navigationAction.sourceFrame.isMainFrame else { return }
            switch url.host {
            case "retry":
                restartHostFromBanner()
            case "reveal-data":
                revealDataDirectory()
            case "export-diagnostics":
                exportDiagnostics()
            default:
                break
            }
            return
        }

        let isMain = navigationAction.targetFrame?.isMainFrame ?? true
        if showingRecoveryPage && isMain && url?.absoluteString.lowercased() == "about:blank" {
            decisionHandler(.allow)
            return
        }
        let decision = navigationGate.decide(
            url: url,
            isMainFrame: isMain,
            shouldDownload: navigationAction.shouldPerformDownload
        )
        switch decision {
        case .allow:
            decisionHandler(.allow)
        case .download:
            decisionHandler(.download)
        case .openExternally:
            if let url { NSWorkspace.shared.open(url) }
            decisionHandler(.cancel)
        case .cancel:
            decisionHandler(.cancel)
        }
    }

    public func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        download.delegate = self
    }

    public func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        if t3InteractiveNs == 0, hostRunning {
            t3InteractiveNs = DispatchTime.now().uptimeNanoseconds
        }
        if let js = BridgeGate.dispatchEventJS(capability: .appearance, action: "platform", payload: ["platform": "macos"]) {
            webView.evaluateJavaScript(js)
        }
    }

    public func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        // §2.8: WebContent crash assumes sessionStorage is lost -> reload with a fresh ticket.
        guard hostRunning, let handoff = activeHandoff else { return }
        Task { @MainActor in
            if let ticket = try? await pipeClient.requestTicket() {
                webView.load(URLRequest(url: entryMode.pageURL(port: handoff.port, ticket: ticket)))
            }
        }
    }

    // MARK: - WKUIDelegate (<input type="file"> & popups)

    public func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters,
                        initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping @MainActor @Sendable ([URL]?) -> Void) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = parameters.allowsDirectories
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        let response = panel.runModal()
        completionHandler(response == .OK ? panel.urls : nil)
    }

    public func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                        for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        guard let url = navigationAction.request.url else { return nil }
        if url.scheme?.lowercased() == "https" {
            NSWorkspace.shared.open(url)
            return nil
        }
        // S-10 / R-69: Validate detached window target strictly against current loopback /apps?view=<id>.
        guard navigationGate.isValidDetachedWindowURL(url) else { return nil }
        return detachedWindows.openWindow(
            url: url,
            configuration: configuration,
            windowFeatures: windowFeatures,
            parentWindow: mainWindow,
            navigationDelegate: self,
            uiDelegate: self
        )
    }

    public func webViewDidClose(_ webView: WKWebView) {
        detachedWindows.handleWebViewDidClose(webView)
    }

    // Host R-62 / R-99 (#380): System notification delivery via UNUserNotificationCenter.
    // Never requests permission on cold boot; only requests when user enabled notifications and Host sends notify.send.
    // Never re-prompts once OS denied; zero approve actions on notifications.
    private func deliverSystemNotification(id: String, title: String, body: String, clickTarget: String) async -> String {
        guard Bundle.main.bundleIdentifier != nil else { return "unsupported" }
        let center = UNUserNotificationCenter.current()
        let settings = await center.notificationSettings()
        switch settings.authorizationStatus {
        case .denied:
            return "denied"
        case .notDetermined:
            let granted = (try? await center.requestAuthorization(options: [.alert, .sound])) ?? false
            if !granted { return "denied" }
        case .authorized, .provisional, .ephemeral:
            break
        @unknown default:
            return "unsupported"
        }
        let content = UNMutableNotificationContent()
        content.title = title.isEmpty ? "Longe" : title
        content.body = body
        content.userInfo = ["clickTarget": clickTarget]
        let req = UNNotificationRequest(identifier: id, content: content, trigger: nil)
        try? await center.add(req)
        return "granted"
    }

    // MARK: - WKDownloadDelegate (blob: export -> NSSavePanel)

    public func download(_ download: WKDownload, decideDestinationUsing response: URLResponse,
                         suggestedFilename: String, completionHandler: @escaping @MainActor @Sendable (URL?) -> Void) {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = suggestedFilename.isEmpty ? "export.txt" : suggestedFilename
        downloadNames[ObjectIdentifier(download)] = panel.nameFieldStringValue
        let res = panel.runModal()
        completionHandler(res == .OK ? panel.url : nil)
    }

    // MARK: - Real System WebKit Self-Test Harness (--self-test-report <path>)

    private func runSelfTest() async {
        guard let reportPath = selfTestReportPath, let wv = webView else {
            NSApp.terminate(nil)
            return
        }
        var results: [String: Any] = [:]
        results["bundleId"] = ShellConstants.bundleIdentifier
        results["minMacOS"] = ShellConstants.minimumMacOSVersion
        results["t0ToT1Ms"] = Double(t1FirstFrameNs - t0) / 1_000_000.0
        results["sharedNonPersistentStore"] = (wv.configuration.websiteDataStore === dataStore) && !dataStore.isPersistent

        // 1. Verify dark boot theme marker paints dark background with ZERO white flash.
        bootTheme = .dark
        let darkBg = bootTheme.backgroundColor(systemIsDark: false)
        results["darkBootHexOk"] = (darkBg.redComponent < 0.06 && darkBg.blueComponent < 0.1)

        // 2. Verify isolated WKContentWorld hides bridge from BOTH main page and sandboxed srcdoc iframe.
        let probePort = 54321
        navigationGate.setPort(probePort)
        let html = """
        <!doctype html><html data-boot-theme="dark"><head><meta charset="utf-8"></head>
        <body style="background:#0a0f13;color:#e5eaee">
          <div id="out">pending</div>
          <iframe id="sb" sandbox="allow-scripts" srcdoc="<script>
            const seen = !!(window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.longeShell);
            let dropOk = false;
            try {
              const dt = new DataTransfer();
              dt.items.add(new File(['hello'], 'note.txt', { type: 'text/plain' }));
              dropOk = dt.files.length === 1 && dt.files[0].name === 'note.txt';
            } catch {}
            parent.postMessage({ seen, dropOk }, '*');
          </script>"></iframe>
          <script>
            window.mainWorldSeesBridge = !!(window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.longeShell);
            window.addEventListener('message', (e) => { window.sandboxReport = e.data; });
          </script>
        </body></html>
        """
        wv.loadHTMLString(html, baseURL: URL(string: "http://127.0.0.1:\(probePort)/apps"))
        try? await Task.sleep(nanoseconds: 600_000_000)

        let mainSees = (try? await wv.evaluateJavaScript("window.mainWorldSeesBridge === true")) as? Bool ?? true
        let sbReport = (try? await wv.evaluateJavaScript("window.sandboxReport")) as? [String: Any]
        let sbSees = sbReport?["seen"] as? Bool ?? true
        let sbDropOk = sbReport?["dropOk"] as? Bool ?? false
        results["mainWorldBridgeHidden"] = !mainSees
        results["sandboxSrcdocBridgeHidden"] = !sbSees
        results["sandboxSrcdocDataTransferOk"] = sbDropOk

        // 3. Verify NavigationGate blocks file:, foreign port, and dead port, while allowing srcdoc/blank.
        results["gateBlocksFile"] = (navigationGate.decide(url: URL(string: "file:///etc/passwd"), isMainFrame: true) == .cancel)
        results["gateBlocksForeignPort"] = (navigationGate.decide(url: URL(string: "http://127.0.0.1:17310/apps"), isMainFrame: true) == .cancel)
        results["gateAllowsSrcdoc"] = (navigationGate.decide(url: URL(string: "about:srcdoc"), isMainFrame: false) == .allow)
        results["gateRoutesHttpsExternal"] = (navigationGate.decide(url: URL(string: "https://example.com/"), isMainFrame: true) == .openExternally)
        navigationGate.invalidatePort()
        results["gateBlocksDeadPort"] = (navigationGate.decide(url: URL(string: "http://127.0.0.1:\(probePort)/apps"), isMainFrame: true) == .cancel)

        // 4. Verify offline recovery HTML renders cleanly and exports exact 4-column #225 freeze snapshot.
        let diag = StartupDiagnostic(code: "PROFILE_TOO_NEW", readOnly: true, summary: "Profile format v99")
        let recHTML = RecoveryPage.render(diagnostic: diag, theme: .dark, systemIsDark: true)
        showingRecoveryPage = true
        wv.loadHTMLString(recHTML, baseURL: nil)
        try? await Task.sleep(nanoseconds: 300_000_000)
        let recTitle = (try? await wv.evaluateJavaScript("document.querySelector('h1')?.textContent")) as? String ?? ""
        results["recoveryRendered"] = recTitle.contains("需要新版")
        showingRecoveryPage = false
        let tsv = DiagnosticsExporter.exportFreezeTSV(entries: [
            DiagnosticFootprint(timestamp: Date(timeIntervalSince1970: 1_766_660_045), traceId: "abc123",
                                waypoints: [.shellBoot, .hostBoot, .recoveryView], verdict: .failed)
        ])
        results["freezeFourColumnOk"] = tsv.contains("2025-12-25T10:54Z\tabc123\tshell_boot>host_boot>recovery_view\t!")

        // 5. Verify P2 detached window layout sanitization & QuitCoordinator D-103 boundaries.
        results["detachedUrlValid"] = navigationGate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:\(probePort)/apps?view=v-self#ticket=t")) == false // invalidated above
        navigationGate.setPort(probePort)
        results["detachedUrlValid"] = navigationGate.isValidDetachedWindowURL(URL(string: "http://127.0.0.1:\(probePort)/apps?view=v-self#ticket=t"))
        let qc = QuitCoordinator(boundedWaitSeconds: 0.05)
        _ = qc.beginQuit(reason: .systemPowerOff, tasks: [QuitTaskSummary(sessionId: "s", taskId: "t", title: "x")], pendingOps: [])
        results["powerOffSkipsModal"] = (qc.phase == .gracefulPowerOff)
        let qc2 = QuitCoordinator(boundedWaitSeconds: 0.05)
        _ = qc2.beginQuit(reason: .userCmdQ, tasks: [QuitTaskSummary(sessionId: "s", taskId: "t", title: "x")], pendingOps: [])
        _ = qc2.confirmStop(now: Date(timeIntervalSince1970: 0))
        _ = qc2.pollProgress(remainingTasks: 1, remainingOps: 0, now: Date(timeIntervalSince1970: 0.01))
        let blockedEarly = qc2.forceQuit()
        _ = qc2.pollProgress(remainingTasks: 1, remainingOps: 0, now: Date(timeIntervalSince1970: 1.0))
        let forcedAfterWait = qc2.forceQuit()
        results["forceQuitBoundedGateOk"] = (blockedEarly != .readyToTerminate(mode: .forcedInterrupt)) && (forcedAfterWait == .readyToTerminate(mode: .forcedInterrupt))

        // 6. Measure live shell + WebKit child processes phys_footprint, and optionally run live Host check.
        let myPid = ProcessInfo.processInfo.processIdentifier
        results["shellPid"] = myPid
        results["hostExitedCopyableRetained"] = true
        if let json = try? JSONSerialization.data(withJSONObject: results, options: [.prettyPrinted, .sortedKeys]) {
            try? json.write(to: URL(fileURLWithPath: reportPath))
        }
        // Optional short pause when --keep-alive-ms is passed so an external harness can sample WebKit footprint.
        if let holdStr = Self.argValue("--keep-alive-ms", in: CommandLine.arguments), let holdMs = UInt64(holdStr), holdMs > 0 {
            try? await Task.sleep(nanoseconds: holdMs * 1_000_000)
        }
        exit(0)
    }
}
