//
//  ModConflictAnalyzer.swift
//  Switchium-iOS (derived from SwitchiumLauncher Core; licensed under AGPL-3.0)
//

import Foundation

/// Minimal representation of an installed mod folder or archive for LayeredFS conflict analysis.
public struct SwitchiumModDescriptor: Hashable, Identifiable {
    public let id: String
    public let name: String
    public let relativeFilePaths: [String]
    public let isEnabled: Bool

    public init(id: String, name: String, relativeFilePaths: [String], isEnabled: Bool = true) {
        self.id = id
        self.name = name
        self.relativeFilePaths = relativeFilePaths
        self.isEnabled = isEnabled
    }
}

/// Describes a single RomFS/ExeFS relative path overwritten by two or more mods.
public struct SwitchiumModFileConflict: Hashable, Identifiable {
    public var id: String { relativePath }
    public let relativePath: String
    public let winningModID: String
    public let winningModName: String
    public let overriddenModIDs: [String]
    public let overriddenModNames: [String]

    public init(
        relativePath: String,
        winningModID: String,
        winningModName: String,
        overriddenModIDs: [String],
        overriddenModNames: [String]
    ) {
        self.relativePath = relativePath
        self.winningModID = winningModID
        self.winningModName = winningModName
        self.overriddenModIDs = overriddenModIDs
        self.overriddenModNames = overriddenModNames
    }
}

/// Complete LayeredFS conflict report for a game's installed mods.
public struct SwitchiumModConflictReport: Hashable {
    public let conflicts: [SwitchiumModFileConflict]
    public let effectiveFileOwnership: [String: String]

    public var hasConflicts: Bool { !conflicts.isEmpty }
    public var conflictingPathCount: Int { conflicts.count }

    public var involvedModIDs: Set<String> {
        var result: Set<String> = []
        for conflict in conflicts {
            result.insert(conflict.winningModID)
            result.formUnion(conflict.overriddenModIDs)
        }
        return result
    }

    public init(conflicts: [SwitchiumModFileConflict], effectiveFileOwnership: [String: String]) {
        self.conflicts = conflicts
        self.effectiveFileOwnership = effectiveFileOwnership
    }
}

/// Analyzes enabled RomFS/ExeFS mods in deterministic order (index 0 = highest priority) and resolves final file winners.
public struct ModConflictAnalyzer {
    public init() {}

    public func analyze(mods: [SwitchiumModDescriptor]) -> SwitchiumModConflictReport {
        let enabledMods = mods.filter { $0.isEnabled }
        var contributorsByPath: [String: [SwitchiumModDescriptor]] = [:]

        for mod in enabledMods {
            var seenInMod: Set<String> = []
            for rawPath in mod.relativeFilePaths {
                guard let normalized = SafeZIPInspector.normalizeModRelativePath(rawPath),
                      seenInMod.insert(normalized).inserted else {
                    continue
                }
                contributorsByPath[normalized, default: []].append(mod)
            }
        }

        var conflicts: [SwitchiumModFileConflict] = []
        var ownership: [String: String] = [:]

        for (path, contributors) in contributorsByPath {
            guard let winner = contributors.first else { continue }
            ownership[path] = winner.id

            if contributors.count > 1 {
                let overridden = Array(contributors.dropFirst())
                conflicts.append(
                    SwitchiumModFileConflict(
                        relativePath: path,
                        winningModID: winner.id,
                        winningModName: winner.name,
                        overriddenModIDs: overridden.map { $0.id },
                        overriddenModNames: overridden.map { $0.name }
                    )
                )
            }
        }

        conflicts.sort { $0.relativePath.localizedStandardCompare($1.relativePath) == .orderedAscending }
        return SwitchiumModConflictReport(conflicts: conflicts, effectiveFileOwnership: ownership)
    }

    /// Indexes relative RomFS/ExeFS paths inside an installed mod directory without modifying its contents.
    public func indexRomFSFolder(at folderURL: URL) -> (paths: [String], totalSizeBytes: Int64) {
        guard let enumerator = FileManager.default.enumerator(
            at: folderURL,
            includingPropertiesForKeys: [.isRegularFileKey, .fileSizeKey],
            options: [.skipsHiddenFiles]
        ) else {
            return ([], 0)
        }

        let basePath = folderURL.standardizedFileURL.path
        var normalizedPaths: Set<String> = []
        var totalBytes: Int64 = 0

        while let fileURL = enumerator.nextObject() as? URL {
            let values = try? fileURL.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey])
            guard values?.isRegularFile == true else { continue }
            totalBytes += Int64(values?.fileSize ?? 0)

            let fullPath = fileURL.standardizedFileURL.path
            let relative = fullPath.hasPrefix(basePath)
                ? String(fullPath.dropFirst(basePath.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
                : fileURL.lastPathComponent

            if let normalized = SafeZIPInspector.normalizeModRelativePath(relative) {
                normalizedPaths.insert(normalized)
            }
        }

        return (normalizedPaths.sorted(), totalBytes)
    }
}
