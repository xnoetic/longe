import Foundation

/// T-66 / R-55 (docs/desktop-app-plan.md §4.3): NavigationGate covering main frame AND subframes.
/// Taken from the reviewed legacy gate design and hardened for sandboxed srcdoc apps and blob downloads.
public enum NavigationDecision: Sendable, Equatable {
    case allow
    case download
    case openExternally
    case cancel
}

public final class NavigationGate: @unchecked Sendable {
    private let lock = NSLock()
    private var port: Int?
    private var blockedCount: Int = 0

    public init(port: Int?) {
        self.port = port
    }

    public var activePort: Int? {
        lock.lock()
        defer { lock.unlock() }
        return port
    }

    public var cancelledNavigations: Int {
        lock.lock()
        defer { lock.unlock() }
        return blockedCount
    }

    public func setPort(_ newPort: Int?) {
        lock.lock()
        defer { lock.unlock() }
        port = newPort
    }

    /// R-57 / §2.7: Once the Host exits, invalidate its port immediately so a newly bound
    /// local process reusing that port can never receive navigations from stale pages.
    public func invalidatePort() {
        setPort(nil)
    }

    public func decide(url: URL?, isMainFrame: Bool, shouldDownload: Bool = false) -> NavigationDecision {
        guard let url else {
            return recordCancel()
        }
        let scheme = url.scheme?.lowercased() ?? ""

        // Blob downloads originating from the current Host loopback origin route to NSSavePanel.
        if scheme == "blob" {
            guard isMainFrame, shouldDownload, let currentPort = activePort else {
                return recordCancel()
            }
            let expectedPrefix = "blob:http://127.0.0.1:\(currentPort)/"
            return url.absoluteString.hasPrefix(expectedPrefix) ? .download : recordCancel()
        }

        // Application pages live inside sandbox="allow-scripts" about:srcdoc / about:blank subframes.
        if !isMainFrame {
            if scheme == "about" {
                let raw = url.absoluteString.lowercased()
                if raw == "about:srcdoc" || raw == "about:blank" {
                    return .allow
                }
            }
            return recordCancel()
        }

        // Main frame: external HTTPS links open in the system default browser, never inside Longe.
        if scheme == "https" {
            return .openExternally
        }

        // Main frame: strictly current loopback HTTP origin only. Reject file:, foreign ports, others.
        if scheme == "http" {
            guard let currentPort = activePort,
                  url.host?.lowercased() == "127.0.0.1",
                  url.port == currentPort else {
                return recordCancel()
            }
            if shouldDownload {
                return .download
            }
            return .allow
        }

        return recordCancel()
    }

    /// S-10 (§4.1): Validates window.open targets for detached native windows.
    public func isValidDetachedWindowURL(_ url: URL?) -> Bool {
        guard let url, let currentPort = activePort else { return false }
        return url.scheme?.lowercased() == "http"
            && url.host?.lowercased() == "127.0.0.1"
            && url.port == currentPort
            && url.path == "/apps"
            && (URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.contains(where: { $0.name == "view" && !($0.value ?? "").isEmpty }) == true)
    }

    private func recordCancel() -> NavigationDecision {
        lock.lock()
        blockedCount += 1
        lock.unlock()
        return .cancel
    }
}
