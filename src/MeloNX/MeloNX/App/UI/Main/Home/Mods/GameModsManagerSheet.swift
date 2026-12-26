//
//  GameModsManagerSheet.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 16/02/2025.
//  Switchium-iOS enhancements (LayeredFS conflict analysis via ModConflictAnalyzer,
//  SafeZIP validation for mod archives, duplicate-load fix), AGPL-3.0.
//

import SwiftUI
import UniformTypeIdentifiers

struct ModsManagerSheet: View {
    // MARK: - Properties
    @State private var mods: [ModItem] = []
    @State private var conflictReport = SwitchiumModConflictReport(conflicts: [], effectiveFileOwnership: [:])
    @State private var importMessage: String?
    var game: Game?
    @State private var modsURL: URL? = nil
    @Environment(\.dismiss) var dismiss
    @Environment(\.colorScheme) private var colorScheme

    private let conflictAnalyzer = ModConflictAnalyzer()

    // MARK: - Models
    class ModItem: Identifiable, ObservableObject {
        let id = UUID()
        let url: URL
        let filename: String
        let path: String
        let indexedFilePaths: [String]
        let totalSizeBytes: Int64

        init(url: URL, filename: String, path: String, indexedFilePaths: [String] = [], totalSizeBytes: Int64 = 0) {
            self.url = url
            self.filename = filename
            self.path = path
            self.indexedFilePaths = indexedFilePaths
            self.totalSizeBytes = totalSizeBytes
        }
    }

