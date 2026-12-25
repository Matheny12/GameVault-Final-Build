import SwiftUI

@main
struct GameVaultCompanionApp: App {
    @StateObject private var engine = GvMonitorEngine()
    @Environment(\.openWindow) private var openWindow

    var body: some Scene {
        Window("GameVault Desktop Companion", id: "main") {
            ContentView()
                .environmentObject(engine)
                .frame(minWidth: 960, minHeight: 640)
                .preferredColorScheme(.dark)
        }
        .defaultSize(width: 1120, height: 740)

        MenuBarExtra {
            VStack(alignment: .leading, spacing: 6) {
                Text(engine.isPlaying ? "Playing: \(engine.activeGame?.title ?? "Game")" : "GameVault: Cloud Ready")
                    .font(.headline)
                Text(engine.cloudOnline ? "Cloud Synced • \(engine.lastSyncText)" : "Offline / Not Signed In")
                    .font(.caption)
                    .foregroundColor(.secondary)
                Divider()
                Button("Open GameVault Companion") {
                    openWindow(id: "main")
                    NSApp.activate(ignoringOtherApps: true)
                }
                Button("Scan Installed Games") {
                    engine.scanInstalledGames()
                }
                Button("Sync Now") {
                    Task { await engine.refreshNow() }
                }
                Divider()
                Button("Quit GameVault Companion") {
                    NSApp.terminate(nil)
                }
            }
            .padding(6)
        } label: {
            Image(systemName: engine.isPlaying ? "gamecontroller.fill" : "gamecontroller")
        }
    }
}
