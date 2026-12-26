import PadinaDesignSystem
import SwiftUI

/// Names the app on every pop-up (the Padina apps' pop-ups look alike): its icon and name, top left.
struct PopupSourceTag: View {
    static let name = "AgentsSessionHopper"

    @Environment(\.pdTheme) private var theme
    var iconOnly = false  // no room for the name (narrow Capsule/Island row with a long title)

    var body: some View {
        HStack(spacing: 5) {
            Image(nsImage: AboutView.icon).resizable().interpolation(.high)
                .frame(width: 15, height: 15)
                .accessibilityHidden(true)
            if !iconOnly {
                Text(Self.name).font(PDType.small.weight(.semibold)).foregroundStyle(theme.secondaryInk)
                    .fixedSize()
            }
        }
    }

    /// The "·" between the tag and the row's first item.
    static func dot(_ size: CGFloat) -> some View {
        Text("·").font(.system(size: size, weight: .semibold)).foregroundStyle(Look.theme.secondaryInk)
            .accessibilityHidden(true)
    }

    /// The thin rule between the tag and the row's first item (Capsule).
    static func divider(_ height: CGFloat) -> some View {
        Rectangle().fill(Look.theme.stroke).frame(width: 1, height: height).accessibilityHidden(true)
    }
}
