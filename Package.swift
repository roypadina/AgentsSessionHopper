// swift-tools-version: 6.0

import PackageDescription

let package = Package(
    name: "AgentsSessionHopper",
    platforms: [
        .macOS(.v14)
    ],
    products: [
        .library(name: "SessionHopperCore", targets: ["SessionHopperCore"]),
        .executable(name: "sessionhopper", targets: ["sessionhopper"])
    ],
    targets: [
        // Engine: profiles, limits, hand-off policy, hooks, status-line bridge, supervisor. No UI; network only for ntfy alerts.
        .target(name: "SessionHopperCore"),
        // The CLI (`sessionhopper`). Ships inside the app bundle at Contents/Helpers/.
        .executableTarget(name: "sessionhopper", dependencies: ["SessionHopperCore"]),
        .testTarget(name: "SessionHopperCoreTests", dependencies: ["SessionHopperCore"]),
        // Drives the built CLI against a fake `claude` stub. Depends on the CLI so it is built first.
        .testTarget(name: "SessionHopperIntegrationTests", dependencies: ["SessionHopperCore", "sessionhopper"])
    ]
)

// The menu-bar app is macOS only; Linux builds the engine and the CLI.
#if os(macOS)
package.products.append(.executable(name: "AgentsSessionHopper", targets: ["AgentsSessionHopper"]))
// In-app updates for the app only; the engine and the CLI never link it.
package.dependencies.append(.package(url: "https://github.com/sparkle-project/Sparkle", from: "2.10.0"))
// The app's look, for the app only. Exact: a new version may change how the app looks.
package.dependencies.append(.package(url: "https://github.com/roypadina/PadinaDesignSystem", exact: "0.1.9"))
package.targets += [
    // The menu-bar app: control plane over the same state directory.
    .executableTarget(
        name: "AgentsSessionHopper",
        dependencies: ["SessionHopperCore", .product(name: "Sparkle", package: "Sparkle"), "PadinaDesignSystem"],
        // Sparkle.framework is embedded in Contents/Frameworks (Scripts/package_app.sh).
        // The second flag set marks the app as built with the current SDK (macOS still 14 at the least): an older mark makes macOS draw
        // old switches, buttons and menus. The CLI is not touched.
        linkerSettings: [.unsafeFlags(["-Xlinker", "-rpath", "-Xlinker", "@executable_path/../Frameworks",
                                       "-Xlinker", "-platform_version", "-Xlinker", "macos", "-Xlinker", "14.0", "-Xlinker", "27.0"])]
    ),
    .testTarget(name: "ScreenshotTests", dependencies: ["AgentsSessionHopper", "SessionHopperCore", "PadinaDesignSystem"])
]
#endif
