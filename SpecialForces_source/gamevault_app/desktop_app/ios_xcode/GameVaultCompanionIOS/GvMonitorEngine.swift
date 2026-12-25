import Foundation
import Combine

@MainActor
final class GvMonitorEngine: ObservableObject {
    private let store = GvSessionStore.shared

    @Published var serverUrl: String
    @Published var agentKey: String
    @Published var userName: String
    @Published var userEmail: String
    @Published var cloudOnline: Bool = false
    @Published var activeSession: GvActiveSession?
    @Published var pendingCount: Int = 0
    @Published var lastSyncText: String
    @Published var statusBanner: String = ""
    @Published var statusIsError: Bool = false
    @Published var overview: [String: Any] = [:]
    @Published var selectedRig: String
    @Published var customTrackedGames: [String]
    @Published var strictGameOnly: Bool
    @Published var elapsedSeconds: Int = 0
    @Published var isBusy: Bool = false

    private var api: GvApiClient
    private var tickTimer: Timer?
    private var lastHeartbeatSent: Date = .distantPast
    private var lastOverviewFetch: Date = .distantPast

    init() {
        self.serverUrl = store.serverUrl
        self.agentKey = store.agentKey
        self.userName = store.userName
        self.userEmail = store.userEmail
        self.selectedRig = store.selectedRig
        self.customTrackedGames = store.customTrackedGames
        self.strictGameOnly = store.strictGameOnly
        self.lastSyncText = store.lastSyncText
        self.activeSession = store.activeSession
        self.pendingCount = store.pendingSessions.count
        self.api = GvApiClient(serverUrl: store.serverUrl, agentKey: store.agentKey)
        updateElapsed()
        startTimers()
    }

    var rigName: String { store.rigName }
    var isPlaying: Bool { activeSession != nil }

    func setBanner(_ text: String, isError: Bool = false) {
        statusBanner = text
        statusIsError = isError
    }

    func syncFromSharedStore() {
        activeSession = store.activeSession
        pendingCount = store.pendingSessions.count
        customTrackedGames = store.customTrackedGames
        strictGameOnly = store.strictGameOnly
        updateElapsed()
    }

    func updateCredentials(url: String, key: String, name: String, email: String) {
        store.serverUrl = url
        store.agentKey = key
        store.userName = name
        store.userEmail = email

        serverUrl = store.serverUrl
        agentKey = store.agentKey
        userName = store.userName
        userEmail = store.userEmail
        api = GvApiClient(serverUrl: serverUrl, agentKey: agentKey)

        Task {
            await flushPendingSessions()
            await refreshNow()
        }
    }

    func signOut() {
        store.agentKey = ""
        store.userName = "Player"
        store.userEmail = ""
        agentKey = ""
        userName = "Player"
        userEmail = ""
        cloudOnline = false
        overview = [:]
        api = GvApiClient(serverUrl: serverUrl, agentKey: "")
        setBanner("Signed out.")
    }

    func signIn(url: String, email: String, password: String) async -> String? {
        let cleanUrl = url.trimmingCharacters(in: CharacterSet(charactersIn: "/ "))
        let client = GvApiClient(serverUrl: cleanUrl, agentKey: "")
        guard let res = await client.request(method: "POST", path: "/api/agent/login", body: [
            "email": email.trimmingCharacters(in: .whitespacesAndNewlines),
            "password": password
        ]) else {
            return "Could not reach \(cleanUrl)"
        }
        if (res["ok"] as? Bool) == true, let token = res["agent_key"] as? String {
            let usr = res["user"] as? [String: Any]
            let first = usr?["first_name"] as? String ?? ""
            let last = usr?["last_name"] as? String ?? ""
            let fullName = "\(first) \(last)".trimmingCharacters(in: .whitespaces)
            let em = usr?["email"] as? String ?? email
            updateCredentials(url: cleanUrl, key: token, name: fullName.isEmpty ? "Player" : fullName, email: em)
            setBanner("Signed in as \(fullName.isEmpty ? em : fullName)")
            return nil
        }
        return res["error"] as? String ?? "Sign in failed."
    }

    func setStrictGameOnly(_ enabled: Bool) {
        store.strictGameOnly = enabled
        strictGameOnly = enabled
    }

