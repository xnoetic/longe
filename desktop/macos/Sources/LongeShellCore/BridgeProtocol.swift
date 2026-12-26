import Foundation

/// T-67 / R-56 (docs/desktop-app-plan.md §4.4): Strict five-capability native shell bridge.
/// Messages are registered inside a dedicated WKContentWorld and double-checked natively for
/// main-frame + current loopback origin so sandboxed srcdoc iframes can neither see nor call it.
public enum BridgeCapability: String, CaseIterable, Sendable {
    case appearance
    case update
    case session
    case menu
    case hostExited
}

public enum BridgeValidationResult: Sendable, Equatable {
    case accepted(capability: BridgeCapability, action: String, payload: [String: String])
    case dropped(reason: String)
}

public final class BridgeGate: @unchecked Sendable {
    private let lock = NSLock()
    private let navigationGate: NavigationGate
    private var droppedCount: Int = 0

    public init(navigationGate: NavigationGate) {
        self.navigationGate = navigationGate
    }

    public var droppedMessages: Int {
        lock.lock()
        defer { lock.unlock() }
        return droppedCount
    }

    public func validate(
        body: Any,
        isMainFrame: Bool,
        originScheme: String?,
        originHost: String?,
        originPort: Int?
    ) -> BridgeValidationResult {
        guard isMainFrame else {
            return drop("not_main_frame")
        }
        guard let expectedPort = navigationGate.activePort,
              originScheme?.lowercased() == "http",
              originHost?.lowercased() == "127.0.0.1",
              originPort == expectedPort else {
            return drop("invalid_origin")
        }
        guard let dict = body as? [String: Any],
              let capRaw = dict["capability"] as? String,
              let capability = BridgeCapability(rawValue: capRaw),
              let action = dict["action"] as? String,
              !action.isEmpty, action.count <= 64 else {
            return drop("invalid_capability")
        }
        var cleanPayload: [String: String] = [:]
        if let rawPayload = dict["payload"] as? [String: Any] {
            for (k, v) in rawPayload where k.count <= 32 {
                if let s = v as? String, s.count <= 256 {
                    cleanPayload[k] = s
                } else if let b = v as? Bool {
                    cleanPayload[k] = b ? "true" : "false"
                }
            }
        }
        return .accepted(capability: capability, action: action, payload: cleanPayload)
    }

    private func drop(_ reason: String) -> BridgeValidationResult {
        lock.lock()
        droppedCount += 1
        lock.unlock()
        return .dropped(reason: reason)
    }

    /// Generates the .atDocumentStart boot theme marker script injected into the main frame's page world.
    /// Sets only data-boot-theme and __LONGE_BOOT_THEME__ so shell.css renders dark before JS modules run.
    public static func bootThemeScript(theme: BootTheme) -> String {
        let safe = theme.rawValue
        return """
        (() => {
          try {
            window.__LONGE_BOOT_THEME__ = '\(safe)';
            document.documentElement.dataset.bootTheme = '\(safe)';
          } catch {}
        })();
        """
    }

    /// Generates the isolated WKContentWorld relay script (main-frame only).
    /// Sandboxed srcdoc iframes cannot dispatch CustomEvents onto the parent window (SecurityError),
    /// and this script deliberately ignores window 'message' events.
    public static func isolatedWorldRelayScript() -> String {
        """
        (() => {
          const handler = window.webkit?.messageHandlers?.\(ShellConstants.bridgeHandlerName);
          if (!handler) return;
          const allowed = new Set(['appearance', 'update', 'session', 'menu', 'hostExited']);
          window.addEventListener('longe:shell-theme', (ev) => {
            const mode = ev?.detail?.themeMode;
            if (mode === 'light' || mode === 'dark' || mode === 'system') {
              handler.postMessage({ capability: 'appearance', action: 'setTheme', payload: { themeMode: mode } });
            }
          });
          window.addEventListener('longe:shell-request', (ev) => {
            const detail = ev?.detail;
            if (!detail || !allowed.has(detail.capability) || typeof detail.action !== 'string') return;
            handler.postMessage({ capability: detail.capability, action: detail.action, payload: detail.payload || {} });
          });
          window.addEventListener('mousedown', (ev) => {
            if (ev.button === 0 && ev.target?.id === 'workbar') {
              handler.postMessage({ capability: 'appearance', action: 'dragWindow', payload: {} });
            }
          });
        })();
        """
    }

    /// Builds a JS snippet evaluated inside the page main world to push an allowlisted shell event.
    public static func dispatchEventJS(capability: BridgeCapability, action: String, payload: [String: Any]) -> String? {
        guard let data = try? JSONSerialization.data(withJSONObject: [
            "capability": capability.rawValue,
            "action": action,
            "payload": payload
        ]),
        let json = String(data: data, encoding: .utf8) else {
            return nil
        }
        return "window.dispatchEvent(new CustomEvent('longe:shell-event',{detail:\(json)}));"
    }
}
