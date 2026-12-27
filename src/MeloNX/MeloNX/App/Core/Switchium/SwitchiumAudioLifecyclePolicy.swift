//
//  SwitchiumAudioLifecyclePolicy.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Pure-Swift audio session & background lifecycle state machine.
//  Guarantees zero background audio / launcher music leaks when the app
//  resigns active, enters background, locks screen, or receives iOS audio
//  interruption / routeChange / mediaServicesWereReset notifications while
//  not in the foreground `.active` state.
//

import Foundation

public enum SwitchiumAppLifecycleState: String, Equatable, Sendable {
    case active
    case inactive
    case background
}

public struct SwitchiumAudioLifecycleSnapshot: Equatable, Sendable {
    public let appState: SwitchiumAppLifecycleState
    public let isEmulationRunning: Bool
    public let isManuallyPaused: Bool
    public let isLauncherMusicEnabled: Bool
    public let isLauncherMusicSelected: Bool

    public init(
        appState: SwitchiumAppLifecycleState,
        isEmulationRunning: Bool,
        isManuallyPaused: Bool,
        isLauncherMusicEnabled: Bool,
        isLauncherMusicSelected: Bool
    ) {
        self.appState = appState
        self.isEmulationRunning = isEmulationRunning
        self.isManuallyPaused = isManuallyPaused
        self.isLauncherMusicEnabled = isLauncherMusicEnabled
        self.isLauncherMusicSelected = isLauncherMusicSelected
    }
}

public struct SwitchiumAudioLifecycleDecision: Equatable, Sendable {
    public let shouldActivateAudioSession: Bool
    public let shouldDeactivateAudioSession: Bool
    public let shouldStopLauncherMusic: Bool
    public let shouldPlayLauncherMusic: Bool
    public let shouldPauseEmulationAudio: Bool
    public let shouldResumeEmulationAudio: Bool

    public init(
        shouldActivateAudioSession: Bool,
        shouldDeactivateAudioSession: Bool,
        shouldStopLauncherMusic: Bool,
        shouldPlayLauncherMusic: Bool,
        shouldPauseEmulationAudio: Bool,
        shouldResumeEmulationAudio: Bool
    ) {
        self.shouldActivateAudioSession = shouldActivateAudioSession
        self.shouldDeactivateAudioSession = shouldDeactivateAudioSession
        self.shouldStopLauncherMusic = shouldStopLauncherMusic
        self.shouldPlayLauncherMusic = shouldPlayLauncherMusic
        self.shouldPauseEmulationAudio = shouldPauseEmulationAudio
        self.shouldResumeEmulationAudio = shouldResumeEmulationAudio
    }
}

public enum SwitchiumAudioLifecyclePolicy {
    /// Default value for launcher background music: OFF so the app never plays
    /// music unexpectedly on launch or after finishing setup.
    public static let defaultLauncherMusicEnabled: Bool = false

    /// Evaluates what the audio session, launcher music player, and SDL2 game audio
    /// driver must do on an app/scene lifecycle transition (`willResignActive`,
    /// `didEnterBackground`, `willEnterForeground`, `didBecomeActive`, `scenePhase`).
    public static func onLifecycleTransition(_ snapshot: SwitchiumAudioLifecycleSnapshot) -> SwitchiumAudioLifecycleDecision {
        guard snapshot.appState == .active else {
            return SwitchiumAudioLifecycleDecision(
                shouldActivateAudioSession: false,
                shouldDeactivateAudioSession: true,
                shouldStopLauncherMusic: true,
                shouldPlayLauncherMusic: false,
                shouldPauseEmulationAudio: true,
                shouldResumeEmulationAudio: false
            )
        }

        let wantGameAudio = snapshot.isEmulationRunning && !snapshot.isManuallyPaused
        let wantLauncherMusic = !snapshot.isEmulationRunning
            && snapshot.isLauncherMusicEnabled
            && snapshot.isLauncherMusicSelected
        let needAudioSession = wantGameAudio || wantLauncherMusic

        return SwitchiumAudioLifecycleDecision(
            shouldActivateAudioSession: needAudioSession,
            shouldDeactivateAudioSession: !needAudioSession,
            shouldStopLauncherMusic: !wantLauncherMusic,
            shouldPlayLauncherMusic: wantLauncherMusic,
            shouldPauseEmulationAudio: snapshot.isEmulationRunning && snapshot.isManuallyPaused,
            shouldResumeEmulationAudio: wantGameAudio
        )
    }

