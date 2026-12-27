//
//  SafeZIPInspector.swift
//  Switchium-iOS (derived from SwitchiumLauncher Core; licensed under AGPL-3.0)
//

import Foundation

public enum SwitchiumArchiveKind: String, Sendable {
    case firmware
    case keysMetadataOnly
    case romFSMod
}

public enum SwitchiumArchiveValidationError: Error, Equatable, LocalizedError {
    case fileNotAccessible
    case permissionDenied
    case notAZIPArchive
    case corruptedZIPStructure
    case emptyArchive
    case entryCountLimitExceeded(count: Int, limit: Int)
    case uncompressedSizeLimitExceeded(bytes: Int64, limitBytes: Int64)
    case suspiciousCompressionRatio(entryName: String, ratio: Double)
    case unsafeEntryPath(String)
    case insufficientDiskSpace(requiredBytes: Int64, availableBytes: Int64)
    case wrongArchiveType(expected: SwitchiumArchiveKind, foundSummary: String)

    public var errorDescription: String? {
        switch self {
        case .fileNotAccessible:
            return NSLocalizedString("switchium.zip.error.not_accessible", value: "Archive file could not be read.", comment: "")
        case .permissionDenied:
            return NSLocalizedString("switchium.zip.error.permission_denied", value: "Permission denied while opening the archive.", comment: "")
        case .notAZIPArchive:
            return NSLocalizedString("switchium.zip.error.not_zip", value: "The selected file is not a valid ZIP archive.", comment: "")
        case .corruptedZIPStructure:
            return NSLocalizedString("switchium.zip.error.corrupted", value: "The ZIP archive directory is damaged or incomplete.", comment: "")
        case .emptyArchive:
            return NSLocalizedString("switchium.zip.error.empty", value: "The ZIP archive contains no files.", comment: "")
        case let .entryCountLimitExceeded(count, limit):
            return String(
                format: NSLocalizedString("switchium.zip.error.entry_limit", value: "Archive has too many entries (%d, limit %d).", comment: ""),
                count, limit
            )
        case let .uncompressedSizeLimitExceeded(bytes, limitBytes):
            let req = ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
            let lim = ByteCountFormatter.string(fromByteCount: limitBytes, countStyle: .file)
            return String(
                format: NSLocalizedString("switchium.zip.error.size_limit", value: "Archive uncompressed size (%@) exceeds safety limit (%@).", comment: ""),
                req, lim
            )
        case let .suspiciousCompressionRatio(entryName, ratio):
            return String(
                format: NSLocalizedString("switchium.zip.error.ratio", value: "Blocked suspicious compression ratio (%.0fx) in entry '%@'.", comment: ""),
                ratio, entryName
            )
        case let .unsafeEntryPath(path):
            return String(
                format: NSLocalizedString("switchium.zip.error.unsafe_path", value: "Archive contains an unsafe file path ('%@').", comment: ""),
                path
            )
        case let .insufficientDiskSpace(requiredBytes, availableBytes):
            let req = ByteCountFormatter.string(fromByteCount: requiredBytes, countStyle: .file)
            let avail = ByteCountFormatter.string(fromByteCount: availableBytes, countStyle: .file)
            return String(
                format: NSLocalizedString("switchium.zip.error.disk_space", value: "Not enough free storage: need %@, available %@.", comment: ""),
                req, avail
            )
        case let .wrongArchiveType(expected, foundSummary):
            switch expected {
            case .firmware:
                if foundSummary.hasPrefix("keys-archive") {
                    return NSLocalizedString(
                        "switchium.zip.error.keys_in_firmware",
                        value: "This archive contains .keys files, not Nintendo Switch firmware (.nca). Import prod.keys in the Keys step instead.",
                        comment: ""
                    )
                }
                return NSLocalizedString(
                    "switchium.zip.error.no_nca",
                    value: "No .nca system archives were found in this firmware ZIP.",
                    comment: ""
                )
            case .keysMetadataOnly:
                return NSLocalizedString(
                    "switchium.zip.error.no_keys",
                    value: "No .keys files were found in this archive.",
                    comment: ""
                )
            case .romFSMod:
                return NSLocalizedString(
                    "switchium.zip.error.no_mod_files",
                    value: "No RomFS or ExeFS mod files were found in this archive.",
                    comment: ""
                )
            }
        }
    }
}

