import AppKit
import LongeShellCore

@MainActor
func bootstrap() {
    let app = NSApplication.shared
    app.setActivationPolicy(.regular)
    let delegate = AppController(arguments: CommandLine.arguments)
    app.delegate = delegate
    // Retain delegate strongly for the lifetime of the run loop.
    withExtendedLifetime(delegate) {
        app.run()
    }
}

MainActor.assumeIsolated {
    bootstrap()
}
