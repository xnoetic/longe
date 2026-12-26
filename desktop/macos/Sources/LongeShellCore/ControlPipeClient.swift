import Foundation
import Darwin

public enum ControlPipeError: Error, Sendable, Equatable {
    case spawnFailed(Int32)
    case hostExitedBeforeHandoff(code: Int32)
    case malformedHandoff
    case startupFailed(StartupDiagnostic)
    case versionMismatch(expected: String, actual: String)
    case closed
    case frameTooLarge
    case hostError(String)
}

public struct PipeFrame: Codable, Sendable {
    public let id: String
    public let kind: String
    public let method: String?
    public let params: [String: String]?
    public let ok: Bool?
    public let result: [String: String]?
    public let error: String?
    public let event: String?

    public init(id: String, kind: String, method: String? = nil, params: [String: String]? = nil,
                ok: Bool? = nil, result: [String: String]? = nil, error: String? = nil, event: String? = nil) {
        self.id = id
        self.kind = kind
        self.method = method
        self.params = params
        self.ok = ok
        self.result = result
        self.error = error
        self.event = event
    }
}

/// R-52 (docs/desktop-app-plan.md §2.3): Spawns longe-host via posix_spawn with a clean
/// environment whitelist and exactly two inherited anonymous pipes (Host->Shell, Shell->Host + EOF).
public final class ControlPipeClient: @unchecked Sendable {
    public static let maxFrameBytes = 64 * 1024

    private let lock = NSLock()
    private let writeLock = NSLock()
    private var childPid: pid_t = -1
    private var readFd: Int32 = -1
    private var writeFd: Int32 = -1
    private var pending: [String: CheckedContinuation<[String: Any], Error>] = [:]
    private var closed = false
    private var readThread: Thread?

    public var onPickerRequest: (@Sendable (_ prompt: String) async -> String)?
    public var onHostExited: (@Sendable (_ status: Int32) -> Void)?

    public init() {}

    /// Spawns Host and reads the first line (either handoff JSON or startup.error event).
    /// Slow startup is NOT treated as failure (no arbitrary wall-clock handoff timeout).
    public func launch(
        executablePath: String,
        arguments: [String],
        inheritedEnv: [String: String] = ProcessInfo.processInfo.environment,
        expectedVersion: String = ShellConstants.expectedHostVersion
    ) throws -> HandoffInfo {
        var hostToShell: [Int32] = [0, 0]
        var shellToHost: [Int32] = [0, 0]
        guard pipe(&hostToShell) == 0 else {
            throw ControlPipeError.spawnFailed(errno)
        }
        guard pipe(&shellToHost) == 0 else {
            Darwin.close(hostToShell[0])
            Darwin.close(hostToShell[1])
            throw ControlPipeError.spawnFailed(errno)
        }

        let parentRead = hostToShell[0]
        let childWrite = hostToShell[1]
        let childRead = shellToHost[0]
        let parentWrite = shellToHost[1]

        // Parent ends must never leak into spawned child.
        _ = fcntl(parentRead, F_SETFD, FD_CLOEXEC)
        _ = fcntl(parentWrite, F_SETFD, FD_CLOEXEC)

        var fileActions: posix_spawn_file_actions_t?
        posix_spawn_file_actions_init(&fileActions)
        defer { posix_spawn_file_actions_destroy(&fileActions) }

        // Map child pipe ends explicitly onto FD 3 (Host->Shell) and FD 4 (Shell->Host).
        posix_spawn_file_actions_adddup2(&fileActions, childWrite, 3)
        posix_spawn_file_actions_adddup2(&fileActions, childRead, 4)
        posix_spawn_file_actions_addclose(&fileActions, childWrite)
        posix_spawn_file_actions_addclose(&fileActions, childRead)
        posix_spawn_file_actions_addopen(&fileActions, 0, "/dev/null", O_RDONLY, 0)
        posix_spawn_file_actions_addopen(&fileActions, 1, "/dev/null", O_WRONLY, 0)

        var spawnAttrs: posix_spawnattr_t?
        posix_spawnattr_init(&spawnAttrs)
        defer { posix_spawnattr_destroy(&spawnAttrs) }
        // Close every other inherited descriptor so Host receives strictly FDs 0, 1, 2, 3, 4.
        posix_spawnattr_setflags(&spawnAttrs, Int16(POSIX_SPAWN_CLOEXEC_DEFAULT))
        posix_spawn_file_actions_addinherit_np(&fileActions, 2)
        posix_spawn_file_actions_addinherit_np(&fileActions, 3)
        posix_spawn_file_actions_addinherit_np(&fileActions, 4)

        let fullArgs = [executablePath] + arguments + ["--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4"]
        let cArgs = fullArgs.map { strdup($0) } + [nil]
        defer { for ptr in cArgs { free(ptr) } }

        let cleanEnv = ShellEnvironment.scrub(inheritedEnv)
        let cEnv = cleanEnv.map { strdup("\($0.key)=\($0.value)") } + [nil]
        defer { for ptr in cEnv { free(ptr) } }

        var pid: pid_t = -1
        let rc = posix_spawn(&pid, executablePath, &fileActions, &spawnAttrs, cArgs, cEnv)
        Darwin.close(childWrite)
        Darwin.close(childRead)

        guard rc == 0 else {
            Darwin.close(parentRead)
            Darwin.close(parentWrite)
            throw ControlPipeError.spawnFailed(rc)
        }

        lock.lock()
        self.childPid = pid
        self.readFd = parentRead
        self.writeFd = parentWrite
        lock.unlock()

        // Read the single startup line (handoff or startup.error).
        guard let firstLine = readLineSync(fd: parentRead) else {
            var status: Int32 = 0
            waitpid(pid, &status, 0)
            stop()
            throw ControlPipeError.hostExitedBeforeHandoff(code: status)
        }

        guard let obj = try? JSONSerialization.jsonObject(with: firstLine) as? [String: Any] else {
            stop()
            throw ControlPipeError.malformedHandoff
        }

        if let event = obj["event"] as? String, event == "startup.error",
           let payload = obj["payload"] as? [String: Any] {
            let code = payload["error"] as? String ?? "UNAVAILABLE"
            let ro = payload["readOnly"] as? Bool ?? true
            let msg = payload["message"] as? String ?? "无法启动本地服务。"
            stop()
            throw ControlPipeError.startupFailed(StartupDiagnostic(code: code, readOnly: ro, summary: msg))
        }

        guard let port = obj["port"] as? Int,
              let instance = obj["instance"] as? String,
              let version = obj["version"] as? String,
              let ticket = obj["ticket"] as? String,
              port >= 1024, !instance.isEmpty, ticket.count == 64 else {
            stop()
            throw ControlPipeError.malformedHandoff
        }

        if version != expectedVersion {
            stop()
            throw ControlPipeError.versionMismatch(expected: expectedVersion, actual: version)
        }

        startReaderLoop()
        return HandoffInfo(port: port, instance: instance, version: version, ticket: ticket)
    }

