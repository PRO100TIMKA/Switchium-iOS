//
//  FPSMonitor.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 21/12/2024.
//  Switchium-iOS enhancements (live p50/p95 frame time, 1% low FPS, render scale,
//  thermal state, available RAM, active CPU mode badge), AGPL-3.0.
//

import Foundation
import Combine
import Darwin

@MainActor
class FPSMonitor: ObservableObject {
    @Published private(set) var currentFPS: UInt64 = 0
    @Published private(set) var p50Ms: Float = 0
    @Published private(set) var p95Ms: Float = 0
    @Published private(set) var onePercentLowFps: Float = 0
    @Published private(set) var resScale: Float = 1.0
    @Published private(set) var activeCpuMode: Int = 0
    @Published private(set) var thermalState: ProcessInfo.ThermalState = .nominal
    @Published private(set) var availableRAMBytes: UInt64 = 0
    private var task: Task<Void, Never>?

    init() {
        // The loop lives inside the task and re-binds `self` on every tick, so a
        // released monitor is not kept alive by its own polling task.
        task = Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { return }

                self.currentFPS = UInt64(max(0, RyujinxBridge.currentFPS))
                self.p50Ms = RyujinxBridge.liveP50Ms
                self.p95Ms = RyujinxBridge.liveP95Ms
                self.onePercentLowFps = RyujinxBridge.liveOnePercentLowFps
                let scale = RyujinxBridge.liveResScale
                self.resScale = scale > 0 ? scale : 1.0
                self.activeCpuMode = RyujinxBridge.activeCpuMode
                self.thermalState = ProcessInfo.processInfo.thermalState
                self.availableRAMBytes = UInt64(os_proc_available_memory())

                try? await Task.sleep(nanoseconds: 200_000_000)
            }
        }
    }

    deinit {
        task?.cancel()
    }

    func formatFPS() -> String {
        String(format: "FPS: %llu", currentFPS)
    }

    func formatOnePercentLow() -> String {
        onePercentLowFps > 0.1 ? String(format: "1%%: %.1f", onePercentLowFps) : "1%: --"
    }

    func formatFrameTimes() -> String {
        if p50Ms > 0.1 {
            return String(format: "p50/95: %.1f/%.1fms", p50Ms, p95Ms)
        }
        return "p50/95: --"
    }

    func formatScale() -> String {
        String(format: "Scale: %.2fx", resScale)
    }

    var cpuModeLabel: String {
        switch activeCpuMode {
        case 1: return "JIT"
        case 2: return NSLocalizedString("Interpreter", comment: "JIT-less CPU mode badge")
        case 3: return "HV"
        default: return Ryujinx.shared.jitenabled ? "JIT" : NSLocalizedString("Interpreter", comment: "JIT-less CPU mode badge")
        }
    }

    var isInterpreterActive: Bool {
        activeCpuMode == 2 || (activeCpuMode == 0 && !Ryujinx.shared.jitenabled)
    }

    var thermalLabel: String {
        switch thermalState {
        case .nominal: return "nominal"
        case .fair: return "fair"
        case .serious: return "serious"
        case .critical: return "critical"
        @unknown default: return "unknown"
        }
    }
}
