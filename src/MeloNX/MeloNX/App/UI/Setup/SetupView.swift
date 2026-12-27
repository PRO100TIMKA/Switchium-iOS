//
//  SetupView.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 04/03/2025.
//  Switchium-iOS enhancements (SafeZIP firmware pre-validation, clear personal-cert
//  entitlement diagnostics, Firmware 23.5.0/LibHac guidance, iCloud backup exclusion), AGPL-3.0.
//

import SwiftUI
import UniformTypeIdentifiers

struct SetupView: View {
    private struct SetupErrorMessage: Identifiable {
        let id = UUID()
        let title: LocalizedStringKey
        let message: String
    }

    @Environment(\.colorScheme) private var colorScheme
    @AppStorage(SwitchiumTheme.storageKey) private var appearanceRaw: String = SwitchiumAppearanceMode.system.rawValue

    @State private var isImportingKeys = false
    @State private var isImportingFirmware = false
    @State private var isInstallingFirmware = false
    @State private var activeErrorMessage: SetupErrorMessage?
    @State private var showSkipAlert = false
    @State private var showDiagnostics = false
    @State private var keysImported = false
    @State private var firmImported = false
    @State private var stagedFirmwareInstallURL: URL?
    @State private var firmwareWaitTask: Task<Void, Never>?
    @State private var lastValidatedFirmwareSummary: String?
    @State private var showMainSetup = false
    @State private var runtimeSnapshot: SwitchiumRuntimeSnapshot = .capture()
    @AppStorage("skippedSetup") var skippedSetup: Bool = false
    @Binding var isInSetup: Bool

    private var mode: SwitchiumAppearanceMode {
        SwitchiumAppearanceMode(rawValue: appearanceRaw) ?? .system
    }

    private var canFinishSetup: Bool {
        keysImported && firmImported && !isInstallingFirmware
    }

    var body: some View {
        Group {
            if showMainSetup {
                mainBody
            } else {
                LinearGradient(
                    gradient: Gradient(colors: [
                        Color.blue.opacity(0.1),
                        Color.red.opacity(0.1)
                    ]),
                    startPoint: .topLeading,
                    endPoint: .bottomTrailing
                )
                .ignoresSafeArea()
                .overlay(content: { IconAnimation(showMainSetup: $showMainSetup) })
            }
        }
    }

