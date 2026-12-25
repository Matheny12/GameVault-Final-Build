import AppIntents
import Foundation

/// Runs silently in the background when triggered by an iOS Shortcuts "When App Is Opened" automation.
/// Only games pass GvGameFilter; non-game apps are automatically ignored.
struct StartGameSessionIntent: AppIntent {
    static var title: LocalizedStringResource = "Start Game Session"
    static var description = IntentDescription("Starts tracking a game in GameVault silently in the background. Non-game apps are ignored.")
    static var openAppWhenRun: Bool = false

    @Parameter(title: "Game Name")
    var gameTitle: String

    @Parameter(title: "Storefront", default: "App Store (iOS)")
    var storefront: String

    @Parameter(title: "Genre", default: "Action")
    var genre: String

    static var parameterSummary: some ParameterSummary {
        Summary("Start tracking \(\.$gameTitle) in GameVault") {
            \.$storefront
            \.$genre
        }
    }

    func perform() async throws -> some IntentResult & ProvidesDialog {
        let store = GvSessionStore.shared
        let customSet = Set(store.customTrackedGames.map { $0.lowercased() })
        let librarySet = Set(store.cachedLibraryTitles.map { $0.lowercased() })

        let verdict = GvGameFilter.evaluate(
            rawTitle: gameTitle,
            allowCustomGames: customSet,
            libraryTitles: librarySet,
            strictGameOnly: store.strictGameOnly
        )

        switch verdict {
        case .blocked(let reason):
            return .result(dialog: IntentDialog(stringLiteral: reason))

        case .allowed(let normalized, _):
            let api = GvApiClient(serverUrl: store.serverUrl, agentKey: store.agentKey)

            // Save any previously active game before switching to the new one.
            if let prev = store.activeSession, prev.title.lowercased() != normalized.lowercased() {
                let end = Date()
                let payload = store.makeSessionPayload(
                    title: prev.title,
                    storefront: prev.storefront,
                    genre: prev.genre,
                    developer: prev.developer,
                    startTime: prev.startTime,
                    endTime: end
                )
                if store.agentKey.isEmpty {
                    store.enqueuePending(GvPendingSession(
                        title: prev.title, storefront: prev.storefront, genre: prev.genre,
                        developer: prev.developer, startTime: prev.startTime, endTime: end, source: prev.source
                    ))
                } else if let res = await api.request(method: "POST", path: "/api/agent/session", body: payload), (res["ok"] as? Bool) == true {
                    // Saved previous session cleanly.
                } else {
                    store.enqueuePending(GvPendingSession(
                        title: prev.title, storefront: prev.storefront, genre: prev.genre,
                        developer: prev.developer, startTime: prev.startTime, endTime: end, source: prev.source
                    ))
                }
            }

            // If already tracking this exact game, keep its original start time.
            if let current = store.activeSession, current.title.lowercased() == normalized.lowercased() {
                return .result(dialog: IntentDialog(stringLiteral: "Already tracking \(normalized)."))
            }

            let session = GvActiveSession(
                title: normalized,
                storefront: storefront.isEmpty ? "App Store (iOS)" : storefront,
                genre: genre.isEmpty ? "Action" : genre,
                developer: normalized,
                startTime: Date(),
                source: "shortcuts"
            )
            store.activeSession = session

            if !store.agentKey.isEmpty {
                let res = await api.request(
                    method: "POST",
                    path: "/api/agent/heartbeat",
                    body: store.makeHeartbeatPayload(active: session, openNow: true)
                )
                if var updated = store.activeSession {
                    if let sn = res?["session_num"] as? Int { updated.sessionNum = sn }
                    if let eid = res?["entry_id"] as? Int { updated.entryId = eid }
                    store.activeSession = updated
                }
            }

            return .result(dialog: IntentDialog(stringLiteral: "GameVault started tracking \(normalized)."))
        }
    }
}

/// Runs silently in the background when triggered by an iOS Shortcuts "When App Is Closed" automation.
struct StopGameSessionIntent: AppIntent {
    static var title: LocalizedStringResource = "Stop Game Session"
    static var description = IntentDescription("Stops the active GameVault game session and uploads it to your cloud history (or queues it offline).")
    static var openAppWhenRun: Bool = false

    @Parameter(title: "Game Name (optional)")
    var gameTitle: String?

    static var parameterSummary: some ParameterSummary {
        Summary("Stop tracking \(\.$gameTitle) in GameVault")
    }

