//
//  PerformanceOverlay.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 21/12/2024.
//  Switchium-iOS enhancements (FPS, p50/p95 ms, 1% low, render scale, RAM footprint/avail,
//  thermal state, and honest JIT / Interpreter CPU mode badge), AGPL-3.0.
//

import SwiftUI

struct PerformanceOverlayView: View {
    @StateObject private var memorymonitor = MemoryUsageMonitor()
    @StateObject private var fpsmonitor = FPSMonitor()
    @State private var batteryLevel: Int = Int(UIDevice.current.batteryLevel * 100)

    @AppStorage("showBatteryPercentage") var showBatteryPercentage: Bool = false
    @AppStorage("horizontalorvertical") var horizontalorvertical: Bool = false

    @State private var batteryObserver: NSObjectProtocol?

    private var thermalColor: Color {
        switch fpsmonitor.thermalState {
        case .nominal: return .green
        case .fair: return .yellow
        case .serious: return .orange
        case .critical: return .red
        @unknown default: return .white
        }
    }

    private var cpuBadgeColor: Color {
        fpsmonitor.isInterpreterActive ? .orange : .green
    }

    private var ramText: String {
        let used = memorymonitor.formatMemorySize(memorymonitor.memoryUsage)
        if fpsmonitor.availableRAMBytes > 0 {
            let availMB = fpsmonitor.availableRAMBytes / 1_048_576
            return "RAM: \(used) (free \(availMB)MB)"
        }
        return "RAM: \(used)"
    }

    @ViewBuilder
    var content: some View {
        if horizontalorvertical {
            HStack(spacing: 8) {
                Text(fpsmonitor.cpuModeLabel)
                    .font(.caption2.monospaced().weight(.bold))
                    .foregroundStyle(cpuBadgeColor)
                Text("\(fpsmonitor.formatFPS()) · \(fpsmonitor.formatOnePercentLow())")
                    .font(.caption2.monospaced())
                    .foregroundStyle(.white)
                Text(fpsmonitor.formatFrameTimes())
                    .font(.caption2.monospaced())
                    .foregroundStyle(.white.opacity(0.9))
                Text(fpsmonitor.formatScale())
                    .font(.caption2.monospaced())
                    .foregroundStyle(.cyan)
                Text(ramText)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.white)
                Text("T:\(fpsmonitor.thermalLabel)")
                    .font(.caption2.monospaced().weight(.semibold))
                    .foregroundStyle(thermalColor)
                if showBatteryPercentage {
                    Text("\(batteryLevel)%")
                        .font(.caption2.monospaced())
                        .foregroundStyle(.white)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
        } else {
            VStack(alignment: .trailing, spacing: 4) {
                HStack(spacing: 6) {
                    Text(fpsmonitor.cpuModeLabel)
                        .font(.caption2.monospaced().weight(.bold))
                        .foregroundStyle(cpuBadgeColor)
                    Text(fpsmonitor.formatFPS())
                        .font(.caption.monospaced().weight(.semibold))
                        .foregroundStyle(.white)
                }
                Text("\(fpsmonitor.formatOnePercentLow()) · \(fpsmonitor.formatScale())")
                    .font(.caption2.monospaced())
                    .foregroundStyle(.cyan)
                Text(fpsmonitor.formatFrameTimes())
                    .font(.caption2.monospaced())
                    .foregroundStyle(.white.opacity(0.9))
                Text(ramText)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.white)
                HStack(spacing: 6) {
                    Text("Thermal: \(fpsmonitor.thermalLabel)")
                        .font(.caption2.monospaced().weight(.semibold))
                        .foregroundStyle(thermalColor)
                    if showBatteryPercentage {
                        Text("Bat: \(batteryLevel)%")
                            .font(.caption2.monospaced())
                            .foregroundStyle(.white)
                    }
                }
            }
            .padding(8)
            .frame(minWidth: 175)
        }
    }

    var body: some View {
        Group {
            if #available(iOS 19.0, *), !NativeSettingsManager.shared.disableLiquidGlass.value {
                GlassEffectContainer {
                    content
                        .glassEffect(.clear.tint(.black.opacity(0.6)), in: RoundedRectangle(cornerRadius: 8))
                }
            } else {
                content
                    .background(Color.black.opacity(0.75))
                    .clipShape(RoundedRectangle(cornerRadius: 8))
            }
        }
        .onAppear {
            UIDevice.current.isBatteryMonitoringEnabled = true
            batteryLevel = Int(UIDevice.current.batteryLevel * 100)

            // Register only once; without this every re-render of the overlay
            // leaves another observer behind.
            guard batteryObserver == nil else { return }

            batteryObserver = NotificationCenter.default.addObserver(
                forName: UIDevice.batteryLevelDidChangeNotification,
                object: nil,
                queue: .main
            ) { _ in
                batteryLevel = Int(UIDevice.current.batteryLevel * 100)
            }
        }
        .onDisappear {
            if let batteryObserver {
                NotificationCenter.default.removeObserver(batteryObserver)
                self.batteryObserver = nil
            }
        }
    }
}
