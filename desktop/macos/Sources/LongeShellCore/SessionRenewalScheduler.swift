import Foundation

/// T-69 / R-58: Explicit proactive UI session renewal scheduler.
/// Renews before expiry (default 20 min before 8 h TTL, or scaled proportionally for compressed
/// TTL test fixtures) and immediately on system wake so pages never hit 401 -> stopped().
public enum RenewalPhase: Sendable, Equatable {
    case idle
    case scheduled(dueAt: Date)
    case renewing
    case failed(attempts: Int)
}

public final class SessionRenewalScheduler: @unchecked Sendable {
    private let lock = NSLock()
    private let defaultLead: TimeInterval
    private var currentPhase: RenewalPhase = .idle
    private var generation: Int = 0

    public init(defaultLeadSeconds: TimeInterval = 20 * 60) {
        self.defaultLead = max(0, defaultLeadSeconds)
    }

    public var phase: RenewalPhase {
        lock.lock()
        defer { lock.unlock() }
        return currentPhase
    }

    /// Computes when to proactively renew before the session expires.
    /// For compressed TTLs (e.g. 6 s in tests), renews at 50% of TTL (at least 0.2 s before expiry).
    public func renewalDelay(ttlSeconds: TimeInterval) -> TimeInterval {
        let clamped = max(0.5, ttlSeconds)
        if clamped <= defaultLead * 1.5 {
            return max(0.2, clamped * 0.5)
        }
        return clamped - defaultLead
    }

    public func schedule(ttlSeconds: TimeInterval, now: Date = Date()) -> (generation: Int, delay: TimeInterval, dueAt: Date) {
        lock.lock()
        defer { lock.unlock() }
        generation += 1
        let delay = renewalDelay(ttlSeconds: ttlSeconds)
        let due = now.addingTimeInterval(delay)
        currentPhase = .scheduled(dueAt: due)
        return (generation, delay, due)
    }

    public func beginRenewal() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if case .renewing = currentPhase {
            return false
        }
        currentPhase = .renewing
        return true
    }

    public func markSucceeded(nextTTLSeconds: TimeInterval, now: Date = Date()) -> Date {
        let info = schedule(ttlSeconds: nextTTLSeconds, now: now)
        return info.dueAt
    }

    public func markFailed(previousAttempts: Int) -> Int {
        lock.lock()
        defer { lock.unlock() }
        let next = previousAttempts + 1
        currentPhase = .failed(attempts: next)
        return next
    }

    public func isDue(now: Date = Date()) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if case .scheduled(let dueAt) = currentPhase {
            return now >= dueAt
        }
        return false
    }

    public func reset() {
        lock.lock()
        defer { lock.unlock() }
        generation += 1
        currentPhase = .idle
    }
}
