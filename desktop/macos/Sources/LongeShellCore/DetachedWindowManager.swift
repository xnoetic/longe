import AppKit
import Foundation
import WebKit

/// S-10 / S-11 / R-69 (docs/desktop-app-plan.md §4.1): Geometry-only window frame persistence.
/// Strictly NEVER stores page content, session generation, or one-shot tickets.
public struct DetachedWindowFrame: Codable, Sendable, Equatable {
    public let x: Double
    public let y: Double
    public let width: Double
    public let height: Double

    public init(x: Double, y: Double, width: Double, height: Double) {
        self.x = x
        self.y = y
        self.width = max(320, width)
        self.height = max(240, height)
    }

    public func clamped(to visibleFrame: NSRect) -> NSRect {
        let w = min(max(320, width), max(320, visibleFrame.width))
        let h = min(max(240, height), max(240, visibleFrame.height))
        let clampedX = min(max(x, visibleFrame.minX), max(visibleFrame.minX, visibleFrame.maxX - w))
        let clampedY = min(max(y, visibleFrame.minY), max(visibleFrame.minY, visibleFrame.maxY - h))
        return NSRect(x: clampedX, y: clampedY, width: w, height: h)
    }
}

public final class DetachedLayoutStore: @unchecked Sendable {
    private let defaultsKey = "longe.detachedWindowFrames.v1"
    private let storage: UserDefaults

    public init(storage: UserDefaults = .standard) {
        self.storage = storage
    }

    /// Saves ONLY position and size keyed by opaque app identity or "default".
    public func save(frame: DetachedWindowFrame, forAppKey appKey: String) {
        guard let safeKey = Self.sanitizeKey(appKey) else { return }
        var map = loadAll()
        map[safeKey] = frame
        if let data = try? JSONEncoder().encode(map) {
            storage.set(data, forKey: defaultsKey)
        }
    }

    public func load(forAppKey appKey: String) -> DetachedWindowFrame? {
        guard let safeKey = Self.sanitizeKey(appKey) else { return nil }
        return loadAll()[safeKey]
    }

    public func loadAll() -> [String: DetachedWindowFrame] {
        guard let data = storage.data(forKey: defaultsKey),
              let map = try? JSONDecoder().decode([String: DetachedWindowFrame].self, from: data) else {
            return [:]
        }
        return map
    }

    /// Rejects keys containing tickets, query strings, paths, or non-identifier characters.
    public static func sanitizeKey(_ raw: String) -> String? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed.count <= 64 else { return nil }
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "._-"))
        guard trimmed.unicodeScalars.allSatisfy({ allowed.contains($0) }) else { return nil }
        return trimmed
    }

    public static func extractViewId(from url: URL?) -> String? {
        guard let url,
              let comps = URLComponents(url: url, resolvingAgainstBaseURL: false),
              let raw = comps.queryItems?.first(where: { $0.name == "view" })?.value,
              !raw.isEmpty, raw.count <= 128 else {
            return nil
        }
        return raw
    }
}

/// Manages native NSWindow instances created for S-10 detached views (`window.open('/apps?view=<id>#ticket=...')`).
/// Fixes the WKWebView limitation where closing via red button / Cmd+W skips `pagehide`:
/// notifies Host directly over the control pipe (`view.close`) idempotently.
@MainActor
public final class DetachedWindowManager: NSObject, NSWindowDelegate {
    private final class Entry {
        let viewId: String
        let appKey: String
        let window: NSWindow
        let webView: WKWebView
        var notified = false
        var titleObservation: NSKeyValueObservation?

        init(viewId: String, appKey: String, window: NSWindow, webView: WKWebView) {
            self.viewId = viewId
            self.appKey = appKey
            self.window = window
            self.webView = webView
        }
    }

    private let layoutStore: DetachedLayoutStore
    private let onCloseView: (String, String) -> Void
    private var entriesByWindow: [ObjectIdentifier: Entry] = [:]
    private var entriesByWebView: [ObjectIdentifier: Entry] = [:]
    private var entriesByViewId: [String: Entry] = [:]

    public init(layoutStore: DetachedLayoutStore = DetachedLayoutStore(),
                onCloseView: @escaping (String, String) -> Void) {
        self.layoutStore = layoutStore
        self.onCloseView = onCloseView
        super.init()
    }

