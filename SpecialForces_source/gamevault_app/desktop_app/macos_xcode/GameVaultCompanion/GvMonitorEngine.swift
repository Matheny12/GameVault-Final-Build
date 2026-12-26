import AppKit
import Foundation
import ServiceManagement

struct GvRunningGame {
    let title: String
    let bundleId: String
    let exeName: String
    let pid: pid_t
    let startedAt: Date
}

@MainActor
final class GvMonitorEngine: ObservableObject {
    @Published var serverUrl: String {
        didSet { UserDefaults.standard.set(serverUrl, forKey: "gv_server_url") }
    }
    @Published var agentKey: String {
        didSet { UserDefaults.standard.set(agentKey, forKey: "gv_agent_key") }
    }
    @Published var userName: String = "Player"
    @Published var isAdmin: Bool = false
    @Published var hasFounderPass: Bool = false
    @Published var planTier: String = "free"
    @Published var cloudOnline: Bool = false
    @Published var isPlaying: Bool = false
    @Published var activeGame: GvRunningGame?
    @Published var lastSyncText: String = "Starting..."
    @Published var statusMessage: String = ""
    @Published var overview: [String: Any] = [:]
    @Published var installedGames: [[String: Any]] = []
    @Published var selectedRig: String = "Auto (Active / Latest PC)"
    @Published var launchAtLogin: Bool = false

    private var timer: Timer?
    private var api: GvApiClient
    private var lastOverviewFetch: Date = .distantPast
    private var lastSessionSamples: Int = 0
    private var cpuAccum: Double = 0

    private static let excludedLaunchers: Set<String> = [
        "steam", "steam_osx", "steamwebhelper", "epicgameslauncher", "eadesktop", "origin",
        "galaxyclient", "goggalaxy", "riotclientservices", "riotclientux", "battle.net",
        "ubisoftconnect", "minecraftlauncher", "prismlauncher", "modrinth", "curseforge",
        "heroic", "lutris", "itch", "robloxplayerlauncher", "gamevaultcompanion", "xcode",
        "safari", "google chrome", "firefox", "finder", "terminal", "iterm2", "discord", "spotify"
    ]

    private static let knownMacGames: [String] = [
        "minecraft", "roblox", "balatro", "stardew", "terraria", "factorio", "hades",
        "celeste", "hollow knight", "league of legends", "dota 2", "counter-strike", "world of warcraft"
    ]

    init() {
        let savedUrl = UserDefaults.standard.string(forKey: "gv_server_url") ?? "https://gamevault-tyler-tejas.vercel.app"
        let savedKey = UserDefaults.standard.string(forKey: "gv_agent_key") ?? ""
        self.serverUrl = savedUrl
        self.agentKey = savedKey
        self.api = GvApiClient(serverUrl: savedUrl, agentKey: savedKey)
        self.launchAtLogin = (SMAppService.mainApp.status == .enabled)
        startLoop()
    }

    var rigName: String {
        Host.current().localizedName ?? ProcessInfo.processInfo.hostName
    }

    var rigSpecs: [String: Any] {
        let ramGb = max(4, Int(ProcessInfo.processInfo.physicalMemory / (1024 * 1024 * 1024)))
        return [
            "rig_name": rigName,
            "cpu_model": "Apple Silicon / Mac",
            "gpu_model": "Apple GPU",
            "ram_gb": ramGb,
            "os_name": "macOS \(ProcessInfo.processInfo.operatingSystemVersionString)",
            "resolutions": ["1080p", "1440p"]
        ]
    }

    func updateCredentials(url: String, key: String, name: String) {
        serverUrl = url.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        agentKey = key.trimmingCharacters(in: .whitespacesAndNewlines)
        userName = name
        api = GvApiClient(serverUrl: serverUrl, agentKey: agentKey)
        Task { await refreshNow() }
    }

    func signIn(email: String, password: String) async -> String? {
        let client = GvApiClient(serverUrl: serverUrl, agentKey: "")
        guard let res = await client.request(method: "POST", path: "/api/agent/login", body: [
            "email": email, "password": password
        ]) else {
            return "Could not reach \(serverUrl)"
        }
        if (res["ok"] as? Bool) == true, let token = res["agent_key"] as? String {
            let usr = res["user"] as? [String: Any]
            let fullName = "\(usr?["first_name"] as? String ?? "") \(usr?["last_name"] as? String ?? "")".trimmingCharacters(in: .whitespaces)
            updateCredentials(url: serverUrl, key: token, name: fullName.isEmpty ? "Player" : fullName)
            return nil
        }
        return res["error"] as? String ?? "Sign in failed."
    }