    /// Evaluates what to do when `AVAudioSession.interruptionNotification` begins.
    public static func onAudioInterruptionBegan(_ snapshot: SwitchiumAudioLifecycleSnapshot) -> SwitchiumAudioLifecycleDecision {
        return SwitchiumAudioLifecycleDecision(
            shouldActivateAudioSession: false,
            shouldDeactivateAudioSession: false,
            shouldStopLauncherMusic: true,
            shouldPlayLauncherMusic: false,
            shouldPauseEmulationAudio: true,
            shouldResumeEmulationAudio: false
        )
    }

    /// Evaluates what to do when `AVAudioSession.interruptionNotification` ends.
    /// NEVER activates `AVAudioSession` or resumes playback if `appState != .active`.
    public static func onAudioInterruptionEnded(_ snapshot: SwitchiumAudioLifecycleSnapshot) -> SwitchiumAudioLifecycleDecision {
        guard snapshot.appState == .active else {
            return SwitchiumAudioLifecycleDecision(
                shouldActivateAudioSession: false,
                shouldDeactivateAudioSession: false,
                shouldStopLauncherMusic: true,
                shouldPlayLauncherMusic: false,
                shouldPauseEmulationAudio: true,
                shouldResumeEmulationAudio: false
            )
        }

        return onLifecycleTransition(snapshot)
    }

    /// Evaluates what to do on `AVAudioSession.routeChangeNotification`
    /// (e.g. AirPods / Bluetooth disconnect or reconnect).
    /// NEVER activates `AVAudioSession` if `appState != .active`.
    public static func onAudioRouteChange(
        _ snapshot: SwitchiumAudioLifecycleSnapshot,
        oldDeviceUnavailable: Bool
    ) -> SwitchiumAudioLifecycleDecision {
        guard snapshot.appState == .active else {
            return SwitchiumAudioLifecycleDecision(
                shouldActivateAudioSession: false,
                shouldDeactivateAudioSession: false,
                shouldStopLauncherMusic: true,
                shouldPlayLauncherMusic: false,
                shouldPauseEmulationAudio: true,
                shouldResumeEmulationAudio: false
            )
        }

        if oldDeviceUnavailable && !snapshot.isEmulationRunning {
            // Stop launcher music cleanly when headphones unplug in the menu.
            return SwitchiumAudioLifecycleDecision(
                shouldActivateAudioSession: false,
                shouldDeactivateAudioSession: true,
                shouldStopLauncherMusic: true,
                shouldPlayLauncherMusic: false,
                shouldPauseEmulationAudio: false,
                shouldResumeEmulationAudio: false
            )
        }

        return onLifecycleTransition(snapshot)
    }

    /// Evaluates what to do on `AVAudioSession.mediaServicesWereResetNotification`.
    /// NEVER activates `AVAudioSession` if `appState != .active`.
    public static func onMediaServicesReset(_ snapshot: SwitchiumAudioLifecycleSnapshot) -> SwitchiumAudioLifecycleDecision {
        guard snapshot.appState == .active else {
            return SwitchiumAudioLifecycleDecision(
                shouldActivateAudioSession: false,
                shouldDeactivateAudioSession: false,
                shouldStopLauncherMusic: true,
                shouldPlayLauncherMusic: false,
                shouldPauseEmulationAudio: true,
                shouldResumeEmulationAudio: false
            )
        }

        return onLifecycleTransition(snapshot)
    }

    /// Guard checked before starting or looping launcher background music.
    public static func canStartLauncherMusic(
        appState: SwitchiumAppLifecycleState,
        isEmulationRunning: Bool,
        isLauncherMusicEnabled: Bool,
        userInitiatedPreview: Bool = false
    ) -> Bool {
        guard appState == .active, !isEmulationRunning else {
            return false
        }
        return userInitiatedPreview || isLauncherMusicEnabled
    }
}
