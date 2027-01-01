import Foundation

/// D-77 + D-103 / R-70 / T-83 (docs/desktop-app-plan.md §2.6):
/// Explicit quit coordination state machine closing BOTH D-77 boundaries:
/// 1. Bounded-wait "Force Quit" escape valve for stuck tasks (next boot records `interrupt` via Journal.Recover).
/// 2. System logout/shutdown skips blocking modal dialogs and runs graceful ordered shutdown immediately.
public struct QuitTaskSummary: Sendable, Equatable {
    public let sessionId: String
    public let taskId: String
    public let title: String
    public let pendingKind: String?

    public init(sessionId: String, taskId: String, title: String, pendingKind: String? = nil) {
        self.sessionId = sessionId
        self.taskId = taskId
        self.title = title
        self.pendingKind = pendingKind
    }
}

public struct QuitPendingOp: Sendable, Equatable {
    public let key: String
    public let name: String
    public let action: String

    public init(key: String, name: String, action: String) {
        self.key = key
        self.name = name
        self.action = action
    }
}

public enum QuitReason: Sendable, Equatable {
    case userCmdQ
    case updateRestart
    case systemPowerOff
}

public enum TerminationMode: Sendable, Equatable {
    case cooperative
    case forcedInterrupt
    case powerOffGraceful
}

public enum QuitPhase: Sendable, Equatable {
    case running
    case confirmingLastWindowClose(tasks: [QuitTaskSummary], pendingOps: [QuitPendingOp])
    case confirmingQuit(reason: QuitReason, tasks: [QuitTaskSummary], pendingOps: [QuitPendingOp])
    case stopping(reason: QuitReason, startedAt: Date, remainingTasks: Int, remainingOps: Int, canForceQuit: Bool)
    case gracefulPowerOff
    case readyToTerminate(mode: TerminationMode)
}

public final class QuitCoordinator: @unchecked Sendable {
    private let lock = NSLock()
    public let boundedWaitSeconds: TimeInterval
    private var currentPhase: QuitPhase = .running

    public init(boundedWaitSeconds: TimeInterval = 10.0) {
        self.boundedWaitSeconds = max(0.05, boundedWaitSeconds)
    }

