//
//  BaseController.swift
//  MeloNX
//
//  Created by Stossy11 on 19/10/2025.
//

import Foundation
import CoreHaptics
import UIKit
import GameController
import CoreMotion

class BaseController: Equatable, Identifiable {
    private(set) lazy var pointer: UnsafeMutableRawPointer = {
        UnsafeMutableRawPointer(Unmanaged.passUnretained(self).toOpaque())
    }()
    
    var id: String {
        let pointerInt64 = Int64(bitPattern: UInt64(UInt(bitPattern: self.pointer)))
        return String(pointerInt64, radix: 16, uppercase: true)
    }
    
    var type: ControllerType
    var virtual: Bool = false
    var name: String { virtual ? "Switchium Virtual Controller" : nativeController?.vendorName ?? "Unknown" }
    var nativeController: GCController?
    
    // Motion
    var orientation: UIDeviceOrientation = UIDevice.current.orientation == .unknown ? .landscapeLeft : UIDevice.current.orientation
    let motionOperation = OperationQueue()
    var lastAccel = SIMD3<Float>(repeating: 0)
    var lastGyro = SIMD3<Float>(repeating: 0)
    let filterAlpha: Float = 0.05
    
    private var hapticEngine: CHHapticEngine?
    private var rumbleController: RumbleController?
    var motionManager = CMMotionManager()

    var inputQueue: DispatchQueue
    var motionQueue: DispatchQueue
    
    var usesDeviceHandlers: Bool {
        virtual ? true : (name.lowercased() == "Joy-Con (l/R)".lowercased() ||
                          name.lowercased().hasSuffix("backbone") ||
                          name.lowercased() == "backbone one")
    }

    init(nativeController: GCController?) {
        self.nativeController = nativeController
        self.virtual = nativeController == nil
        self.type = virtual ? .joyconPair : .proController
        
        let identifier = UUID().uuidString
        let queueLabel = virtual ? "com.meliora.app.controller.virtual" : "com.meliora.app.controller.\(identifier)"
        
        self.inputQueue = DispatchQueue(label: queueLabel, qos: .userInteractive)
        self.motionQueue = DispatchQueue(label: queueLabel + ".motion", qos: .background)
        
        // Only attach once
        RyujinxBridge.attachGamepad(self.pointer, self.name)
        
        setupController()
    }

    public func setupController() {
        // Motion setup is usually low frequency, async is fine here
        inputQueue.async { [weak self] in
            guard let self = self else { return }
            self.setupMotion()
        }
        
        setupHaptics()
    }
    
    func updateAxisValue(x: Float, y: Float, forAxis axis: Int) {
        RyujinxBridge.setGamepadStickAxis(self.pointer, stickId: axis, x: x, y: y)
    }
    
    func thumbstickMoved(_ stick: ThumbstickType, x: Double, y: Double) {
        if stick == .right {
            updateAxisValue(x: Float(x), y: Float(-y), forAxis: 2)
        } else {
            updateAxisValue(x: Float(x), y: Float(-y), forAxis: 1)
        }
    }
    
    func setButtonState(_ state: UInt8, for button: VirtualControllerButton) {
        RyujinxBridge.setGamepadButtonState(self.pointer, buttonId: button.rawValue, pressed: state == 1)
    }
    
    func setupHaptics() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            
            let createHaptic: (Bool) -> Void = { device in
                if let engine = self.hapticEngine {
                    do {
                        try engine.start()
                        self.rumbleController = RumbleController(engine: engine, rumbleMultiplier: device ? 2.0 : 2.5)
                    } catch {
                        self.rumbleController = nil
                    }
                }
                
                RegisterCallbackWithData("rumble-\(self.id)") { [weak self] data in
                    guard let self = self else { return }
                    if let rumbleData = RumbleData(data: data ?? Data()) {
                        self.rumbleController?.rumble(lowFreq: rumbleData.lowFrequency,
                                                    highFreq: rumbleData.highFrequency,
                                                    durationMs: rumbleData.durationMs)
                    }
                }
            }
            
            if let nativeController = self.nativeController, !self.usesDeviceHandlers {
                self.hapticEngine = nativeController.haptics?.createEngine(withLocality: .all)
                createHaptic(false)
            } else {
                self.hapticEngine = try? CHHapticEngine()
                createHaptic(true)
            }
        }
    }

    func cleanup() {
        if let gamepad = nativeController?.extendedGamepad {
            gamepad.buttonA.valueChangedHandler = nil
            gamepad.buttonB.valueChangedHandler = nil
            gamepad.buttonX.valueChangedHandler = nil
            gamepad.buttonY.valueChangedHandler = nil
            gamepad.dpad.up.valueChangedHandler = nil
            gamepad.dpad.down.valueChangedHandler = nil
            gamepad.dpad.left.valueChangedHandler = nil
            gamepad.dpad.right.valueChangedHandler = nil
            gamepad.leftShoulder.valueChangedHandler = nil
            gamepad.rightShoulder.valueChangedHandler = nil
            gamepad.leftThumbstickButton?.valueChangedHandler = nil
            gamepad.rightThumbstickButton?.valueChangedHandler = nil
            gamepad.buttonMenu.valueChangedHandler = nil
            gamepad.buttonOptions?.valueChangedHandler = nil
            gamepad.leftThumbstick.valueChangedHandler = nil
            gamepad.rightThumbstick.valueChangedHandler = nil
            gamepad.leftTrigger.valueChangedHandler = nil
            gamepad.rightTrigger.valueChangedHandler = nil
        }

        nativeController?.motion?.valueChangedHandler = nil
        nativeController?.motion?.sensorsActive = false
        motionManager.stopDeviceMotionUpdates()

        let rumble = rumbleController
        let engine = hapticEngine
        rumbleController = nil
        hapticEngine = nil
        DispatchQueue.main.async {
            rumble?.stop()
            engine?.stop(completionHandler: nil)
        }

        let ptr = self.pointer
        inputQueue.async {
            RyujinxBridge.detachGamepad(ptr)
        }
    }
    
    static func == (lhs: BaseController, rhs: BaseController) -> Bool {
        lhs.id == rhs.id
    }
}
