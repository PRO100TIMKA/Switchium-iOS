//
//  run_swift_tests.swift
//  Switchium-iOS CI Unit Test Runner (AGPL-3.0)
//
//  Compiled alongside SafeZIPInspector.swift, ModConflictAnalyzer.swift, and
//  SwitchiumLogSanitizer.swift directly on the macOS GitHub Actions runner.
//

import Foundation

@main
enum SwitchiumSwiftTests {
    static var passed = 0
    static var failed = 0

    static func expect(_ condition: Bool, _ name: String) {
        if condition {
            passed += 1
            print("[PASS] \(name)")
        } else {
            failed += 1
            fputs("[FAIL] \(name)\n", stderr)
        }
    }

    static func appendLE16(_ data: inout Data, _ v: UInt16) {
        data.append(UInt8(v & 0xFF))
        data.append(UInt8((v >> 8) & 0xFF))
    }

    static func appendLE32(_ data: inout Data, _ v: UInt32) {
        data.append(UInt8(v & 0xFF))
        data.append(UInt8((v >> 8) & 0xFF))
        data.append(UInt8((v >> 16) & 0xFF))
        data.append(UInt8((v >> 24) & 0xFF))
    }

    static func appendLE64(_ data: inout Data, _ v: UInt64) {
        appendLE32(&data, UInt32(v & 0xFFFF_FFFF))
        appendLE32(&data, UInt32((v >> 32) & 0xFFFF_FFFF))
    }

