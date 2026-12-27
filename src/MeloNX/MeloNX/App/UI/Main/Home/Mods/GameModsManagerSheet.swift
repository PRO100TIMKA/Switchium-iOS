//
//  GameModsManagerSheet.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 16/02/2025.
//  Switchium-iOS enhancements (enable/disable toggles persisted to Ryujinx mods.json,
//  deterministic priority ordering, SafeZIP validated ZIP/folder import & extraction,
//  LayeredFS conflict analysis, FPS performance mod guide & structure validator,
//  and Safe Launch without mods), AGPL-3.0.
//

import Compression
import SwiftUI
import UniformTypeIdentifiers

struct ModsManagerSheet: View {
    // MARK: - Properties
    @State private var mods: [ModItem] = []
    @State private var conflictReport = SwitchiumModConflictReport(conflicts: [], effectiveFileOwnership: [:])
    @State private var importMessage: String?
    @State private var showFPSGuide = false
    var game: Game?
    var onSafeLaunch: ((Game) -> Void)? = nil
    @State private var modsURL: URL? = nil
    @Environment(\.dismiss) var dismiss
    @Environment(\.colorScheme) private var colorScheme

    private let conflictAnalyzer = ModConflictAnalyzer()
    private let fpsValidator = FPSModValidator()

    // MARK: - Models
    private struct RyujinxModEntryJSON: Codable {
        var name: String
        var path: String
        var enabled: Bool
    }

    private struct RyujinxModsMetadataJSON: Codable {
        var mods: [RyujinxModEntryJSON]
    }

    struct ModItem: Identifiable {
        let id: String
        let url: URL
        let filename: String
        let path: String
        var isEnabled: Bool
        let indexedFilePaths: [String]
        let totalSizeBytes: Int64
        let validationReport: SwitchiumFPSModValidationReport
    }

