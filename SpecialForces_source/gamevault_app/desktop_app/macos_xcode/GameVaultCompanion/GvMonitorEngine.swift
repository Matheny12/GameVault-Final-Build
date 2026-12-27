import AppKit
import CryptoKit
import Foundation
import ServiceManagement
import SwiftUI

struct GvRunningGame {
    let title: String
    let bundleId: String
    let exeName: String
    let storefront: String
    let pid: pid_t
    let startedAt: Date
}

final class GvMiniOverlayController {
    private var panel: NSPanel?
    private let titleLabel = NSTextField(labelWithString: "GameVault Standby")
    private let statsLabel = NSTextField(labelWithString: "CPU --% | RAM -- MB")
    private let subLabel = NSTextField(labelWithString: "Drag to move • Click Mini FPS Overlay to hide")

    var isVisible: Bool { panel?.isVisible ?? false }

    func toggle() {
        if isVisible {
            panel?.orderOut(nil)
        } else {
            ensurePanel()
            panel?.orderFrontRegardless()
        }
    }

    func update(title: String, stats: String, sub: String, playing: Bool) {
        titleLabel.stringValue = title
        titleLabel.textColor = playing
            ? NSColor(red: 92/255, green: 124/255, blue: 250/255, alpha: 1)
            : NSColor(red: 52/255, green: 211/255, blue: 153/255, alpha: 1)
        statsLabel.stringValue = stats
        subLabel.stringValue = sub
    }

