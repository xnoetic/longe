// swift-tools-version: 6.2
import PackageDescription

let package = Package(
    name: "LongeShell",
    platforms: [
        // D-103 §9 #7: minimum supported macOS is 14.0 (Popover API requires Safari 17).
        // Earlier OS versions than the local test machine are reported as unverified (D-20).
        .macOS(.v14)
    ],
    products: [
        .library(name: "LongeShellCore", targets: ["LongeShellCore"]),
        .executable(name: "LongeShell", targets: ["LongeShell"])
    ],
    targets: [
        .target(
            name: "LongeShellCore",
            path: "Sources/LongeShellCore",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("WebKit")
            ]
        ),
        .executableTarget(
            name: "LongeShell",
            dependencies: ["LongeShellCore"],
            path: "Sources/LongeShell",
            exclude: ["Info.plist", "LongeShell.entitlements"],
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("WebKit")
            ]
        ),
        .testTarget(
            name: "LongeShellTests",
            dependencies: ["LongeShellCore"],
            path: "Tests/LongeShellTests"
        )
    ]
)
