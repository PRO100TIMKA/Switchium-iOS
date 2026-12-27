//
//  SwitchiumCpuModePolicy.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Pure-Swift policy resolving Auto / JIT (StikDebug) / JIT-less (Interpreter)
//  execution modes from signing entitlements and active JIT state.
//

import Foundation

public enum SwitchiumCpuModeSelection: String, CaseIterable, Codable, Identifiable, Sendable {
    case auto = "Auto"
    case jit = "Jit"
    case interpreter = "Interpreter"

    public var id: String { rawValue }

    public static let storageKey = "switchiumCpuExecutionMode"

    public var displayName: String {
        switch self {
        case .auto:
            return "Auto"
        case .jit:
            return "JIT (StikDebug)"
        case .interpreter:
            return "JIT-less (Interpreter)"
        }
    }
}

public enum SwitchiumResolvedCpuBackend: String, Equatable, Sendable {
    case jit = "Jit"
    case interpreter = "Interpreter"
}

public struct SwitchiumCpuModeResolution: Equatable, Sendable {
    public let backend: SwitchiumResolvedCpuBackend
    public let requiresStikDebugAttach: Bool
    public let shouldInitializeDualMappedJIT: Bool
    public let forcedMemoryManagerMode: String?
    public let shouldDisablePTC: Bool
    public let blockedErrorMessage: String?

    public var isInterpreter: Bool { backend == .interpreter }

    public init(
        backend: SwitchiumResolvedCpuBackend,
        requiresStikDebugAttach: Bool,
        shouldInitializeDualMappedJIT: Bool,
        forcedMemoryManagerMode: String?,
        shouldDisablePTC: Bool,
        blockedErrorMessage: String?
    ) {
        self.backend = backend
        self.requiresStikDebugAttach = requiresStikDebugAttach
        self.shouldInitializeDualMappedJIT = shouldInitializeDualMappedJIT
        self.forcedMemoryManagerMode = forcedMemoryManagerMode
        self.shouldDisablePTC = shouldDisablePTC
        self.blockedErrorMessage = blockedErrorMessage
    }
}

public enum SwitchiumCpuModePolicy {
    // This iOS build is interpreter-only. Leave previous preferences intact
    // so using this build does not rewrite the user's settings in other builds.
    public static let interpreterOnly = true

    public static func effectiveSelection(_ saved: String?) -> SwitchiumCpuModeSelection {
        if interpreterOnly { return .interpreter }
        return saved.flatMap(SwitchiumCpuModeSelection.init(rawValue:)) ?? .auto
    }

    /// Resolves which CPU backend should launch a game.
    ///
    /// - `.auto` (default): uses JIT when `get-task-allow` / `dynamic-codesigning`
    ///   (or macOS host) AND active JIT are available; otherwise falls back cleanly
    ///   to `InterpreterEngine` + `SoftwarePageTable` with ZERO `PROT_EXEC` and NO crash.
    /// - `.interpreter`: always launches `InterpreterEngine` + `SoftwarePageTable`.
    /// - `.jit`: explicitly requires StikDebug JIT; never fakes a bypass without `get-task-allow`.
    public static func resolve(
        selection: SwitchiumCpuModeSelection,
        isMacHost: Bool,
        hasGetTaskAllow: Bool,
        hasDynamicCodesigning: Bool,
        isJITActive: Bool,
        ignoreJITFlag: Bool = false
    ) -> SwitchiumCpuModeResolution {
        let canAttachJIT = isMacHost || hasGetTaskAllow || hasDynamicCodesigning

        switch selection {
        case .interpreter:
            return SwitchiumCpuModeResolution(
                backend: .interpreter,
                requiresStikDebugAttach: false,
                shouldInitializeDualMappedJIT: false,
                forcedMemoryManagerMode: "SoftwarePageTable",
                shouldDisablePTC: true,
                blockedErrorMessage: nil
            )

        case .auto:
            if isMacHost || (canAttachJIT && (isJITActive || ignoreJITFlag)) {
                return SwitchiumCpuModeResolution(
                    backend: .jit,
                    requiresStikDebugAttach: false,
                    shouldInitializeDualMappedJIT: !isMacHost && !hasDynamicCodesigning,
                    forcedMemoryManagerMode: nil,
                    shouldDisablePTC: false,
                    blockedErrorMessage: nil
                )
            }

            // Missing get-task-allow (e.g. Feather Distribution cert) OR JIT not attached:
            // automatically run real JIT-less InterpreterEngine without crashing or blocking!
            return SwitchiumCpuModeResolution(
                backend: .interpreter,
                requiresStikDebugAttach: false,
                shouldInitializeDualMappedJIT: false,
                forcedMemoryManagerMode: "SoftwarePageTable",
                shouldDisablePTC: true,
                blockedErrorMessage: nil
            )

        case .jit:
            if isMacHost || (canAttachJIT && (isJITActive || ignoreJITFlag)) {
                return SwitchiumCpuModeResolution(
                    backend: .jit,
                    requiresStikDebugAttach: false,
                    shouldInitializeDualMappedJIT: !isMacHost && !hasDynamicCodesigning,
                    forcedMemoryManagerMode: nil,
                    shouldDisablePTC: false,
                    blockedErrorMessage: nil
                )
            }

            if canAttachJIT {
                return SwitchiumCpuModeResolution(
                    backend: .jit,
                    requiresStikDebugAttach: true,
                    shouldInitializeDualMappedJIT: !hasDynamicCodesigning,
                    forcedMemoryManagerMode: nil,
                    shouldDisablePTC: false,
                    blockedErrorMessage: nil
                )
            }

            return SwitchiumCpuModeResolution(
                backend: .jit,
                requiresStikDebugAttach: false,
                shouldInitializeDualMappedJIT: false,
                forcedMemoryManagerMode: nil,
                shouldDisablePTC: false,
                blockedErrorMessage: "JIT mode requires get-task-allow (Personal Development certificate + LocalDevVPN + StikDebug). Switch CPU Mode to Auto or JIT-less (Interpreter) to run homebrew and 2D/indie titles on a Distribution certificate."
            )
        }
    }
}