    func toggleLoginItem(_ enable: Bool) {
        do {
            if enable { try SMAppService.mainApp.register() }
            else { try SMAppService.mainApp.unregister() }
            launchAtLogin = (SMAppService.mainApp.status == .enabled)
        } catch {
            statusMessage = "Login item error: \(error.localizedDescription)"
        }
    }

    func authorizeGamesFolder() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        panel.message = "Select your Steam / Games folder so GameVault can scan installed titles inside the Mac App Sandbox."
        if panel.runModal() == .OK, let url = panel.url {
            if let bookmark = try? url.bookmarkData(options: .withSecurityScope, includingResourceValuesForKeys: nil, relativeTo: nil) {
                UserDefaults.standard.set(bookmark, forKey: "gv_games_folder_bookmark")
                scanInstalledGames()
            }
        }
    }

    func scanInstalledGames() {
        var found: [[String: Any]] = []
        if let bm = UserDefaults.standard.data(forKey: "gv_games_folder_bookmark") {
            var stale = false
            if let folder = try? URL(resolvingBookmarkData: bm, options: .withSecurityScope, relativeTo: nil, bookmarkDataIsStale: &stale),
               folder.startAccessingSecurityScopedResource() {
                defer { folder.stopAccessingSecurityScopedResource() }
                if let items = try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil) {
                    for item in items where item.pathExtension == "app" {
                        let name = item.deletingPathExtension().lastPathComponent
                        if name.lowercased().contains("launcher") { continue }
                        found.append([
                            "title": name, "storefront": "macOS App", "developer": name,
                            "genre": "Action", "exe": item.lastPathComponent, "game_version": "unknown"
                        ])
                    }
                }
            }
        }
        installedGames = found
        Task {
            if !agentKey.isEmpty {
                _ = await api.request(method: "POST", path: "/api/agent/installed-games", body: [
                    "rig": rigSpecs, "rig_name": rigName, "games": found
                ])
            }
        }
    }

    func buyFounderPass() async {
        guard let res = await api.request(method: "POST", path: "/api/agent/billing/checkout", body: [:]) else {
            statusMessage = "Could not reach server."
            return
        }
        if (res["ok"] as? Bool) == true, let urlStr = res["checkout_url"] as? String, let url = URL(string: urlStr) {
            NSWorkspace.shared.open(url)
        } else {
            statusMessage = (res["error"] as? String) ?? "Checkout unavailable."
        }
    }

    func getRequest(_ path: String) async -> [String: Any]? {
        return await api.request(method: "GET", path: path)
    }

    func postAction(_ path: String, body: [String: Any]) async -> (Bool, String?) {
        let res = await api.request(method: "POST", path: path, body: body)
        if (res?["ok"] as? Bool) == true {
            await refreshNow()
            return (true, nil)
        }
        return (false, res?["error"] as? String ?? "Request failed.")
    }

    func startLoop() {
        timer?.invalidate()
        timer = Timer.scheduledTimer(withTimeInterval: 3.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                await self?.tick()
            }
        }
        Task { await refreshNow() }
    }

    func refreshNow() async {
        guard !agentKey.isEmpty else { return }
        if let ov = await api.request(method: "GET", path: "/api/agent/overview") {
            if (ov["ok"] as? Bool) == true {
                overview = ov
                cloudOnline = true
                lastOverviewFetch = Date()
                if let usr = ov["user"] as? [String: Any] {
                    userName = "\(usr["first_name"] as? String ?? "") \(usr["last_name"] as? String ?? "")".trimmingCharacters(in: .whitespaces)
                    isAdmin = (usr["is_admin"] as? Bool) ?? false
                    hasFounderPass = (usr["has_founder_pass"] as? Bool) ?? false
                    planTier = (usr["plan_tier"] as? String) ?? "free"
                }
                if let mon = ov["monitor"] as? [String: Any], let sr = mon["selected_rig"] as? String, !sr.isEmpty {
                    selectedRig = sr
                }
                let fmt = DateFormatter()
                fmt.dateFormat = "HH:mm:ss"
                lastSyncText = "Synced " + fmt.string(from: Date())
            }
        } else {
            cloudOnline = false
        }
    }

    private func detectRunningGame() -> GvRunningGame? {
        let catalogGames = ((overview["catalog"] as? [String: Any])?["games"] as? [[String: Any]]) ?? []
        for app in NSWorkspace.shared.runningApplications {
            guard app.activationPolicy == .regular else { continue }
            let name = (app.localizedName ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let low = name.lowercased()
            if low.isEmpty || low.contains("launcher") || Self.excludedLaunchers.contains(low) { continue }

            let matchesKnown = Self.knownMacGames.contains(where: { low.contains($0) })
            let matchesInstalled = installedGames.contains(where: { ($0["title"] as? String ?? "").lowercased() == low })
            let matchesCatalog = catalogGames.contains(where: {
                let kt = ($0["title"] as? String ?? "").lowercased()
                return kt.count >= 4 && (low == kt || low.contains(kt))
            })

            if matchesKnown || matchesInstalled || matchesCatalog {
                return GvRunningGame(
                    title: name,
                    bundleId: app.bundleIdentifier ?? "",
                    exeName: name,
                    pid: app.processIdentifier,
                    startedAt: activeGame?.title == name ? (activeGame?.startedAt ?? Date()) : Date()
                )
            }
        }
        return nil
    }

    private func tick() async {
        guard !agentKey.isEmpty else { return }
        let detected = detectRunningGame()

        if let prev = activeGame, (detected == nil || detected?.title != prev.title) {
            let endDt = Date()
            let fmt = DateFormatter()
            fmt.locale = Locale(identifier: "en_US_POSIX")
            fmt.dateFormat = "yyyy-MM-dd'T'HH:mm:ss"
            let avgCpu = lastSessionSamples > 0 ? (cpuAccum / Double(lastSessionSamples)) : 18.0
            _ = await api.request(method: "POST", path: "/api/agent/session", body: [
                "rig": rigSpecs,
                "rig_name": rigName,
                "game": ["title": prev.title, "storefront": "macOS App", "developer": prev.title, "genre": "Action"],
                "start_time": fmt.string(from: prev.startedAt),
                "end_time": fmt.string(from: endDt),
                "avg_fps": 60.0,
                "avg_cpu": avgCpu,
                "avg_gpu": 45.0,
                "peak_vram": 2048,
                "driver_version": "macOS Metal",
                "game_version": "1.0",
                "graphics_preset": "High"
            ])
            lastSessionSamples = 0
            cpuAccum = 0
        }

        activeGame = detected
        isPlaying = (detected != nil)

        if let g = detected {
            let fmt = DateFormatter()
            fmt.locale = Locale(identifier: "en_US_POSIX")
            fmt.dateFormat = "yyyy-MM-dd'T'HH:mm:ss"
            lastSessionSamples += 1
            cpuAccum += 25.0
            _ = await api.request(method: "POST", path: "/api/agent/heartbeat", body: [
                "specs": rigSpecs,
                "rig_name": rigName,
                "active_session": [
                    "game": ["title": g.title, "storefront": "macOS App", "developer": g.title, "genre": "Action"],
                    "start_time": fmt.string(from: g.startedAt),
                    "end_time": fmt.string(from: Date()),
                    "open_now": lastSessionSamples == 1,
                    "live_fps": 60.0,
                    "avg_fps": 60.0,
                    "live_cpu": 25.0,
                    "avg_cpu": cpuAccum / Double(lastSessionSamples),
                    "live_gpu": 45.0,
                    "avg_gpu": 45.0,
                    "peak_vram": 2048,
                    "elapsed_sec": Int(Date().timeIntervalSince(g.startedAt))
                ]
            ])
        } else {
            _ = await api.request(method: "POST", path: "/api/agent/heartbeat", body: [
                "specs": rigSpecs, "rig_name": rigName, "active_session": NSNull()
            ])
        }

        if Date().timeIntervalSince(lastOverviewFetch) >= 6 {
            await refreshNow()
        }
    }
}