public struct SwitchiumZIPInspectionLimits: Hashable, Sendable {
    public let maxEntryCount: Int
    public let maxSingleEntryUncompressedBytes: Int64
    public let maxTotalUncompressedBytes: Int64
    public let maxCompressionRatio: Double
    public let minSizeForRatioCheckBytes: Int64

    public init(
        maxEntryCount: Int = 10_000,
        maxSingleEntryUncompressedBytes: Int64 = 2_147_483_648,
        maxTotalUncompressedBytes: Int64 = 4_294_967_296,
        maxCompressionRatio: Double = 100.0,
        minSizeForRatioCheckBytes: Int64 = 1_048_576
    ) {
        self.maxEntryCount = maxEntryCount
        self.maxSingleEntryUncompressedBytes = maxSingleEntryUncompressedBytes
        self.maxTotalUncompressedBytes = maxTotalUncompressedBytes
        self.maxCompressionRatio = maxCompressionRatio
        self.minSizeForRatioCheckBytes = minSizeForRatioCheckBytes
    }

    public static let `default` = SwitchiumZIPInspectionLimits()
}

public struct SwitchiumZIPEntryMetadata: Hashable, Sendable {
    public let path: String
    public let compressedSize: Int64
    public let uncompressedSize: Int64
    public let isDirectory: Bool

    public init(path: String, compressedSize: Int64, uncompressedSize: Int64, isDirectory: Bool) {
        self.path = path
        self.compressedSize = compressedSize
        self.uncompressedSize = uncompressedSize
        self.isDirectory = isDirectory
    }
}

public struct SwitchiumZIPArchiveSummary: Hashable, Sendable {
    public let fileName: String
    public let archiveSizeBytes: Int64
    public let totalUncompressedBytes: Int64
    public let entries: [SwitchiumZIPEntryMetadata]

    public var fileEntries: [SwitchiumZIPEntryMetadata] {
        entries.filter { !$0.isDirectory }
    }
}

public struct SwitchiumFirmwareArchiveInspection: Hashable, Sendable {
    public let fileName: String
    public let archiveSizeBytes: Int64
    public let totalFileCount: Int
    public let ncaFileCount: Int
    public let totalUncompressedBytes: Int64
}

/// Filename-only inspection of a keys ZIP archive. Never decompresses or reads secret bytes.
public struct SwitchiumKeysArchiveListingInspection: Hashable, Sendable {
    public let fileName: String
    public let keyFileCount: Int
    public let containsProdKeysEntry: Bool
}

public struct SwitchiumModArchiveInspection: Hashable, Sendable {
    public let fileName: String
    public let archiveSizeBytes: Int64
    public let normalizedRomFSPaths: [String]
    public let totalUncompressedBytes: Int64
}

/// Pure-Swift Central Directory ZIP + ZIP64 inspector with path-traversal, zip-bomb, and free-space guards.
public struct SafeZIPInspector {
    public let limits: SwitchiumZIPInspectionLimits
    private let diskSpaceProvider: (URL) -> Int64?

    public init(
        limits: SwitchiumZIPInspectionLimits = .default,
        diskSpaceProvider: @escaping (URL) -> Int64? = SafeZIPInspector.systemAvailableDiskSpace
    ) {
        self.limits = limits
        self.diskSpaceProvider = diskSpaceProvider
    }

    /// Reads ONLY the ZIP End-of-Central-Directory (including ZIP64) and Central Directory headers.
    /// Never extracts or reads payload bytes.
    public func inspectCentralDirectory(at url: URL, checkDiskSpaceForExtraction: Bool = false) throws -> SwitchiumZIPArchiveSummary {
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw SwitchiumArchiveValidationError.fileNotAccessible
        }

        let handle: FileHandle
        do {
            handle = try FileHandle(forReadingFrom: url)
        } catch let nsError as NSError where nsError.code == NSFileReadNoPermissionError {
            throw SwitchiumArchiveValidationError.permissionDenied
        } catch {
            throw SwitchiumArchiveValidationError.fileNotAccessible
        }
        defer { try? handle.close() }

        let fileSize: Int64
        do {
            fileSize = Int64(try handle.seekToEnd())
        } catch {
            throw SwitchiumArchiveValidationError.fileNotAccessible
        }

        guard fileSize >= 22 else {
            throw SwitchiumArchiveValidationError.notAZIPArchive
        }