    private func ensurePanel() {
        if panel != nil { return }
        let frame = NSRect(x: 40, y: 800, width: 280, height: 86)
        let p = NSPanel(
            contentRect: frame,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        p.level = .floating
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.isMovableByWindowBackground = true
        p.backgroundColor = NSColor(red: 20/255, green: 27/255, blue: 51/255, alpha: 0.94)
        p.isOpaque = false
        p.hasShadow = true

        let content = NSView(frame: NSRect(origin: .zero, size: frame.size))
        content.wantsLayer = true
        content.layer?.cornerRadius = 8
        content.layer?.borderWidth = 1
        content.layer?.borderColor = NSColor(red: 92/255, green: 124/255, blue: 250/255, alpha: 0.9).cgColor
        content.layer?.backgroundColor = NSColor(red: 20/255, green: 27/255, blue: 51/255, alpha: 0.94).cgColor

        titleLabel.font = .boldSystemFont(ofSize: 12)
        titleLabel.textColor = NSColor(red: 52/255, green: 211/255, blue: 153/255, alpha: 1)
        titleLabel.frame = NSRect(x: 12, y: 54, width: 256, height: 18)

        statsLabel.font = .boldSystemFont(ofSize: 13)
        statsLabel.textColor = .white
        statsLabel.frame = NSRect(x: 12, y: 31, width: 256, height: 20)

        subLabel.font = .systemFont(ofSize: 10)
        subLabel.textColor = NSColor(red: 152/255, green: 164/255, blue: 201/255, alpha: 1)
        subLabel.frame = NSRect(x: 12, y: 12, width: 256, height: 14)

        content.addSubview(titleLabel)
        content.addSubview(statsLabel)
        content.addSubview(subLabel)
        p.contentView = content
        panel = p
    }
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
    @Published var liveCpu: Double = 0
    @Published var avgCpu: Double = 0
    @Published var peakMemMb: Int = 0
    @Published var elapsedSec: Int = 0
    @Published var pendingQueueCount: Int = 0
    @Published var overlayVisible: Bool = false

    private var timer: Timer?
    private var api: GvApiClient
    private let overlay = GvMiniOverlayController()
    private var lastOverviewFetch: Date = .distantPast
    private var lastScanTime: Date = .distantPast
    private var lastUpdateCheck: Date = .distantPast
    private var isUpdating: Bool = false
    private var lastSessionSamples: Int = 0
    private var cpuAccum: Double = 0
    private var cachedSpecs: [String: Any]?
    private var pendingSessionsKey = "gv_mac_pending_sessions"
    private let installedZipShaKey = "gv_mac_installed_zip_sha256"

    private static let excludedLaunchers: Set<String> = [
        "steam", "steam_osx", "steamwebhelper", "epicgameslauncher", "eadesktop", "ea", "origin",
        "galaxyclient", "goggalaxy", "riotclientservices", "riotclientux", "battle.net",
        "ubisoftconnect", "uplaywebcore", "minecraftlauncher", "prismlauncher", "modrinth", "curseforge",
        "heroic", "lutris", "itch", "robloxplayerlauncher", "gamevaultcompanion", "xcode",
        "safari", "google chrome", "firefox", "finder", "terminal", "iterm2", "discord",
        "spotify", "slack", "messages", "mail", "notes", "music", "preview", "system settings",
        "msiexec", "bootstrapper", "eos host", "eosbootstrapper", "xbox.apps.tcui",
        "antigravity", "visual studio code", "code", "cursor", "electron", "installer", "updater"
    ]

    private static let knownMacGames: [String] = [
        "minecraft", "roblox", "balatro", "stardew", "terraria", "factorio", "hades",
        "celeste", "hollow knight", "league of legends", "dota 2", "counter-strike",
        "world of warcraft", "civilization", "no man's sky", "disco elysium", "subnautica"
    ]

    init() {
        let savedUrl = UserDefaults.standard.string(forKey: "gv_server_url") ?? "https://gamevault-tyler-tejas.vercel.app"
        let savedKey = UserDefaults.standard.string(forKey: "gv_agent_key") ?? ""
        self.serverUrl = savedUrl
        self.agentKey = savedKey
        self.api = GvApiClient(serverUrl: savedUrl, agentKey: savedKey)
        self.launchAtLogin = (SMAppService.mainApp.status == .enabled)
        self.pendingQueueCount = loadPendingSessions().count
        startLoop()
    }

    var rigName: String {
        String((Host.current().localizedName ?? ProcessInfo.processInfo.hostName).prefix(60))
    }

    var rigSpecs: [String: Any] {
        if let c = cachedSpecs { return c }
        let ramGb = max(4, Int(round(Double(ProcessInfo.processInfo.physicalMemory) / (1024.0 * 1024.0 * 1024.0))))
        var cpu = Self.runCmd("/usr/sbin/sysctl", ["-n", "machdep.cpu.brand_string"])
        if cpu.isEmpty { cpu = "Apple Silicon / Mac" }
        var osVer = Self.runCmd("/usr/bin/sw_vers", ["-productVersion"])
        if osVer.isEmpty { osVer = ProcessInfo.processInfo.operatingSystemVersionString }
        var gpu = "Apple GPU (Metal)"
        let sp = Self.runCmd("/usr/sbin/system_profiler", ["SPDisplaysDataType"])
        for line in sp.split(separator: "\n") {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("Chipset Model:") {
                gpu = trimmed.replacingOccurrences(of: "Chipset Model:", with: "").trimmingCharacters(in: .whitespaces)
                break
            }
        }
        let specs: [String: Any] = [
            "rig_name": rigName,
            "cpu_model": String(cpu.prefix(80)),
            "gpu_model": String(gpu.prefix(80)),
            "ram_gb": ramGb,
            "driver_version": "macOS \(osVer)",
            "os_name": "macOS \(osVer)",
            "resolutions": ["1080p", "1440p", "4K"]
        ]
        cachedSpecs = specs
        return specs
    }

    private static func runCmd(_ path: String, _ args: [String]) -> String {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: path)
        p.arguments = args
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = Pipe()
        do {
            try p.run()
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            p.waitUntilExit()
            return String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        } catch {
            return ""
        }
    }

    private static func fmtTimestamp(_ date: Date) -> String {
        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.dateFormat = "yyyy-MM-dd'T'HH:mm:ss"
        return fmt.string(from: date)
    }

    private func sampleCpuPercent() -> Double {
        let out = Self.runCmd("/bin/ps", ["-A", "-o", "%cpu"])
        var sum = 0.0
        for line in out.split(separator: "\n").dropFirst() {
            if let v = Double(line.trimmingCharacters(in: .whitespaces)) {
                sum += v
            }
        }
        let cores = max(1, ProcessInfo.processInfo.processorCount)
        return min(100.0, max(0.0, ((sum / Double(cores)) * 10).rounded() / 10))
    }

    private func sampleProcessRssMb(pid: pid_t) -> Int {
        let out = Self.runCmd("/bin/ps", ["-p", "\(pid)", "-o", "rss="])
        if let kb = Int(out.trimmingCharacters(in: .whitespacesAndNewlines)) {
            return max(0, kb / 1024)
        }
        return 0
    }

