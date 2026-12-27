//
//  SwitchiumDiagnosticsSheet.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Live JIT, signing entitlements, memory headroom, LibHac/Firmware 23.5.0
//  diagnostics, StikDebug TXM helper, and sanitized log export.
//

import SwiftUI
import UIKit

struct SwitchiumDiagnosticsSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.colorScheme) private var colorScheme
    @AppStorage(SwitchiumTheme.storageKey) private var appearanceRaw: String = SwitchiumAppearanceMode.system.rawValue

    @State private var snapshot: SwitchiumRuntimeSnapshot = .capture()
    @State private var copiedScript = false
    @State private var exportError: String?
    @State private var shareFileURL: URL?
    @State private var showingShareSheet = false

    private var mode: SwitchiumAppearanceMode {
        SwitchiumAppearanceMode(rawValue: appearanceRaw) ?? .system
    }

    var body: some View {
        iOSNav {
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    runtimeStatusCard
                    certificateGuidanceCard
                    firmwareCompatibilityCard
                    stikDebugCard
                    exportLogsCard
                }
                .padding(16)
            }
            .background(SwitchiumTheme.pageBackground(colorScheme: colorScheme, mode: mode).ignoresSafeArea())
            .navigationTitle("JIT & Diagnostics")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarLeading) {
                    Button {
                        snapshot = .capture()
                        Ryujinx.shared.checkForJIT()
                    } label: {
                        Label("Refresh", systemImage: "arrow.clockwise")
                    }
                    .accessibilityLabel("Refresh diagnostics")
                }
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("Done") { dismiss() }
                }
            }
            .onAppear {
                snapshot = .capture()
            }
            .sheet(isPresented: $showingShareSheet, onDismiss: {
                if let url = shareFileURL {
                    try? FileManager.default.removeItem(at: url)
                    shareFileURL = nil
                }
            }) {
                if let url = shareFileURL {
                    SwitchiumActivityView(activityItems: [url])
                }
            }
            .alert("Export Error", isPresented: Binding(
                get: { exportError != nil },
                set: { if !$0 { exportError = nil } }
            )) {
                Button("OK", role: .cancel) {}
            } message: {
                Text(exportError ?? "")
            }
        }
    }

    private var runtimeStatusCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                Image(systemName: snapshot.isJITEnabled ? "bolt.fill" : "bolt.slash.fill")
                    .foregroundColor(snapshot.isJITEnabled ? SwitchiumTheme.ok(for: colorScheme) : SwitchiumTheme.warning(for: colorScheme))
                    .font(.title3)
                Text(snapshot.isJITEnabled ? "JIT Enabled" : "JIT Not Acquired")
                    .font(.headline)
                Spacer()
                Text("v\(snapshot.appVersion)")
                    .font(.caption.monospaced())
                    .foregroundColor(.secondary)
            }

            Divider()

            diagRow("Device", snapshot.deviceModel)
            diagRow("OS", snapshot.osVersion)
            diagRow("TXM (iOS 26+ brk #0x69)", snapshot.hasTXM ? "Detected" : "Not detected")
            diagRow("CPU Mode Setting", SwitchiumCpuModePolicy.effectiveSelection(
                UserDefaults.standard.string(forKey: SwitchiumCpuModeSelection.storageKey)
            ).rawValue)
            diagRow("CS_DEBUGGED", snapshot.isCSDebugged ? "YES" : "NO")
            diagRow("get-task-allow", snapshot.hasGetTaskAllow ? "Present" : "Missing (JIT-less Interpreter)", highlight: snapshot.hasGetTaskAllow ? .ok : .warning)
            diagRow("increased-memory-limit", snapshot.hasIncreasedMemoryLimit ? "Enabled" : "Missing", highlight: snapshot.hasIncreasedMemoryLimit ? .ok : .error)
            diagRow("extended-virtual-addressing", snapshot.hasExtendedVirtualAddressing ? "Enabled" : "Not present", highlight: snapshot.hasExtendedVirtualAddressing ? .ok : .neutral)
            diagRow("Physical RAM", "\(snapshot.physicalRAMMB) MB")
            diagRow("Available RAM (Jetsam)", "\(snapshot.availableRAMMB) MB")
            diagRow("Current Footprint", "\(snapshot.physicalFootprintMB) MB")
            diagRow("Memory Governor", snapshot.memoryGovernorEnabled ? "ON" : "OFF")
            diagRow("Thermal State", snapshot.thermalStateText)
        }
        .padding(16)
        .switchiumCardSurface(cornerRadius: 16)
    }

    private var certificateGuidanceCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Image(systemName: certIconName)
                    .foregroundColor(certIconColor)
                Text("Certificate & Entitlements")
                    .font(.headline)
            }

            Text(certificateMessage)
                .font(.footnote)
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(16)
        .switchiumCardSurface(cornerRadius: 16)
    }

    private var firmwareCompatibilityCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Image(systemName: "cpu")
                    .foregroundColor(SwitchiumTheme.accent(for: colorScheme))
                Text("Firmware & LibHac Compatibility")
                    .font(.headline)
            }

            diagRow("prod.keys (local)", snapshot.hasProdKeys ? "Imported" : "Not imported", highlight: snapshot.hasProdKeys ? .ok : .warning)
            diagRow("Installed Firmware", snapshot.firmwareDisplay)
            diagRow("LibHac Core", snapshot.libHacVersion)

            Text("LibHac 0.19.0 defines 32 master key slots (0x00–0x1F) and includes the 20.0.0+ keyboard patch. Firmware 23.5.0 is unverified on device; if verification or game boot fails, try enabling Ignore Missing Services or use a proven 19.0.1 / 20.x Firmware + prod.keys pair.")
                .font(.footnote)
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(16)
        .switchiumCardSurface(cornerRadius: 16)
    }

    private var stikDebugCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: "ladybug.fill")
                    .foregroundColor(SwitchiumTheme.accent(for: colorScheme))
                Text("StikDebug & LocalDevVPN (iOS 26+)")
                    .font(.headline)
            }

            Text("1. Enable Developer Mode in iOS Settings → Privacy & Security.\n2. Create a one-time .mobiledevicepairing file via idevice_pair / iLoader.\n3. Turn on LocalDevVPN, then activate JIT for Switchium in StikDebug.\n4. On iPhone 17 Pro Max (iOS 26+ TXM), StikDebug automatically uses its built-in JIT26 handler with BreakpointJIT.framework — do not override script-data on TXM.")
                .font(.footnote)
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            HStack(spacing: 10) {
                if !snapshot.isMacHost && (snapshot.hasGetTaskAllow || snapshot.hasDynamicCodesigning) {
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
                    .accessibilityHint("Opens StikDebug to attach JIT to Switchium")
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
                        .background(SwitchiumTheme.cardBorder(colorScheme: colorScheme, mode: mode))
                        .foregroundColor(.primary)
                        .cornerRadius(10)
                }
                .accessibilityHint("Copies the StikDebug JavaScript helper to the clipboard for non-TXM or manual setups")
            }
        }
        .padding(16)
        .switchiumCardSurface(cornerRadius: 16)
    }

    private var exportLogsCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: "shield.lefthalf.filled")
                    .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                Text("Sanitized Diagnostic Export")
                    .font(.headline)
            }

            Text("Exports runtime telemetry and recent logs after automatically redacting cryptographic keys, auth tokens, and local desktop user paths.")
                .font(.footnote)
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            Button {
                do {
                    let url = try SwitchiumRuntimeSnapshot.exportSanitizedReportURL()
                    shareFileURL = url
                    showingShareSheet = true
                } catch {
                    exportError = error.localizedDescription
                }
            } label: {
                Label("Export Sanitized Logs", systemImage: "square.and.arrow.up")
                    .font(.subheadline.weight(.semibold))
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                    .background(SwitchiumTheme.accent(for: colorScheme))
                    .foregroundColor(.white)
                    .cornerRadius(12)
            }
        }
        .padding(16)
        .switchiumCardSurface(cornerRadius: 16)
    }

    private enum Highlight {
        case neutral, ok, warning, error
    }

    private func diagRow(_ title: LocalizedStringKey, _ value: String, highlight: Highlight = .neutral) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(title)
                .font(.caption)
                .foregroundColor(.secondary)
            Spacer(minLength: 8)
            Text(value)
                .font(.caption.monospaced().weight(highlight == .neutral ? .regular : .semibold))
                .foregroundColor(highlightColor(highlight))
                .multilineTextAlignment(.trailing)
        }
        .accessibilityElement(children: .combine)
    }

    private func highlightColor(_ highlight: Highlight) -> Color {
        switch highlight {
        case .neutral: return .primary
        case .ok: return SwitchiumTheme.ok(for: colorScheme)
        case .warning: return SwitchiumTheme.warning(for: colorScheme)
        case .error: return SwitchiumTheme.error(for: colorScheme)
        }
    }

    private var certIconName: String {
        switch snapshot.certificateStatus {
        case .personalDevReady, .dynamicCodesigning, .macOSHost:
            return "checkmark.seal.fill"
        case .missingGetTaskAllow:
            return "exclamationmark.triangle.fill"
        }
    }

    private var certIconColor: Color {
        switch snapshot.certificateStatus {
        case .personalDevReady, .dynamicCodesigning, .macOSHost:
            return SwitchiumTheme.ok(for: colorScheme)
        case .missingGetTaskAllow:
            return SwitchiumTheme.warning(for: colorScheme)
        }
    }

    private var certificateMessage: LocalizedStringKey {
        switch snapshot.certificateStatus {
        case .macOSHost:
            return "Running on macOS host. iOS certificate entitlements are not required."
        case .dynamicCodesigning:
            return "Signed with dynamic-codesigning (TrollStore / privileged environment). JIT and memory entitlements are ready."
        case .personalDevReady:
            if snapshot.hasIncreasedMemoryLimit && snapshot.hasExtendedVirtualAddressing {
                return "Personal development signing profile detected with get-task-allow, increased-memory-limit, and extended-virtual-addressing. Optimal setup for StikDebug JIT on iPhone 17 Pro Max."
            } else if snapshot.hasIncreasedMemoryLimit {
                return "Personal development signing profile detected with get-task-allow and increased-memory-limit. Ready for StikDebug JIT. If your provisioning profile includes extended-virtual-addressing, you can use the -extended-va.ipa build for extra virtual address headroom."
            } else {
                return "get-task-allow is present, but increased-memory-limit is missing. Re-sign while preserving increased-memory-limit so iOS Jetsam does not terminate heavy Switch games."
            }
        case .missingGetTaskAllow:
            return "get-task-allow is missing (typical of Distribution certificates via Feather). JIT-less Mode (Interpreter) is active automatically for homebrew, 2D/indie, and light games. For heavy 3D games like Zelda (30–60 FPS), sign with a Development certificate / free Apple ID via SideStore, AltStore, or PlumeImpactor preserving get-task-allow + increased-memory-limit and attach StikDebug."
        }
    }
}

private struct SwitchiumActivityView: UIViewControllerRepresentable {
    let activityItems: [Any]

    func makeUIViewController(context: Context) -> UIActivityViewController {
        let controller = UIActivityViewController(activityItems: activityItems, applicationActivities: nil)
        return controller
    }

    func updateUIViewController(_ uiViewController: UIActivityViewController, context: Context) {}
}