    // MARK: - Body
    var body: some View {
        iOSNav {
            List {
                // Safe Launch + Preset quick actions
                if let game {
                    Section {
                        if let onSafeLaunch {
                            Button {
                                dismiss()
                                onSafeLaunch(game)
                            } label: {
                                Label("Safe Launch (No Mods)", systemImage: "shield.checkered")
                                    .font(.subheadline.weight(.semibold))
                                    .foregroundStyle(SwitchiumTheme.accent(for: colorScheme))
                            }
                        }

                        Text("Mods are loaded from mods/contents/\(game.titleId)/ in top-to-bottom priority order. Toggle mods or reorder priority below; changes are saved directly to Ryujinx mods.json.")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }

                // Dedicated Performance Mods (FPS) guidance & structure check
                Section {
                    DisclosureGroup("Performance Mods (FPS) — Setup & Structure", isExpanded: $showFPSGuide) {
                        VStack(alignment: .leading, spacing: 8) {
                            Text("Switchium does not bundle copyrighted game patches or mods. Import your own DynamicFPS, 60FPS, or FPS++ mod (.zip or folder) here:")
                                .font(.caption)
                                .foregroundStyle(.secondary)

                            Text("Expected folder layout:\n• mods/contents/<TitleID>/<ModName>/exefs/*.pchtxt (or *.ips / subsdk)\n• mods/contents/<TitleID>/<ModName>/romfs/...\n• mods/contents/<TitleID>/<ModName>/cheats/<BuildID>.txt")
                                .font(.caption2.monospaced())
                                .foregroundStyle(.primary)
                                .padding(8)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .background(Color(.secondarySystemBackground))
                                .clipShape(RoundedRectangle(cornerRadius: 8))

                            Text("For Zelda (BotW / TotK) 60 FPS: use JIT mode (Development cert + StikDebug), enable your FPS mod matching your exact update BuildID, and choose the 'Max 60 FPS (With FPS Mod)' preset in Per-Game Settings.")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        .padding(.vertical, 4)
                    }
                    .font(.subheadline.weight(.semibold))

                    let fpsMods = mods.filter { $0.validationReport.isFPSModCandidate }
                    if !fpsMods.isEmpty {
                        ForEach(fpsMods) { mod in
                            fpsValidationRow(mod)
                        }
                    }
                } header: {
                    Text("Performance Mods (FPS)")
                }

                // Conflict report (strictly across enabled mods in priority order)
                if !mods.isEmpty {
                    Section {
                        if conflictReport.hasConflicts {
                            HStack(spacing: 8) {
                                Image(systemName: "exclamationmark.triangle.fill")
                                    .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
                                Text("\(conflictReport.conflictingPathCount) conflicting path(s) among enabled mods")
                                    .font(.subheadline.weight(.semibold))
                                    .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
                            }

                            ForEach(Array(conflictReport.conflicts.prefix(40))) { conflict in
                                VStack(alignment: .leading, spacing: 4) {
                                    Text(conflict.relativePath)
                                        .font(.caption.monospaced())
                                        .foregroundColor(.primary)
                                        .lineLimit(2)
                                    Text("Winner (higher priority): \(conflict.winningModName)")
                                        .font(.caption2.weight(.semibold))
                                        .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                                    Text("Overridden: \(conflict.overriddenModNames.joined(separator: ", "))")
                                        .font(.caption2)
                                        .foregroundColor(.secondary)
                                }
                                .padding(.vertical, 2)
                                .accessibilityElement(children: .combine)
                            }
                        } else {
                            HStack(spacing: 8) {
                                Image(systemName: "checkmark.circle.fill")
                                    .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                                Text("No path conflicts among enabled mods")
                                    .font(.subheadline)
                                    .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                            }
                        }
                    } header: {
                        Text("LayeredFS Conflict Check")
                    }
                }

                // Installed Mods with enable/disable toggles & priority controls
                Section {
                    if mods.isEmpty {
                        emptyStateView
                    } else {
                        ForEach(Array(mods.enumerated()), id: \.element.id) { index, mod in
                            modRow(mod, index: index)
                        }
                        .onMove(perform: moveMods)
                        .onDelete(perform: removeMods)
                    }
                } header: {
                    HStack {
                        Text("Installed Mods (Top = Highest Priority)")
                        Spacer()
                        if mods.count > 1 {
                            EditButton()
                                .font(.caption)
                        }
                    }
                }
            }
            .navigationTitle("\(game?.titleName ?? "Game") Mods")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarLeading) {
                    Button("Done") {
                        dismiss()
                    }
                }

                ToolbarItem(placement: .navigationBarTrailing) {
                    Button {
                        FileImporterManager.shared.importFiles(types: [.folder, .zip], allowMultiple: true, completion: handleFileImport)
                    } label: {
                        Label("Add Mod", systemImage: "plus")
                    }
                }
            }
            .onAppear {
                loadData()
            }
            .alert("Mod Manager", isPresented: Binding(
                get: { importMessage != nil },
                set: { if !$0 { importMessage = nil } }
            )) {
                Button("OK", role: .cancel) {}
            } message: {
                Text(importMessage ?? "")
            }
        }
    }

    // MARK: - Subviews

