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

        // 9. SwitchiumAudioLifecyclePolicy tests (Block 1: zero background music / audio leaks)
        expect(SwitchiumAudioLifecyclePolicy.defaultLauncherMusicEnabled == false, "Launcher background music is OFF by default")

        let bgPlayingGame = SwitchiumAudioLifecycleSnapshot(
            appState: .background,
            isEmulationRunning: true,
            isManuallyPaused: false,
            isLauncherMusicEnabled: true,
            isLauncherMusicSelected: true
        )
        let bgDecision = SwitchiumAudioLifecyclePolicy.onLifecycleTransition(bgPlayingGame)
        expect(!bgDecision.shouldActivateAudioSession && bgDecision.shouldDeactivateAudioSession, "Background transition deactivates AVAudioSession")
        expect(bgDecision.shouldStopLauncherMusic && !bgDecision.shouldPlayLauncherMusic, "Background transition stops launcher music")
        expect(bgDecision.shouldPauseEmulationAudio && !bgDecision.shouldResumeEmulationAudio, "Background transition pauses SDL emulation audio")

        let inactiveSwitcher = SwitchiumAudioLifecycleSnapshot(
            appState: .inactive,
            isEmulationRunning: false,
            isManuallyPaused: false,
            isLauncherMusicEnabled: true,
            isLauncherMusicSelected: true
        )
        let inactiveDecision = SwitchiumAudioLifecyclePolicy.onLifecycleTransition(inactiveSwitcher)
        expect(inactiveDecision.shouldStopLauncherMusic && inactiveDecision.shouldDeactivateAudioSession, "App Switcher / lock (.inactive) stops launcher music and deactivates session")

        // Critical regression check: interruptionEnded / routeChange / mediaReset while backgrounded or inactive MUST NEVER reactivate AVAudioSession!
        let intEndedBg = SwitchiumAudioLifecyclePolicy.onAudioInterruptionEnded(bgPlayingGame)
        expect(!intEndedBg.shouldActivateAudioSession && !intEndedBg.shouldResumeEmulationAudio && !intEndedBg.shouldPlayLauncherMusic,
               "interruptionNotification(.ended) in background refuses setActive(true)")

        let intEndedInactive = SwitchiumAudioLifecyclePolicy.onAudioInterruptionEnded(inactiveSwitcher)
        expect(!intEndedInactive.shouldActivateAudioSession && !intEndedInactive.shouldPlayLauncherMusic,
               "interruptionNotification(.ended) while inactive refuses setActive(true)")

        let routeBg = SwitchiumAudioLifecyclePolicy.onAudioRouteChange(bgPlayingGame, oldDeviceUnavailable: false)
        expect(!routeBg.shouldActivateAudioSession && !routeBg.shouldResumeEmulationAudio,
               "routeChangeNotification in background refuses setActive(true)")

        let mediaResetBg = SwitchiumAudioLifecyclePolicy.onMediaServicesReset(bgPlayingGame)
        expect(!mediaResetBg.shouldActivateAudioSession && mediaResetBg.shouldStopLauncherMusic && mediaResetBg.shouldPauseEmulationAudio,
               "mediaServicesWereReset in background refuses setActive(true)")

        // Returning to active: game resumes ONLY when not manually paused; launcher music plays ONLY if enabled & not in game
        let activeGameRunning = SwitchiumAudioLifecycleSnapshot(
            appState: .active,
            isEmulationRunning: true,
            isManuallyPaused: false,
            isLauncherMusicEnabled: true,
            isLauncherMusicSelected: true
        )
        let activeGameDec = SwitchiumAudioLifecyclePolicy.onLifecycleTransition(activeGameRunning)
        expect(activeGameDec.shouldActivateAudioSession && activeGameDec.shouldResumeEmulationAudio && activeGameDec.shouldStopLauncherMusic,
               "Returning active during unpaused game resumes game audio and keeps launcher music off")

        let activeGameManuallyPaused = SwitchiumAudioLifecycleSnapshot(
            appState: .active,
            isEmulationRunning: true,
            isManuallyPaused: true,
            isLauncherMusicEnabled: false,
            isLauncherMusicSelected: false
        )
        let manualPauseDec = SwitchiumAudioLifecyclePolicy.onLifecycleTransition(activeGameManuallyPaused)
        expect(!manualPauseDec.shouldResumeEmulationAudio && manualPauseDec.shouldPauseEmulationAudio,
               "Returning active during manually paused game keeps game audio paused")

        let activeMenuMusicOff = SwitchiumAudioLifecycleSnapshot(
            appState: .active,
            isEmulationRunning: false,
            isManuallyPaused: false,
            isLauncherMusicEnabled: false,
            isLauncherMusicSelected: true
        )
        let menuOffDec = SwitchiumAudioLifecyclePolicy.onLifecycleTransition(activeMenuMusicOff)
        expect(!menuOffDec.shouldPlayLauncherMusic && menuOffDec.shouldStopLauncherMusic,
               "Active menu with default launcher music OFF does not play music")

        let activeMenuMusicOnUnplug = SwitchiumAudioLifecycleSnapshot(
            appState: .active,
            isEmulationRunning: false,
            isManuallyPaused: false,
            isLauncherMusicEnabled: true,
            isLauncherMusicSelected: true
        )
        let unplugDec = SwitchiumAudioLifecyclePolicy.onAudioRouteChange(activeMenuMusicOnUnplug, oldDeviceUnavailable: true)
        expect(unplugDec.shouldStopLauncherMusic && !unplugDec.shouldActivateAudioSession,
               "AirPods/headphone disconnect in menu stops launcher music cleanly")

        expect(!SwitchiumAudioLifecyclePolicy.canStartLauncherMusic(appState: .background, isEmulationRunning: false, isLauncherMusicEnabled: true),
               "canStartLauncherMusic denies playback in background")

        // 10. SwitchiumCpuModePolicy tests (Block 2: Feather Distribution JIT-less auto-fallback vs Development JIT)
        let featherAuto = SwitchiumCpuModePolicy.resolve(
            selection: .auto,
            isMacHost: false,
            hasGetTaskAllow: false,
            hasDynamicCodesigning: false,
            isJITActive: false
        )
        expect(featherAuto.backend == .interpreter && !featherAuto.requiresStikDebugAttach && !featherAuto.shouldInitializeDualMappedJIT,
               "Feather Distribution cert (no get-task-allow) + Auto selects InterpreterEngine without JIT init")
        expect(featherAuto.forcedMemoryManagerMode == "SoftwarePageTable" && featherAuto.shouldDisablePTC && featherAuto.blockedErrorMessage == nil,
               "Feather Distribution Auto forces SoftwarePageTable, disables PTC, and does not block launch")

        let devActiveJIT = SwitchiumCpuModePolicy.resolve(
            selection: .auto,
            isMacHost: false,
            hasGetTaskAllow: true,
            hasDynamicCodesigning: false,
            isJITActive: true
        )
        expect(devActiveJIT.backend == .jit && !devActiveJIT.requiresStikDebugAttach && devActiveJIT.shouldInitializeDualMappedJIT,
               "Development cert with active JIT + Auto selects JIT backend")

        let manualJitOnFeather = SwitchiumCpuModePolicy.resolve(
            selection: .jit,
            isMacHost: false,
            hasGetTaskAllow: false,
            hasDynamicCodesigning: false,
            isJITActive: false
        )
        expect(manualJitOnFeather.blockedErrorMessage != nil && !manualJitOnFeather.shouldInitializeDualMappedJIT,
               "Manual JIT on Distribution cert without get-task-allow returns honest error (no fake bypass)")

        let manualInterpWithJit = SwitchiumCpuModePolicy.resolve(
            selection: .interpreter,
            isMacHost: false,
            hasGetTaskAllow: true,
            hasDynamicCodesigning: false,
            isJITActive: true
        )
        expect(manualInterpWithJit.backend == .interpreter && manualInterpWithJit.forcedMemoryManagerMode == "SoftwarePageTable",
               "Manual Interpreter overrides active JIT cleanly")

        // 11. FPSModValidator & SwitchiumPerformancePreset tests (Block 3)
        let fpsValidator = FPSModValidator()
        let validDynamicFPS = fpsValidator.validate(
            modName: "DynamicFPS_v1.5.5",
            rawRelativePaths: ["exefs/1.2.1.pchtxt", "romfs/System/Config.byml", "__MACOSX/._1.2.1.pchtxt"],
            expectedTitleId: "0100f2c0115b6000"
        )
        expect(validDynamicFPS.status == .valid && validDynamicFPS.isFPSModCandidate && validDynamicFPS.pchtxtCount == 1 && validDynamicFPS.romfsFileCount == 1,
               "FPSModValidator accepts valid DynamicFPS exefs/*.pchtxt + romfs mod")

        let atmosphereMisplaced = fpsValidator.validate(
            modName: "60FPS_Patch",
            rawRelativePaths: ["atmosphere/exefs_patches/60fps/DEADBEEF.ips"],
            expectedTitleId: "0100f2c0115b6000"
        )
        expect(atmosphereMisplaced.status == .warning && atmosphereMisplaced.ipsCount == 1 && !atmosphereMisplaced.warnings.isEmpty,
               "FPSModValidator warns on Atmosphere exefs_patches layout with guidance")

        let wrongTitleMod = fpsValidator.validate(
            modName: "FPS++",
            rawRelativePaths: ["atmosphere/contents/01007ef00011e000/exefs/1.6.0.pchtxt"],
            expectedTitleId: "0100f2c0115b6000"
        )
        expect(wrongTitleMod.status == .invalid && !wrongTitleMod.isReadyToLoad && !wrongTitleMod.issues.isEmpty,
               "FPSModValidator rejects mismatched embedded TitleID")

        let preset30Env = SwitchiumPerformancePreset.stable30.environmentOverrides
        let preset60Env = SwitchiumPerformancePreset.max60.environmentOverrides
        expect(preset30Env["MELIORA_TARGET_FPS"] == "30" && preset30Env["MELIORA_FLOOR"] == "0.65" && preset30Env["MELIORA_ADAPTIVE_PROFILE"] == "balanced30",
               "Stable 30 FPS preset sets 30 FPS pacing + 0.65 floor + balanced30 profile")
        expect(preset60Env["MELIORA_TARGET_FPS"] == "60" && preset60Env["MELIORA_FLOOR"] == "0.50" && preset60Env["MELIORA_ADAPTIVE_PROFILE"] == "max60",
               "Max 60 FPS preset sets 60 FPS pacing + 0.50 floor + max60 profile")

        // 12. SwitchiumCrashLogStore tests (captures PC/opcode/engine & sanitizes before UI Copy)
        let crashLogsDir = tempDir.appendingPathComponent("Logs", isDirectory: true)
        try! FileManager.default.createDirectory(at: crashLogsDir, withIntermediateDirectories: true)
        let crashFile = SwitchiumCrashLogStore.crashLogURL(in: tempDir)
        let syntheticCrash = """
        Switchium-iOS Crash Report (2026-12-27 12:00:00 UTC)
        Summary: UndefinedInstructionException at 0x00000000094a29dc (opcode 0x0ea0ac02)
        CPU Engine: Interpreter
        Process: Application
        PC: 0x00000000094a29dc
        Opcode: 0x0ea0ac02
        Path: /Users/secretuser/Desktop/game.nsp
        """
        try! syntheticCrash.write(to: crashFile, atomically: true, encoding: .utf8)

        let loadedCrash = SwitchiumCrashLogStore.loadPendingCrashReport(in: tempDir)
        expect(loadedCrash != nil, "SwitchiumCrashLogStore loads pending last-crash.log")
        expect(loadedCrash?.pcHex == "0x00000000094a29dc" && loadedCrash?.opcodeHex == "0x0ea0ac02",
               "SwitchiumCrashLogStore parses PC and opcode hex")
        expect(loadedCrash?.cpuEngine == "Interpreter", "SwitchiumCrashLogStore parses active CPU engine")
        expect(loadedCrash?.sanitizedBody.contains("secretuser") == false, "SwitchiumCrashLogStore sanitizes host paths")

        SwitchiumCrashLogStore.acknowledgeAndClear(in: tempDir)
        expect(SwitchiumCrashLogStore.loadPendingCrashReport(in: tempDir) == nil,
               "SwitchiumCrashLogStore clears last-crash.log after acknowledgement")

        print("\nSwitchium Swift test summary: \(passed) passed, \(failed) failed")
        if failed > 0 {
            exit(1)
        }
    }
}
