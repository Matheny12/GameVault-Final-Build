import BackgroundTasks
import SwiftUI

@main
struct GameVaultiOSApp: App {
    @StateObject private var engine = GvMonitorEngine()
    @Environment(\.scenePhase) private var scenePhase

    private static let bgRefreshId = "com.tyler-tejas.gamevault.ios.sync"

    init() {
        BGTaskScheduler.shared.register(forTaskWithIdentifier: Self.bgRefreshId, using: nil) { task in
            guard let refreshTask = task as? BGAppRefreshTask else {
                task.setTaskCompleted(success: false)
                return
            }
            Self.handleBackgroundSync(task: refreshTask)
        }
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(engine)
                .preferredColorScheme(.dark)
                .tint(GvTheme.accent)
        }
        .onChange(of: scenePhase) { phase in
            switch phase {
            case .active:
                engine.syncFromSharedStore()
                Task { await engine.refreshNow() }
            case .background:
                Self.scheduleBackgroundSync()
            default:
                break
            }
        }
    }

    private static func scheduleBackgroundSync() {
        let req = BGAppRefreshTaskRequest(identifier: bgRefreshId)
        req.earliestBeginDate = Date(timeIntervalSinceNow: 15 * 60)
        try? BGTaskScheduler.shared.submit(req)
    }

    private static func handleBackgroundSync(task: BGAppRefreshTask) {
        scheduleBackgroundSync()
        let work = Task {
            let store = GvSessionStore.shared
            guard !store.agentKey.isEmpty else {
                task.setTaskCompleted(success: true)
                return
            }
            let api = GvApiClient(serverUrl: store.serverUrl, agentKey: store.agentKey)
            for item in store.pendingSessions {
                let payload = store.makeSessionPayload(
                    title: item.title,
                    storefront: item.storefront,
                    genre: item.genre,
                    developer: item.developer,
                    startTime: item.startTime,
                    endTime: item.endTime
                )
                if let res = await api.request(method: "POST", path: "/api/agent/session", body: payload),
                   (res["ok"] as? Bool) == true {
                    store.removePending(id: item.id)
                }
            }
            if let active = store.activeSession {
                _ = await api.request(
                    method: "POST",
                    path: "/api/agent/heartbeat",
                    body: store.makeHeartbeatPayload(active: active)
                )
            }
            task.setTaskCompleted(success: true)
        }
        task.expirationHandler = {
            work.cancel()
        }
    }
}