    private func fpsValidationRow(_ mod: ModItem) -> some View {
        let report = mod.validationReport
        let iconName: String
        let iconColor: Color
        switch report.status {
        case .valid:
            iconName = "checkmark.seal.fill"
            iconColor = SwitchiumTheme.ok(for: colorScheme)
        case .warning:
            iconName = "exclamationmark.triangle.fill"
            iconColor = SwitchiumTheme.warning(for: colorScheme)
        case .invalid:
            iconName = "xmark.octagon.fill"
            iconColor = SwitchiumTheme.error(for: colorScheme)
        }

        return VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 6) {
                Image(systemName: iconName)
                    .foregroundColor(iconColor)
                Text(mod.filename)
                    .font(.caption.weight(.semibold))
                Spacer()
                Text("pchtxt:\(report.pchtxtCount) ips:\(report.ipsCount) romfs:\(report.romfsFileCount)")
                    .font(.caption2.monospaced())
                    .foregroundStyle(.secondary)
            }
            ForEach(report.issues, id: \.self) { issue in
                Text(issue)
                    .font(.caption2)
                    .foregroundColor(SwitchiumTheme.error(for: colorScheme))
            }
            ForEach(report.warnings, id: \.self) { warning in
                Text(warning)
                    .font(.caption2)
                    .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
            }
        }
        .padding(.vertical, 2)
    }

    private var emptyStateView: some View {
        Group {
            if #available(iOS 17, *) {
                ContentUnavailableView(
                    "No Mods Found",
                    systemImage: "arrow.down.circle",
                    description: Text("Tap + to import a mod .zip or folder (exefs / romfs / pchtxt / cheats).")
                )
            } else {
                VStack(spacing: 16) {
                    Image(systemName: "arrow.down.circle")
                        .font(.system(size: 52))
                        .foregroundColor(.secondary)
                    Text("No Mods Found")
                        .font(.title3.weight(.semibold))
                    Text("Tap + to import a mod .zip or folder (exefs / romfs / pchtxt / cheats).")
                        .font(.subheadline)
                        .foregroundColor(.secondary)
                        .multilineTextAlignment(.center)
                        .padding(.horizontal)
                }
                .frame(maxWidth: .infinity)
                .padding(.vertical, 24)
            }
        }
    }

    private func modRow(_ mod: ModItem, index: Int) -> some View {
        let hasConflict = mod.isEnabled && conflictReport.involvedModIDs.contains(mod.filename)
        let sizeText = ByteCountFormatter.string(fromByteCount: mod.totalSizeBytes, countStyle: .file)

        return HStack(spacing: 10) {
            Toggle(isOn: Binding(
                get: { mods[safe: index]?.isEnabled ?? mod.isEnabled },
                set: { newValue in
                    guard index < mods.count else { return }
                    mods[index].isEnabled = newValue
                    saveModsMetadata()
                    recomputeConflicts()
                }
            )) {
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 6) {
                        Text("#\(index + 1)")
                            .font(.caption2.monospaced().weight(.bold))
                            .foregroundColor(.secondary)
                        Text(mod.filename)
                            .foregroundColor(mod.isEnabled ? .primary : .secondary)
                            .font(.body)
                            .lineLimit(1)
                        if mod.validationReport.isFPSModCandidate {
                            Text("FPS")
                                .font(.caption2.weight(.bold))
                                .padding(.horizontal, 5)
                                .padding(.vertical, 1)
                                .background(SwitchiumTheme.accent(for: colorScheme).opacity(0.18))
                                .foregroundColor(SwitchiumTheme.accent(for: colorScheme))
                                .clipShape(Capsule())
                        }
                    }

                    HStack(spacing: 6) {
                        Text("\(mod.indexedFilePaths.count) files · \(sizeText)")
                            .font(.caption)
                            .foregroundColor(.secondary)
                        if mod.validationReport.status == .invalid {
                            Image(systemName: "xmark.octagon.fill")
                                .font(.caption2)
                                .foregroundColor(SwitchiumTheme.error(for: colorScheme))
                        } else if mod.validationReport.status == .warning || hasConflict {
                            Image(systemName: "exclamationmark.triangle.fill")
                                .font(.caption2)
                                .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
                        }
                    }
                }
            }
            .toggleStyle(SwitchToggleStyle(tint: SwitchiumTheme.accent(for: colorScheme)))

            if mods.count > 1 {
                VStack(spacing: 4) {
                    Button {
                        moveMod(from: index, offset: -1)
                    } label: {
                        Image(systemName: "chevron.up")
                            .font(.caption.weight(.bold))
                    }
                    .buttonStyle(.borderless)
                    .disabled(index == 0)

                    Button {
                        moveMod(from: index, offset: 1)
                    } label: {
                        Image(systemName: "chevron.down")
                            .font(.caption.weight(.bold))
                    }
                    .buttonStyle(.borderless)
                    .disabled(index == mods.count - 1)
                }
                .foregroundColor(.secondary)
            }
        }
        .contextMenu {
            if index > 0 {
                Button {
                    moveMod(from: index, offset: -1)
                } label: {
                    Label("Move Up (Higher Priority)", systemImage: "arrow.up")
                }
            }
            if index < mods.count - 1 {
                Button {
                    moveMod(from: index, offset: 1)
                } label: {
                    Label("Move Down (Lower Priority)", systemImage: "arrow.down")
                }
            }
            Button(role: .destructive) {
                removeMod(at: IndexSet(integer: index))
            } label: {
                Label("Delete", systemImage: "trash")
            }
        }
        .swipeActions(edge: .trailing) {
            Button(role: .destructive) {
                removeMod(at: IndexSet(integer: index))
            } label: {
                Label("Delete", systemImage: "trash")
            }
        }
    }

    // MARK: - Persistence (Ryujinx games/<titleId>/mods.json)

    private func modsJsonURL(for titleId: String) -> URL {
        URL.documentsDirectory
            .appendingPathComponent("games", isDirectory: true)
            .appendingPathComponent(titleId.lowercased(), isDirectory: true)
            .appendingPathComponent("mods.json")
    }

    private func loadModsMetadata(for titleId: String) -> [RyujinxModEntryJSON] {
        let url = modsJsonURL(for: titleId)
        guard let data = try? Data(contentsOf: url),
              let decoded = try? JSONDecoder().decode(RyujinxModsMetadataJSON.self, from: data) else {
            return []
        }
        return decoded.mods
    }

    private func saveModsMetadata() {
        guard let game else { return }
        let url = modsJsonURL(for: game.titleId)
        let dir = url.deletingLastPathComponent()
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        SwitchiumStorageGuard.excludeFromBackup(dir)

        let entries = mods.map { mod in
            RyujinxModEntryJSON(name: mod.filename, path: mod.url.path, enabled: mod.isEnabled)
        }
        let payload = RyujinxModsMetadataJSON(mods: entries)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? encoder.encode(payload) {
            try? data.write(to: url, options: .atomic)
            SwitchiumStorageGuard.excludeFromBackup(url)
        }
    }

    // MARK: - Data & Conflict Analysis

    private func loadData() {
        guard let game = game else { return }

        let documentsDirectory = URL.documentsDirectory
        let gameModsDir = documentsDirectory
            .appendingPathComponent("mods", isDirectory: true)
            .appendingPathComponent("contents", isDirectory: true)
            .appendingPathComponent(game.titleId, isDirectory: true)
        modsURL = gameModsDir

        let savedMeta = loadModsMetadata(for: game.titleId)
        var orderByPath: [String: Int] = [:]
        var enabledByPath: [String: Bool] = [:]
        for (idx, entry) in savedMeta.enumerated() {
            let key = entry.path.lowercased()
            orderByPath[key] = idx
            enabledByPath[key] = entry.enabled
        }

        let contents = ((try? FileManager.default.contentsOfDirectory(
            at: gameModsDir,
            includingPropertiesForKeys: [.isDirectoryKey],
            options: [.skipsHiddenFiles]
        )) ?? []).sorted { a, b in
            let ia = orderByPath[a.path.lowercased()] ?? Int.max
            let ib = orderByPath[b.path.lowercased()] ?? Int.max
            if ia != ib { return ia < ib }
            return a.lastPathComponent.localizedStandardCompare(b.lastPathComponent) == .orderedAscending
        }

        var loaded: [ModItem] = []
        for fileURL in contents {
            let relativePath = "mods/\(game.titleId)/\(fileURL.lastPathComponent)"
            let indexed = conflictAnalyzer.indexRomFSFolder(at: fileURL)
            let rawPaths = fpsValidator.collectRawRelativePaths(at: fileURL)
            let validation = fpsValidator.validate(
                modName: fileURL.lastPathComponent,
                rawRelativePaths: rawPaths,
                expectedTitleId: game.titleId
            )
            let isEnabled = enabledByPath[fileURL.path.lowercased()] ?? true
            loaded.append(
                ModItem(
                    id: fileURL.path,
                    url: fileURL,
                    filename: fileURL.lastPathComponent,
                    path: relativePath,
                    isEnabled: isEnabled,
                    indexedFilePaths: indexed.paths,
                    totalSizeBytes: indexed.totalSizeBytes,
                    validationReport: validation
                )
            )
        }

        mods = loaded
        recomputeConflicts()
    }

    private func recomputeConflicts() {
        let descriptors = mods.map { mod in
            SwitchiumModDescriptor(
                id: mod.filename,
                name: mod.filename,
                relativeFilePaths: mod.indexedFilePaths,
                isEnabled: mod.isEnabled
            )
        }
        conflictReport = conflictAnalyzer.analyze(mods: descriptors)
    }

    private func moveMod(from index: Int, offset: Int) {
        let target = index + offset
        guard index >= 0, index < mods.count, target >= 0, target < mods.count else { return }
        mods.swapAt(index, target)
        saveModsMetadata()
        recomputeConflicts()
    }

    private func moveMods(from source: IndexSet, to destination: Int) {
        mods.move(fromOffsets: source, toOffset: destination)
        saveModsMetadata()
        recomputeConflicts()
    }

    // MARK: - Safe ZIP / Folder Import

    private func handleFileImport(result: Result<[URL], Error>) {
        switch result {
        case .success(let urls):
            for selectedURL in urls {
                guard let game = game,
                      selectedURL.startAccessingSecurityScopedResource() else {
                    importMessage = "Permission denied to access selected mod."
                    return
                }

                defer { selectedURL.stopAccessingSecurityScopedResource() }

                do {
                    let fileManager = FileManager.default
                    let modsRoot = URL.documentsDirectory.appendingPathComponent("mods", isDirectory: true)
                    let gameModsDirectory = modsRoot
                        .appendingPathComponent("contents", isDirectory: true)
                        .appendingPathComponent(game.titleId, isDirectory: true)

                    try fileManager.createDirectory(at: gameModsDirectory, withIntermediateDirectories: true)
                    SwitchiumStorageGuard.excludeFromBackup(modsRoot)

                    if !selectedURL.hasDirectoryPath && selectedURL.pathExtension.lowercased() == "zip" {
                        let inspector = SafeZIPInspector()
                        let inspection = try inspector.inspectModArchive(at: selectedURL)
                        let modName = selectedURL.deletingPathExtension().lastPathComponent
                        let destination = gameModsDirectory.appendingPathComponent(modName, isDirectory: true)
                        if fileManager.fileExists(atPath: destination.path) {
                            try fileManager.removeItem(at: destination)
                        }

                        let extractedCount = try Self.extractValidatedModZIP(from: selectedURL, to: destination)
                        SwitchiumStorageGuard.excludeFromBackup(destination)

                        let rawPaths = fpsValidator.collectRawRelativePaths(at: destination)
                        let report = fpsValidator.validate(modName: modName, rawRelativePaths: rawPaths, expectedTitleId: game.titleId)
                        if let firstIssue = report.issues.first ?? report.warnings.first {
                            importMessage = "Imported '\(modName)' (\(extractedCount) files). Note: \(firstIssue)"
                        } else {
                            importMessage = "Imported '\(modName)' (\(extractedCount) files, \(inspection.normalizedRomFSPaths.count) mod entries validated)."
                        }
                        continue
                    }

                    let destination = gameModsDirectory.appendingPathComponent(selectedURL.lastPathComponent)
                    if fileManager.fileExists(atPath: destination.path) {
                        try fileManager.removeItem(at: destination)
                    }
                    try fileManager.copyItem(at: selectedURL, to: destination)
                    SwitchiumStorageGuard.excludeFromBackup(destination)
                } catch {
                    importMessage = error.localizedDescription
                }
            }

            loadData()
            saveModsMetadata()

        case .failure(let error):
            importMessage = error.localizedDescription
        }
    }

    /// Safely extracts a pre-validated mod ZIP (Stored method 0 or Deflate method 8) into `destinationDir`
    /// by reading the Central Directory (supports standard & streaming data-descriptor ZIPs).
    /// Strips a single redundant outer wrapper directory if all entries share one and contain `exefs`/`romfs`/`cheats`.
    private static func extractValidatedModZIP(from zipURL: URL, to destinationDir: URL) throws -> Int {
        let archiveData = try Data(contentsOf: zipURL, options: .mappedIfSafe)
        let fm = FileManager.default
        try fm.createDirectory(at: destinationDir, withIntermediateDirectories: true)

        guard archiveData.count >= 22 else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        // Locate EOCD (End of Central Directory)
        let minOffset = max(0, archiveData.count - 65_557)
        var eocdOffset: Int?
        var pos = archiveData.count - 22
        while pos >= minOffset {
            if readU32LE(archiveData, pos) == 0x0605_4B50 {
                eocdOffset = pos
                break
            }
            pos -= 1
        }
        guard let eocd = eocdOffset else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        let entryCount = Int(readU16LE(archiveData, eocd + 10))
        let cdSize = Int(readU32LE(archiveData, eocd + 12))
        let cdOffset = Int(readU32LE(archiveData, eocd + 16))
        guard cdOffset >= 0, cdSize >= 0, cdOffset + cdSize <= archiveData.count else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        var cursor = cdOffset
        let cdEnd = cdOffset + cdSize
        var extracted: [(path: String, data: Data)] = []

        for _ in 0..<entryCount {
            guard cursor + 46 <= cdEnd, readU32LE(archiveData, cursor) == 0x0201_4B50 else { break }

            let method = readU16LE(archiveData, cursor + 10)
            let compSize = Int(readU32LE(archiveData, cursor + 20))
            let uncompSize = Int(readU32LE(archiveData, cursor + 24))
            let nameLen = Int(readU16LE(archiveData, cursor + 28))
            let extraLen = Int(readU16LE(archiveData, cursor + 30))
            let commentLen = Int(readU16LE(archiveData, cursor + 32))
            let localHeaderOffset = Int(readU32LE(archiveData, cursor + 42))

            let nameStart = cursor + 46
            let nameEnd = nameStart + nameLen
            guard nameEnd <= cdEnd else { break }
            let nameData = archiveData.subdata(in: nameStart..<nameEnd)
            let rawPath = String(data: nameData, encoding: .utf8) ?? String(data: nameData, encoding: .isoLatin1) ?? ""
            cursor = nameEnd + extraLen + commentLen

            if rawPath.isEmpty || rawPath.hasSuffix("/") { continue }
            let parts = rawPath.replacingOccurrences(of: "\\", with: "/").split(separator: "/").map(String.init)
            if parts.contains("..") || parts.contains("__MACOSX") || parts.last?.hasPrefix("._") == true || parts.last == ".DS_Store" {
                continue
            }

            guard localHeaderOffset >= 0, localHeaderOffset + 30 <= archiveData.count,
                  readU32LE(archiveData, localHeaderOffset) == 0x0403_4B50 else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }
            let localNameLen = Int(readU16LE(archiveData, localHeaderOffset + 26))
            let localExtraLen = Int(readU16LE(archiveData, localHeaderOffset + 28))
            let dataStart = localHeaderOffset + 30 + localNameLen + localExtraLen
            let dataEnd = dataStart + compSize
            guard dataStart >= 0, dataEnd <= archiveData.count else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }

            let payloadSlice = archiveData.subdata(in: dataStart..<dataEnd)
            let outputData: Data
            if method == 0 {
                outputData = payloadSlice
            } else if method == 8 {
                if uncompSize == 0 {
                    outputData = Data()
                } else {
                    var dst = Data(count: uncompSize)
                    let decodedCount: Int = payloadSlice.withUnsafeBytes { srcPtr in
                        dst.withUnsafeMutableBytes { dstPtr in
                            guard let s = srcPtr.baseAddress?.assumingMemoryBound(to: UInt8.self),
                                  let d = dstPtr.baseAddress?.assumingMemoryBound(to: UInt8.self) else {
                                return 0
                            }
                            return compression_decode_buffer(d, uncompSize, s, compSize, nil, COMPRESSION_ZLIB)
                        }
                    }
                    guard decodedCount > 0 else {
                        throw NSError(domain: "SwitchiumModZIP", code: 3, userInfo: [
                            NSLocalizedDescriptionKey: "Could not decompress '\(rawPath)'. Unzip the archive in the iOS Files app and import the folder."
                        ])
                    }
                    dst.count = decodedCount
                    outputData = dst
                }
            } else {
                throw NSError(domain: "SwitchiumModZIP", code: 4, userInfo: [
                    NSLocalizedDescriptionKey: "Unsupported ZIP compression method (\(method)). Unzip in the iOS Files app and import the extracted folder."
                ])
            }

            extracted.append((parts.joined(separator: "/"), outputData))
        }

        // Strip a single redundant top-level wrapper folder when it wraps exefs/romfs/cheats.
        var stripPrefix: String? = nil
        let firstSegments = Set(extracted.compactMap { $0.path.split(separator: "/").first.map(String.init) })
        if firstSegments.count == 1, let onlyRoot = firstSegments.first {
            let low = onlyRoot.lowercased()
            if low != "exefs" && low != "romfs" && low != "cheats" {
                let hasSub = extracted.contains { item in
                    let comps = item.path.split(separator: "/").map { $0.lowercased() }
                    return comps.count >= 2 && (comps[1] == "exefs" || comps[1] == "romfs" || comps[1] == "cheats")
                }
                if hasSub {
                    stripPrefix = onlyRoot + "/"
                }
            }
        }

        let canonicalRoot = destinationDir.standardizedFileURL.path
        var count = 0
        for item in extracted {
            var rel = item.path
            if let prefix = stripPrefix, rel.hasPrefix(prefix) {
                rel = String(rel.dropFirst(prefix.count))
            }
            guard !rel.isEmpty else { continue }
            let targetURL = destinationDir.appendingPathComponent(rel).standardizedFileURL
            guard targetURL.path.hasPrefix(canonicalRoot + "/") else {
                throw SwitchiumArchiveValidationError.unsafeEntryPath(rel)
            }
            try fm.createDirectory(at: targetURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try item.data.write(to: targetURL, options: .atomic)
            count += 1
        }

        return count
    }

    private static func readU16LE(_ data: Data, _ o: Int) -> UInt16 {
        UInt16(data[o]) | (UInt16(data[o + 1]) << 8)
    }

    private static func readU32LE(_ data: Data, _ o: Int) -> UInt32 {
        UInt32(data[o]) | (UInt32(data[o + 1]) << 8) | (UInt32(data[o + 2]) << 16) | (UInt32(data[o + 3]) << 24)
    }

    private func removeMods(at offsets: IndexSet) {
        offsets.forEach { removeMod(at: IndexSet(integer: $0)) }
    }

    private func removeMod(at indexSet: IndexSet) {
        guard let index = indexSet.first, index < mods.count else { return }
        let modToRemove = mods[index]

        do {
            try FileManager.default.removeItem(at: modToRemove.url)
            mods.remove(at: index)
            saveModsMetadata()
            recomputeConflicts()
        } catch {
            importMessage = error.localizedDescription
        }
    }
}

private extension Array {
    subscript(safe index: Int) -> Element? {
        indices.contains(index) ? self[index] : nil
    }
}
