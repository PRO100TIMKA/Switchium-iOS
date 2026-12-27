//
//  LaunchGameHandler.swift
//  MeloNX
//
//  Created by Stossy11 on 10/11/2025.
//

import Combine
import Foundation
import SwiftUI

class LaunchGameHandler: ObservableObject {
    @Published var currentGame: Game? = nil
    @Published var profileSelected = false
    @Published var showApp: Bool = true
    @Published var isPortrait: Bool = true
    @Published var startError: String? = nil
    @Published var nextLaunchDisablesMods: Bool = false
    @AppStorage("gametorun") var gametorun: String = ""
    @AppStorage("gametorun-date") var gametorunDate: String = ""
    
    static var succeededJIT: Bool = true
    
    private static let jitEntitlement = "com.apple.developer.kernel.increased-memory-limit"
    
    private let ryujinx = Ryujinx.shared
    private let nativeSettings = NativeSettingsManager.shared
    private let settingsManager = SettingsManager.shared
    private let persettings = PerGameSettingsManager.shared
    private let controllerManager = ControllerManager.shared
    
    private var config: Ryujinx.Arguments {
        settingsManager.config
    }
    
    private var hasJITEntitlement: Bool {
        ProcessInfo.processInfo.isiOSAppOnMac ? true : checkAppEntitlement(Self.jitEntitlement)
    }

    var selectedCpuMode: SwitchiumCpuModeSelection {
        let raw = UserDefaults.standard.string(forKey: SwitchiumCpuModeSelection.storageKey)
            ?? SwitchiumCpuModeSelection.auto.rawValue
        return SwitchiumCpuModeSelection(rawValue: raw) ?? .auto
    }

    func resolveCpuMode() -> SwitchiumCpuModeResolution {
        SwitchiumCpuModePolicy.resolve(
            selection: selectedCpuMode,
            isMacHost: ProcessInfo.processInfo.isiOSAppOnMac,
            hasGetTaskAllow: checkAppEntitlement("get-task-allow"),
            hasDynamicCodesigning: checkAppEntitlement("dynamic-codesigning"),
            isJITActive: ryujinx.jitenabled,
            ignoreJITFlag: nativeSettings.ignoreJIT.value
        )
    }
    
    var isGameReady: Bool {
        let resolution = resolveCpuMode()
        return currentGame != nil
            && !resolution.requiresStikDebugAttach
            && (nativeSettings.showProfileonGame.value ? profileSelected : true)
    }
    
    var shouldLaunchGame: Bool {
        isGameReady && hasJITEntitlement
    }
    
    var shouldShowEntitlement: Bool {
        isGameReady && !hasJITEntitlement
    }
    
    var shouldShowPopover: Bool {
        let resolution = resolveCpuMode()
        return currentGame != nil
            && !resolution.requiresStikDebugAttach
            && !profileSelected
            && nativeSettings.showProfileonGame.value
            && hasJITEntitlement
    }
    
    var shouldCheckJIT: Bool {
        let resolution = resolveCpuMode()
        return currentGame != nil
            && resolution.requiresStikDebugAttach
            && hasJITEntitlement
    }
    
    
    
    func enableJIT() {
        ryujinx.checkForJIT()
        print("Has TXM? \(ProcessInfo.processInfo.hasTXM)")

        let resolution = resolveCpuMode()
        if resolution.isInterpreter {
            return
        }
        
        if !ryujinx.jitenabled {
            if nativeSettings.useTrollStore.value {
                gametorunDate = "\(Date().timeIntervalSince1970)"
                gametorun = currentGame?.titleId ?? ""
                askForJIT()
            } else if nativeSettings.stikJIT.value {
                gametorunDate = "\(Date().timeIntervalSince1970)"
                gametorun = currentGame?.titleId ?? ""
                enableJITStik()
            } else {
                // nothing
            }
        }
    }
    
    func launchWithoutMods(_ game: Game) {
        nextLaunchDisablesMods = true
        currentGame = game
    }

    func startGame() {
        ryujinx.checkForJIT()
        let resolution = resolveCpuMode()

        if let blocked = resolution.blockedErrorMessage {
            self.currentGame = nil
            self.startError = blocked
            return
        }

        if !resolution.isInterpreter {
            enableJIT()

            // enableJIT hands off to TrollStore/StikJIT and relaunches the app with
            // `gametorun` set. Trying to start emulation on this pass would run
            // without a JIT, so bail out and wait for the relaunch.
            if !ryujinx.jitenabled, !(nativeSettings.ignoreJIT.value as Bool), !gametorun.isEmpty {
                return
            }
        }
        
        guard let currentGame else { return }

        let disableModsForRun = nextLaunchDisablesMods
        nextLaunchDisablesMods = false
        setenv("SWITCHIUM_DISABLE_MODS", disableModsForRun ? "1" : "0", 1)

        let preset = SwitchiumPerformancePreset.load(for: currentGame.titleId)
        let jitReady = configureEnvironmentVariables(resolution: resolution, preset: preset)
        if !resolution.isInterpreter && !jitReady && !nativeSettings.ignoreJIT.value && !ProcessInfo.processInfo.isiOSAppOnMac {
            let titleName = currentGame.titleName
            self.currentGame = nil
            self.startError = "JIT is not active for '\(titleName)'. Enable LocalDevVPN, attach Switchium in StikDebug (TXM BreakpointJIT), or switch CPU Mode to Auto / JIT-less (Interpreter)."
            return
        }

        MusicSelectorView.stopMusic()
        nativeSettings.isVirtualController.value = controllerManager.hasVirtualController()
        MetalView.createView()
        
        persettings.loadSettings()
        
        let config = persettings.config[currentGame.titleId] ?? self.config
        
        controllerManager.registerControllerTypeForMatchingControllers()
        config.gamepath = currentGame.fileURL.path
        config.resolvedCpuMode = resolution.backend.rawValue
        config.inputids = Array(Set(controllerManager.selectedControllers))
        
        if config.inputids.isEmpty {
            config.inputids.append("0")
        }
        
        print(config.inputids)
        
        do {
            try ryujinx.start(with: config)
        } catch {
            print("Failed to start game '\(currentGame.titleId)': \(error)")
            self.currentGame = nil
            
            // A silent print is invisible to the user; surface the failure.
            startError = "Failed to start '\(currentGame.titleName)': \(error.localizedDescription)"
        }
    }
    
