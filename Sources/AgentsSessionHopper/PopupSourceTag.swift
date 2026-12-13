import SwiftUI

/// Names the app on every pop-up (the Padina apps' pop-ups look alike): its icon and name, top left.
/// Not in the kit files: those stay app-neutral.
struct PopupSourceTag: View {
    static let name = "AgentsSessionHopper"

    var iconOnly = false  // no room for the name (narrow Capsule/Island row with a long title)

    var body: some View {
        HStack(spacing: 5) {
            Image(nsImage: AboutView.icon).resizable().interpolation(.high)
                .frame(width: 15, height: 15)
                .accessibilityHidden(true)
            if !iconOnly {
                // Fixed colour: `.secondary` would turn into a dim tint inside a signal-coloured row.
                Text(Self.name).font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(Color(nsColor: .secondaryLabelColor))
                    .fixedSize()
            }
        }
    }

    /// The "·" between the tag and the row's first item.
    static func dot(_ size: CGFloat) -> some View {
        Text("·").font(.system(size: size, weight: .semibold)).foregroundStyle(Color(nsColor: .tertiaryLabelColor))
            .accessibilityHidden(true)
    }

    /// The thin rule between the tag and the row's first item (Capsule).
    static func divider(_ height: CGFloat) -> some View {
        Rectangle().fill(Color.primary.opacity(0.15)).frame(width: 1, height: height).accessibilityHidden(true)
    }
}