    func toggleOverlay() {
        overlay.toggle()
        overlayVisible = overlay.isVisible
    }

    func updateCredentials(url: String, key: String, name: String) {
        serverUrl = url.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        agentKey = key.trimmingCharacters(in: .whitespacesAndNewlines)
        userName = name
        api = GvApiClient(serverUrl: serverUrl, agentKey: agentKey)
        Task {
            await flushPendingSessions()
            scanInstalledGames()
            await refreshNow()
        }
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

    func selectTrackedRig(_ rig: String) {
        selectedRig = rig
        let payloadRig = rig.hasPrefix("Auto") ? "auto" : rig
        Task {
            _ = await api.request(method: "POST", path: "/api/agent/select-rig", body: ["rig_name": payloadRig])
            await refreshNow()
        }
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
        panel.message = "Select an extra Games folder for GameVault to include when scanning installed titles."
        if panel.runModal() == .OK, let url = panel.url {
            if let bookmark = try? url.bookmarkData(options: .withSecurityScope, includingResourceValuesForKeys: nil, relativeTo: nil) {
                UserDefaults.standard.set(bookmark, forKey: "gv_games_folder_bookmark")
                scanInstalledGames()
            }
        }
    }

    func scanInstalledGames() {
        var foundByTitle: [String: [String: Any]] = [:]
        let fm = FileManager.default
        let home = fm.homeDirectoryForCurrentUser.path

        func addGame(title: String, store: String, exe: String, installDir: String) {
            let clean = title
                .replacingOccurrences(of: ".app", with: "")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let low = clean.lowercased()
            if clean.isEmpty || low.contains("launcher") || low.contains("redistributable") || low.contains("steamworks") { return }
            if foundByTitle[low] != nil { return }
            foundByTitle[low] = [
                "title": clean,
                "storefront": store,
                "developer": clean,
                "genre": "Action",
                "exe_name": exe,
                "exe": exe,
                "install_dir": installDir,
                "game_version": "unknown"
            ]
        }

        // 1. Steam appmanifests
        let steamDir = "\(home)/Library/Application Support/Steam/steamapps"
        if let items = try? fm.contentsOfDirectory(atPath: steamDir) {
            for item in items where item.hasPrefix("appmanifest_") && item.hasSuffix(".acf") {
                if let txt = try? String(contentsOfFile: "\(steamDir)/\(item)", encoding: .utf8),
                   let nameRange = txt.range(of: #""name"\s+"([^"]+)""#, options: .regularExpression) {
                    let line = String(txt[nameRange])
                    let parts = line.split(separator: "\"")
                    if parts.count >= 4 {
                        addGame(title: String(parts[3]), store: "Steam", exe: String(parts[3]), installDir: steamDir)
                    }
                }
            }
        }

        // 2. Minecraft
        let mcDir = "\(home)/Library/Application Support/minecraft"
        if fm.fileExists(atPath: mcDir) {
            addGame(title: "Minecraft", store: "Minecraft", exe: "java", installDir: mcDir)
        }

        // 3. /Applications & ~/Applications games
        for root in ["/Applications", "\(home)/Applications"] {
            guard let items = try? fm.contentsOfDirectory(atPath: root) else { continue }
            for item in items where item.hasSuffix(".app") {
                let name = (item as NSString).deletingPathExtension
                let low = name.lowercased()
                if Self.excludedLaunchers.contains(low) || low.contains("gamevault") { continue }
                let full = "\(root)/\(item)"
                let plistPath = "\(full)/Contents/Info.plist"
                let isGameCategory = ((try? String(contentsOfFile: plistPath, encoding: .utf8)) ?? "").lowercased().contains("public.app-category.games")
                let isKnown = Self.knownMacGames.contains(where: { low.contains($0) })
                if isGameCategory || isKnown {
                    addGame(title: name, store: "macOS App", exe: item, installDir: full)
                }
            }
        }

        // 4. Optional user-authorized folder
        if let bm = UserDefaults.standard.data(forKey: "gv_games_folder_bookmark") {
            var stale = false
            if let folder = try? URL(resolvingBookmarkData: bm, options: .withSecurityScope, relativeTo: nil, bookmarkDataIsStale: &stale),
               folder.startAccessingSecurityScopedResource() {
                defer { folder.stopAccessingSecurityScopedResource() }
                if let items = try? fm.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil) {
                    for item in items where item.pathExtension == "app" {
                        addGame(title: item.deletingPathExtension().lastPathComponent, store: "macOS App", exe: item.lastPathComponent, installDir: item.path)
                    }
                }
            }
        }

        let sorted = foundByTitle.values.sorted {
            ($0["title"] as? String ?? "").localizedCaseInsensitiveCompare($1["title"] as? String ?? "") == .orderedAscending
        }
        installedGames = sorted
        lastScanTime = Date()
        Task {
            if !agentKey.isEmpty {
                _ = await api.request(method: "POST", path: "/api/agent/register-rig", body: rigSpecs)
                _ = await api.request(method: "POST", path: "/api/agent/installed-games", body: [
                    "rig": rigSpecs, "rig_name": rigName, "games": sorted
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

    private func loadPendingSessions() -> [[String: Any]] {
        guard let data = UserDefaults.standard.data(forKey: pendingSessionsKey),
              let arr = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else {
            return []
        }
        return arr
    }

    private func savePendingSessions(_ arr: [[String: Any]]) {
        if let data = try? JSONSerialization.data(withJSONObject: arr) {
            UserDefaults.standard.set(data, forKey: pendingSessionsKey)
        }
        pendingQueueCount = arr.count
    }

    private func flushPendingSessions() async {
        guard !agentKey.isEmpty else { return }
        let list = loadPendingSessions()
        guard !list.isEmpty else { return }
        var remaining: [[String: Any]] = []
        for item in list {
            if let res = await api.request(method: "POST", path: "/api/agent/session", body: item),
               (res["ok"] as? Bool) == true {
                continue
            }
            remaining.append(item)
        }
        savePendingSessions(remaining)
    }

    func openUpdatesPage() {
        let base = serverUrl.trimmingCharacters(in: CharacterSet(charactersIn: "/ "))
        if let url = URL(string: "\(base)/monitor") {
            NSWorkspace.shared.open(url)
        }
    }

    func checkForUpdates(manual: Bool) async {
        guard !isUpdating else { return }
        lastUpdateCheck = Date()
        guard let ver = await api.request(method: "GET", path: "/api/agent/version"),
              (ver["ok"] as? Bool) == true else {
            if manual {
                statusMessage = "Could not reach \(serverUrl) to check updates. Opening download page option available in Account & PCs."
            }
            return
        }
        let remoteSha = ((ver["macos_zip_sha256"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let dlUrlStr = (ver["macos_zip_url"] as? String) ?? "\(serverUrl)/static/downloads/GameVault-Companion-macOS.zip"
        let rVer = (ver["version"] as? String) ?? "latest"
        guard !remoteSha.isEmpty, let dlUrl = URL(string: dlUrlStr) else {
            if manual { statusMessage = "No macOS auto-update package found on server — click Download Updates to grab it from the site." }
            return
        }

        let currentSha = (UserDefaults.standard.string(forKey: installedZipShaKey) ?? "").lowercased()
        if currentSha == remoteSha {
            if manual { statusMessage = "You're up to date (v\(rVer) • \(remoteSha.prefix(8)))." }
            return
        }
        // Only auto-update when idle (never interrupt an active game session).
        if !manual && isPlaying { return }
        // First run baseline: record current hash only if manual check hasn't requested force install.
        if currentSha.isEmpty && !manual {
            UserDefaults.standard.set(remoteSha, forKey: installedZipShaKey)
            return
        }

        isUpdating = true
        defer { isUpdating = false }
        if manual { statusMessage = "Downloading update v\(rVer)..." }

        do {
            let (tmpData, resp) = try await URLSession.shared.data(from: dlUrl)
            let status = (resp as? HTTPURLResponse)?.statusCode ?? 500
            guard (200...299).contains(status), !tmpData.isEmpty else {
                if manual { statusMessage = "Auto-update download failed (HTTP \(status)). Use Download Updates to get it from the site." }
                return
            }
            let digest = SHA256.hash(data: tmpData).map { String(format: "%02x", $0) }.joined()
            guard digest == remoteSha else {
                if manual { statusMessage = "Update verification failed (SHA-256 mismatch). Use Download Updates on the site." }
                return
            }

            let stageDir = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("gv-update-\(Int(Date().timeIntervalSince1970))")
            try FileManager.default.createDirectory(at: stageDir, withIntermediateDirectories: true)
            let zipPath = stageDir.appendingPathComponent("GameVault-Companion-macOS.zip")
            try tmpData.write(to: zipPath)

            let unzipRes = Self.runCmd("/usr/bin/unzip", ["-oq", zipPath.path, "-d", stageDir.path])
            _ = unzipRes
            let newApp = stageDir.appendingPathComponent("GameVault Companion.app")
            guard FileManager.default.fileExists(atPath: newApp.path) else {
                if manual { statusMessage = "Update zip did not contain GameVault Companion.app. Use Download Updates on the site." }
                return
            }

            let targetApp = Bundle.main.bundleURL.pathExtension == "app"
                ? Bundle.main.bundleURL.path
                : "/Applications/GameVault Companion.app"
            UserDefaults.standard.set(remoteSha, forKey: installedZipShaKey)

            let pid = ProcessInfo.processInfo.processIdentifier
            let script = """
            while kill -0 \(pid) 2>/dev/null; do sleep 0.3; done
            rm -rf "\(targetApp)"
            ditto "\(newApp.path)" "\(targetApp)"
            xattr -cr "\(targetApp)" 2>/dev/null || true
            codesign --force --deep --sign - "\(targetApp)" 2>/dev/null || true
            open "\(targetApp)"
            rm -rf "\(stageDir.path)"
            """
            let sh = Process()
            sh.executableURL = URL(fileURLWithPath: "/bin/sh")
            sh.arguments = ["-c", script]
            try sh.run()
            NSApp.terminate(nil)
        } catch {
            if manual { statusMessage = "Auto-update failed: \(error.localizedDescription). Use Download Updates on the site." }
        }
    }

    func startLoop() {
        scanInstalledGames()
        timer?.invalidate()
        timer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                await self?.tick()
            }
        }
        Task {
            await refreshNow()
            await checkForUpdates(manual: false)
        }
    }

    func refreshNow() async {
        guard !agentKey.isEmpty else { return }
        await flushPendingSessions()
        if let ov = await api.request(method: "GET", path: "/api/agent/overview") {
            if (ov["ok"] as? Bool) == true {
                overview = ov
                cloudOnline = true
                lastOverviewFetch = Date()
                if let usr = ov["user"] as? [String: Any] {
                    let full = "\(usr["first_name"] as? String ?? "") \(usr["last_name"] as? String ?? "")".trimmingCharacters(in: .whitespaces)
                    if !full.isEmpty { userName = full }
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
        let customRules = ((overview["monitor"] as? [String: Any])?["custom_rules"] as? [[String: Any]]) ?? []

        for app in NSWorkspace.shared.runningApplications {
            guard app.activationPolicy == .regular else { continue }
            let name = (app.localizedName ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let low = name.lowercased()
            if low.isEmpty || low.contains("launcher") || Self.excludedLaunchers.contains(low) || low.contains("gamevault") { continue }

            // 1. Custom process rules
            for r in customRules {
                let exe = ((r["exe"] as? String) ?? (r["exe_name"] as? String) ?? "").lowercased()
                if !exe.isEmpty && (low.contains(exe) || (app.bundleIdentifier?.lowercased().contains(exe) ?? false)) {
                    let t = (r["title"] as? String) ?? name
                    return GvRunningGame(
                        title: t, bundleId: app.bundleIdentifier ?? "", exeName: name,
                        storefront: (r["storefront"] as? String) ?? "Direct",
                        pid: app.processIdentifier,
                        startedAt: activeGame?.title == t ? (activeGame?.startedAt ?? Date()) : Date()
                    )
                }
            }

            // 2. Installed games
            if let inst = installedGames.first(where: { ($0["title"] as? String ?? "").lowercased() == low }) {
                let t = (inst["title"] as? String) ?? name
                return GvRunningGame(
                    title: t, bundleId: app.bundleIdentifier ?? "", exeName: name,
                    storefront: (inst["storefront"] as? String) ?? "macOS App",
                    pid: app.processIdentifier,
                    startedAt: activeGame?.title == t ? (activeGame?.startedAt ?? Date()) : Date()
                )
            }

            // 3. Known & catalog games
            let matchesKnown = Self.knownMacGames.contains(where: { low.contains($0) })
            let matchesCatalog = catalogGames.contains(where: {
                let kt = ($0["title"] as? String ?? "").lowercased()
                return kt.count >= 6 && !Self.excludedLaunchers.contains(kt) && (low == kt || low.contains(kt))
            })
            if matchesKnown || matchesCatalog {
                return GvRunningGame(
                    title: name, bundleId: app.bundleIdentifier ?? "", exeName: name,
                    storefront: "macOS App",
                    pid: app.processIdentifier,
                    startedAt: activeGame?.title == name ? (activeGame?.startedAt ?? Date()) : Date()
                )
            }
        }
        return nil
    }

    private func tick() async {
        let cpuSample = sampleCpuPercent()
        liveCpu = cpuSample

        if Date().timeIntervalSince(lastScanTime) >= 60 {
            scanInstalledGames()
        }

        let detected = detectRunningGame()

        if let prev = activeGame, (detected == nil || detected?.title != prev.title) {
            let endDt = Date()
            let sessionAvgCpu = lastSessionSamples > 0 ? ((cpuAccum / Double(lastSessionSamples)) * 10).rounded() / 10 : cpuSample
            let payload: [String: Any] = [
                "rig": rigSpecs,
                "rig_name": rigName,
                "game": ["title": prev.title, "storefront": prev.storefront, "developer": prev.title, "genre": "Action"],
                "player_name": userName,
                "start_time": Self.fmtTimestamp(prev.startedAt),
                "end_time": Self.fmtTimestamp(endDt),
                "avg_fps": 0.0,
                "avg_cpu": sessionAvgCpu,
                "avg_gpu": 0.0,
                "peak_vram": peakMemMb,
                "driver_version": (rigSpecs["driver_version"] as? String) ?? "macOS",
                "game_version": "1.0",
                "graphics_preset": "High"
            ]
            if !agentKey.isEmpty,
               let res = await api.request(method: "POST", path: "/api/agent/session", body: payload),
               (res["ok"] as? Bool) == true {
                // saved
            } else {
                var q = loadPendingSessions()
                q.append(payload)
                savePendingSessions(q)
            }
            lastSessionSamples = 0
            cpuAccum = 0
            avgCpu = 0
            peakMemMb = 0
            elapsedSec = 0
        }

        activeGame = detected
        isPlaying = (detected != nil)

        if let g = detected {
            lastSessionSamples += 1
            cpuAccum += cpuSample
            avgCpu = ((cpuAccum / Double(lastSessionSamples)) * 10).rounded() / 10
            let rss = sampleProcessRssMb(pid: g.pid)
            peakMemMb = max(peakMemMb, rss)
            elapsedSec = max(0, Int(Date().timeIntervalSince(g.startedAt)))

            overlay.update(
                title: "[REC] \(g.title)",
                stats: String(format: "CPU %.0f%% | RAM %d MB", cpuSample, peakMemMb),
                sub: "\(elapsedSec / 60)m \(elapsedSec % 60)s • \(rigName)",
                playing: true
            )

            if !agentKey.isEmpty {
                _ = await api.request(method: "POST", path: "/api/agent/heartbeat", body: [
                    "specs": rigSpecs,
                    "rig_name": rigName,
                    "active_session": [
                        "game": ["title": g.title, "storefront": g.storefront, "developer": g.title, "genre": "Action"],
                        "start_time": Self.fmtTimestamp(g.startedAt),
                        "end_time": Self.fmtTimestamp(Date()),
                        "open_now": lastSessionSamples == 1,
                        "live_fps": 0.0,
                        "avg_fps": 0.0,
                        "live_cpu": cpuSample,
                        "avg_cpu": avgCpu,
                        "live_gpu": 0.0,
                        "avg_gpu": 0.0,
                        "peak_vram": peakMemMb,
                        "elapsed_sec": elapsedSec
                    ]
                ])
            }
        } else {
            overlay.update(
                title: "GameVault Standby",
                stats: String(format: "CPU %.0f%% | %@", cpuSample, cloudOnline ? "Cloud Ready" : "Offline"),
                sub: "Drag to move • \(rigName)",
                playing: false
            )

            if !agentKey.isEmpty {
                _ = await api.request(method: "POST", path: "/api/agent/heartbeat", body: [
                    "specs": rigSpecs, "rig_name": rigName, "active_session": NSNull()
                ])
            }
        }

        if !agentKey.isEmpty && Date().timeIntervalSince(lastOverviewFetch) >= 6 {
            await refreshNow()
        }
        if Date().timeIntervalSince(lastUpdateCheck) >= 300 {
            await checkForUpdates(manual: false)
        }
    }
}