    public func request(_ method: String, params: [String: Any]? = nil) async throws -> [String: Any] {
        let id = UUID().uuidString.replacingOccurrences(of: "-", with: "")
        return try await withCheckedThrowingContinuation { cont in
            lock.lock()
            if closed {
                lock.unlock()
                cont.resume(throwing: ControlPipeError.closed)
                return
            }
            pending[id] = cont
            lock.unlock()

            var frame: [String: Any] = ["id": id, "kind": "request", "method": method]
            if let params { frame["params"] = params }
            do {
                try writeFrame(frame)
            } catch {
                lock.lock()
                let waiter = pending.removeValue(forKey: id)
                lock.unlock()
                waiter?.resume(throwing: error)
            }
        }
    }

    public func requestTicket() async throws -> String {
        let res = try await request("ticket.issue")
        guard let ticket = res["ticket"] as? String, ticket.count == 64 else {
            throw ControlPipeError.hostError("UNAVAILABLE")
        }
        return ticket
    }

    public func closeView(viewId: String, reason: String = "window_closed") async throws {
        _ = try await request("view.close", params: ["viewId": viewId, "reason": reason])
    }

    public func requestTasksStatus() async throws -> [String: Any] {
        try await request("tasks.status")
    }

    public func requestStopAllTasks(reason: String = "SHUTDOWN") async throws -> [String: Any] {
        try await request("tasks.stop", params: ["reason": reason])
    }

    public func requestShutdown(reason: String = "quit") async {
        _ = try? await request("host.shutdown", params: ["reason": reason])
    }

    public func stop() {
        lock.lock()
        if closed {
            lock.unlock()
            return
        }
        closed = true
        let rfd = readFd
        let wfd = writeFd
        let pid = childPid
        readFd = -1
        writeFd = -1
        childPid = -1
        let waiters = pending
        pending.removeAll()
        lock.unlock()

        for (_, waiter) in waiters {
            waiter.resume(throwing: ControlPipeError.closed)
        }
        if wfd >= 0 { Darwin.close(wfd) }
        if rfd >= 0 { Darwin.close(rfd) }
        if pid > 0 {
            var status: Int32 = 0
            // Give Host bounded time to exit gracefully on EOF before reaping (never kill eagerly before EOF).
            for _ in 0..<50 {
                if waitpid(pid, &status, WNOHANG) != 0 { return }
                usleep(50_000)
            }
            kill(pid, SIGTERM)
            waitpid(pid, &status, 0)
        }
    }

