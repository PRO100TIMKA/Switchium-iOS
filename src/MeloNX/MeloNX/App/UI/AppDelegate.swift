//
//  AppDelegate.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 18/07/2025.
//  Switchium-iOS modifications (AVAudioSession configuration & iCloud backup exclusion), AGPL-3.0.
//

import AVFoundation
import UIKit
import SwiftUI

@main
class AppDelegate: UIResponder, UIApplicationDelegate {
    static var orientationLock = UIInterfaceOrientationMask.all
    static var window: UIWindow?
    static var url: URL?

    func application(
        _ application: UIApplication,
        didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]?
    ) -> Bool {
        // Start log capture as early as possible so crash diagnostics have context.
        _ = LogCapture.shared

        // Exclude locally imported keys, firmware, ROMs, mods, and caches from iCloud Backup.
        SwitchiumStorageGuard.excludeAppDataDirectoriesFromBackup()

        // Configure playback audio session so game audio plays cleanly and recovers after interruptions.
        configureAudioSession()

        let window = UIWindow(frame: UIScreen.main.bounds)
        window.rootViewController = UIHostingController(rootView: MeloNXApp())
        AppDelegate.window = window
        window.makeKeyAndVisible()

        return true
    }

    private func configureAudioSession() {
        let session = AVAudioSession.sharedInstance()
        do {
            try session.setCategory(.playback, mode: .default, options: [])
            try session.setActive(true)
        } catch {
            print("[Switchium] AVAudioSession setup warning: \(error.localizedDescription)")
        }

        NotificationCenter.default.addObserver(
            forName: AVAudioSession.interruptionNotification,
            object: session,
            queue: .main
        ) { notification in
            guard let info = notification.userInfo,
                  let typeValue = info[AVAudioSessionInterruptionTypeKey] as? UInt,
                  let type = AVAudioSession.InterruptionType(rawValue: typeValue) else {
                return
            }

            if type == .ended {
                let s = AVAudioSession.sharedInstance()
                try? s.setCategory(.playback, mode: .default, options: [])
                try? s.setActive(true)
            }
        }

        // Recover cleanly when AirPods / Bluetooth headsets connect or disconnect mid-game.
        NotificationCenter.default.addObserver(
            forName: AVAudioSession.routeChangeNotification,
            object: session,
            queue: .main
        ) { notification in
            guard let info = notification.userInfo,
                  let reasonValue = info[AVAudioSessionRouteChangeReasonKey] as? UInt,
                  let reason = AVAudioSession.RouteChangeReason(rawValue: reasonValue) else {
                return
            }

            switch reason {
            case .oldDeviceUnavailable, .newDeviceAvailable, .categoryChange:
                let s = AVAudioSession.sharedInstance()
                try? s.setCategory(.playback, mode: .default, options: [])
                try? s.setActive(true)
            default:
                break
            }
        }

        // Re-establish playback session if iOS resets system media services.
        NotificationCenter.default.addObserver(
            forName: AVAudioSession.mediaServicesWereResetNotification,
            object: session,
            queue: .main
        ) { _ in
            let s = AVAudioSession.sharedInstance()
            try? s.setCategory(.playback, mode: .default, options: [])
            try? s.setActive(true)
        }
    }

    func application(_ app: UIApplication,
                     open url: URL,
                     options: [UIApplication.OpenURLOptionsKey: Any] = [:]) -> Bool {
        AppDelegate.url = url
        NotificationCenter.default.post(name: .init("URLOpened"), object: url)
        return true
    }

    func application(_ application: UIApplication, supportedInterfaceOrientationsFor window: UIWindow?) -> UIInterfaceOrientationMask {
        return AppDelegate.orientationLock
    }
}
