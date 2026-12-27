//
//  FPSModValidator.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Pure-Swift structural validator for user-supplied Nintendo Switch FPS & performance
//  mods (DynamicFPS, 60FPS, FPS++, exefs *.pchtxt / *.ips, romfs, cheats) and per-game
//  30 FPS / 60 FPS performance preset definitions.
//  Zero copyrighted mod binaries or game patches are bundled.
//

import Foundation

// MARK: - Per-Game Performance Presets (Heavy 3D / Zelda 30-60 FPS in JIT mode)

public enum SwitchiumPerformancePreset: String, CaseIterable, Codable, Identifiable, Sendable {
    case `default` = "default"
    case stable30 = "stable30"
    case max60 = "max60"

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .default:
            return "Default (Global Settings)"
        case .stable30:
            return "Stable 30 FPS (Cool / No Throttling)"
        case .max60:
            return "Max 60 FPS (With FPS Mod)"
        }
    }

    public var shortBadge: String {
        switch self {
        case .default: return "Default"
        case .stable30: return "30 FPS"
        case .max60: return "60 FPS"
        }
    }

    public var summaryDescription: String {
        switch self {
        case .default:
            return "Uses your global graphics and Meliora pacing settings."
        case .stable30:
            return "33.3 ms pacing (exact 4 ticks on 120 Hz ProMotion), 0.85× handheld scale (0.65× adaptive floor), Shader Cache ON. Reduces heat and keeps Zelda steady in JIT mode."
        case .max60:
            return "16.7 ms pacing (exact 2 ticks on 120 Hz ProMotion), fast adaptive scale step-down to 0.50× handheld under GPU load, Shader Cache + Macro HLE ON. Requires JIT + user-supplied DynamicFPS / 60FPS mod."
        }
    }

    /// Runtime environment overrides applied when launching a game with this preset.
    public var environmentOverrides: [String: String] {
        switch self {
        case .default:
            return [:]
        case .stable30:
            return [
                "MELIORA_TARGET_FPS": "30",
                "MELIORA_ADAPTIVE": "1",
                "MELIORA_ADAPTIVE_PROFILE": "balanced30",
                "MELIORA_FLOOR": "0.65",
                "MELIORA_QOS": "1",
            ]
        case .max60:
            return [
                "MELIORA_TARGET_FPS": "60",
                "MELIORA_ADAPTIVE": "1",
                "MELIORA_ADAPTIVE_PROFILE": "max60",
                "MELIORA_FLOOR": "0.50",
                "MELIORA_QOS": "1",
            ]
        }
    }

    public var recommendedResolutionScale: Double? {
        switch self {
        case .default: return nil
        case .stable30: return 0.85
        case .max60: return 0.85
        }
    }

    public var recommendedDockedMode: Bool? {
        switch self {
        case .default: return nil
        case .stable30: return false
        case .max60: return false
        }
    }

    public static func storageKey(for titleId: String) -> String {
        "switchiumPerformancePreset_\(titleId.lowercased())"
    }

    public static func load(for titleId: String, defaults: UserDefaults = .standard) -> SwitchiumPerformancePreset {
        let key = storageKey(for: titleId)
        guard let raw = defaults.string(forKey: key),
              let preset = SwitchiumPerformancePreset(rawValue: raw) else {
            return .default
        }
        return preset
    }

    public static func save(_ preset: SwitchiumPerformancePreset, for titleId: String, defaults: UserDefaults = .standard) {
        let key = storageKey(for: titleId)
        if preset == .default {
            defaults.removeObject(forKey: key)
        } else {
            defaults.set(preset.rawValue, forKey: key)
        }
    }
}

// MARK: - FPS Mod Structure Validation

public enum SwitchiumModStructureStatus: String, Equatable, Sendable {
    case valid
    case warning
    case invalid
}

public enum SwitchiumModComponentKind: String, Hashable, Sendable {
    case exefsPatch
    case exefsBinary
    case romfsOverride
    case cheats
}

public struct SwitchiumFPSModValidationReport: Equatable, Sendable {
    public let modName: String
    public let status: SwitchiumModStructureStatus
    public let detectedComponents: Set<SwitchiumModComponentKind>
    public let isFPSModCandidate: Bool
    public let pchtxtCount: Int
    public let ipsCount: Int
    public let romfsFileCount: Int
    public let cheatFileCount: Int
    public let warnings: [String]
    public let issues: [String]

    public var isReadyToLoad: Bool {
        status != .invalid
    }
}

/// Validates folder/ZIP layouts of user-supplied Switch mods and FPS performance mods
/// (`DynamicFPS`, `60FPS`, `FPS++`, `*.pchtxt`, `*.ips`, `exefs`, `romfs`, `cheats`).
public struct FPSModValidator {
    public init() {}