    public func writeFrame(_ obj: [String: Any]) throws {
        var data = try JSONSerialization.data(withJSONObject: obj)
        guard data.count <= Self.maxFrameBytes else {
            throw ControlPipeError.frameTooLarge
        }
        data.append(0x0A)
        writeLock.lock()
        defer { writeLock.unlock() }
        lock.lock()
        let fd = writeFd
        lock.unlock()
        guard fd >= 0 else { throw ControlPipeError.closed }
        try data.withUnsafeBytes { raw in
            var offset = 0
            while offset < raw.count {
                let ptr = raw.baseAddress!.advanced(by: offset)
                let written = Darwin.write(fd, ptr, raw.count - offset)
                if written < 0 {
                    if errno == EINTR { continue }
                    throw ControlPipeError.closed
                }
                offset += written
            }
        }
    }

    private func readLineSync(fd: Int32) -> Data? {
        var buf = Data()
        var byte: UInt8 = 0
        while buf.count <= Self.maxFrameBytes {
            let n = Darwin.read(fd, &byte, 1)
            if n == 0 { return buf.isEmpty ? nil : buf }
            if n < 0 {
                if errno == EINTR { continue }
                return nil
            }
            if byte == 0x0A { return buf }
            buf.append(byte)
        }
        return nil
    }

    private func startReaderLoop() {
        let thread = Thread { [weak self] in
            self?.runReaderLoop()
        }
        thread.name = "ai.longe.shell.pipe-reader"
        readThread = thread
        thread.start()
    }

    private func runReaderLoop() {
        var chunk = [UInt8](repeating: 0, count: 8192)
        var line = Data()
        var discarding = false

        while true {
            lock.lock()
            let fd = readFd
            let isClosed = closed
            lock.unlock()
            if isClosed || fd < 0 { break }

            let n = Darwin.read(fd, &chunk, chunk.count)
            if n == 0 { break }
            if n < 0 {
                if errno == EINTR { continue }
                break
            }
            for i in 0..<n {
                let b = chunk[i]
                if b == 0x0A {
                    if discarding {
                        discarding = false
                        line.removeAll(keepingCapacity: true)
                        continue
                    }
                    if !line.isEmpty {
                        handleFrame(line)
                        line.removeAll(keepingCapacity: true)
                    }
                } else if !discarding {
                    if line.count >= Self.maxFrameBytes {
                        discarding = true
                        line.removeAll(keepingCapacity: true)
                    } else {
                        line.append(b)
                    }
                }
            }
        }

        // Host closed its write pipe (exited or crashed). Reap and notify UI without wiping drafts.
        lock.lock()
        let wasClosed = closed
        closed = true
        let pid = childPid
        childPid = -1
        let waiters = pending
        pending.removeAll()
        lock.unlock()

        for (_, waiter) in waiters {
            waiter.resume(throwing: ControlPipeError.closed)
        }
        var status: Int32 = 0
        if pid > 0 {
            waitpid(pid, &status, 0)
        }
        if !wasClosed {
            onHostExited?(status)
        }
    }

    private func handleFrame(_ data: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let id = obj["id"] as? String,
              let kind = obj["kind"] as? String else {
            return
        }
        switch kind {
        case "response":
            lock.lock()
            let waiter = pending.removeValue(forKey: id)
            lock.unlock()
            guard let waiter else { return }
            if (obj["ok"] as? Bool) == true {
                waiter.resume(returning: obj["result"] as? [String: Any] ?? [:])
            } else {
                waiter.resume(throwing: ControlPipeError.hostError(obj["error"] as? String ?? "UNAVAILABLE"))
            }
        case "request":
            let method = obj["method"] as? String ?? ""
            if method == "picker.open" {
                let params = obj["params"] as? [String: Any]
                let prompt = params?["prompt"] as? String ?? "选择文件夹"
                Task { [weak self] in
                    let folder = await self?.onPickerRequest?(prompt) ?? ""
                    try? self?.writeFrame([
                        "id": id,
                        "kind": "response",
                        "ok": true,
                        "result": ["folder": folder]
                    ])
                }
            } else {
                try? writeFrame([
                    "id": id,
                    "kind": "response",
                    "ok": false,
                    "error": "DENIED"
                ])
            }
        default:
            break
        }
    }
}