    func perform() async throws -> some IntentResult & ProvidesDialog {
        let store = GvSessionStore.shared
        guard let active = store.activeSession else {
            return .result(dialog: "No active GameVault session is running.")
        }

        if let filter = gameTitle?.trimmingCharacters(in: .whitespacesAndNewlines), !filter.isEmpty {
            let lowFilter = filter.lowercased()
            let lowActive = active.title.lowercased()
            if !lowActive.contains(lowFilter) && !lowFilter.contains(lowActive) {
                return .result(dialog: IntentDialog(stringLiteral: "Ignored because \(active.title) is the active game."))
            }
        }

        let end = Date()
        let elapsed = max(1, Int(end.timeIntervalSince(active.startTime)))
        store.activeSession = nil

        let api = GvApiClient(serverUrl: store.serverUrl, agentKey: store.agentKey)
        let payload = store.makeSessionPayload(
            title: active.title,
            storefront: active.storefront,
            genre: active.genre,
            developer: active.developer,
            startTime: active.startTime,
            endTime: end
        )

        if !store.agentKey.isEmpty,
           let res = await api.request(method: "POST", path: "/api/agent/session", body: payload),
           (res["ok"] as? Bool) == true {
            _ = await api.request(method: "POST", path: "/api/agent/heartbeat", body: store.makeHeartbeatPayload(active: nil))
            return .result(dialog: IntentDialog(stringLiteral: "Saved \(active.title) (\(formatElapsed(elapsed))) to GameVault."))
        } else {
            store.enqueuePending(GvPendingSession(
                title: active.title, storefront: active.storefront, genre: active.genre,
                developer: active.developer, startTime: active.startTime, endTime: end, source: active.source
            ))
            return .result(dialog: IntentDialog(stringLiteral: "Queued \(active.title) (\(formatElapsed(elapsed))) offline for sync."))
        }
    }
}

/// Logs a completed game session directly (useful for Siri or custom Shortcuts).
struct LogGameSessionIntent: AppIntent {
    static var title: LocalizedStringResource = "Log Game Session"
    static var description = IntentDescription("Logs a completed game session directly to GameVault. Non-game apps are rejected.")
    static var openAppWhenRun: Bool = false

    @Parameter(title: "Game Name")
    var gameTitle: String

    @Parameter(title: "Minutes Played", default: 30)
    var minutes: Int

    @Parameter(title: "Storefront", default: "App Store (iOS)")
    var storefront: String

    static var parameterSummary: some ParameterSummary {
        Summary("Log \(\.$minutes) minutes of \(\.$gameTitle) in GameVault") {
            \.$storefront
        }
    }

    func perform() async throws -> some IntentResult & ProvidesDialog {
        let store = GvSessionStore.shared
        let verdict = GvGameFilter.evaluate(
            rawTitle: gameTitle,
            allowCustomGames: Set(store.customTrackedGames.map { $0.lowercased() }),
            libraryTitles: Set(store.cachedLibraryTitles.map { $0.lowercased() }),
            strictGameOnly: store.strictGameOnly
        )
        switch verdict {
        case .blocked(let reason):
            return .result(dialog: IntentDialog(stringLiteral: reason))
        case .allowed(let normalized, _):
            let mins = max(1, min(1440, minutes))
            let end = Date()
            let start = end.addingTimeInterval(-Double(mins * 60))
            let api = GvApiClient(serverUrl: store.serverUrl, agentKey: store.agentKey)
            let payload = store.makeSessionPayload(
                title: normalized,
                storefront: storefront.isEmpty ? "App Store (iOS)" : storefront,
                genre: "Action",
                developer: normalized,
                startTime: start,
                endTime: end
            )
            if !store.agentKey.isEmpty,
               let res = await api.request(method: "POST", path: "/api/agent/session", body: payload),
               (res["ok"] as? Bool) == true {
                return .result(dialog: IntentDialog(stringLiteral: "Logged \(mins) minutes of \(normalized)."))
            }
            store.enqueuePending(GvPendingSession(
                title: normalized, storefront: storefront.isEmpty ? "App Store (iOS)" : storefront,
                genre: "Action", developer: normalized, startTime: start, endTime: end, source: "shortcuts"
            ))
            return .result(dialog: IntentDialog(stringLiteral: "Queued \(mins) minutes of \(normalized) offline."))
        }
    }
}

/// Checks whether a game session is currently being tracked.
struct GetTrackingStatusIntent: AppIntent {
    static var title: LocalizedStringResource = "GameVault Tracking Status"
    static var description = IntentDescription("Checks which game GameVault is currently tracking and how long you've played.")
    static var openAppWhenRun: Bool = false

    func perform() async throws -> some IntentResult & ProvidesDialog {
        let store = GvSessionStore.shared
        guard let active = store.activeSession else {
            let pending = store.pendingSessions.count
            let suffix = pending > 0 ? " \(pending) offline session(s) queued." : ""
            return .result(dialog: IntentDialog(stringLiteral: "GameVault is idle and ready.\(suffix)"))
        }
        let secs = max(0, Int(Date().timeIntervalSince(active.startTime)))
        return .result(dialog: IntentDialog(stringLiteral: "Tracking \(active.title) for \(formatElapsed(secs))."))
    }
}

struct GameVaultShortcuts: AppShortcutsProvider {
    static var appShortcuts: [AppShortcut] {
        AppShortcut(
            intent: StartGameSessionIntent(),
            phrases: [
                "Start tracking a game in \(.applicationName)",
                "Start game session in \(.applicationName)"
            ],
            shortTitle: "Start Game Session",
            systemImageName: "gamecontroller.fill"
        )
        AppShortcut(
            intent: StopGameSessionIntent(),
            phrases: [
                "Stop tracking in \(.applicationName)",
                "End game session in \(.applicationName)"
            ],
            shortTitle: "Stop Game Session",
            systemImageName: "stop.circle.fill"
        )
        AppShortcut(
            intent: GetTrackingStatusIntent(),
            phrases: [
                "Check \(.applicationName) tracking status",
                "What game is \(.applicationName) tracking"
            ],
            shortTitle: "Tracking Status",
            systemImageName: "timer"
        )
    }
}
