import Foundation
import AppKit

public enum ShellConstants {
    public static let bundleIdentifier = "ai.longe.desktop"
    public static let minimumMacOSVersion = "14.0"
    public static let expectedHostVersion = "0.1.0"
    public static let contentWorldName = "ai.longe.shell"
    public static let bridgeHandlerName = "longeShell"
    public static let bootThemeKey = "longe.bootTheme"
    public static let archiveURLString = "https://github.com/xnoetic/longe/releases"
}

/// A-34: Entry mode decides whether the Host initializes/opens the bundled workbench or enters management read-only.
public enum EntryMode: String, Sendable, Equatable {
    case home
    case apps

    public static func resolve(arguments: [String], optionKeyHeld: Bool) -> EntryMode {
        if arguments.contains("--apps") || optionKeyHeld {
            return .apps
        }
        return .home
    }

    public func pageURL(port: Int, ticket: String) -> URL {
        let query = self == .home ? "?home" : ""
        return URL(string: "http://127.0.0.1:\(port)/apps\(query)#ticket=\(ticket)")!
    }
}

/// T-65 / R-53: Single appearance preference kept by the shell so the very first solid frame
/// matches the user's last theme with zero cold-start white flash under nonPersistent() storage.
public enum BootTheme: String, Sendable, Equatable {
    case light
    case dark
    case system

    public func resolvedIsDark(systemIsDark: Bool) -> Bool {
        switch self {
        case .light: return false
        case .dark: return true
        case .system: return systemIsDark
        }
    }

    /// Exact DESIGN.md Light (宣纸清琉 #faf8f5) and Dark (月夜青墨 #0a0f13) paper backgrounds.
    public func backgroundColor(systemIsDark: Bool) -> NSColor {
        if resolvedIsDark(systemIsDark: systemIsDark) {
            return NSColor(srgbRed: 0x0A / 255.0, green: 0x0F / 255.0, blue: 0x13 / 255.0, alpha: 1.0)
        }
        return NSColor(srgbRed: 0xFA / 255.0, green: 0xF8 / 255.0, blue: 0xF5 / 255.0, alpha: 1.0)
    }

    public static func load(from defaults: UserDefaults = .standard) -> BootTheme {
        guard let raw = defaults.string(forKey: ShellConstants.bootThemeKey),
              let theme = BootTheme(rawValue: raw) else {
            return .system
        }
        return theme
    }

    public func save(to defaults: UserDefaults = .standard) {
        // Only this single non-sensitive appearance token is stored by the shell.
        defaults.set(rawValue, forKey: ShellConstants.bootThemeKey)
    }
}

public struct HandoffInfo: Codable, Sendable, Equatable {
    public let port: Int
    public let instance: String
    public let version: String
    public let ticket: String

    public init(port: Int, instance: String, version: String, ticket: String) {
        self.port = port
        self.instance = instance
        self.version = version
        self.ticket = ticket
    }
}

public struct StartupDiagnostic: Sendable, Equatable {
    public let code: String
    public let readOnly: Bool
    public let summary: String

    public init(code: String, readOnly: Bool, summary: String) {
        self.code = code
        self.readOnly = readOnly
        self.summary = summary
    }
}

public enum ShellEnvironment {
    private static let ignoredPrefixes = ["LONGE_DEV_", "DOTNET_", "ASPNETCORE_", "LONGE_TEST_"]
    private static let allowedKeys: Set<String> = [
        "HOME", "PATH", "USER", "LOGNAME", "SHELL", "TMPDIR",
        "LANG", "LC_ALL", "LC_CTYPE", "TZ", "XDG_RUNTIME_DIR",
        "__CF_USER_TEXT_ENCODING", "LONGE_REVISION"
    ]

    /// R-52: Clean environment whitelist used when posix_spawning longe-host.
    public static func scrub(_ inherited: [String: String]) -> [String: String] {
        var clean: [String: String] = [:]
        for (key, value) in inherited {
            let upper = key.uppercased()
            if ignoredPrefixes.contains(where: { upper.hasPrefix($0) }) {
                continue
            }
            if allowedKeys.contains(key) {
                clean[key] = value
            }
        }
        return clean
    }
}