    @discardableResult
    private func configureEnvironmentVariables(
        resolution: SwitchiumCpuModeResolution,
        preset: SwitchiumPerformancePreset = .default
    ) -> Bool {
        // Meliora experimental toggles (UserDefaults); also applied in
        // MeloNXApp.setupEnvironment() before MoltenVK first initializes.
        let threadQoS = UserDefaults.standard.object(forKey: "melioraThreadQoS") as? Bool ?? true
        setenv("MELIORA_QOS", threadQoS ? "1" : "0", 1)

        // Meliora Adaptive Engine: closed-loop render scale, pacing target and live pacing.
        let melioraAdaptive = UserDefaults.standard.object(forKey: "melioraAdaptive") as? Bool ?? true
        setenv("MELIORA_ADAPTIVE", melioraAdaptive ? "1" : "0", 1)

        let target30 = UserDefaults.standard.bool(forKey: "melioraTarget30")
        setenv("MELIORA_TARGET_FPS", target30 ? "30" : "60", 1)
        setenv("MELIORA_ADAPTIVE_PROFILE", "default", 1)
        unsetenv("MELIORA_FLOOR")

        // Apply per-game Heavy 3D / Zelda 30-60 FPS preset overrides when selected.
        for (key, value) in preset.environmentOverrides {
            setenv(key, value, 1)
        }

        let melioraSmooth = UserDefaults.standard.bool(forKey: "melioraSmooth")
        setenv("MELIORA_SMOOTH", melioraSmooth ? "1" : "0", 1)

        let mvkPrefill = UserDefaults.standard.bool(forKey: "melioraMvkPrefillCmdBuffers")
        setenv("MVK_CONFIG_PREFILL_METAL_COMMAND_BUFFERS", mvkPrefill ? "1" : "0", 1)

        let mvkCompression = UserDefaults.standard.bool(forKey: "melioraMvkShaderCompression")
        setenv("MVK_CONFIG_SHADER_COMPRESSION_ALGORITHM", mvkCompression ? "4" : "0", 1)

        var jitReady = true
        if resolution.isInterpreter {
            // Strict JIT-less path: never touch dual-mapped executable regions or PROT_EXEC.
            setenv("DUAL_MAPPED_JIT", "0", 1)
            setenv("SWITCHIUM_CPU_MODE", "interpreter", 1)
            Self.succeededJIT = false
            jitReady = false
        } else {
            setenv("SWITCHIUM_CPU_MODE", "jit", 1)
            let useDualMappedJIT: Bool
            if #available(iOS 19, *) {
                useDualMappedJIT = resolution.shouldInitializeDualMappedJIT
                    && nativeSettings.setting(forKey: "DUAL_MAPPED_JIT", default: true).value
            } else {
                useDualMappedJIT = resolution.shouldInitializeDualMappedJIT
                    && nativeSettings.setting(forKey: "DUAL_MAPPED_JIT", default: false).value
            }

            if useDualMappedJIT {
                setenv("DUAL_MAPPED_JIT", "1", 1)
                if checkDebugged() || checkAppEntitlement("dynamic-codesigning") || ProcessInfo.processInfo.isiOSAppOnMac {
                    Self.succeededJIT = RyujinxBridge.initialize_dualmapped()
                    jitReady = Self.succeededJIT
                } else {
                    Self.succeededJIT = false
                    jitReady = false
                }
            } else {
                setenv("DUAL_MAPPED_JIT", "0", 1)
                jitReady = isJITEnabled()
            }
        }
        
        guard let device = MTLCreateSystemDefaultDevice() else {
            setenv("MVK_CONFIG_USE_METAL_ARGUMENT_BUFFERS", "1", 1)
            return jitReady
        }
        
        let supportsArgumentBuffersTier2 = device.argumentBuffersSupport.rawValue >= MTLArgumentBuffersTier.tier2.rawValue
        setenv("MVK_CONFIG_USE_METAL_ARGUMENT_BUFFERS", supportsArgumentBuffersTier2 ? "1" : "0", 1)
        return jitReady
    }
}
