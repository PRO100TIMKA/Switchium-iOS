//
//  SettingsCard.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 10/11/2025.
//  Switchium-iOS OLED Dark & Reduce Transparency adaptation, AGPL-3.0.
//

import SwiftUI

struct SettingsCard<Content: View>: View {
    @Environment(\.colorScheme) var colorScheme
    @AppStorage("oldSettingsUI") var oldSettingsUI = false
    @AppStorage(SwitchiumTheme.storageKey) private var appearanceRaw: String = SwitchiumAppearanceMode.system.rawValue
    let content: Content

    private var mode: SwitchiumAppearanceMode {
        SwitchiumAppearanceMode(rawValue: appearanceRaw) ?? .system
    }

    init(@ViewBuilder content: () -> Content) {
        self.content = content()
    }

    var body: some View {
        if UIDevice.current.userInterfaceIdiom == .phone || oldSettingsUI {
            if mode.isOLED {
                content
                    .padding()
                    .switchiumCardSurface(cornerRadius: 12)
                    .padding(.horizontal)
            } else {
                content
                    .padding()
                    .liquidGlass {
                        RoundedRectangle(cornerRadius: 12)
                            .fill(colorScheme == .dark ? Color(.systemGray6) : Color.white)
                            .shadow(color: Color.black.opacity(0.05), radius: 5, x: 0, y: 2)
                    }
                    .padding(.horizontal)
            }
        } else {
            VStack {
                Divider()
                content
                Divider()
            }
            .padding()
        }
    }
}
