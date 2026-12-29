import Foundation
import XCTest

final class NetworkCopyTests: XCTestCase {
    func testNetworkDescriptionsDoNotClaimOnlyUpdatesAndNtfy() throws {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent()
        for path in ["Sources/AgentsSessionHopper/SettingsView.swift", "Sources/AgentsSessionHopper/WelcomeWindow.swift",
                     "Sources/AgentsSessionHopper/Onboarding.swift", "Sources/sessionhopper/main.swift",
                     "README.md", "docs/wiki/Home.md", "docs/wiki/FAQ.md", "docs/wiki/Privacy-and-terms.md"] {
            let copy = try String(contentsOf: root.appendingPathComponent(path), encoding: .utf8)
            for claim in ["the only requests the app sends", "makes no network requests of its own",
                          "no network requests of its own", "The CLI and the Linux build send nothing"] {
                XCTAssertFalse(copy.contains(claim), "\(path): \(claim)")
            }
        }
    }
}