    func addCustomTrackedGame(_ title: String) -> String? {
        let trimmed = title.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return "Enter a game name." }
        let low = trimmed.lowercased()
        if GvGameFilter.blockedNonGameApps.contains(low) || low.contains("gamevault") {
            return "\"\(trimmed)\" is blocked because it's a non-game app."
        }
        store.addCustomGame(trimmed)
        customTrackedGames = store.customTrackedGames
        setBanner("Added \"\(trimmed)\" to tracked games.")
        return nil
    }

    func removeCustomTrackedGame(_ title: String) {
        store.removeCustomGame(title)
        customTrackedGames = store.customTrackedGames
    }

    var knownLibraryTitlesSet: Set<String> {
        var set = Set(store.cachedLibraryTitles.map { $0.lowercased() })
        if let lib = overview["library"] as? [[String: Any]] {
            for r in lib {
                if let t = r["title"] as? String { set.insert(t.lowercased()) }
            }
        }
        if let cat = overview["catalog"] as? [String: Any], let games = cat["games"] as? [[String: Any]] {
            for g in games {
                if let t = g["title"] as? String { set.insert(t.lowercased()) }
            }
        }
        return set
    }

    func startGameSession(title: String, storefront: String = "App Store (iOS)", genre: String = "Action", source: String = "manual") async -> String? {
        let customSet = Set(store.customTrackedGames.map { $0.lowercased() })
        let verdict = GvGameFilter.evaluate(
            rawTitle: title,
            allowCustomGames: customSet,
            libraryTitles: knownLibraryTitlesSet,
            strictGameOnly: store.strictGameOnly
        )
        switch verdict {
        case .blocked(let reason):
            setBanner(reason, isError: true)
            return reason
        case .allowed(let normalized, _):
            // Finish any previous active session first.
            if activeSession != nil {
                await stopGameSession()
            }
            let session = GvActiveSession(
                title: normalized,
                storefront: storefront,
                genre: genre,
                developer: normalized,
                startTime: Date(),
                source: source
            )
            store.activeSession = session
            activeSession = session
            updateElapsed()
            setBanner("Tracking \(normalized)")
            await sendHeartbeat(openNow: true)
            return nil
        }
    }

    func stopGameSession() async {
        guard let current = store.activeSession else {
            activeSession = nil
            elapsedSeconds = 0
            return
        }
        let endTime = Date()
        store.activeSession = nil
        activeSession = nil
        elapsedSeconds = 0

        let payload = store.makeSessionPayload(
            title: current.title,
            storefront: current.storefront,
            genre: current.genre,
            developer: current.developer,
            startTime: current.startTime,
            endTime: endTime
        )
        if !agentKey.isEmpty, let res = await api.request(method: "POST", path: "/api/agent/session", body: payload), (res["ok"] as? Bool) == true {
            setBanner("Saved \(current.title) session (\(formatElapsed(Int(endTime.timeIntervalSince(current.startTime))))).")
            _ = await api.request(method: "POST", path: "/api/agent/heartbeat", body: store.makeHeartbeatPayload(active: nil))
            await refreshNow()
        } else {
            store.enqueuePending(GvPendingSession(
                title: current.title,
                storefront: current.storefront,
                genre: current.genre,
                developer: current.developer,
                startTime: current.startTime,
                endTime: endTime,
                source: current.source
            ))
            pendingCount = store.pendingSessions.count
            setBanner("Offline — queued \(current.title) to sync when connected.", isError: true)
        }
    }

    func logManualSession(title: String, minutes: Int, storefront: String = "App Store (iOS)", genre: String = "Action") async -> String? {
        let mins = max(1, min(1440, minutes))
        let end = Date()
        let start = end.addingTimeInterval(-Double(mins * 60))
        let payload = store.makeSessionPayload(
            title: title,
            storefront: storefront,
            genre: genre,
            developer: title,
            startTime: start,
            endTime: end
        )
        guard !agentKey.isEmpty else {
            store.enqueuePending(GvPendingSession(
                title: title, storefront: storefront, genre: genre, developer: title,
                startTime: start, endTime: end, source: "manual"
            ))
            pendingCount = store.pendingSessions.count
            return "Saved locally — sign in to sync."
        }
        if let res = await api.request(method: "POST", path: "/api/agent/session", body: payload), (res["ok"] as? Bool) == true {
            setBanner("Logged \(mins)m of \(title).")
            await refreshNow()
            return nil
        }
        return "Could not log session right now."
    }

    func addLibraryGame(gameId: Int, platformId: Int, storefront: String = "App Store (iOS)", status: String = "Backlog", ownershipFmt: String = "Digital") async -> String? {
        guard !agentKey.isEmpty else { return "Sign in first." }
        let res = await api.request(method: "POST", path: "/api/agent/library/add", body: [
            "game_id": gameId,
            "platform_id": platformId,
            "storefront": storefront,
            "status": status,
            "ownership_fmt": ownershipFmt
        ])
        if (res?["ok"] as? Bool) == true {
            setBanner("Added game to your library.")
            await refreshNow()
            return nil
        }
        return res?["error"] as? String ?? "Could not add game."
    }

    func updateLibraryEntry(entryId: Int, status: String, rating: Int?) async -> String? {
        guard !agentKey.isEmpty else { return "Sign in first." }
        var body: [String: Any] = ["status": status]
        body["rating"] = rating.map { String($0) } ?? ""
        let res = await api.request(method: "POST", path: "/api/agent/library/\(entryId)/edit", body: body)
        if (res?["ok"] as? Bool) == true {
            setBanner("Updated library entry.")
            await refreshNow()
            return nil
        }
        return res?["error"] as? String ?? "Could not update entry."
    }

    func deleteLibraryEntry(entryId: Int) async -> String? {
        guard !agentKey.isEmpty else { return "Sign in first." }
        let res = await api.request(method: "POST", path: "/api/agent/library/\(entryId)/delete", body: [:])
        if (res?["ok"] as? Bool) == true {
            setBanner("Removed game from library.")
            await refreshNow()
            return nil
        }
        return res?["error"] as? String ?? "Could not remove game."
    }

    func selectTrackedRig(_ rig: String) async {
        guard !agentKey.isEmpty else { return }
        let res = await api.request(method: "POST", path: "/api/agent/select-rig", body: ["rig_name": rig])
        if (res?["ok"] as? Bool) == true {
            selectedRig = rig
            store.selectedRig = rig
            await refreshNow()
        }
    }

    func flushPendingSessions() async {
        guard !agentKey.isEmpty else { return }
        let queue = store.pendingSessions
        guard !queue.isEmpty else {
            pendingCount = 0
            return
        }
        var synced = 0
        for item in queue {
            let payload = store.makeSessionPayload(
                title: item.title,
                storefront: item.storefront,
                genre: item.genre,
                developer: item.developer,
                startTime: item.startTime,
                endTime: item.endTime
            )
            if let res = await api.request(method: "POST", path: "/api/agent/session", body: payload), (res["ok"] as? Bool) == true {
                store.removePending(id: item.id)
                synced += 1
            }
        }
        pendingCount = store.pendingSessions.count
        if synced > 0 {
            setBanner("Synced \(synced) offline game session\(synced == 1 ? "" : "s").")
        }
    }

    func sendHeartbeat(openNow: Bool = false) async {
        guard !agentKey.isEmpty else { return }
        let current = store.activeSession
        let body = store.makeHeartbeatPayload(active: current, openNow: openNow)
        if let res = await api.request(method: "POST", path: "/api/agent/heartbeat", body: body), (res["ok"] as? Bool) == true {
            cloudOnline = true
            lastHeartbeatSent = Date()
            if var s = store.activeSession {
                if let sn = res["session_num"] as? Int { s.sessionNum = sn }
                if let eid = res["entry_id"] as? Int { s.entryId = eid }
                store.activeSession = s
                activeSession = s
            }
        } else {
            cloudOnline = false
        }
    }

    func refreshNow() async {
        syncFromSharedStore()
        guard !agentKey.isEmpty else {
            cloudOnline = false
            return
        }
        isBusy = true
        defer { isBusy = false }

        await flushPendingSessions()

        if let ov = await api.request(method: "GET", path: "/api/agent/overview"), (ov["ok"] as? Bool) == true {
            overview = ov
            cloudOnline = true
            lastOverviewFetch = Date()
            if let usr = ov["user"] as? [String: Any] {
                let first = usr["first_name"] as? String ?? ""
                let last = usr["last_name"] as? String ?? ""
                let fullName = "\(first) \(last)".trimmingCharacters(in: .whitespaces)
                if !fullName.isEmpty {
                    userName = fullName
                    store.userName = fullName
                }
                if let em = usr["email"] as? String, !em.isEmpty {
                    userEmail = em
                    store.userEmail = em
                }
            }
            if let mon = ov["monitor"] as? [String: Any], let sr = mon["selected_rig"] as? String, !sr.isEmpty {
                selectedRig = sr
                store.selectedRig = sr
            }
            // Cache game titles so background App Intents can filter against library/catalog without network.
            var titles: [String] = []
            if let lib = ov["library"] as? [[String: Any]] {
                titles.append(contentsOf: lib.compactMap { $0["title"] as? String })
            }
            if let cat = ov["catalog"] as? [String: Any], let games = cat["games"] as? [[String: Any]] {
                titles.append(contentsOf: games.compactMap { $0["title"] as? String })
            }
            if !titles.isEmpty {
                store.cachedLibraryTitles = Array(Set(titles))
            }
            let fmt = DateFormatter()
            fmt.dateFormat = "HH:mm:ss"
            let label = "Synced \(fmt.string(from: Date()))"
            lastSyncText = label
            store.lastSyncText = label
        } else {
            cloudOnline = false
        }
    }

    func startTimers() {
        tickTimer?.invalidate()
        tickTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.onTick()
            }
        }
        Task { await refreshNow() }
    }

    private func onTick() {
        // Keep UI synced with changes triggered in the background by App Intents / Shortcuts.
        let sharedActive = store.activeSession
        if sharedActive != activeSession {
            activeSession = sharedActive
        }
        let sharedPending = store.pendingSessions.count
        if sharedPending != pendingCount {
            pendingCount = sharedPending
        }
        updateElapsed()

        if activeSession != nil && Date().timeIntervalSince(lastHeartbeatSent) >= 12 {
            Task { await sendHeartbeat() }
        } else if !agentKey.isEmpty && Date().timeIntervalSince(lastOverviewFetch) >= 20 {
            Task { await refreshNow() }
        }
    }

    private func updateElapsed() {
        if let s = activeSession {
            elapsedSeconds = max(0, Int(Date().timeIntervalSince(s.startTime)))
        } else {
            elapsedSeconds = 0
        }
    }
}
