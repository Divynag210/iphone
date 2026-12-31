import SwiftUI

/// The same colours as the Windows app, for light and dark.
enum Theme {
    static let background = Color(light: 0xF1F5F6, dark: 0x0C171C)
    static let surface = Color(light: 0xFFFFFF, dark: 0x14242B)
    static let ink = Color(light: 0x12252E, dark: 0xE9F1F3)
    static let muted = Color(light: 0x566C76, dark: 0x93AAB3)
    static let line = Color(light: 0xD5DFE3, dark: 0x243C46)
    static let accent = Color(light: 0x0A6E7F, dark: 0x3FB6C4)
    static let onAccent = Color(light: 0xFFFFFF, dark: 0x06222A)
    static let accentSoft = Color(light: 0xD6EAEE, dark: 0x183C46)
    static let good = Color(light: 0x1B7F4F, dark: 0x5CC692)
    static let bad = Color(light: 0xBF3A31, dark: 0xFF8B80)
}

extension Color {
    init(hex: UInt32) {
        self.init(red: Double(hex >> 16 & 255) / 255, green: Double(hex >> 8 & 255) / 255, blue: Double(hex & 255) / 255)
    }

    init(light: UInt32, dark: UInt32) {
        let day = UIColor(Color(hex: light)), night = UIColor(Color(hex: dark))
        self.init(uiColor: UIColor { $0.userInterfaceStyle == .dark ? night : day })
    }
}

/// A wide button. The main one is filled.
struct WideButton: ButtonStyle {
    var isMain = false

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.body.weight(.semibold))
            .multilineTextAlignment(.center)
            .frame(maxWidth: .infinity, minHeight: 52)
            .padding(.horizontal, 8)
            .foregroundStyle(isMain ? Theme.onAccent : Theme.accent)
            .background(isMain ? Theme.accent : Theme.accentSoft, in: RoundedRectangle(cornerRadius: 14))
            .opacity(configuration.isPressed ? 0.7 : 1)
    }
}