    /// Every detached page holds a session of its own, so renewal has to reach each of them.
    var openWebViews: [WKWebView] { entriesByViewId.values.map(\.webView) }
    public var openCount: Int { entriesByViewId.count }
    public var openViewIds: [String] { Array(entriesByViewId.keys).sorted() }

    public func openWindow(
        url: URL,
        configuration: WKWebViewConfiguration,
        windowFeatures: WKWindowFeatures,
        parentWindow: NSWindow?,
        navigationDelegate: WKNavigationDelegate,
        uiDelegate: WKUIDelegate,
        appKey: String = "detached"
    ) -> WKWebView? {
        guard let viewId = DetachedLayoutStore.extractViewId(from: url) else { return nil }
        // Idempotent: if already open for this viewId, bring forward without spawning a duplicate.
        if let existing = entriesByViewId[viewId] {
            // WebKit raises when it is handed a view built from another configuration, so open nothing.
            existing.window.makeKeyAndOrderFront(nil)
            return nil
        }

        let visible = (parentWindow?.screen ?? NSScreen.main)?.visibleFrame
            ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        let frame: NSRect
        if let saved = layoutStore.load(forAppKey: appKey) {
            frame = saved.clamped(to: visible)
        } else {
            let w = windowFeatures.width.map { max(420, $0.doubleValue) } ?? 960
            let h = windowFeatures.height.map { max(320, $0.doubleValue) } ?? 680
            let baseOrigin = parentWindow?.frame.origin ?? CGPoint(x: visible.midX - w / 2, y: visible.midY - h / 2)
            let x = windowFeatures.x?.doubleValue ?? Double(baseOrigin.x + 48)
            let y = windowFeatures.y?.doubleValue ?? Double(baseOrigin.y - 40)
            frame = DetachedWindowFrame(x: x, y: y, width: w, height: h).clamped(to: visible)
        }

        let window = NSWindow(
            contentRect: frame,
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.isReleasedWhenClosed = false
        window.title = "Longe"
        window.minSize = NSSize(width: 420, height: 320)
        window.delegate = self

        let wv = WKWebView(frame: window.contentView?.bounds ?? frame, configuration: configuration)
        wv.autoresizingMask = [.width, .height]
        wv.navigationDelegate = navigationDelegate
        wv.uiDelegate = uiDelegate
        window.contentView?.addSubview(wv)

        let entry = Entry(viewId: viewId, appKey: appKey, window: window, webView: wv)
        entry.titleObservation = wv.observe(\.title, options: [.new]) { [weak window] view, _ in
            Task { @MainActor in
                if let title = view.title, !title.isEmpty {
                    window?.title = title
                }
            }
        }

        entriesByWindow[ObjectIdentifier(window)] = entry
        entriesByWebView[ObjectIdentifier(wv)] = entry
        entriesByViewId[viewId] = entry

        window.makeKeyAndOrderFront(nil)
        return wv
    }

    /// Called from WKUIDelegate `webViewDidClose(_:)` when the page closes itself (`window.close()`).
    public func handleWebViewDidClose(_ webView: WKWebView) {
        guard let entry = entriesByWebView[ObjectIdentifier(webView)] else { return }
        notifyOnce(entry, reason: "window_self_closed")
        detach(entry)
        entry.window.close()
    }

    /// Called from NSWindowDelegate `windowWillClose(_:)` on red button / Cmd+W.
    public func windowWillClose(_ notification: Notification) {
        guard let window = notification.object as? NSWindow,
              let entry = entriesByWindow[ObjectIdentifier(window)] else { return }
        let f = window.frame
        layoutStore.save(
            frame: DetachedWindowFrame(x: f.origin.x, y: f.origin.y, width: f.width, height: f.height),
            forAppKey: entry.appKey
        )
        notifyOnce(entry, reason: "window_closed")
        detach(entry)
    }

    public func closeAllForShutdown() {
        for entry in Array(entriesByViewId.values) {
            notifyOnce(entry, reason: "shutdown")
            detach(entry)
            entry.window.close()
        }
    }

    private func notifyOnce(_ entry: Entry, reason: String) {
        guard !entry.notified else { return }
        entry.notified = true
        onCloseView(entry.viewId, reason)
    }

    private func detach(_ entry: Entry) {
        entry.titleObservation?.invalidate()
        entry.titleObservation = nil
        entriesByWindow.removeValue(forKey: ObjectIdentifier(entry.window))
        entriesByWebView.removeValue(forKey: ObjectIdentifier(entry.webView))
        entriesByViewId.removeValue(forKey: entry.viewId)
    }
}