    // MARK: - Body
    var body: some View {
        iOSNav {
            List {
                Section {
                    Text("Please note that mods currently have limited support and may not work or behave correctly.")
                        .foregroundStyle(SwitchiumTheme.warning(for: colorScheme))
                        .font(.caption.bold())
                }

                if !mods.isEmpty {
                    Section {
                        if conflictReport.hasConflicts {
                            HStack(spacing: 8) {
                                Image(systemName: "exclamationmark.triangle.fill")
                                    .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
                                Text("\(conflictReport.conflictingPathCount) conflicting LayeredFS path(s) detected")
                                    .font(.subheadline.weight(.semibold))
                                    .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
                            }

                            ForEach(Array(conflictReport.conflicts.prefix(40))) { conflict in
                                VStack(alignment: .leading, spacing: 4) {
                                    Text(conflict.relativePath)
                                        .font(.caption.monospaced())
                                        .foregroundColor(.primary)
                                        .lineLimit(2)
                                    Text("Winner: \(conflict.winningModName)")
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
                                Text("No path conflicts among installed mods")
                                    .font(.subheadline)
                                    .foregroundColor(SwitchiumTheme.ok(for: colorScheme))
                            }
                        }
                    } header: {
                        Text("LayeredFS Conflict Check")
                    }
                }

                Section {
                    if mods.isEmpty {
                        emptyStateView
                    } else {
                        ForEach(mods) { mod in
                            modRow(mod)
                        }
                        .onDelete(perform: removeMods)
                    }
                } header: {
                    Text("Installed Mods")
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
            .alert("Mod Import", isPresented: Binding(
                get: { importMessage != nil },
                set: { if !$0 { importMessage = nil } }
            )) {
                Button("OK", role: .cancel) {}
            } message: {
                Text(importMessage ?? "")
            }
        }
    }

    // MARK: - Views
    private var emptyStateView: some View {
        Group {
            if #available(iOS 17, *) {
                ContentUnavailableView(
                    "No Mods Found",
                    systemImage: "arrow.down.circle",
                    description: Text("Tap the + button to add game mods.")
                )
            } else {
                VStack(spacing: 20) {
                    Spacer()

                    Image(systemName: "arrow.down.circle")
                        .font(.system(size: 64))
                        .foregroundColor(.secondary)

                    Text("No Mods Found")
                        .font(.title2)
                        .fontWeight(.semibold)

                    Text("Tap the + button to add game mods.")
                        .font(.subheadline)
                        .foregroundColor(.secondary)
                        .multilineTextAlignment(.center)
                        .padding(.horizontal)

                    Spacer()
                }
                .frame(maxWidth: .infinity)
                .listRowInsets(EdgeInsets())
            }
        }
    }

    private func modRow(_ mod: ModItem) -> some View {
        let hasConflict = conflictReport.involvedModIDs.contains(mod.filename)
        let sizeText = ByteCountFormatter.string(fromByteCount: mod.totalSizeBytes, countStyle: .file)

        return Button {
            showAlert(title: "Delete", message: "Would you like to delete \(mod.filename)?", actions: [
                (title: "Cancel", style: .cancel, handler: nil),
                (title: "Delete", style: .destructive, handler: {
                    if let index = mods.firstIndex(where: { $0.path == mod.path }) {
                        removeMod(at: IndexSet(integer: index))
                    }
                })
            ])
        } label: {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(mod.filename)
                        .foregroundColor(.primary)
                        .font(.body)
                    Text("\(mod.indexedFilePaths.count) files · \(sizeText)")
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
                Spacer()
                if hasConflict {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundColor(SwitchiumTheme.warning(for: colorScheme))
                        .accessibilityLabel("Has conflicting files")
                }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .contextMenu {
            Button(role: .destructive) {
                if let index = mods.firstIndex(where: { $0.path == mod.path }) {
                    removeMod(at: IndexSet(integer: index))
                }
            } label: {
                Label("Delete", systemImage: "trash")
            }
        }
        .swipeActions(edge: .trailing) {
            Button(role: .destructive) {
                if let index = mods.firstIndex(where: { $0.path == mod.path }) {
                    removeMod(at: IndexSet(integer: index))
                }
            } label: {
                Label("Delete", systemImage: "trash")
            }
        }
    }

    // MARK: - Data & Conflict Analysis

    private func loadData() {
        guard let game = game else { return }

        let documentsDirectory = URL.documentsDirectory
        let gameModsDir = documentsDirectory
            .appendingPathComponent("mods")
            .appendingPathComponent("contents")
            .appendingPathComponent(game.titleId)
        modsURL = gameModsDir

        let contents = ((try? FileManager.default.contentsOfDirectory(
            at: gameModsDir,
            includingPropertiesForKeys: nil,
            options: [.skipsHiddenFiles]
        )) ?? []).sorted { $0.lastPathComponent.localizedStandardCompare($1.lastPathComponent) == .orderedAscending }

        var loaded: [ModItem] = []
        for fileURL in contents {
            let relativePath = "mods/\(game.titleId)/\(fileURL.lastPathComponent)"
            let indexed = conflictAnalyzer.indexRomFSFolder(at: fileURL)
            loaded.append(
                ModItem(
                    url: fileURL,
                    filename: fileURL.lastPathComponent,
                    path: relativePath,
                    indexedFilePaths: indexed.paths,
                    totalSizeBytes: indexed.totalSizeBytes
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
                isEnabled: true
            )
        }
        conflictReport = conflictAnalyzer.analyze(mods: descriptors)
    }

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
                    if !selectedURL.hasDirectoryPath && selectedURL.pathExtension.lowercased() == "zip" {
                        let inspection = try SafeZIPInspector().inspectModArchive(at: selectedURL)
                        importMessage = "ZIP '\(inspection.fileName)' passed safety checks (\(inspection.normalizedRomFSPaths.count) RomFS/ExeFS files). Unzip the mod folder in the iOS Files app, then import the extracted folder here."
                        continue
                    }

                    let fileManager = FileManager.default
                    let modsRoot = URL.documentsDirectory.appendingPathComponent("mods")
                    let gameModsDirectory = modsRoot
                        .appendingPathComponent("contents")
                        .appendingPathComponent(game.titleId)

                    try fileManager.createDirectory(at: gameModsDirectory, withIntermediateDirectories: true)
                    SwitchiumStorageGuard.excludeFromBackup(modsRoot)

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

        case .failure(let error):
            importMessage = error.localizedDescription
        }
    }

    private func removeMods(at offsets: IndexSet) {
        offsets.forEach { removeMod(at: IndexSet(integer: $0)) }
    }

    private func removeMod(at indexSet: IndexSet) {
        guard let index = indexSet.first else { return }

        let modToRemove = mods[index]

        do {
            try FileManager.default.removeItem(at: modToRemove.url)
            mods.remove(at: index)
            recomputeConflicts()
        } catch {
            importMessage = error.localizedDescription
        }
    }
}
