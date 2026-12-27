//
//  SwitchiumDiagnostics.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Live runtime diagnostics for JIT, signing entitlements, memory headroom,
//  firmware / LibHac compatibility, and sanitized log export.
//

import Foundation
import UIKit
import Darwin

enum SwitchiumCertificateProfileStatus: Equatable {
    case personalDevReady
    case dynamicCodesigning
    case missingGetTaskAllow
    case macOSHost
}

private func switchiumQueryJITEnabled() -> Bool {
    isJITEnabled()
}

struct SwitchiumRuntimeSnapshot {
    let timestamp: Date
    let appVersion: String
    let buildNumber: String
    let bundleID: String
    let deviceModel: String
    let osVersion: String
    let isMacHost: Bool
    let isJITEnabled: Bool
    let isCSDebugged: Bool
    let hasTXM: Bool
    let hasGetTaskAllow: Bool
    let hasDynamicCodesigning: Bool
    let hasIncreasedMemoryLimit: Bool
    let hasExtendedVirtualAddressing: Bool
    let physicalRAMMB: Int
    let availableRAMMB: Int
    let physicalFootprintMB: Int
    let pageSizeBytes: Int
    let memoryGovernorEnabled: Bool
    let thermalStateText: String
    let hasProdKeys: Bool
    let installedFirmwareVersion: String
    let libHacVersion: String

    var certificateStatus: SwitchiumCertificateProfileStatus {
        if isMacHost { return .macOSHost }
        if hasDynamicCodesigning { return .dynamicCodesigning }
        if hasGetTaskAllow { return .personalDevReady }
        return .missingGetTaskAllow
    }

    var firmwareDisplay: String {
        (installedFirmwareVersion.isEmpty || installedFirmwareVersion == "0") ? "Not installed" : installedFirmwareVersion
    }

    static func capture() -> SwitchiumRuntimeSnapshot {
        let info = Bundle.main.infoDictionary
        let version = info?["CFBundleShortVersionString"] as? String ?? "0.0.8"
        let build = info?["CFBundleVersion"] as? String ?? "1"
        let bundleID = Bundle.main.originalBundleID ?? Bundle.main.bundleIdentifier ?? "org.switchium.emu"
        let isMac = ProcessInfo.processInfo.isiOSAppOnMac

        let physicalMB = Int(ProcessInfo.processInfo.physicalMemory / 1_048_576)
        let availableMB = Int(os_proc_available_memory() / 1_048_576)
        let footprintMB = Int(currentPhysicalFootprint() / 1_048_576)
        let governorOn = UserDefaults.standard.object(forKey: MelioraGovernor.enabledKey) as? Bool ?? true

        let thermal: String
        switch ProcessInfo.processInfo.thermalState {
        case .nominal: thermal = "nominal"
        case .fair: thermal = "fair"
        case .serious: thermal = "serious"
        case .critical: thermal = "critical"
        @unknown default: thermal = "unknown"
        }

        return SwitchiumRuntimeSnapshot(
            timestamp: Date(),
            appVersion: version,
            buildNumber: build,
            bundleID: bundleID,
            deviceModel: UIDevice.modelName,
            osVersion: ProcessInfo.processInfo.operatingSystemVersionString,
            isMacHost: isMac,
            isJITEnabled: switchiumQueryJITEnabled(),
            isCSDebugged: checkDebugged(),
            hasTXM: ProcessInfo.processInfo.hasTXM,
            hasGetTaskAllow: checkAppEntitlement("get-task-allow"),
            hasDynamicCodesigning: checkAppEntitlement("dynamic-codesigning"),
            hasIncreasedMemoryLimit: checkAppEntitlement("com.apple.developer.kernel.increased-memory-limit"),
            hasExtendedVirtualAddressing: checkAppEntitlement("com.apple.developer.kernel.extended-virtual-addressing"),
            physicalRAMMB: physicalMB,
            availableRAMMB: availableMB,
            physicalFootprintMB: footprintMB,
            pageSizeBytes: Int(getpagesize()),
            memoryGovernorEnabled: governorOn,
            thermalStateText: thermal,
            hasProdKeys: Ryujinx.shared.checkIfKeysImported(),
            installedFirmwareVersion: Ryujinx.shared.fetchFirmwareVersion(),
            libHacVersion: "0.19.0 (key slots 0x00–0x1F)"
        )
    }

    func formattedSummaryText() -> String {
        let iso = ISO8601DateFormatter().string(from: timestamp)
        let lines: [String] = [
            "=== Switchium-iOS Diagnostic Report (Sanitized) ===",
            "Timestamp: \(iso)",
            "App: Switchium \(appVersion) (\(buildNumber)) [\(bundleID)]",
            "Device: \(deviceModel)",
            "OS: \(osVersion)",
            "TXM Detected (iOS 26+ brk #0x69): \(hasTXM ? "YES" : "NO")",
            "JIT Active: \(isJITEnabled ? "YES" : "NO")",
            "CS_DEBUGGED: \(isCSDebugged ? "YES" : "NO")",
            "Entitlement get-task-allow: \(hasGetTaskAllow ? "YES" : "NO")",
            "Entitlement dynamic-codesigning: \(hasDynamicCodesigning ? "YES" : "NO")",
            "Entitlement increased-memory-limit: \(hasIncreasedMemoryLimit ? "YES" : "NO")",
            "Entitlement extended-virtual-addressing: \(hasExtendedVirtualAddressing ? "YES" : "NO")",
            "Physical RAM: \(physicalRAMMB) MB",
            "Available Process RAM (Jetsam): \(availableRAMMB) MB",
            "Current Physical Footprint: \(physicalFootprintMB) MB",
            "Page Size: \(pageSizeBytes) bytes",
            "Memory Governor: \(memoryGovernorEnabled ? "ON" : "OFF")",
            "Thermal State: \(thermalStateText)",
            "prod.keys present locally: \(hasProdKeys ? "YES" : "NO") (contents never exported)",
            "Installed Firmware: \(firmwareDisplay)",
            "LibHac Core: \(libHacVersion)",
            "Firmware 23.5.0 Note: Key slots cover up to 0x1F when full prod.keys is supplied; FW 23.5.0 is unverified on device — fallback to 19.0.1/20.x if HLE/verify errors occur.",
        ]
        return lines.joined(separator: "\n")
    }

    static func exportSanitizedReportURL(maxLogLines: Int = 600) throws -> URL {
        let snapshot = capture()
        let rawLogs = Array(LogCapture.shared.snapshotLogs().suffix(maxLogLines))
        let safeLogs = SwitchiumLogSanitizer.sanitizeLines(rawLogs)

        var output = SwitchiumLogSanitizer.sanitize(snapshot.formattedSummaryText())
        output += "\n\n=== Captured Logs (Last \(safeLogs.count) lines, sanitized) ===\n"
        if safeLogs.isEmpty {
            output += "(No runtime log lines captured yet.)\n"
        } else {
            output += safeLogs.joined(separator: "\n") + "\n"
        }

        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        let filename = "Switchium-Diagnostics-\(formatter.string(from: Date())).txt"
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(filename)
        try output.write(to: url, atomically: true, encoding: .utf8)
        return url
    }

    private static func currentPhysicalFootprint() -> UInt64 {
        var taskInfo = task_vm_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.stride) / 4
        let result: kern_return_t = withUnsafeMutablePointer(to: &taskInfo) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count)
            }
        }
        return result == KERN_SUCCESS ? taskInfo.phys_footprint : 0
    }
}