    var mainBody: some View {
        iOSNav {
            ZStack {
                if UIDevice.current.systemName.contains("iPadOS") {
                    iPadSetupView()
                } else {
                    iPhoneSetupView()
                }
            }
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button {
                        showDiagnostics = true
                    } label: {
                        Label("JIT & Diagnostics", systemImage: "stethoscope")
                    }
                    .accessibilityLabel("Open JIT and signing diagnostics")
                }
            }
        }
        .sheet(item: $activeErrorMessage) { modal in
            setupErrorModalView(for: modal)
        }
        .sheet(isPresented: $showDiagnostics) {
            SwitchiumDiagnosticsSheet()
        }
        .alert(isPresented: $showSkipAlert) {
            Alert(
                title: Text("Skip Setup?"),
                primaryButton: .destructive(Text("Skip")) {
                    Task { @MainActor in
                        skippedSetup = true
                        isInSetup = false
                    }
                },
                secondaryButton: .cancel()
            )
        }
        .onChange(of: isImportingFirmware) { newValue in
            if newValue {
                FileImporterManager.shared.importFiles(types: [.folder, .zip]) { result in
                    handleFirmwareImport(result: result)
                }
                isImportingFirmware = false
            }
        }
        .onChange(of: isImportingKeys) { newValue in
            if newValue {
                FileImporterManager.shared.importFiles(types: [.item], allowMultiple: true) { result in
                    handleKeysImport(result: result)
                }
                isImportingKeys = false
            }
        }
        .onAppear {
            RyujinxBridge.initialize()
            SwitchiumStorageGuard.excludeAppDataDirectoriesFromBackup()
            isInSetup = true
            refreshSetupStatus()
        }
        .onDisappear {
            firmwareWaitTask?.cancel()
            firmwareWaitTask = nil
        }
    }

    // MARK: - Certificate & Firmware Info Cards

    private var entitlementStatusCard: some View {
        let okColor = SwitchiumTheme.ok(for: colorScheme)
        let warnColor = SwitchiumTheme.warning(for: colorScheme)
        let errColor = SwitchiumTheme.error(for: colorScheme)
        let accentColor = SwitchiumTheme.accent(for: colorScheme)
        let hasAttach = runtimeSnapshot.isMacHost || runtimeSnapshot.hasGetTaskAllow || runtimeSnapshot.hasDynamicCodesigning
        let hasMem = runtimeSnapshot.isMacHost || runtimeSnapshot.hasIncreasedMemoryLimit

        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Image(systemName: (hasAttach && hasMem) ? "checkmark.shield.fill" : "exclamationmark.triangle.fill")
                    .foregroundColor((hasAttach && hasMem) ? okColor : warnColor)
                Text("Signing & Entitlements Check")
                    .font(.subheadline.weight(.semibold))
                Spacer()
                Button("Details") {
                    showDiagnostics = true
                }
                .font(.caption.weight(.semibold))
            }

            HStack(spacing: 12) {
                entitlementPill(
                    title: "get-task-allow",
                    ok: hasAttach,
                    okColor: okColor,
                    failColor: warnColor,
                    warningIcon: true
                )
                entitlementPill(
                    title: "increased-memory-limit",
                    ok: hasMem,
                    okColor: okColor,
                    failColor: errColor
                )
            }

            if runtimeSnapshot.hasExtendedVirtualAddressing {
                Text("extended-virtual-addressing active (extra virtual memory headroom).")
                    .font(.caption)
                    .foregroundColor(okColor)
            }

            if !hasAttach {
                VStack(alignment: .leading, spacing: 6) {
                    HStack(alignment: .top, spacing: 6) {
                        Image(systemName: "exclamationmark.triangle.fill")
                            .font(.caption)
                            .foregroundColor(warnColor)
                            .padding(.top, 1)
                        Text("get-task-allow missing — JIT unavailable")
                            .font(.caption.weight(.semibold))
                            .foregroundColor(warnColor)
                            .fixedSize(horizontal: false, vertical: true)
                    }

                    HStack(alignment: .top, spacing: 6) {
                        Image(systemName: "info.circle.fill")
                            .font(.caption)
                            .foregroundColor(accentColor)
                            .padding(.top, 1)
                        Text("JIT-less Mode (Interpreter) is active: suitable for homebrew, 2D/indie, and light titles. For heavy 3D games like Zelda (30–60 FPS), use a Development profile with get-task-allow + StikDebug (e.g. free Apple ID via SideStore / AltStore / PlumeImpactor).")
                            .font(.caption)
                            .foregroundColor(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            } else if !hasMem {
                Text("increased-memory-limit is missing. Preserve this entitlement in Feather / Sideloadly / PlumeImpactor / SideStore / AltStore to prevent iOS Jetsam crashes.")
                    .font(.caption)
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else {
                Text("Personal certificate entitlements verified. Import your own prod.keys and firmware locally — files never leave this device and are excluded from iCloud Backup.")
                    .font(.caption)
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(14)
        .switchiumCardSurface(cornerRadius: 14)
    }

    private var firmwareCompatibilityHint: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 6) {
                Image(systemName: "info.circle.fill")
                    .foregroundColor(SwitchiumTheme.accent(for: colorScheme))
                Text("Firmware Compatibility (LibHac 0.19.0)")
                    .font(.caption.weight(.semibold))
            }
            Text("Key slots cover up to 0x1F with complete prod.keys (20.0.0+ keyboard patch included). Firmware 23.5.0 is unverified on device; if verification fails, use a matching 19.0.1 / 20.x Firmware + prod.keys pair.")
                .font(.caption)
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            if let summary = lastValidatedFirmwareSummary {
                Text(summary)
                    .font(.caption2.monospaced())
                    .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(12)
        .switchiumCardSurface(cornerRadius: 12)
    }

    private func entitlementPill(
        title: String,
        ok: Bool,
        okColor: Color,
        failColor: Color,
        warningIcon: Bool = false
    ) -> some View {
        HStack(spacing: 4) {
            Image(systemName: ok ? "checkmark.circle.fill" : (warningIcon ? "exclamationmark.triangle.fill" : "xmark.circle.fill"))
                .font(.caption2)
            Text(title)
                .font(.caption2.monospaced())
                .lineLimit(1)
                .minimumScaleFactor(0.8)
        }
        .foregroundColor(ok ? okColor : failColor)
        .accessibilityElement(children: .combine)
        .accessibilityLabel("\(title): \(ok ? "enabled" : "missing")")
    }

    // MARK: - iPad Layout

    @ViewBuilder
    private func iPadSetupView() -> some View {
        GeometryReader { geometry in
            ZStack {
                SwitchiumTheme.pageBackground(colorScheme: colorScheme, mode: mode)
                    .ignoresSafeArea()

                HStack(spacing: 40) {
                    if geometry.size.width > 800 {
                        VStack(alignment: .center, spacing: 20) {
                            appIconHeader(size: 180, cornerRadius: 36)

                            Text("Welcome to Switchium")
                                .font(.title)
                                .fontWeight(.bold)
                                .foregroundColor(.primary)
                                .onTapGesture(count: 2) {
                                    showSkipAlert = true
                                }

                            Text("Set up your Nintendo Switch emulation environment by importing keys and firmware locally.")
                                .font(.subheadline)
                                .foregroundColor(.secondary)
                                .multilineTextAlignment(.center)
                                .padding(.horizontal)
                                .onTapGesture {
                                    openDocumentsFolder()
                                }
                        }
                        .frame(maxWidth: 380)
                    }

                    ScrollView {
                        VStack(spacing: 16) {
                            entitlementStatusCard

                            setupStep(
                                title: "Import Keys",
                                description: "Add your encryption keys\n(prod.keys, optional title.keys)",
                                systemImage: "key.fill",
                                isCompleted: keysImported,
                                action: { isImportingKeys = true }
                            )

                            setupStep(
                                title: "Add Firmware",
                                description: "Install Nintendo Switch firmware\n(Firmware.zip or folder — validated before install)",
                                systemImage: "square.and.arrow.down",
                                isCompleted: firmImported,
                                isEnabled: keysImported && !isInstallingFirmware,
                                action: { isImportingFirmware = true }
                            )

                            firmwareCompatibilityHint

                            if isInstallingFirmware {
                                installingProgressRow
                            }

                            Button(action: attemptFinishSetup) {
                                Text("Finish Setup")
                                    .fontWeight(.semibold)
                                    .frame(maxWidth: .infinity)
                                    .padding()
                                    .background(
                                        canFinishSetup
                                            ? SwitchiumTheme.accent(for: colorScheme)
                                            : SwitchiumTheme.accent(for: colorScheme).opacity(0.35)
                                    )
                                    .foregroundColor(.white)
                                    .cornerRadius(12)
                            }
                            .disabled(!canFinishSetup)
                        }
                        .padding()
                    }
                    .frame(maxWidth: 520)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .padding()
            }
            .navigationTitle("Setup")
            .navigationBarTitleDisplayMode(.inline)
        }
    }

    // MARK: - iPhone Layout

    @ViewBuilder
    private func iPhoneSetupView() -> some View {
        ScrollView {
            VStack(spacing: 14) {
                VStack(spacing: 10) {
                    appIconHeader(size: 72, cornerRadius: 18)

                    Text("Welcome to Switchium!")
                        .font(.title2.weight(.bold))
                        .foregroundColor(.primary)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                        .onTapGesture(count: 2) {
                            showSkipAlert = true
                        }
                }
                .padding(.top, 12)
                .padding(.bottom, 2)

                entitlementStatusCard

                setupStep(
                    title: "Import Keys",
                    description: "Add your encryption keys\n(prod.keys, optional title.keys)",
                    systemImage: "key.fill",
                    isCompleted: keysImported,
                    action: { isImportingKeys = true }
                )

                setupStep(
                    title: "Add Firmware",
                    description: "Install Nintendo Switch firmware\n(Firmware.zip or folder — validated before install)",
                    systemImage: "square.and.arrow.down",
                    isCompleted: firmImported,
                    isEnabled: keysImported && !isInstallingFirmware,
                    action: { isImportingFirmware = true }
                )

                firmwareCompatibilityHint

                if isInstallingFirmware {
                    installingProgressRow
                }
            }
            .padding(.horizontal, 16)
            .padding(.bottom, 20)
        }
        .background(
            SwitchiumTheme.pageBackground(colorScheme: colorScheme, mode: mode)
                .ignoresSafeArea()
        )
        .safeAreaInset(edge: .bottom) {
            VStack(spacing: 0) {
                Button(action: attemptFinishSetup) {
                    Text("Let's Go!")
                        .fontWeight(.semibold)
                        .frame(maxWidth: .infinity)
                        .padding()
                        .background(
                            canFinishSetup
                                ? SwitchiumTheme.accent(for: colorScheme)
                                : SwitchiumTheme.accent(for: colorScheme).opacity(0.35)
                        )
                        .foregroundColor(.white)
                        .cornerRadius(12)
                }
                .disabled(!canFinishSetup)
                .padding(.horizontal, 16)
                .padding(.vertical, 10)
            }
            .background(.ultraThinMaterial)
        }
        .navigationTitle("Setup")
        .navigationBarTitleDisplayMode(.inline)
        .ifAvailableVisibleNavBar()
    }

    private func appIconHeader(size: CGFloat, cornerRadius: CGFloat) -> some View {
        Image(uiImage: UIImage(named: appIcon()) ?? UIImage())
            .resizable()
            .aspectRatio(contentMode: .fit)
            .frame(width: size, height: size)
            .clipShape(RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                    .stroke(
                        LinearGradient(
                            gradient: Gradient(colors: [
                                .blue.opacity(0.6),
                                .red.opacity(0.6)
                            ]),
                            startPoint: .leading,
                            endPoint: .trailing
                        ),
                        lineWidth: 2
                    )
            )
            .shadow(color: .black.opacity(0.12), radius: 12, x: 0, y: 4)
            .onTapGesture {
                if MusicSelectorView.isPlaying {
                    MusicSelectorView.stopMusic()
                } else {
                    let mp3 = MusicSelectorView.getMP3s().first(where: { $0.builtIn })
                    MusicSelectorView.playMusic(mp3, userInitiatedPreview: true)
                }
            }
            .onTapGesture(count: 2) {
                openDocumentsFolder()
            }
            .accessibilityLabel("Switchium app icon")
    }

    private var installingProgressRow: some View {
        HStack(spacing: 12) {
            ProgressView()
            Text("Installing firmware...")
                .font(.subheadline)
                .foregroundColor(.secondary)
            Spacer()
            Button("Cancel", role: .destructive) {
                firmwareWaitTask?.cancel()
                firmwareWaitTask = nil
                isInstallingFirmware = false
                cleanupStagedFirmware()
                refreshSetupStatus()
            }
            .font(.subheadline.weight(.semibold))
        }
        .padding(12)
        .switchiumCardSurface(cornerRadius: 12)
    }

    private func setupStep(
        title: LocalizedStringKey,
        description: LocalizedStringKey,
        systemImage: String,
        isCompleted: Bool,
        isEnabled: Bool = true,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            HStack(alignment: .top, spacing: 12) {
                Image(systemName: systemImage)
                    .foregroundColor(isCompleted ? SwitchiumTheme.ok(for: colorScheme) : SwitchiumTheme.accent(for: colorScheme))
                    .imageScale(.large)
                    .padding(.top, 2)

                VStack(alignment: .leading, spacing: 4) {
                    Text(title)
                        .font(.headline)
                        .foregroundColor(.primary)
                        .multilineTextAlignment(.leading)
                    Text(description)
                        .font(.subheadline)
                        .foregroundColor(.secondary)
                        .multilineTextAlignment(.leading)
                        .fixedSize(horizontal: false, vertical: true)
                }

                Spacer()

                if isCompleted {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                        .padding(.top, 2)
                }
            }
            .padding()
            .switchiumCardSurface(cornerRadius: 14)
        }
        .disabled(!isEnabled || isCompleted)
        .opacity(isEnabled ? 1.0 : 0.55)
    }

    // MARK: - Safe Local Imports

    private func handleKeysImport(result: Result<[URL], Error>) {
        do {
            let selectedFiles = try result.get()
            guard !selectedFiles.isEmpty else {
                presentErrorModal("No key files selected.")
                return
            }

            let fm = FileManager.default
            let systemDir = URL.documentsDirectory.appendingPathComponent("system", isDirectory: true)
            if !fm.fileExists(atPath: systemDir.path) {
                try fm.createDirectory(at: systemDir, withIntermediateDirectories: true)
            }
            SwitchiumStorageGuard.excludeFromBackup(systemDir)

            var importedAnyKey = false
            for fileURL in selectedFiles {
                let accessing = fileURL.startAccessingSecurityScopedResource()
                defer {
                    if accessing {
                        fileURL.stopAccessingSecurityScopedResource()
                    }
                }

                let ext = fileURL.pathExtension.lowercased()
                if ext == "zip" {
                    let inspector = SafeZIPInspector()
                    if let listing = try? inspector.inspectKeysArchiveListingOnly(at: fileURL), listing.containsProdKeysEntry {
                        presentErrorModal("You selected a compressed keys archive (.zip). Unzip it locally in the iOS Files app first, then select prod.keys (and optional title.keys).")
                    } else {
                        presentErrorModal("Please select uncompressed .keys files (prod.keys, optional title.keys) rather than a ZIP archive.")
                    }
                    return
                }

                guard ext == "keys" else {
                    presentErrorModal("Unsupported file '\(fileURL.lastPathComponent)'. Please select prod.keys (and optionally title.keys).")
                    return
                }

                let destinationURL = systemDir.appendingPathComponent(fileURL.lastPathComponent)
                if fm.fileExists(atPath: destinationURL.path) {
                    try fm.removeItem(at: destinationURL)
                }
                try fm.copyItem(at: fileURL, to: destinationURL)
                SwitchiumStorageGuard.excludeFromBackup(destinationURL)
                importedAnyKey = true
            }

            refreshSetupStatus()
            if importedAnyKey && !keysImported {
                presentErrorModal("prod.keys was not found among the selected files. Please select prod.keys (optional title.keys).")
            }
        } catch {
            presentErrorModal("Error importing keys: \(error.localizedDescription)")
        }
    }

    private func handleFirmwareImport(result: Result<[URL], Error>) {
        do {
            let selectedFiles = try result.get()

            guard let fileURL = selectedFiles.first else {
                presentErrorModal("No file selected")
                return
            }

            let accessing = fileURL.startAccessingSecurityScopedResource()
            defer {
                if accessing {
                    fileURL.stopAccessingSecurityScopedResource()
                }
            }

            // Pre-validate ZIP firmware archives before copying or handing off to native LibHac installer
            // (ZIP64, path traversal, zip-bomb ratio, free disk space, .nca verification).
            if !fileURL.hasDirectoryPath && fileURL.pathExtension.lowercased() == "zip" {
                let inspector = SafeZIPInspector()
                let inspection = try inspector.inspectFirmwareArchive(at: fileURL)
                let sizeText = ByteCountFormatter.string(fromByteCount: inspection.totalUncompressedBytes, countStyle: .file)
                lastValidatedFirmwareSummary = "Validated ZIP: \(inspection.ncaFileCount) NCA files (\(sizeText))"
            } else {
                lastValidatedFirmwareSummary = nil
            }

            cleanupStagedFirmware()
            let stagedURL = try stageFirmwareForInstallation(from: fileURL)
            stagedFirmwareInstallURL = stagedURL
            let (string, isErr) = RyujinxBridge.installFirmware(at: stagedURL.path)

            if isErr {
                cleanupStagedFirmware()
                presentErrorModal(string)
                return
            }

            SwitchiumStorageGuard.excludeAppDataDirectoriesFromBackup()
            Ryujinx.shared.firmwareversion = string
            isInstallingFirmware = true

            firmwareWaitTask?.cancel()
            firmwareWaitTask = Task { @MainActor in
                await waitForFirmwareInstallation()
            }
        } catch let validationError as SwitchiumArchiveValidationError {
            isInstallingFirmware = false
            cleanupStagedFirmware()
            presentErrorModal(validationError.localizedDescription)
        } catch {
            isInstallingFirmware = false
            cleanupStagedFirmware()
            presentErrorModal("Error importing firmware: \(error.localizedDescription)")
        }
    }

    private func refreshSetupStatus() {
        keysImported = Ryujinx.shared.checkIfKeysImported()
        let firmware = Ryujinx.shared.fetchFirmwareVersion()
        firmImported = (firmware == "" ? "0" : firmware) != "0"
        runtimeSnapshot = .capture()
    }

    @MainActor
    private func waitForFirmwareInstallation() async {
        let timeoutSeconds = 1800.0
        let pollIntervalNanoseconds: UInt64 = 500_000_000
        let startTime = Date()

        while !Task.isCancelled && Date().timeIntervalSince(startTime) < timeoutSeconds {
            refreshSetupStatus()

            let installError = RyujinxBridge.lastFirmwareInstallError
            if !installError.isEmpty {
                isInstallingFirmware = false
                cleanupStagedFirmware()
                presentErrorModal("Firmware installation failed: \(installError)")
                return
            }

            if firmImported {
                isInstallingFirmware = false
                SwitchiumStorageGuard.excludeAppDataDirectoriesFromBackup()
                cleanupStagedFirmware()
                return
            }

            try? await Task.sleep(nanoseconds: pollIntervalNanoseconds)
        }

        if Task.isCancelled {
            return
        }

        isInstallingFirmware = false
        refreshSetupStatus()

        if !firmImported {
            presentErrorModal("Firmware installation is taking longer than expected. Please keep Switchium open and try again in a few minutes.")
        }
    }

    private func attemptFinishSetup() {
        refreshSetupStatus()

        guard canFinishSetup else {
            return
        }

        isInSetup = false
    }

    @ViewBuilder
    private func setupErrorModalView(for modal: SetupErrorMessage) -> some View {
        iOSNav {
            VStack(spacing: 20) {
                Text(modal.title)
                    .font(.title3)
                    .fontWeight(.semibold)
                    .multilineTextAlignment(.center)

                ScrollView {
                    Text(modal.message)
                        .multilineTextAlignment(.leading)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }

                Button(action: { activeErrorMessage = nil }) {
                    Text("OK")
                        .fontWeight(.semibold)
                        .frame(maxWidth: .infinity)
                        .padding()
                        .background(SwitchiumTheme.accent(for: colorScheme))
                        .foregroundColor(.white)
                        .cornerRadius(12)
                }
            }
            .padding()
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("Close") {
                        activeErrorMessage = nil
                    }
                }
            }
        }
    }

    private func presentErrorModal(_ message: String) {
        activeErrorMessage = SetupErrorMessage(
            title: "Setup Error",
            message: message
        )
    }

    private func stageFirmwareForInstallation(from sourceURL: URL) throws -> URL {
        let fileManager = FileManager.default
        let stagingRoot = URL.documentsDirectory.appendingPathComponent("setup-firmware-staging", isDirectory: true)

        if !fileManager.fileExists(atPath: stagingRoot.path) {
            try fileManager.createDirectory(at: stagingRoot, withIntermediateDirectories: true)
        }
        SwitchiumStorageGuard.excludeFromBackup(stagingRoot)

        let stagingFolder = stagingRoot.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try fileManager.createDirectory(at: stagingFolder, withIntermediateDirectories: true)
        SwitchiumStorageGuard.excludeFromBackup(stagingFolder)

        let stagedURL = stagingFolder.appendingPathComponent(sourceURL.lastPathComponent, isDirectory: sourceURL.hasDirectoryPath)
        try fileManager.copyItem(at: sourceURL, to: stagedURL)
        SwitchiumStorageGuard.excludeFromBackup(stagedURL)

        return stagedURL
    }

    private func cleanupStagedFirmware() {
        guard let stagedURL = stagedFirmwareInstallURL else {
            return
        }

        let fileManager = FileManager.default
        let stagingFolder = stagedURL.deletingLastPathComponent()

        if fileManager.fileExists(atPath: stagingFolder.path) {
            try? fileManager.removeItem(at: stagingFolder)
        }

        stagedFirmwareInstallURL = nil
    }

    private func openDocumentsFolder() {
        guard let documentsUrl = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first else { return }
        var sharedurl = documentsUrl.absoluteString.replacingOccurrences(of: "file://", with: "shareddocuments://")
        if ProcessInfo.processInfo.isiOSAppOnMac {
            sharedurl = documentsUrl.absoluteString
        }
        if let url = URL(string: sharedurl), UIApplication.shared.canOpenURL(url) {
            UIApplication.shared.open(url, options: [:])
        }
    }

    func appIcon(in bundle: Bundle = .main) -> String {
        guard let icons = bundle.object(forInfoDictionaryKey: "CFBundleIcons") as? [String: Any],
              let primaryIcon = icons["CFBundlePrimaryIcon"] as? [String: Any],
              let iconFiles = primaryIcon["CFBundleIconFiles"] as? [String],
              let iconFileName = iconFiles.last else {
            return ""
        }

        return iconFileName
    }
}

private extension View {
    @ViewBuilder
    func ifAvailableVisibleNavBar() -> some View {
        if #available(iOS 16.0, *) {
            self.toolbarBackground(.visible, for: .navigationBar)
        } else {
            self
        }
    }
}