    public var phase: QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        return currentPhase
    }

    /// D-77 §1: Closing the last window NEVER quits the Host. Returns true when an informational
    /// listing should be shown (still allowing direct close while keeping Dock + Host running).
    public func beginLastWindowClose(tasks: [QuitTaskSummary], pendingOps: [QuitPendingOp]) -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        if tasks.isEmpty && pendingOps.isEmpty {
            currentPhase = .running
        } else {
            currentPhase = .confirmingLastWindowClose(tasks: tasks, pendingOps: pendingOps)
        }
        return currentPhase
    }

    public func finishLastWindowCloseKeepRunning() -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        currentPhase = .running
        return currentPhase
    }

    /// D-77 §2 + D-103 boundary #2: User quit (`Cmd+Q` / update restart) lists tasks and waits;
    /// macOS system logout/shutdown skips modal UI completely to avoid SIGKILL data loss.
    public func beginQuit(reason: QuitReason, tasks: [QuitTaskSummary], pendingOps: [QuitPendingOp]) -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        if reason == .systemPowerOff {
            currentPhase = .gracefulPowerOff
            return currentPhase
        }
        if tasks.isEmpty && pendingOps.isEmpty {
            currentPhase = .readyToTerminate(mode: .cooperative)
            return currentPhase
        }
        currentPhase = .confirmingQuit(reason: reason, tasks: tasks, pendingOps: pendingOps)
        return currentPhase
    }

    public func cancel() -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        switch currentPhase {
        case .confirmingLastWindowClose, .confirmingQuit, .stopping:
            currentPhase = .running
        default:
            break
        }
        return currentPhase
    }

    public func confirmStop(now: Date = Date()) -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        guard case .confirmingQuit(let reason, let tasks, let pendingOps) = currentPhase else {
            return currentPhase
        }
        currentPhase = .stopping(
            reason: reason,
            startedAt: now,
            remainingTasks: tasks.count,
            remainingOps: pendingOps.count,
            canForceQuit: false
        )
        return currentPhase
    }

    /// Advances cooperative stopping; only enables the explicit Force Quit escape valve once
    /// `boundedWaitSeconds` has elapsed with work still remaining (D-103 boundary #1).
    public func pollProgress(remainingTasks: Int, remainingOps: Int, now: Date = Date()) -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        guard case .stopping(let reason, let startedAt, _, _, _) = currentPhase else {
            return currentPhase
        }
        if remainingTasks <= 0 && remainingOps <= 0 {
            currentPhase = .readyToTerminate(mode: .cooperative)
            return currentPhase
        }
        let elapsed = now.timeIntervalSince(startedAt)
        let allowEscape = elapsed >= boundedWaitSeconds
        currentPhase = .stopping(
            reason: reason,
            startedAt: startedAt,
            remainingTasks: max(0, remainingTasks),
            remainingOps: max(0, remainingOps),
            canForceQuit: allowEscape
        )
        return currentPhase
    }

    /// Refuses forced exit prior to the bounded wait window so healthy cooperative stops always finish.
    public func forceQuit() -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        guard case .stopping(_, _, _, _, let canForceQuit) = currentPhase, canForceQuit else {
            return currentPhase
        }
        currentPhase = .readyToTerminate(mode: .forcedInterrupt)
        return currentPhase
    }

    public func completePowerOff() -> QuitPhase {
        lock.lock()
        defer { lock.unlock() }
        if case .gracefulPowerOff = currentPhase {
            currentPhase = .readyToTerminate(mode: .powerOffGraceful)
        }
        return currentPhase
    }

    /// Stands in for tasks the Host could not report. Unknown is never treated as idle (workbench R-17).
    public static let unknownStatus = QuitTaskSummary(sessionId: "", taskId: "", title: "无法读取任务状态", pendingKind: "未知")

    public static func parseTasksStatus(_ payload: [String: Any]?) -> (tasks: [QuitTaskSummary], pendingOps: [QuitPendingOp]) {
        guard let payload, payload["activeTasks"] is [Any] else { return ([unknownStatus], []) }
        var tasks: [QuitTaskSummary] = []
        var activeSessionIds: Set<String> = []
        if let rawTasks = payload["activeTasks"] as? [[String: Any]] {
            for t in rawTasks {
                let sid = t["sessionId"] as? String ?? ""
                let tid = t["taskId"] as? String ?? ""
                let title = t["title"] as? String ?? "未命名任务"
                let pendingKind = t["pendingKind"] as? String
                if !sid.isEmpty { activeSessionIds.insert(sid) }
                tasks.append(QuitTaskSummary(sessionId: sid, taskId: tid, title: title, pendingKind: pendingKind))
            }
        }
        var ops: [QuitPendingOp] = []
        var seenOpKeys: Set<String> = []
        if let rawOps = payload["pendingOps"] as? [[String: Any]] {
            for o in rawOps {
                let key = o["key"] as? String ?? ""
                let name = o["name"] as? String ?? "应用"
                let action = o["action"] as? String ?? "pending"
                if !key.isEmpty { seenOpKeys.insert(key) }
                ops.append(QuitPendingOp(key: key, name: name, action: action))
            }
        }
        // Host R-62 / R-98 / Workbench R-17 (#379): unify with Host WaitingInbox items without duplicating active tasks or pending ops.
        if let rawWaiting = payload["waitingItems"] as? [[String: Any]] {
            for w in rawWaiting {
                let id = w["id"] as? String ?? ""
                let kind = w["kind"] as? String ?? ""
                let targetId = w["targetId"] as? String ?? ""
                if kind == "session_expired" { continue }
                if (kind == "session_question" || kind == "session_approval") && !targetId.isEmpty && activeSessionIds.contains(targetId) {
                    continue
                }
                if kind == "app_pending_op" && !targetId.isEmpty && seenOpKeys.contains(targetId) {
                    continue
                }
                let source = w["sourceLabel"] as? String ?? "待处理项"
                let category = w["categoryLabel"] as? String ?? "等你拍板"
                ops.append(QuitPendingOp(key: id, name: source, action: category))
            }
        }
        return (tasks, ops)
    }

    /// Reads why AppKit asked to quit. `willPowerOff` may arrive after the terminate request.
    public static func isSystemPowerOff(quitReason: OSType?) -> Bool {
        guard let quitReason else { return false }
        return ["logo", "rlgo", "rrst", "rest", "rsdn", "shut"].contains { code in
            code.utf8.reduce(OSType(0)) { $0 << 8 | OSType($1) } == quitReason
        }
    }

    public static func formatItemsSummary(tasks: [QuitTaskSummary], pendingOps: [QuitPendingOp]) -> String {
        var lines: [String] = []
        for t in tasks {
            if let kind = t.pendingKind, !kind.isEmpty {
                lines.append("• 任务：\(t.title)（待处理：\(kind)）")
            } else {
                lines.append("• 任务：\(t.title)（运行中）")
            }
        }
        for op in pendingOps {
            lines.append("• 操作：\(op.name)（待核对：\(op.action)）")
        }
        return lines.joined(separator: "\n")
    }
}
