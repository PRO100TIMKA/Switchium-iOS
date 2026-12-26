//
//  SwitchiumTheme.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Adaptive Light / Dark / OLED Dark palette with WCAG 2.2 AA (>= 4.5:1) contrast
//  and safe iOS 26 Liquid Glass / Reduce Transparency fallback.
//

import SwiftUI

enum SwitchiumAppearanceMode: String, CaseIterable, Identifiable {
    case system
    case light
    case dark
    case oled

    var id: String { rawValue }

    var localizedTitle: LocalizedStringKey {
        switch self {
        case .system: return "System"
        case .light: return "Light"
        case .dark: return "Dark"
        case .oled: return "OLED Dark"
        }
    }

    var preferredColorScheme: ColorScheme? {
        switch self {
        case .system: return nil
        case .light: return .light
        case .dark, .oled: return .dark
        }
    }

    var isOLED: Bool { self == .oled }
}

enum SwitchiumTheme {
    static let storageKey = "switchiumAppearanceMode"

    static func pageBackground(colorScheme: ColorScheme, mode: SwitchiumAppearanceMode) -> Color {
        if mode == .oled {
            return Color.black
        }
        return colorScheme == .dark ? Color(UIColor.systemBackground) : Color(UIColor.systemGroupedBackground)
    }

    static func cardBackground(colorScheme: ColorScheme, mode: SwitchiumAppearanceMode) -> Color {
        if mode == .oled {
            return Color(red: 0.08, green: 0.08, blue: 0.10)
        }
        return colorScheme == .dark ? Color(UIColor.secondarySystemBackground) : Color.white
    }

    static func cardBorder(colorScheme: ColorScheme, mode: SwitchiumAppearanceMode) -> Color {
        if mode == .oled {
            return Color.white.opacity(0.16)
        }
        return colorScheme == .dark ? Color.white.opacity(0.10) : Color.black.opacity(0.08)
    }

    static func accent(for colorScheme: ColorScheme) -> Color {
        colorScheme == .dark
            ? Color(red: 0.30, green: 0.64, blue: 1.00) // ~7.8:1 on #000000 and #141418
            : Color(red: 0.00, green: 0.42, blue: 0.84) // ~5.6:1 on #FFFFFF
    }

    static func ok(for colorScheme: ColorScheme) -> Color {
        colorScheme == .dark
            ? Color(red: 0.25, green: 0.85, blue: 0.56)
            : Color(red: 0.09, green: 0.50, blue: 0.24)
    }

    static func warning(for colorScheme: ColorScheme) -> Color {
        colorScheme == .dark
            ? Color(red: 0.98, green: 0.76, blue: 0.22)
            : Color(red: 0.68, green: 0.34, blue: 0.02)
    }

    static func error(for colorScheme: ColorScheme) -> Color {
        colorScheme == .dark
            ? Color(red: 0.98, green: 0.46, blue: 0.46)
            : Color(red: 0.76, green: 0.14, blue: 0.16)
    }
}

struct SwitchiumCardModifier: ViewModifier {
    let cornerRadius: CGFloat
    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @AppStorage(SwitchiumTheme.storageKey) private var appearanceRaw: String = SwitchiumAppearanceMode.system.rawValue
    @ObservedObject private var nativeSettings = NativeSettingsManager.shared

    private var mode: SwitchiumAppearanceMode {
        SwitchiumAppearanceMode(rawValue: appearanceRaw) ?? .system
    }

    func body(content: Content) -> some View {
        let solidFill = SwitchiumTheme.cardBackground(colorScheme: colorScheme, mode: mode)
        let border = SwitchiumTheme.cardBorder(colorScheme: colorScheme, mode: mode)

        #if compiler(>=6.2)
        if #available(iOS 26.0, *),
           !reduceTransparency,
           !nativeSettings.disableLiquidGlass.value,
           !mode.isOLED {
            content
                .background(
                    RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                        .fill(solidFill.opacity(0.75))
                )
                .glassEffect(.regular, in: RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
        } else {
            content
                .background(
                    RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                        .fill(solidFill)
                        .overlay(
                            RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                                .strokeBorder(border, lineWidth: 1)
                        )
                )
        }
        #else
        content
            .background(
                RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                    .fill(solidFill)
                    .overlay(
                        RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                            .strokeBorder(border, lineWidth: 1)
                    )
            )
        #endif
    }
}

extension View {
    func switchiumCardSurface(cornerRadius: CGFloat = 14) -> some View {
        modifier(SwitchiumCardModifier(cornerRadius: cornerRadius))
    }
}
