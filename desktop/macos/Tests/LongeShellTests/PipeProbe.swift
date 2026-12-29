import Foundation
import LongeShellCore

/// Drives ControlPipeClient against a real child. Shared by `swift test` and the swiftc fallback runner.
enum PipeProbe {
    static func run(_ check: @Sendable (Bool, String) -> Void) async throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("longe-pipe-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let host = dir.appendingPathComponent("host.sh")
        // Answers one ticket request, ignores view.close, exits on host.shutdown or EOF.
        try """
        #!/bin/bash
        ticket=$(printf 'a%.0s' {1..64})
        echo "{\\"port\\":54321,\\"instance\\":\\"probe\\",\\"version\\":\\"1\\",\\"ticket\\":\\"$ticket\\"}" >&3
        while read -r line <&4; do
          id=$(sed -E 's/.*"id" *: *"([^"]*)".*/\\1/' <<<"$line")
          case "$line" in
            *ticket.issue*) echo "{\\"id\\":\\"$id\\",\\"kind\\":\\"response\\",\\"ok\\":true,\\"result\\":{\\"ticket\\":\\"$ticket\\"}}" >&3 ;;
            *host.shutdown*) exit 7 ;;
          esac
        done
        """.write(to: host, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: host.path)

        // A plain process has 3 and 4 free, so pipe() hands them out. That is the case that used to break.
        let client = ControlPipeClient()
        let exits = Exits()
        client.onHostExited = { exits.add($0) }

        for round in 1...2 {
            let handoff = try client.launch(executablePath: host.path, arguments: [], expectedVersion: "1")
            check(handoff.port == 54321, "handoff in round \(round)")
            let ticket = try await client.requestTicket()
            check(ticket.count == 64, "ticket in round \(round)")
            // The Host leaves without answering. The next round must work with the same client.
            await client.requestShutdown()
            for _ in 0..<100 where exits.count < round { try await Task.sleep(nanoseconds: 20_000_000) }
            check(exits.count == round, "one exit notice in round \(round)")
            do { _ = try await client.requestTicket(); check(false, "closed after exit") } catch {
                check(error as? ControlPipeError == .closed, "closed after exit")
            }
        }

        _ = try client.launch(executablePath: host.path, arguments: [], expectedVersion: "1")
        let started = Date()
        do { _ = try await client.requestTasksStatus(); check(false, "silent Host") } catch {
            check(error as? ControlPipeError == .timedOut, "silent Host times out")
        }
        check(Date().timeIntervalSince(started) < 8, "bounded wait")
        client.stop()
        check(exits.count == 2, "a requested stop is not an unexpected exit")
    }

    private final class Exits: @unchecked Sendable {
        private let lock = NSLock()
        private var seen: [Int32] = []
        var count: Int { lock.withLock { seen.count } }
        func add(_ status: Int32) { lock.withLock { seen.append(status) } }
    }
}
