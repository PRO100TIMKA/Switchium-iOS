//
//  SwitchiumCrashLogStore.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Pure-Swift reader/sanitizer for Documents/Logs/last-crash.log produced when
//  the emulator catches an UndefinedInstructionException or unhandled crash.
//  Allows showing an in-app crash dialog with a one-tap "Copy Crash Log" button
//  instead of silently exiting to the iOS Home Screen.
//

import Foundation

public struct SwitchiumCrashReport: Identifiable, Equatable, Sendable {
    public let id: String
    public let summary: String
    public let pcHex: String?
    public let opcodeHex: String?
    public let cpuEngine: String?
    public let sanitizedBody: String

    public init(
        id: String,
        summary: String,
        pcHex: String?,
        opcodeHex: String?,
        cpuEngine: String?,
        sanitizedBody: String
    ) {
        self.id = id
        self.summary = summary
        self.pcHex = pcHex
        self.opcodeHex = opcodeHex
        self.cpuEngine = cpuEngine
        self.sanitizedBody = sanitizedBody
    }
}

public enum SwitchiumCrashLogStore {
    public static let relativePath = "Logs/last-crash.log"

    public static func crashLogURL(in documentsDirectory: URL) -> URL {
        documentsDirectory
            .appendingPathComponent("Logs", isDirectory: true)
            .appendingPathComponent("last-crash.log")
    }

    public static func loadPendingCrashReport(in documentsDirectory: URL) -> SwitchiumCrashReport? {
        let url = crashLogURL(in: documentsDirectory)
        guard FileManager.default.fileExists(atPath: url.path),
              let raw = try? String(contentsOf: url, encoding: .utf8) else {
            return nil
        }

        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }

        let sanitized = SwitchiumLogSanitizer.sanitize(trimmed)
        let lines = sanitized.components(separatedBy: .newlines)

        var summary = "The emulation session stopped unexpectedly."
        var pcHex: String?
        var opcodeHex: String?
        var cpuEngine: String?

        for line in lines {
            let l = line.trimmingCharacters(in: .whitespaces)
            if l.hasPrefix("Summary:") {
                let s = String(l.dropFirst("Summary:".count)).trimmingCharacters(in: .whitespaces)
                if !s.isEmpty { summary = s }
            } else if l.hasPrefix("PC:") {
                pcHex = String(l.dropFirst("PC:".count)).trimmingCharacters(in: .whitespaces)
            } else if l.hasPrefix("Opcode:") {
                opcodeHex = String(l.dropFirst("Opcode:".count)).trimmingCharacters(in: .whitespaces)
            } else if l.hasPrefix("CPU Engine:") {
                cpuEngine = String(l.dropFirst("CPU Engine:".count)).trimmingCharacters(in: .whitespaces)
            }
        }

        return SwitchiumCrashReport(
            id: "\(url.path)-\(sanitized.count)",
            summary: summary,
            pcHex: pcHex,
            opcodeHex: opcodeHex,
            cpuEngine: cpuEngine,
            sanitizedBody: sanitized
        )
    }

    public static func acknowledgeAndClear(in documentsDirectory: URL) {
        let url = crashLogURL(in: documentsDirectory)
        try? FileManager.default.removeItem(at: url)
    }
}