        do {
            try handle.seek(toOffset: 0)
            guard let leading = try handle.read(upToCount: 4), leading.count == 4 else {
                throw SwitchiumArchiveValidationError.notAZIPArchive
            }
            let sig = readUInt32LE(leading, at: 0)
            guard sig == 0x0403_4B50 || sig == 0x0605_4B50 || sig == 0x0807_4B50 else {
                throw SwitchiumArchiveValidationError.notAZIPArchive
            }
        } catch let validationError as SwitchiumArchiveValidationError {
            throw validationError
        } catch {
            throw SwitchiumArchiveValidationError.fileNotAccessible
        }

        let tailSize = Int(min(fileSize, 65_557))
        let tailStart = UInt64(fileSize - Int64(tailSize))
        let tailData: Data
        do {
            try handle.seek(toOffset: tailStart)
            guard let data = try handle.read(upToCount: tailSize), data.count == tailSize else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }
            tailData = data
        } catch let validationError as SwitchiumArchiveValidationError {
            throw validationError
        } catch {
            throw SwitchiumArchiveValidationError.fileNotAccessible
        }

        guard let eocdRelativeOffset = locateEOCD(in: tailData) else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        let rawTotalEntries = Int(readUInt16LE(tailData, at: eocdRelativeOffset + 10))
        let rawCDSize = Int64(readUInt32LE(tailData, at: eocdRelativeOffset + 12))
        let rawCDOffset = Int64(readUInt32LE(tailData, at: eocdRelativeOffset + 16))
        let commentLength = Int(readUInt16LE(tailData, at: eocdRelativeOffset + 20))

        guard eocdRelativeOffset + 22 + commentLength == tailData.count else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        var entryCount = rawTotalEntries
        var cdSize = rawCDSize
        var cdOffset = rawCDOffset

        // Handle ZIP64 EOCD when 16-bit/32-bit fields are saturated.
        if rawTotalEntries == 0xFFFF || rawCDSize == 0xFFFF_FFFF || rawCDOffset == 0xFFFF_FFFF {
            let eocdAbsoluteOffset = Int64(tailStart) + Int64(eocdRelativeOffset)
            guard eocdAbsoluteOffset >= 20 else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }
            let locatorOffset = UInt64(eocdAbsoluteOffset - 20)
            do {
                try handle.seek(toOffset: locatorOffset)
                guard let locator = try handle.read(upToCount: 20), locator.count == 20,
                      readUInt32LE(locator, at: 0) == 0x0706_4B50 else {
                    throw SwitchiumArchiveValidationError.corruptedZIPStructure
                }
                let zip64EOCDOffset = readUInt64LE(locator, at: 8)
                guard zip64EOCDOffset < UInt64(fileSize) else {
                    throw SwitchiumArchiveValidationError.corruptedZIPStructure
                }
                try handle.seek(toOffset: zip64EOCDOffset)
                guard let z64 = try handle.read(upToCount: 56), z64.count == 56,
                      readUInt32LE(z64, at: 0) == 0x0606_4B50 else {
                    throw SwitchiumArchiveValidationError.corruptedZIPStructure
                }
                let total64 = readUInt64LE(z64, at: 32)
                let size64 = readUInt64LE(z64, at: 40)
                let offset64 = readUInt64LE(z64, at: 48)
                guard total64 <= UInt64(limits.maxEntryCount) else {
                    throw SwitchiumArchiveValidationError.entryCountLimitExceeded(
                        count: Int(min(total64, UInt64(Int.max))),
                        limit: limits.maxEntryCount
                    )
                }
                entryCount = Int(total64)
                cdSize = Int64(min(size64, UInt64(Int64.max)))
                cdOffset = Int64(min(offset64, UInt64(Int64.max)))
            } catch let validationError as SwitchiumArchiveValidationError {
                throw validationError
            } catch {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }
        }

        guard entryCount > 0 else {
            throw SwitchiumArchiveValidationError.emptyArchive
        }
        guard entryCount <= limits.maxEntryCount else {
            throw SwitchiumArchiveValidationError.entryCountLimitExceeded(count: entryCount, limit: limits.maxEntryCount)
        }
        guard cdOffset >= 0, cdSize >= 0, cdOffset + cdSize <= fileSize else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }
        guard cdSize <= 67_108_864 else {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        let cdData: Data
        do {
            try handle.seek(toOffset: UInt64(cdOffset))
            guard let data = try handle.read(upToCount: Int(cdSize)), data.count == Int(cdSize) else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }
            cdData = data
        } catch let validationError as SwitchiumArchiveValidationError {
            throw validationError
        } catch {
            throw SwitchiumArchiveValidationError.corruptedZIPStructure
        }

        var cursor = 0
        var parsedEntries: [SwitchiumZIPEntryMetadata] = []
        parsedEntries.reserveCapacity(min(entryCount, 512))
        var totalUncompressed: Int64 = 0

        for _ in 0..<entryCount {
            guard cursor + 46 <= cdData.count else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }
            guard readUInt32LE(cdData, at: cursor) == 0x0201_4B50 else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }

            var compressedSize = Int64(readUInt32LE(cdData, at: cursor + 20))
            var uncompressedSize = Int64(readUInt32LE(cdData, at: cursor + 24))
            let fileNameLength = Int(readUInt16LE(cdData, at: cursor + 28))
            let extraLength = Int(readUInt16LE(cdData, at: cursor + 30))
            let commentLengthEntry = Int(readUInt16LE(cdData, at: cursor + 32))

            let nameStart = cursor + 46
            let nameEnd = nameStart + fileNameLength
            let extraEnd = nameEnd + extraLength
            let nextCursor = extraEnd + commentLengthEntry
            guard nextCursor <= cdData.count else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }

            // Parse ZIP64 extra field (header ID 0x0001) when entry sizes are saturated.
            if uncompressedSize == 0xFFFF_FFFF || compressedSize == 0xFFFF_FFFF {
                let (resolvedUncompressed, resolvedCompressed) = parseZip64ExtraField(
                    in: cdData,
                    range: nameEnd..<extraEnd,
                    rawUncompressed: uncompressedSize,
                    rawCompressed: compressedSize
                )
                uncompressedSize = resolvedUncompressed
                compressedSize = resolvedCompressed
            }

            let nameSlice = cdData.subdata(in: nameStart..<nameEnd)
            guard let rawPath = String(data: nameSlice, encoding: .utf8) ?? String(data: nameSlice, encoding: .isoLatin1) else {
                throw SwitchiumArchiveValidationError.corruptedZIPStructure
            }

            try validateSafeRelativePath(rawPath)

            if uncompressedSize > limits.maxSingleEntryUncompressedBytes {
                throw SwitchiumArchiveValidationError.uncompressedSizeLimitExceeded(
                    bytes: uncompressedSize,
                    limitBytes: limits.maxSingleEntryUncompressedBytes
                )
            }

            let (nextTotal, overflow) = totalUncompressed.addingReportingOverflow(uncompressedSize)
            if overflow || nextTotal > limits.maxTotalUncompressedBytes {
                throw SwitchiumArchiveValidationError.uncompressedSizeLimitExceeded(
                    bytes: overflow ? Int64.max : nextTotal,
                    limitBytes: limits.maxTotalUncompressedBytes
                )
            }
            totalUncompressed = nextTotal

            if uncompressedSize >= limits.minSizeForRatioCheckBytes {
                let denominator = max(compressedSize, 1)
                let ratio = Double(uncompressedSize) / Double(denominator)
                if ratio > limits.maxCompressionRatio {
                    throw SwitchiumArchiveValidationError.suspiciousCompressionRatio(entryName: rawPath, ratio: ratio)
                }
            }

            parsedEntries.append(
                SwitchiumZIPEntryMetadata(
                    path: rawPath,
                    compressedSize: compressedSize,
                    uncompressedSize: uncompressedSize,
                    isDirectory: rawPath.hasSuffix("/")
                )
            )
            cursor = nextCursor
        }

        if checkDiskSpaceForExtraction, let available = diskSpaceProvider(url) {
            if available < totalUncompressed {
                throw SwitchiumArchiveValidationError.insufficientDiskSpace(
                    requiredBytes: totalUncompressed,
                    availableBytes: available
                )
            }
        }

        return SwitchiumZIPArchiveSummary(
            fileName: url.lastPathComponent,
            archiveSizeBytes: fileSize,
            totalUncompressedBytes: totalUncompressed,
            entries: parsedEntries
        )
    }

    /// Validates a Switch firmware ZIP archive (handles both flat `*.nca` and fragmented `*.nca/00` entries).
    public func inspectFirmwareArchive(at url: URL) throws -> SwitchiumFirmwareArchiveInspection {
        let summary = try inspectCentralDirectory(at: url, checkDiskSpaceForExtraction: true)
        let files = summary.fileEntries
        let ncaFiles = files.filter { entry in
            let low = entry.path.lowercased()
            return low.hasSuffix(".nca") || low.hasSuffix(".nca/00")
        }

        guard !ncaFiles.isEmpty else {
            let keyCount = files.filter { $0.path.lowercased().hasSuffix(".keys") }.count
            let hint = keyCount > 0 ? "keys-archive(\(keyCount))" : "files(\(files.count))-no-nca"
            throw SwitchiumArchiveValidationError.wrongArchiveType(expected: .firmware, foundSummary: hint)
        }

        return SwitchiumFirmwareArchiveInspection(
            fileName: summary.fileName,
            archiveSizeBytes: summary.archiveSizeBytes,
            totalFileCount: files.count,
            ncaFileCount: ncaFiles.count,
            totalUncompressedBytes: summary.totalUncompressedBytes
        )
    }

    /// Inspects ONLY entry filenames inside a keys ZIP archive. Never decompresses or reads secret bytes.
    public func inspectKeysArchiveListingOnly(at url: URL) throws -> SwitchiumKeysArchiveListingInspection {
        let summary = try inspectCentralDirectory(at: url, checkDiskSpaceForExtraction: false)
        let files = summary.fileEntries
        let keyFiles = files.filter { $0.path.lowercased().hasSuffix(".keys") }

        guard !keyFiles.isEmpty else {
            let ncaCount = files.filter { $0.path.lowercased().hasSuffix(".nca") || $0.path.lowercased().hasSuffix(".nca/00") }.count
            let hint = ncaCount > 0 ? "firmware-archive(\(ncaCount)-nca)" : "files(\(files.count))-no-keys"
            throw SwitchiumArchiveValidationError.wrongArchiveType(expected: .keysMetadataOnly, foundSummary: hint)
        }

        let hasProdKeys = keyFiles.contains { entry in
            (entry.path as NSString).lastPathComponent.lowercased() == "prod.keys"
        }

        return SwitchiumKeysArchiveListingInspection(
            fileName: summary.fileName,
            keyFileCount: keyFiles.count,
            containsProdKeysEntry: hasProdKeys
        )
    }

    /// Indexes relative RomFS/ExeFS file paths inside a mod ZIP without extracting untrusted files.
    public func inspectModArchive(at url: URL) throws -> SwitchiumModArchiveInspection {
        let summary = try inspectCentralDirectory(at: url, checkDiskSpaceForExtraction: false)
        let normalizedPaths = summary.fileEntries.compactMap { entry -> String? in
            Self.normalizeModRelativePath(entry.path)
        }

        guard !normalizedPaths.isEmpty else {
            throw SwitchiumArchiveValidationError.wrongArchiveType(expected: .romFSMod, foundSummary: "no-romfs-or-exefs-files")
        }

        return SwitchiumModArchiveInspection(
            fileName: summary.fileName,
            archiveSizeBytes: summary.archiveSizeBytes,
            normalizedRomFSPaths: Array(Set(normalizedPaths)).sorted(),
            totalUncompressedBytes: summary.totalUncompressedBytes
        )
    }

    /// Normalizes a mod path to canonical lowercase `romfs/...` or `exefs/...` for conflict comparison.
    public static func normalizeModRelativePath(_ rawPath: String) -> String? {
        let cleaned = rawPath
            .replacingOccurrences(of: "\\", with: "/")
            .trimmingCharacters(in: CharacterSet(charactersIn: "/"))

        guard !cleaned.isEmpty else { return nil }
        let components = cleaned.split(separator: "/").map(String.init)
        guard !components.isEmpty else { return nil }

        if components.contains("__MACOSX") || components.last?.hasPrefix("._") == true || components.last == ".DS_Store" {
            return nil
        }

        if let romfsIndex = components.firstIndex(where: { $0.caseInsensitiveCompare("romfs") == .orderedSame }) {
            let tail = components[romfsIndex...]
            guard tail.count > 1 else { return nil }
            return (["romfs"] + tail.dropFirst()).joined(separator: "/").lowercased()
        }

        if let exefsIndex = components.firstIndex(where: { $0.caseInsensitiveCompare("exefs") == .orderedSame }) {
            let tail = components[exefsIndex...]
            guard tail.count > 1 else { return nil }
            return (["exefs"] + tail.dropFirst()).joined(separator: "/").lowercased()
        }

        if let cheatsIndex = components.firstIndex(where: { $0.caseInsensitiveCompare("cheats") == .orderedSame }) {
            let tail = components[cheatsIndex...]
            guard tail.count > 1 else { return nil }
            return (["cheats"] + tail.dropFirst()).joined(separator: "/").lowercased()
        }

        return (["romfs"] + components).joined(separator: "/").lowercased()
    }

    private func validateSafeRelativePath(_ path: String) throws {
        guard !path.isEmpty else {
            throw SwitchiumArchiveValidationError.unsafeEntryPath(path)
        }
        if path.contains("\0") || path.hasPrefix("/") || path.hasPrefix("\\") || path.contains("\\") {
            throw SwitchiumArchiveValidationError.unsafeEntryPath(path)
        }
        if path.count >= 2 {
            let secondIndex = path.index(after: path.startIndex)
            if path[secondIndex] == ":" {
                throw SwitchiumArchiveValidationError.unsafeEntryPath(path)
            }
        }
        let segments = path.split(separator: "/", omittingEmptySubsequences: false)
        if segments.contains("..") {
            throw SwitchiumArchiveValidationError.unsafeEntryPath(path)
        }
    }

    private func parseZip64ExtraField(
        in data: Data,
        range: Range<Int>,
        rawUncompressed: Int64,
        rawCompressed: Int64
    ) -> (Int64, Int64) {
        var pos = range.lowerBound
        var resolvedUncompressed = rawUncompressed
        var resolvedCompressed = rawCompressed

        while pos + 4 <= range.upperBound {
            let headerId = readUInt16LE(data, at: pos)
            let fieldSize = Int(readUInt16LE(data, at: pos + 2))
            let fieldStart = pos + 4
            let fieldEnd = fieldStart + fieldSize
            guard fieldEnd <= range.upperBound else { break }

            if headerId == 0x0001 {
                var offset = fieldStart
                if resolvedUncompressed == 0xFFFF_FFFF, offset + 8 <= fieldEnd {
                    resolvedUncompressed = Int64(min(readUInt64LE(data, at: offset), UInt64(Int64.max)))
                    offset += 8
                }
                if resolvedCompressed == 0xFFFF_FFFF, offset + 8 <= fieldEnd {
                    resolvedCompressed = Int64(min(readUInt64LE(data, at: offset), UInt64(Int64.max)))
                }
                break
            }
            pos = fieldEnd
        }

        return (resolvedUncompressed, resolvedCompressed)
    }

    private func locateEOCD(in tailData: Data) -> Int? {
        guard tailData.count >= 22 else { return nil }
        var index = tailData.count - 22
        while index >= 0 {
            if readUInt32LE(tailData, at: index) == 0x0605_4B50 {
                let commentLength = Int(readUInt16LE(tailData, at: index + 20))
                if index + 22 + commentLength == tailData.count {
                    return index
                }
            }
            if index == 0 { break }
            index -= 1
        }
        return nil
    }

    private func readUInt16LE(_ data: Data, at offset: Int) -> UInt16 {
        UInt16(data[offset]) | (UInt16(data[offset + 1]) << 8)
    }

    private func readUInt32LE(_ data: Data, at offset: Int) -> UInt32 {
        UInt32(data[offset])
            | (UInt32(data[offset + 1]) << 8)
            | (UInt32(data[offset + 2]) << 16)
            | (UInt32(data[offset + 3]) << 24)
    }

    private func readUInt64LE(_ data: Data, at offset: Int) -> UInt64 {
        let low = UInt64(readUInt32LE(data, at: offset))
        let high = UInt64(readUInt32LE(data, at: offset + 4))
        return low | (high << 32)
    }

    public static func systemAvailableDiskSpace(for url: URL) -> Int64? {
        let target = url.deletingLastPathComponent()
        let values = try? target.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey])
        if let important = values?.volumeAvailableCapacityForImportantUsage {
            return important
        }
        if let regular = values?.volumeAvailableCapacity {
            return Int64(regular)
        }
        return nil
    }
}

/// Ensures local Switchium folders (keys, firmware, ROMs, mods, caches) are excluded from iCloud Backup.
public enum SwitchiumStorageGuard {
    public static func excludeFromBackup(_ url: URL) {
        var mutableURL = url
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? mutableURL.setResourceValues(values)
    }

    public static func excludeAppDataDirectoriesFromBackup() {
        let fm = FileManager.default
        guard let documents = fm.urls(for: .documentDirectory, in: .userDomainMask).first else { return }
        let subdirectories = ["system", "bis", "roms", "mods", "games", "setup-firmware-staging", "StackTrace"]
        for name in subdirectories {
            let dir = documents.appendingPathComponent(name, isDirectory: true)
            if fm.fileExists(atPath: dir.path) {
                excludeFromBackup(dir)
            }
        }
    }
}