    static func makeSyntheticZIP(
        entries: [(name: String, compSize: UInt32, uncompSize: UInt32)],
        useZip64EOCD: Bool = false
    ) -> Data {
        var out = Data()
        var localOffsets: [UInt32] = []

        for e in entries {
            localOffsets.append(UInt32(out.count))
            let nameBytes = Data(e.name.utf8)
            appendLE32(&out, 0x0403_4B50)
            appendLE16(&out, 20)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE32(&out, 0)
            appendLE32(&out, e.compSize)
            appendLE32(&out, e.uncompSize)
            appendLE16(&out, UInt16(nameBytes.count))
            appendLE16(&out, 0)
            out.append(nameBytes)
        }

        let cdOffset = UInt64(out.count)
        for (idx, e) in entries.enumerated() {
            let nameBytes = Data(e.name.utf8)
            appendLE32(&out, 0x0201_4B50)
            appendLE16(&out, 20)
            appendLE16(&out, 20)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE32(&out, 0)
            appendLE32(&out, e.compSize)
            appendLE32(&out, e.uncompSize)
            appendLE16(&out, UInt16(nameBytes.count))
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE32(&out, 0)
            appendLE32(&out, localOffsets[idx])
            out.append(nameBytes)
        }
        let cdSize = UInt64(out.count) - cdOffset

        if useZip64EOCD {
            let z64Offset = UInt64(out.count)
            appendLE32(&out, 0x0606_4B50)
            appendLE64(&out, 44)
            appendLE16(&out, 45)
            appendLE16(&out, 45)
            appendLE32(&out, 0)
            appendLE32(&out, 0)
            appendLE64(&out, UInt64(entries.count))
            appendLE64(&out, UInt64(entries.count))
            appendLE64(&out, cdSize)
            appendLE64(&out, cdOffset)

            appendLE32(&out, 0x0706_4B50)
            appendLE32(&out, 0)
            appendLE64(&out, z64Offset)
            appendLE32(&out, 1)

            appendLE32(&out, 0x0605_4B50)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, 0xFFFF)
            appendLE16(&out, 0xFFFF)
            appendLE32(&out, 0xFFFF_FFFF)
            appendLE32(&out, 0xFFFF_FFFF)
            appendLE16(&out, 0)
        } else {
            appendLE32(&out, 0x0605_4B50)
            appendLE16(&out, 0)
            appendLE16(&out, 0)
            appendLE16(&out, UInt16(entries.count))
            appendLE16(&out, UInt16(entries.count))
            appendLE32(&out, UInt32(cdSize))
            appendLE32(&out, UInt32(cdOffset))
            appendLE16(&out, 0)
        }
        return out
    }

    static func main() {
        let tempDir = FileManager.default.temporaryDirectory.appendingPathComponent("switchium-tests-\(UUID().uuidString)")
        try! FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        func writeTemp(_ name: String, _ data: Data) -> URL {
            let url = tempDir.appendingPathComponent(name)
            try! data.write(to: url)
            return url
        }

        let inspector = SafeZIPInspector(diskSpaceProvider: { _ in 10_000_000_000 })

        // 1. Valid firmware ZIP (including nested folder + fragmented .nca/00)
        let validFwURL = writeTemp("fw_valid.zip", makeSyntheticZIP(entries: [
            ("Firmware/0100000000000809.nca", 4096, 4096),
            ("Firmware/0100000000000816.nca/00", 8192, 8192),
        ]))
        do {
            let fw = try inspector.inspectFirmwareArchive(at: validFwURL)
            expect(fw.ncaFileCount == 2, "Valid firmware ZIP detects both flat .nca and fragmented .nca/00")
        } catch {
            expect(false, "Valid firmware ZIP failed unexpectedly: \(error)")
        }

        // 2. Valid ZIP64 EOCD firmware archive
        let zip64URL = writeTemp("fw_zip64.zip", makeSyntheticZIP(entries: [
            ("system_ver.nca", 1024, 2048),
        ], useZip64EOCD: true))
        do {
            let fw64 = try inspector.inspectFirmwareArchive(at: zip64URL)
            expect(fw64.ncaFileCount == 1, "ZIP64 EOCD firmware archive parses cleanly")
        } catch {
            expect(false, "ZIP64 EOCD failed: \(error)")
        }

        // 3. Path traversal rejection
        let traversalURL = writeTemp("evil_traversal.zip", makeSyntheticZIP(entries: [
            ("../outside.nca", 100, 100),
        ]))
        do {
            _ = try inspector.inspectFirmwareArchive(at: traversalURL)
            expect(false, "Path traversal should be rejected")
        } catch let err as SwitchiumArchiveValidationError {
            if case .unsafeEntryPath = err {
                expect(true, "Path traversal '../' rejected")
            } else {
                expect(false, "Unexpected error for traversal: \(err)")
            }
        } catch {
            expect(false, "Unexpected non-validation error: \(error)")
        }

        // 4. Zip-bomb rejection (>100x compression ratio on >=1 MiB entry)
        let bombURL = writeTemp("zip_bomb.zip", makeSyntheticZIP(entries: [
            ("bomb.nca", 1024, 500_000_000),
        ]))
        do {
            _ = try inspector.inspectFirmwareArchive(at: bombURL)
            expect(false, "Zip bomb should be rejected")
        } catch let err as SwitchiumArchiveValidationError {
            if case .suspiciousCompressionRatio = err {
                expect(true, "Zip bomb (>100x ratio) rejected")
            } else {
                expect(false, "Unexpected error for zip bomb: \(err)")
            }
        } catch {
            expect(false, "Unexpected error: \(error)")
        }

        // 5. Keys archive rejected if passed to firmware inspector
        let keysURL = writeTemp("keys_only.zip", makeSyntheticZIP(entries: [
            ("prod.keys", 512, 1024),
            ("title.keys", 256, 512),
        ]))
        do {
            _ = try inspector.inspectFirmwareArchive(at: keysURL)
            expect(false, "Keys ZIP must be rejected by firmware inspector")
        } catch let err as SwitchiumArchiveValidationError {
            if case .wrongArchiveType(.firmware, _) = err {
                expect(true, "Keys ZIP cleanly rejected by firmware inspector")
            } else {
                expect(false, "Unexpected error for keys ZIP: \(err)")
            }
        } catch {
            expect(false, "Unexpected error: \(error)")
        }

        do {
            let listing = try inspector.inspectKeysArchiveListingOnly(at: keysURL)
            expect(listing.containsProdKeysEntry && listing.keyFileCount == 2, "Metadata-only keys listing detects prod.keys without reading payload")
        } catch {
            expect(false, "inspectKeysArchiveListingOnly failed: \(error)")
        }

        // 6. Insufficient disk space guard
        let lowSpaceInspector = SafeZIPInspector(diskSpaceProvider: { _ in 1024 })
        do {
            _ = try lowSpaceInspector.inspectFirmwareArchive(at: validFwURL)
            expect(false, "Low disk space should be rejected")
        } catch let err as SwitchiumArchiveValidationError {
            if case .insufficientDiskSpace = err {
                expect(true, "Insufficient disk space guard triggered")
            } else {
                expect(false, "Unexpected error for low disk space: \(err)")
            }
        } catch {
            expect(false, "Unexpected error: \(error)")
        }

        // 7. ModConflictAnalyzer test
        let analyzer = ModConflictAnalyzer()
        let modA = SwitchiumModDescriptor(
            id: "01_HD_UI",
            name: "01_HD_UI",
            relativeFilePaths: ["MyMod/romfs/UI/Font.bfnt", "MyMod/romfs/Textures/Hero.bntx", "__MACOSX/._Font.bfnt"]
        )
        let modB = SwitchiumModDescriptor(
            id: "02_FontPatch",
            name: "02_FontPatch",
            relativeFilePaths: ["romfs/ui/font.bfnt", "exefs/main.pchtxt"]
        )
        let report = analyzer.analyze(mods: [modA, modB])
        expect(report.hasConflicts && report.conflictingPathCount == 1, "ModConflictAnalyzer detects exact 1 colliding path across case & __MACOSX")
        expect(report.conflicts.first?.relativePath == "romfs/ui/font.bfnt", "Colliding path normalized to romfs/ui/font.bfnt")
        expect(report.conflicts.first?.winningModName == "01_HD_UI", "Highest priority mod wins")
        expect(report.conflicts.first?.overriddenModNames == ["02_FontPatch"], "Overridden mod reported accurately")

        // 8. SwitchiumLogSanitizer test
        let fakeHex32 = String(repeating: "a1", count: 16)
        let fakeHex64 = String(repeating: "b2", count: 32)
        let rawLog = """
        [Meliora] mem footprint=1842MB minAvail=2410MB fps=60
        master_key_16 = \(fakeHex32)
        header_key = \(fakeHex64)
        Authorization: Bearer abcdef1234567890XYZ
        token=ghp_1234567890abcdef1234567890abcdef
        Path: C:\\Users\\sampleuser\\Downloads\\Firmware.zip
        MacPath: /Users/sampleuser/Desktop/test.nsp
        """
        let sanitized = SwitchiumLogSanitizer.sanitize(rawLog)
        expect(sanitized.contains("[Meliora] mem footprint=1842MB"), "Sanitizer preserves legitimate Meliora telemetry")
        expect(!sanitized.contains(fakeHex32), "Sanitizer strips master_key hex values")
        expect(!sanitized.contains(fakeHex64), "Sanitizer strips 64-hex header_key values")
        expect(!sanitized.contains("ghp_1234567890"), "Sanitizer strips GitHub tokens")
        expect(!sanitized.contains("abcdef1234567890XYZ"), "Sanitizer strips Bearer tokens")
        expect(!sanitized.contains("sampleuser"), "Sanitizer strips Windows & macOS desktop usernames")

        print("\nSwitchium Swift test summary: \(passed) passed, \(failed) failed")
        if failed > 0 {
            exit(1)
        }
    }
}
