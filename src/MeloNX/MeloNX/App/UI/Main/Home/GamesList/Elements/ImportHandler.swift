//
//  ImportHandler.swift
//  MeloNX / Switchium-iOS
//
//  Created by Stossy11 on 10/11/2025.
//  Switchium-iOS enhancements (SafeZIP firmware pre-check, iCloud backup exclusion,
//  unsupported-extension guard fix), AGPL-3.0.
//

import Foundation

class ImportHandler {
    static public func handleRunningGame(result: Result<[URL], Error>, gameHandler: LaunchGameHandler) {
        switch result {
        case .success(let urls):
            guard let url = urls.first else {
                return
            }

            let accessing = url.startAccessingSecurityScopedResource()

            do {
                let handle = try FileHandle(forReadingFrom: url)
                defer { try? handle.close() }
                let fileExtension = (url.pathExtension as NSString)

                let gameInfo = RyujinxBridge.getGameInfo(arg0: handle.fileDescriptor, arg1: fileExtension)

                let game = Game.convertGameInfoToGame(gameInfo: gameInfo, url: url)

                Task { @MainActor in
                    gameHandler.currentGame = game
                }
            } catch {
                if accessing {
                    url.stopAccessingSecurityScopedResource()
                }
                showAlert(title: "Failed to open game", message: error.localizedDescription, actions: [
                    (title: "OK", style: .cancel, handler: nil)
                ])
            }

        case .failure(let err):
            print("File import failed: \(err.localizedDescription)")
        }
    }

    static public func handleAddingGame(result: Result<[URL], Error>) {
        switch result {
        case .success(let urls):
            guard let url = urls.first else {
                return
            }

            let accessing = url.startAccessingSecurityScopedResource()
            defer { if accessing { url.stopAccessingSecurityScopedResource() } }

            do {
                if !GameFileType.isSupported(fileExtension: url.pathExtension) {
                    showAlert(title: "Failed to import", message: "Unsupported file extension", actions: [
                        (title: "Cancel", style: .cancel, handler: nil)
                    ])
                    return
                }

                let fileManager = FileManager.default
                guard let documentsDirectory = fileManager.urls(for: .documentDirectory, in: .userDomainMask).first else {
                    return
                }
                let romsDirectory = documentsDirectory.appendingPathComponent("roms")

                if !fileManager.fileExists(atPath: romsDirectory.path) {
                    try? fileManager.createDirectory(at: romsDirectory, withIntermediateDirectories: true, attributes: nil)
                }
                SwitchiumStorageGuard.excludeFromBackup(romsDirectory)

                let destinationURL = romsDirectory.appendingPathComponent(url.lastPathComponent)
                try fileManager.copyItem(at: url, to: destinationURL)
                SwitchiumStorageGuard.excludeFromBackup(destinationURL)

                let refreshedGames = Ryujinx.shared.loadGames()
                Task { @MainActor in
                    Ryujinx.shared.games = refreshedGames
                }
            } catch {
                showAlert(title: "Failed to import", message: error.localizedDescription, actions: [
                    (title: "Cancel", style: .cancel, handler: nil)
                ])
            }
        case .failure(let err):
            print("File import failed: \(err.localizedDescription)")
        }
    }

    static public func handleFirmwareImport(result: Result<[URL], Error>) {
        switch result {
        case .success(let urls):
            guard let url = urls.first else {
                return
            }

            let accessing = url.startAccessingSecurityScopedResource()
            defer {
                if accessing {
                    url.stopAccessingSecurityScopedResource()
                }
            }

            do {
                if !url.hasDirectoryPath && url.pathExtension.lowercased() == "zip" {
                    _ = try SafeZIPInspector().inspectFirmwareArchive(at: url)
                }

                let (string, isErr) = RyujinxBridge.installFirmware(at: url.path)

                if isErr {
                    showAlert(title: "Installing Firmware Failed", message: string, actions: [
                        (title: "Cancel", style: .cancel, handler: nil)
                    ])
                } else {
                    SwitchiumStorageGuard.excludeAppDataDirectoriesFromBackup()
                    Task { @MainActor in
                        Ryujinx.shared.firmwareversion = string
                    }
                }
            } catch {
                showAlert(title: "Installing Firmware Failed", message: error.localizedDescription, actions: [
                    (title: "Cancel", style: .cancel, handler: nil)
                ])
            }
        case .failure(let error):
            showAlert(title: "Installing Firmware Failed", message: error.localizedDescription, actions: [
                (title: "Cancel", style: .cancel, handler: nil)
            ])
        }
    }
}
