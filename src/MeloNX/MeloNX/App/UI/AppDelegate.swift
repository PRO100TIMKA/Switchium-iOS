//
//  AppDelegate.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 18/07/2025.
//  Switchium-iOS modifications (strict foreground-gated AVAudioSession & SDL2
//  audio lifecycle, zero background audio leaks, iCloud backup exclusion), AGPL-3.0.
//

import AVFoundation
import UIKit
import SwiftUI

@main
class AppDelegate: UIResponder, UIApplicationDelegate {
    static var orientationLock = UIInterfaceOrientationMask.all
    static var window: UIWindow?
    static var url: URL?

    private static var lifecycleObserversRegistered = false

    func application(
        _ application: UIApplication,
        didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]?
    ) -> Bool {
        // Start log capture as early as possible so crash diagnostics have context.
        _ = LogCapture.shared

        // Exclude locally imported keys, firmware, ROMs, mods, and caches from iCloud Backup.
        SwitchiumStorageGuard.excludeAppDataDirectoriesFromBackup()

        // Configure audio session observers without eagerly interrupting other apps' audio.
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
            // Prepare playback category lazily; activation happens only when game audio
            // starts or when the user explicitly opts in to launcher background music.
            try session.setCategory(.playback, mode: .default, options: [])
        } catch {
            print("[Switchium] AVAudioSession category setup warning: \(error.localizedDescription)")
        }

        guard !Self.lifecycleObserversRegistered else { return }
        Self.lifecycleObserversRegistered = true

        let center = NotificationCenter.default

        // App lifecycle notifications: guarantee immediate silence in app switcher,
        // background, and lock screen, and notify other apps (Spotify/YouTube) to resume.
        center.addObserver(
            forName: UIApplication.willResignActiveNotification,
            object: nil,
            queue: .main
        ) { _ in
            Self.handleAppLifecycleTransition(to: .inactive)
        }

        center.addObserver(
            forName: UIApplication.didEnterBackgroundNotification,
            object: nil,
            queue: .main
        ) { _ in
            Self.handleAppLifecycleTransition(to: .background)
        }

        center.addObserver(
            forName: UIApplication.willEnterForegroundNotification,
            object: nil,
            queue: .main
        ) { _ in
            // Remain quiet until didBecomeActive confirms the app is truly foreground active.
            if UIApplication.shared.applicationState != .active {
                MusicSelectorView.stopMusic()
            }
        }

        center.addObserver(
            forName: UIApplication.didBecomeActiveNotification,
            object: nil,
            queue: .main
        ) { _ in
            Self.handleAppLifecycleTransition(to: .active)
        }

        // Audio interruptions (phone calls, Siri, alarms): pause on begin and ONLY
        // re-activate on end if Switchium is currently foreground `.active`.
        center.addObserver(
            forName: AVAudioSession.interruptionNotification,
            object: session,
            queue: .main
        ) { notification in
            guard let info = notification.userInfo,
                  let typeValue = info[AVAudioSessionInterruptionTypeKey] as? UInt,
                  let type = AVAudioSession.InterruptionType(rawValue: typeValue) else {
                return
            }

            let snapshot = Self.currentAudioLifecycleSnapshot()
            switch type {
            case .began:
                let decision = SwitchiumAudioLifecyclePolicy.onAudioInterruptionBegan(snapshot)
                Self.applyAudioDecision(decision)
            case .ended:
                let decision = SwitchiumAudioLifecyclePolicy.onAudioInterruptionEnded(snapshot)
                Self.applyAudioDecision(decision)
            @unknown default:
                break
            }
        }

        // Route changes (AirPods / Bluetooth headset connect/disconnect): NEVER activate
        // the audio session if the app is backgrounded, inactive, or the screen is locked.
        center.addObserver(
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
                let snapshot = Self.currentAudioLifecycleSnapshot()
                let decision = SwitchiumAudioLifecyclePolicy.onAudioRouteChange(
                    snapshot,
                    oldDeviceUnavailable: reason == .oldDeviceUnavailable
                )
                Self.applyAudioDecision(decision)
            default:
                break
            }
        }

        // Media services reset: only re-establish category/session when `.active`.
        center.addObserver(
            forName: AVAudioSession.mediaServicesWereResetNotification,
            object: session,
            queue: .main
        ) { _ in
            let snapshot = Self.currentAudioLifecycleSnapshot()
            let decision = SwitchiumAudioLifecyclePolicy.onMediaServicesReset(snapshot)
            Self.applyAudioDecision(decision)
        }
    }

    static func currentLifecycleState() -> SwitchiumAppLifecycleState {
        switch UIApplication.shared.applicationState {
        case .active:
            return .active
        case .inactive:
            return .inactive
        case .background:
            return .background
        @unknown default:
            return .inactive
        }
    }

    static func currentAudioLifecycleSnapshot(
        overrideState: SwitchiumAppLifecycleState? = nil
    ) -> SwitchiumAudioLifecycleSnapshot {
        let state = overrideState ?? currentLifecycleState()
        let ryujinx = Ryujinx.shared
        let musicEnabled = NativeSettingsManager.shared.setting(
            forKey: MusicSelectorView.launcherMusicEnabledKey,
            default: SwitchiumAudioLifecyclePolicy.defaultLauncherMusicEnabled
        ).value
        let selectedTrack = NativeSettingsManager.shared.backgroundMusic("").value
        let playRandom = NativeSettingsManager.shared.playRandom(false).value

        return SwitchiumAudioLifecycleSnapshot(
            appState: state,
            isEmulationRunning: ryujinx.isRunning,
            isManuallyPaused: ryujinx.isManuallyPaused,
            isLauncherMusicEnabled: musicEnabled,
            isLauncherMusicSelected: !selectedTrack.isEmpty || playRandom
        )
    }

    static func handleAppLifecycleTransition(to state: SwitchiumAppLifecycleState) {
        let snapshot = currentAudioLifecycleSnapshot(overrideState: state)
        let decision = SwitchiumAudioLifecyclePolicy.onLifecycleTransition(snapshot)
        applyAudioDecision(decision)
    }

    static func activateAudioSessionForForegroundPlayback() {
        guard UIApplication.shared.applicationState == .active else {
            return
        }
        let session = AVAudioSession.sharedInstance()
        try? session.setCategory(.playback, mode: .default, options: [])
        try? session.setActive(true)
    }

    static func deactivateAudioSessionNotifyingOthers() {
        let session = AVAudioSession.sharedInstance()
        try? session.setActive(false, options: .notifyOthersOnDeactivation)
    }

    private static func applyAudioDecision(_ decision: SwitchiumAudioLifecycleDecision) {
        if decision.shouldStopLauncherMusic {
            MusicSelectorView.stopMusic()
        }

        if decision.shouldPauseEmulationAudio {
            RyujinxBridge.setAudioPaused(true)
        }

        if decision.shouldDeactivateAudioSession {
            deactivateAudioSessionNotifyingOthers()
            return
        }

        if decision.shouldActivateAudioSession && UIApplication.shared.applicationState == .active {
            activateAudioSessionForForegroundPlayback()
        }

        if decision.shouldResumeEmulationAudio && UIApplication.shared.applicationState == .active {
            RyujinxBridge.setAudioPaused(false)
        }

        if decision.shouldPlayLauncherMusic && UIApplication.shared.applicationState == .active {
            MusicSelectorView.playMusic()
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
