import Foundation

/// T-68 / R-57 (shared 4-column freeze diagnostic contract with #225):
/// Outputs strictly four public tab-separated columns:
///   1. Minute-precision UTC timestamp (YYYY-MM-DDTHH:MMZ — NO seconds!)
///   2. Opaque trace ID
///   3. Closed waypoint enum chain (non-vocabulary tokens collapse or drop fail-closed)
///   4. Receipt verdict ('?' | '✓' | '!')
/// Never emits sessionId/operationId, paths, stack traces, prompts, or credentials.
public enum DiagnosticsWaypoint: String, CaseIterable, Sendable {
    case shellBoot = "shell_boot"
    case hostBoot = "host_boot"
    case pipeHandoff = "pipe_handoff"
    case appWire = "app_wire"
    case sessionRenew = "session_renew"
    case recoveryView = "recovery_view"
    case hostExit = "host_exit"
    case appUpdate = "app_update"
}

public enum DiagnosticsVerdict: String, Sendable {
    case unknown = "?"
    case ok = "✓"
    case failed = "!"

    /// Monotonic downgrade rule matching #225: ✓ -> ? -> ! (retries never erase prior failures).
    public func combine(_ next: DiagnosticsVerdict) -> DiagnosticsVerdict {
        switch (self, next) {
        case (.failed, _), (_, .failed): return .failed
        case (.unknown, _), (_, .unknown): return .unknown
        case (.ok, .ok): return .ok
        }
    }
}

public struct DiagnosticFootprint: Sendable, Equatable {
    public let minuteTimestamp: String
    public let traceId: String
    public let waypoints: [DiagnosticsWaypoint]
    public let verdict: DiagnosticsVerdict

    public init(timestamp: Date, traceId: String, waypoints: [DiagnosticsWaypoint], verdict: DiagnosticsVerdict) {
        self.minuteTimestamp = DiagnosticsExporter.formatMinuteUTC(timestamp)
        // Keep only safe opaque hex/alnum identifiers (max 16 chars).
        let filtered = traceId.filter { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") }
        self.traceId = String(filtered.prefix(16)).isEmpty ? "t0" : String(filtered.prefix(16))
        self.waypoints = waypoints
        self.verdict = verdict
    }
}

public enum DiagnosticsExporter {
    public static func formatMinuteUTC(_ date: Date) -> String {
        // Strip seconds strictly (YYYY-MM-DDTHH:MMZ).
        let cal = Calendar(identifier: .gregorian)
        let utc = TimeZone(secondsFromGMT: 0)!
        let c = cal.dateComponents(in: utc, from: date)
        return String(format: "%04d-%02d-%02dT%02d:%02dZ",
                      c.year ?? 1970, c.month ?? 1, c.day ?? 1, c.hour ?? 0, c.minute ?? 0)
    }

    public static func sanitizeWaypoint(_ raw: String) -> DiagnosticsWaypoint? {
        DiagnosticsWaypoint(rawValue: raw)
    }

    /// Exports byte-exact public four-column TSV snapshot compatible with #225 freeze.
    public static func exportFreezeTSV(entries: [DiagnosticFootprint]) -> String {
        var lines: [String] = ["minute_utc\ttrace_id\twaypoints\tverdict"]
        for entry in entries {
            let chain = entry.waypoints.map(\.rawValue).joined(separator: ">")
            guard !chain.isEmpty else { continue }
            lines.append("\(entry.minuteTimestamp)\t\(entry.traceId)\t\(chain)\t\(entry.verdict.rawValue)")
        }
        return lines.joined(separator: "\n") + "\n"
    }
}
