import AppKit
import Darwin
import Foundation
import OSLog
import QuartzCore
import WebKit

// #236 (M12 01 PR-0): Empty AppKit first-frame physical floor probe (docs/desktop-app-plan.md §3.1 / §3.2).
// Compiles with Command Line Tools swiftc (no Xcode required).
// Measures T0 (kernel process creation via sysctl KERN_PROC_PID) -> main -> NSApplication ready -> T1 first draw.
// Optional --probe-webview measures creating a blank WKWebView AFTER first frame (non-blocking delta).
// Optional --hold-ms <N> keeps the process alive briefly so the parent script can sample /usr/bin/footprint.

private func kernelStartEpochMs() -> Double {
    var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()]
    var info = kinfo_proc()
    var size = MemoryLayout<kinfo_proc>.size
    let rc = sysctl(&mib, UInt32(mib.count), &info, &size, nil, 0)
    guard rc == 0, size == MemoryLayout<kinfo_proc>.size, info.kp_proc.p_starttime.tv_sec > 0 else {
        fputs("No kernel process start time is available.\n", stderr)
        exit(EXIT_FAILURE)
    }
    let tv = info.kp_proc.p_starttime
    return Double(tv.tv_sec) * 1000.0 + Double(tv.tv_usec) / 1000.0
}

private let t0EpochMs = kernelStartEpochMs()
private let tMainEpochMs = Date().timeIntervalSince1970 * 1000.0

private final class FloorAppDelegate: NSObject, NSApplicationDelegate {
    private let probeWebView: Bool
    private let holdMs: Int
    private let signpostLog = OSLog(subsystem: "ai.longe.perf.pr0", category: "startup")
    private let signpostId: OSSignpostID
    private var window: NSWindow?
    private var webView: WKWebView?
    private var appReadyEpochMs: Double = 0
    private var t1FirstDrawEpochMs: Double = 0
    private var wkCreateMs: Double?

    init(probeWebView: Bool, holdMs: Int) {
        self.probeWebView = probeWebView
        self.holdMs = holdMs
        self.signpostId = OSSignpostID(log: signpostLog)
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        appReadyEpochMs = Date().timeIntervalSince1970 * 1000.0
        os_signpost(.begin, log: signpostLog, name: "EmptyAppKitFirstFrame", signpostID: signpostId)

        let rect = NSRect(x: -10000, y: -10000, width: 1024, height: 720)
        let win = NSWindow(
            contentRect: rect,
            styleMask: [.titled, .closable, .resizable],
            backing: .buffered,
            defer: false
        )
        win.title = "Longe PR-0 Floor"
        win.isReleasedWhenClosed = false
        win.backgroundColor = NSColor(srgbRed: 0.97, green: 0.96, blue: 0.93, alpha: 1.0)
        win.orderFrontRegardless()
        win.displayIfNeeded()
        CATransaction.flush()
        self.window = win

        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.t1FirstDrawEpochMs = Date().timeIntervalSince1970 * 1000.0
            os_signpost(.end, log: self.signpostLog, name: "EmptyAppKitFirstFrame", signpostID: self.signpostId)

            if self.probeWebView {
                let start = DispatchTime.now().uptimeNanoseconds
                let cfg = WKWebViewConfiguration()
                cfg.websiteDataStore = .nonPersistent()
                let view = WKWebView(frame: NSRect(x: 0, y: 0, width: 1024, height: 720), configuration: cfg)
                let end = DispatchTime.now().uptimeNanoseconds
                self.webView = view
                self.wkCreateMs = Double(end - start) / 1_000_000.0
            }

            self.emitReport()
            if self.holdMs > 0 {
                DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(self.holdMs)) {
                    NSApp.terminate(nil)
                }
            } else {
                NSApp.terminate(nil)
            }
        }
    }

    private func emitReport() {
        guard t0EpochMs <= tMainEpochMs, tMainEpochMs <= appReadyEpochMs, appReadyEpochMs <= t1FirstDrawEpochMs else {
            fputs("Invalid process or wall-clock timing.\n", stderr)
            exit(EXIT_FAILURE)
        }
        var payload: [String: Any] = [
            "pid": Int(getpid()),
            "t0EpochMs": t0EpochMs,
            "mainMs": max(0.0, tMainEpochMs - t0EpochMs),
            "appReadyMs": max(0.0, appReadyEpochMs - t0EpochMs),
            "t1FirstDrawMs": max(0.0, t1FirstDrawEpochMs - t0EpochMs),
            "probeWebView": probeWebView
        ]
        if let wk = wkCreateMs {
            payload["wkWebViewCreateMs"] = wk
        }
        if let data = try? JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys]),
           let text = String(data: data, encoding: .utf8) {
            print(text)
            fflush(stdout)
        }
    }
}

let args = CommandLine.arguments
let probeWebView = args.contains("--probe-webview")
var holdMs = 0
if let idx = args.firstIndex(of: "--hold-ms"), idx + 1 < args.count, let parsed = Int(args[idx + 1]) {
    holdMs = max(0, min(parsed, 10_000))
}

private let app = NSApplication.shared
app.setActivationPolicy(.prohibited)
private let delegate = FloorAppDelegate(probeWebView: probeWebView, holdMs: holdMs)
app.delegate = delegate
app.run()