    public func validate(
        modName: String,
        rawRelativePaths: [String],
        expectedTitleId: String? = nil
    ) -> SwitchiumFPSModValidationReport {
        let cleanedPaths: [String] = rawRelativePaths.compactMap { raw in
            let p = raw
                .replacingOccurrences(of: "\\", with: "/")
                .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
            guard !p.isEmpty else { return nil }
            let parts = p.split(separator: "/").map(String.init)
            if parts.contains("__MACOSX") || parts.last?.hasPrefix("._") == true || parts.last == ".DS_Store" {
                return nil
            }
            return p
        }

        guard !cleanedPaths.isEmpty else {
            return SwitchiumFPSModValidationReport(
                modName: modName,
                status: .invalid,
                detectedComponents: [],
                isFPSModCandidate: false,
                pchtxtCount: 0,
                ipsCount: 0,
                romfsFileCount: 0,
                cheatFileCount: 0,
                warnings: [],
                issues: ["Mod folder contains no loadable files (empty or metadata only)."]
            )
        }

        var components: Set<SwitchiumModComponentKind> = []
        var pchtxtCount = 0
        var ipsCount = 0
        var romfsCount = 0
        var cheatCount = 0
        var warnings: [String] = []
        var issues: [String] = []
        var hasRootPatchOutsideExefs = false
        var hasExefsPatchesAtmosphereLayout = false
        var mismatchedTitleId: String?

        let normalizedExpectedTitle = expectedTitleId?.lowercased().trimmingCharacters(in: .whitespacesAndNewlines)

        for path in cleanedPaths {
            let parts = path.split(separator: "/").map(String.init)
            let lowerParts = parts.map { $0.lowercased() }
            let fileName = lowerParts.last ?? ""

            // Check if user accidentally wrapped atmosphere/contents/<otherTitleId>/... inside this game's folder.
            if let contentsIdx = lowerParts.firstIndex(of: "contents"), contentsIdx + 1 < lowerParts.count {
                let embeddedId = lowerParts[contentsIdx + 1]
                if embeddedId.count == 16,
                   embeddedId.allSatisfy({ $0.isHexDigit }),
                   let expected = normalizedExpectedTitle,
                   !expected.isEmpty,
                   embeddedId != expected {
                    mismatchedTitleId = embeddedId
                }
            }

            if lowerParts.contains("exefs_patches") {
                hasExefsPatchesAtmosphereLayout = true
            }

            let inExefs = lowerParts.contains("exefs")
            let inRomfs = lowerParts.contains("romfs")
            let inCheats = lowerParts.contains("cheats")

            if fileName.hasSuffix(".pchtxt") {
                pchtxtCount += 1
                if inExefs {
                    components.insert(.exefsPatch)
                } else {
                    hasRootPatchOutsideExefs = true
                }
            } else if fileName.hasSuffix(".ips") {
                ipsCount += 1
                if inExefs {
                    components.insert(.exefsPatch)
                } else {
                    hasRootPatchOutsideExefs = true
                }
            } else if inExefs {
                components.insert(.exefsBinary)
            } else if inRomfs {
                romfsCount += 1
                components.insert(.romfsOverride)
            } else if inCheats && fileName.hasSuffix(".txt") {
                cheatCount += 1
                components.insert(.cheats)
            }
        }

        let lowerName = modName.lowercased()
        let nameHintsFPS = lowerName.contains("fps")
            || lowerName.contains("60hz")
            || lowerName.contains("dynamic")
            || lowerName.contains("ultracam")
            || lowerName.contains("frame")
        let isFPSModCandidate = nameHintsFPS || pchtxtCount > 0 || ipsCount > 0

        if let wrongId = mismatchedTitleId {
            issues.append("Archive targets TitleID \(wrongId.uppercased()), which does not match this game (\(normalizedExpectedTitle?.uppercased() ?? "")).")
        }

        if hasRootPatchOutsideExefs {
            if hasExefsPatchesAtmosphereLayout {
                warnings.append("Atmosphere 'exefs_patches' folder detected. Move the .pchtxt/.ips file into '<ModName>/exefs/' so Switchium ModLoader applies it for this game.")
            } else {
                warnings.append("Found .pchtxt/.ips patch outside an 'exefs/' subfolder. Switchium requires '<ModName>/exefs/<patch>.pchtxt' to load ExeFS patches.")
            }
        }

        if components.isEmpty && !hasRootPatchOutsideExefs {
            issues.append("Missing 'exefs/', 'romfs/', or 'cheats/' folder. Expected layout: mods/contents/<TitleID>/<ModName>/(exefs|romfs|cheats)/...")
        }

        if isFPSModCandidate && pchtxtCount == 0 && ipsCount == 0 && !components.contains(.exefsBinary) {
            warnings.append("No .pchtxt, .ips, or ExeFS binary patch found inside 'exefs/'. Verify your DynamicFPS / 60FPS mod files match your exact game update BuildID.")
        }

        let status: SwitchiumModStructureStatus
        if !issues.isEmpty {
            status = .invalid
        } else if !warnings.isEmpty {
            status = .warning
        } else {
            status = .valid
        }

        return SwitchiumFPSModValidationReport(
            modName: modName,
            status: status,
            detectedComponents: components,
            isFPSModCandidate: isFPSModCandidate,
            pchtxtCount: pchtxtCount,
            ipsCount: ipsCount,
            romfsFileCount: romfsCount,
            cheatFileCount: cheatCount,
            warnings: warnings,
            issues: issues
        )
    }

    /// Recursively collects raw relative file paths inside a mod directory for structural validation.
    public func collectRawRelativePaths(at folderURL: URL) -> [String] {
        guard let enumerator = FileManager.default.enumerator(
            at: folderURL,
            includingPropertiesForKeys: [.isRegularFileKey],
            options: [.skipsHiddenFiles]
        ) else {
            return []
        }

        let basePath = folderURL.standardizedFileURL.path
        var results: [String] = []
        while let fileURL = enumerator.nextObject() as? URL {
            let values = try? fileURL.resourceValues(forKeys: [.isRegularFileKey])
            guard values?.isRegularFile == true else { continue }
            let full = fileURL.standardizedFileURL.path
            let rel = full.hasPrefix(basePath)
                ? String(full.dropFirst(basePath.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
                : fileURL.lastPathComponent
            results.append(rel)
        }
        return results.sorted()
    }
}
