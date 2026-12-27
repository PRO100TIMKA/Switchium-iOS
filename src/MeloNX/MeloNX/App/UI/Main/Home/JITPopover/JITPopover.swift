//
//  JITPopover.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 10/11/2025.
//  Switchium-iOS enhancements (StikDebug script copy, Diagnostics sheet link,
//  timer cleanup, OLED/WCAG contrast), AGPL-3.0.
//

import SwiftUI

struct JITPopover: View {
    var onJITEnabled: () -> Void
    @Environment(\.presentationMode) var presentationMode
    @Environment(\.colorScheme) private var colorScheme
    @EnvironmentObject var gameHandler: LaunchGameHandler

    @State private var isJIT: Bool = false
    @State private var pulseAnimation: Bool = false
    @State private var pollTimer: Timer?
    @State private var copiedScript: Bool = false
    @State private var showDiagnostics: Bool = false

    var body: some View {
        VStack(spacing: 18) {
            ZStack {
                Circle()
                    .fill(SwitchiumTheme.accent(for: colorScheme).opacity(0.14))
                    .frame(width: 96, height: 96)
                    .scaleEffect(pulseAnimation ? 1.2 : 1.0)
                    .opacity(pulseAnimation ? 0 : 1)
                    .animation(
                        Animation.easeInOut(duration: 1.5)
                            .repeatForever(autoreverses: false),
                        value: pulseAnimation
                    )

                Image(systemName: "cpu.fill")
                    .font(.system(size: 46))
                    .foregroundColor(SwitchiumTheme.accent(for: colorScheme))
            }
            .padding(.top, 8)

            VStack(spacing: 6) {
                Text("Waiting for JIT")
                    .font(.title2)
                    .fontWeight(.semibold)
                    .foregroundColor(.primary)

                Text("Waiting for Just-In-Time compilation...")
                    .font(.subheadline)
                    .foregroundColor(.secondary)
                    .multilineTextAlignment(.center)
            }

            VStack(alignment: .leading, spacing: 10) {
                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "info.circle.fill")
                        .foregroundColor(SwitchiumTheme.accent(for: colorScheme))
                        .font(.system(size: 16))

                    Text("JIT compilation enables Switchium to achieve full speed on iOS 26+ via LocalDevVPN + StikDebug (TXM BreakpointJIT).")
                        .font(.footnote)
                        .foregroundColor(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                        .font(.system(size: 16))

                    Text("This process is required for the emulator to function properly.")
                        .font(.footnote)
                        .foregroundColor(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(12)
            .background(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .fill(Color(.systemGray6))
            )

            VStack(spacing: 10) {
                HStack(spacing: 10) {
                    Button {
                        enableJITStik()
                    } label: {
                        Label("Launch StikDebug", systemImage: "bolt.circle.fill")
                            .font(.footnote.weight(.semibold))
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 10)
                            .background(SwitchiumTheme.accent(for: colorScheme))
                            .foregroundColor(.white)
                            .cornerRadius(10)
                    }

                    Button {
                        UIPasteboard.general.string = decodedStikDebugScript()
                        copiedScript = true
                        DispatchQueue.main.asyncAfter(deadline: .now() + 2.0) {
                            copiedScript = false
                        }
                    } label: {
                        Label(copiedScript ? "Script Copied" : "Copy StikDebug JS", systemImage: copiedScript ? "checkmark" : "doc.on.doc")
                            .font(.footnote.weight(.semibold))
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 10)
                            .background(Color(.systemGray5))
                            .foregroundColor(.primary)
                            .cornerRadius(10)
                    }
                }

                HStack(spacing: 12) {
                    Button {
                        showDiagnostics = true
                    } label: {
                        Label("JIT & Diagnostics", systemImage: "stethoscope")
                            .font(.footnote.weight(.medium))
                    }

                    Spacer()

                    Button {
                        pollTimer?.invalidate()
                        pollTimer = nil
                        UserDefaults.standard.set(SwitchiumCpuModeSelection.interpreter.rawValue, forKey: SwitchiumCpuModeSelection.storageKey)
                        gameHandler.objectWillChange.send()
                        presentationMode.wrappedValue.dismiss()
                    } label: {
                        Label("Use Interpreter", systemImage: "tortoise.fill")
                            .font(.footnote.weight(.semibold))
                    }

                    Button(role: .cancel) {
                        pollTimer?.invalidate()
                        pollTimer = nil
                        gameHandler.currentGame = nil
                        presentationMode.wrappedValue.dismiss()
                    } label: {
                        Label("Back to Library", systemImage: "xmark.circle")
                            .font(.footnote.weight(.semibold))
                            .foregroundColor(.secondary)
                    }
                }
                .padding(.top, 2)
            }
        }
        .padding(24)
        .frame(maxWidth: 420)
        .switchiumCardSurface(cornerRadius: 20)
        .sheet(isPresented: $showDiagnostics) {
            SwitchiumDiagnosticsSheet()
        }
        .onAppear {
            pulseAnimation = true
            gameHandler.enableJIT()

            pollTimer?.invalidate()
            pollTimer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { timer in
                isJIT = isJITEnabled()

                if isJIT {
                    timer.invalidate()
                    pollTimer = nil
                    withAnimation(.spring(response: 0.3, dampingFraction: 0.7)) {
                        presentationMode.wrappedValue.dismiss()
                    }
                    onJITEnabled()
                    Ryujinx.shared.checkForJIT()
                }
            }
        }
        .onDisappear {
            pollTimer?.invalidate()
            pollTimer = nil
        }
    }
}
