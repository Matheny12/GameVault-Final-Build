import SwiftUI

enum GvTab: String, CaseIterable, Identifiable {
    case dashboard = "Dashboard"
    case live = "Live Monitor"
    case library = "Library & Games"
    case sessions = "Sessions & Perf"
    case stats = "Player Stats"
    case catalog = "Catalog"
    case friends = "Friends & Peers"
    case account = "Account & PCs"
    case admin = "Admin"

    var id: String { rawValue }
}

enum GvActiveSheet: Identifiable {
    case signIn
    case addLibrary
    case editLibrary([String: Any])
    case logSession
    case addStat
    case lookupStat
    case addWatcher
    case addCatalog(String)
    case searchAccounts
    case addFriend
    case addPeer
    case editProfile
    case changePassword
    case addRig
    case addIdentity
    case addRule
    case connectBank

    var id: String {
        switch self {
        case .signIn: return "signIn"
        case .addLibrary: return "addLibrary"
        case .editLibrary(let d): return "editLib_\(d["entry_id"] as? Int ?? 0)"
        case .logSession: return "logSession"
        case .addStat: return "addStat"
        case .lookupStat: return "lookupStat"
        case .addWatcher: return "addWatcher"
        case .addCatalog(let s): return "addCat_\(s)"
        case .searchAccounts: return "searchAccounts"
        case .addFriend: return "addFriend"
        case .addPeer: return "addPeer"
        case .editProfile: return "editProfile"
        case .changePassword: return "changePassword"
        case .addRig: return "addRig"
        case .addIdentity: return "addIdentity"
        case .addRule: return "addRule"
        case .connectBank: return "connectBank"
        }
    }
}

struct ContentView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @State private var selectedTab: GvTab = .live
    @State private var activeSheet: GvActiveSheet?
    @State private var libSearch = ""
    @State private var libStatus = "All"
    @State private var catSection = "Games"
    @State private var catSearch = ""
    @State private var adminSearch = ""
    @State private var friendSearch = ""

    var body: some View {
        VStack(spacing: 0) {
            topBar
            tabStrip
            Divider().background(GvTheme.line)
            if !engine.statusMessage.isEmpty {
                HStack {
                    Text(engine.statusMessage).font(.caption).foregroundColor(GvTheme.accent)
                    Spacer()
                    Button("Dismiss") { engine.statusMessage = "" }.buttonStyle(.plain).font(.caption).foregroundColor(GvTheme.muted)
                }
                .padding(.horizontal, 14).padding(.vertical, 6).background(GvTheme.card2)
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    switch selectedTab {
                    case .dashboard: dashboardView
                    case .live: liveView
                    case .library: libraryView
                    case .sessions: sessionsView
                    case .stats: statsView
                    case .catalog: catalogView
                    case .friends: friendsView
                    case .account: accountView
                    case .admin: adminView
                    }
                }
                .padding(14)
            }
            .background(GvTheme.bg)
        }
        .background(GvTheme.bg)
        .onAppear {
            if engine.agentKey.isEmpty { activeSheet = .signIn }
        }
        .sheet(item: $activeSheet) { sheet in
            sheetBody(for: sheet).environmentObject(engine)
        }
    }

    private var topBar: some View {
        VStack(spacing: 8) {
            HStack {
                Text("GameVault Desktop Companion")
                    .font(.system(size: 16, weight: .bold))
                    .foregroundColor(.white)
                Text(engine.cloudOnline ? (engine.isPlaying ? "[REC] Recording Live" : "[OK] Cloud Synced 24/7") : "[OFFLINE]")
                    .font(.system(size: 12, weight: .bold))
                    .foregroundColor(engine.cloudOnline ? (engine.isPlaying ? GvTheme.accent : GvTheme.green) : GvTheme.red)
                Spacer()
                if engine.isAdmin {
                    Text("ADMIN")
                        .font(.system(size: 10, weight: .bold))
                        .padding(.horizontal, 6).padding(.vertical, 2)
                        .background(Color.orange).foregroundColor(.black).cornerRadius(4)
                }
                if engine.hasFounderPass {
                    Text("FOUNDER")
                        .font(.system(size: 10, weight: .bold))
                        .padding(.horizontal, 6).padding(.vertical, 2)
                        .background(GvTheme.accent).foregroundColor(.white).cornerRadius(4)
                }
                Text("\(engine.userName) • \(engine.lastSyncText)")
                    .font(.system(size: 11))
                    .foregroundColor(GvTheme.muted)
            }
            HStack(spacing: 8) {
                Text("Tracked PC:")
                    .font(.system(size: 12, weight: .bold))
                    .foregroundColor(GvTheme.muted)
                let knownRigs = ((engine.overview["monitor"] as? [String: Any])?["known_rigs"] as? [[String: Any]] ?? [])
                    .compactMap { $0["rig_name"] as? String }
                    .filter { !$0.isEmpty }
                let choices = ["Auto (Active / Latest PC)"] + knownRigs
                Picker("", selection: Binding(
                    get: { choices.contains(engine.selectedRig) ? engine.selectedRig : choices[0] },
                    set: { engine.selectTrackedRig($0) }
                )) {
                    ForEach(choices, id: \.self) { Text($0).tag($0) }
                }
                .labelsHidden()
                .frame(width: 210)
                Button(engine.overlayVisible ? "Hide FPS Overlay" : "Mini FPS Overlay") { engine.toggleOverlay() }
                    .buttonStyle(GvButtonStyle(primary: true))
                Button("Scan Games") { engine.scanInstalledGames() }.buttonStyle(GvButtonStyle())
                Button("Sync Now") { Task { await engine.refreshNow() } }.buttonStyle(GvButtonStyle())
                Button("Open Web App") {
                    if let url = URL(string: engine.serverUrl) { NSWorkspace.shared.open(url) }
                }.buttonStyle(GvButtonStyle())
                Button("Check Updates") { Task { await engine.checkForUpdates(manual: true) } }.buttonStyle(GvButtonStyle())
                Button("Switch Account") { activeSheet = .signIn }.buttonStyle(GvButtonStyle())
                Spacer()
            }
        }
        .padding(12)
        .background(GvTheme.card)
    }

    private var tabStrip: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 6) {
                ForEach(GvTab.allCases.filter { $0 != .admin || engine.isAdmin }) { tab in
                    Button(tab.rawValue) { selectedTab = tab }
                        .buttonStyle(GvButtonStyle(primary: selectedTab == tab))
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
        }
        .background(GvTheme.card2)
    }

    private var dashboardView: some View {
        let dash = engine.overview["dashboard"] as? [String: Any] ?? [:]
        let genres = dash["genres"] as? [[String: Any]] ?? []
        let topGames = dash["top_games"] as? [[String: Any]] ?? []

        return VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 10) {
                GvKpiCard(title: "Total Titles", value: "\(dash["total_entries"] as? Int ?? 0)", highlight: true)
                GvKpiCard(title: "Completion Rate", value: String(format: "%.1f%%", dash["completion_rate"] as? Double ?? 0))
                GvKpiCard(title: "Avg Rating", value: (dash["avg_rating"] as? Double).map { String(format: "%.1f", $0) } ?? "-")
                GvKpiCard(title: "Total Hours", value: String(format: "%.1f h", dash["total_hours"] as? Double ?? 0))
                GvKpiCard(title: "Longest Played", value: String(format: "%.1f h", dash["longest_played"] as? Double ?? 0))
            }
            HStack(alignment: .top, spacing: 12) {
                GvCard {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("Playtime by Primary Genre").font(.headline).foregroundColor(.white)
                        ForEach(Array(genres.enumerated()), id: \.offset) { _, g in
                            HStack {
                                Text(g["name"] as? String ?? "").foregroundColor(GvTheme.text)
                                Spacer()
                                Text("\(g["games"] as? Int ?? 0) titles • \(String(format: "%.1f h", g["hours"] as? Double ?? 0))")
                                    .foregroundColor(GvTheme.muted)
                            }.font(.system(size: 12))
                        }
                    }
                }
                GvCard {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("Most Played Games").font(.headline).foregroundColor(.white)
                        ForEach(Array(topGames.enumerated()), id: \.offset) { _, t in
                            HStack {
                                Text(t["title"] as? String ?? "").foregroundColor(GvTheme.text)
                                Spacer()
                                Text("\(t["status"] as? String ?? "") • \(String(format: "%.1f h", t["hours_played"] as? Double ?? 0))")
                                    .foregroundColor(GvTheme.muted)
                            }.font(.system(size: 12))
                        }
                    }
                }
            }
        }
    }

    private var liveView: some View {
        let mon = engine.overview["monitor"] as? [String: Any] ?? [:]
        let sp = mon["pc_specs"] as? [String: Any] ?? engine.rigSpecs
        let devices = mon["known_rigs"] as? [[String: Any]] ?? []
        let remoteActive = mon["active_session"] as? [String: Any]
        let liveStats = remoteActive?["in_game_stats"] as? [[String: Any]] ?? []

        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                VStack(alignment: .leading, spacing: 6) {
                    Text(engine.isPlaying ? "[REC] Tracking Active Session" : "[READY] Standby • Menu Bar Agent Active")
                        .font(.system(size: 12, weight: .bold))
                        .foregroundColor(engine.isPlaying ? GvTheme.green : GvTheme.accent)
                    Text(engine.activeGame?.title ?? "Ready on \(engine.rigName)")
                        .font(.system(size: 22, weight: .bold)).foregroundColor(.white)
                    Text("Closing this window keeps GameVault running in your Mac menu bar alongside games.")
                        .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                }.frame(maxWidth: .infinity, alignment: .leading)
            }
            HStack(spacing: 10) {
                GvKpiCard(title: "Live / Avg FPS", value: engine.isPlaying ? "Tracking" : "Idle", highlight: true)
                GvKpiCard(title: "Live / Avg CPU", value: engine.isPlaying ? String(format: "%.0f%% / %.0f%%", engine.liveCpu, engine.avgCpu) : String(format: "%.0f%%", engine.liveCpu))
                GvKpiCard(title: "Peak Memory", value: "\(engine.peakMemMb) MB")
                GvKpiCard(title: "Elapsed | Status", value: engine.isPlaying ? "\(engine.elapsedSec / 60)m \(engine.elapsedSec % 60)s" : (engine.cloudOnline ? "Cloud Ready" : "Offline"))
                GvKpiCard(title: "Queue / Auto-Start", value: "\(engine.pendingQueueCount) • \(engine.launchAtLogin ? "On" : "Off")")
            }
            HStack(alignment: .top, spacing: 12) {
                GvCard {
                    VStack(alignment: .leading, spacing: 6) {
                        Text("Tracked PC Hardware & Readiness").font(.headline).foregroundColor(.white)
                        Text("Rig: \(sp["rig_name"] as? String ?? engine.rigName)\nCPU: \(sp["cpu_model"] as? String ?? "-")\nGPU: \(sp["gpu_model"] as? String ?? "-")\nOS: \(sp["driver_version"] as? String ?? "-")\nRAM: \(sp["ram_gb"] as? Int ?? 0) GB")
                            .font(.system(size: 12)).foregroundColor(GvTheme.text)
                        Divider().background(GvTheme.line)
                        Text(engine.cloudOnline ? "✓ Cloud Synced • \(engine.installedGames.count) games scanned" : "⚠ Offline • Buffering locally")
                            .font(.system(size: 12, weight: .semibold)).foregroundColor(engine.cloudOnline ? GvTheme.green : GvTheme.red)
                    }
                }
                GvCard {
                    VStack(alignment: .leading, spacing: 6) {
                        Text("Live Telemetry & In-Game Stats (\(liveStats.count))").font(.headline).foregroundColor(.white)
                        if liveStats.isEmpty {
                            Text("No live in-game stats reported yet.").font(.caption).foregroundColor(GvTheme.muted)
                        } else {
                            ForEach(Array(liveStats.enumerated()), id: \.offset) { _, st in
                                HStack {
                                    Text(st["stat_label"] as? String ?? "").foregroundColor(.white)
                                    Spacer()
                                    Text("\(st["stat_value"] as? String ?? "") \(st["stat_unit"] as? String ?? "")").foregroundColor(GvTheme.accent)
                                }.font(.system(size: 12))
                                Divider().background(GvTheme.line)
                            }
                        }
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Connected Devices & Multi-PC Status (\(devices.count))").font(.headline).foregroundColor(.white)
                    if devices.isEmpty {
                        Text("No other devices connected yet.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(devices.enumerated()), id: \.offset) { _, d in
                            let playing = (d["playing"] as? Bool) ?? false
                            let online = (d["online"] as? Bool) ?? false
                            HStack {
                                Text(d["rig_name"] as? String ?? "").foregroundColor(.white).fontWeight(.semibold)
                                Spacer()
                                Text(playing ? "PLAYING: \(d["active_title"] as? String ?? "")" : (online ? "Online" : "Standby"))
                                    .font(.system(size: 12)).foregroundColor(playing ? GvTheme.green : GvTheme.muted)
                            }
                            Divider().background(GvTheme.line)
                        }
                    }
                }
            }
        }
    }

    private var libraryView: some View {
        let lib = (engine.overview["library"] as? [[String: Any]] ?? []).filter { item in
            let title = (item["title"] as? String ?? "").lowercased()
            let st = item["status"] as? String ?? ""
            return (libSearch.isEmpty || title.contains(libSearch.lowercased())) && (libStatus == "All" || st == libStatus)
        }

        return VStack(alignment: .leading, spacing: 10) {
            HStack {
                TextField("Filter library...", text: $libSearch).textFieldStyle(.roundedBorder).frame(width: 200)
                Picker("Status", selection: $libStatus) {
                    ForEach(["All", "Playing", "Backlog", "Completed", "Dropped"], id: \.self) { Text($0) }
                }.frame(width: 170)
                Button("+ Add to Library") { activeSheet = .addLibrary }.buttonStyle(GvButtonStyle(primary: true))
                Spacer()
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Cloud Library (\(lib.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(lib.enumerated()), id: \.offset) { _, row in
                        let eid = row["entry_id"] as? Int ?? 0
                        HStack {
                            Text(row["title"] as? String ?? "").foregroundColor(.white).fontWeight(.semibold)
                            Spacer()
                            Text("\(row["status"] as? String ?? "") • \(row["storefront"] as? String ?? "") • \(String(format: "%.1f h", row["hours_played"] as? Double ?? 0))")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            Button("Edit") { activeSheet = .editLibrary(row) }.buttonStyle(GvButtonStyle())
                            Button("Remove") {
                                Task { _ = await engine.postAction("/api/agent/library/\(eid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Installed Mac Games Detected (\(engine.installedGames.count))").font(.headline).foregroundColor(.white)
                    if engine.installedGames.isEmpty {
                        Text("Click Scan Games to detect Steam, Minecraft, and /Applications games.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(engine.installedGames.enumerated()), id: \.offset) { _, g in
                            HStack {
                                Text(g["title"] as? String ?? "").foregroundColor(.white).fontWeight(.semibold)
                                Spacer()
                                Text("\(g["storefront"] as? String ?? "") • \(g["exe_name"] as? String ?? "")")
                                    .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            }
                            Divider().background(GvTheme.line)
                        }
                    }
                }
            }
        }
    }

    private var sessionsView: some View {
        let sessions = engine.overview["recent_sessions"] as? [[String: Any]] ?? []
        let perf = engine.overview["performance"] as? [[String: Any]] ?? []

        return VStack(alignment: .leading, spacing: 12) {
            HStack {
                Button("+ Log Manual Session") { activeSheet = .logSession }.buttonStyle(GvButtonStyle(primary: true))
                Spacer()
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Recent Play Sessions").font(.headline).foregroundColor(.white)
                    ForEach(Array(sessions.enumerated()), id: \.offset) { _, s in
                        let eid = s["entry_id"] as? Int ?? 0
                        let snum = s["session_num"] as? Int ?? 0
                        HStack {
                            Text(s["title"] as? String ?? "").foregroundColor(.white)
                            Spacer()
                            Text("\(s["start_time"] as? String ?? "") • \(s["minutes"] as? Int ?? 0)m • \(String(format: "%.0f", s["avg_fps"] as? Double ?? 0)) FPS • \(s["rig_name"] as? String ?? "")")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            Button("Delete") {
                                Task { _ = await engine.postAction("/api/agent/sessions/\(eid)/\(snum)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Per-Rig Performance & Bottleneck Analysis").font(.headline).foregroundColor(.white)
                    ForEach(Array(perf.enumerated()), id: \.offset) { _, p in
                        HStack {
                            Text("\(p["rig_name"] as? String ?? "") — \(p["title"] as? String ?? "")").foregroundColor(.white)
                            Spacer()
                            Text("\(p["verdict"] as? String ?? "") • \(String(format: "%.1f", p["fps"] as? Double ?? 0)) FPS")
                                .font(.system(size: 12)).foregroundColor(GvTheme.green)
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var statsView: some View {
        let stats = engine.overview["game_stats"] as? [[String: Any]] ?? []
        let watchers = engine.overview["watchers"] as? [[String: Any]] ?? []
        return VStack(alignment: .leading, spacing: 12) {
            HStack {
                Button("+ Add Stat") { activeSheet = .addStat }.buttonStyle(GvButtonStyle(primary: true))
                Button("Online API Lookup") { activeSheet = .lookupStat }.buttonStyle(GvButtonStyle())
                Button("+ Add Watcher") { activeSheet = .addWatcher }.buttonStyle(GvButtonStyle())
                Spacer()
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Player Stats (\(stats.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(stats.enumerated()), id: \.offset) { _, st in
                        let sid = st["stat_id"] as? Int ?? 0
                        HStack {
                            Text("\(st["game_title"] as? String ?? "") — \(st["stat_label"] as? String ?? "")").foregroundColor(.white)
                            Spacer()
                            Text("\(st["stat_value"] as? String ?? "") \(st["stat_unit"] as? String ?? "")").foregroundColor(GvTheme.accent)
                            Button("Delete") {
                                Task { _ = await engine.postAction("/api/agent/stats/\(sid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }.font(.system(size: 12))
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Automated Stat Watchers (\(watchers.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(watchers.enumerated()), id: \.offset) { _, w in
                        let wid = w["watcher_id"] as? Int ?? 0
                        HStack {
                            Text("\(w["game_title"] as? String ?? "*") — \(w["stat_label"] as? String ?? "") (\(w["source_type"] as? String ?? ""))").foregroundColor(.white)
                            Spacer()
                            Button("Delete") {
                                Task { _ = await engine.postAction("/api/agent/stats/watcher/\(wid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }.font(.system(size: 12))
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var catalogView: some View {
        let cat = engine.overview["catalog"] as? [String: Any] ?? [:]
        let raw = cat[catSection.lowercased()] as? [[String: Any]] ?? []
        let items = raw.filter { it in
            let nm = ((it["title"] as? String) ?? (it["name"] as? String) ?? "").lowercased()
            return catSearch.isEmpty || nm.contains(catSearch.lowercased())
        }

        return VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("Section:")
                    .font(.system(size: 12, weight: .bold))
                    .foregroundColor(GvTheme.muted)
                    .lineLimit(1)
                    .fixedSize()
                Picker("", selection: $catSection) {
                    ForEach(["Games", "Developers", "Genres", "Platforms"], id: \.self) { Text($0) }
                }.pickerStyle(.segmented).labelsHidden().frame(width: 360)
                TextField("Search...", text: $catSearch).textFieldStyle(.roundedBorder).frame(width: 180)
                Button("+ Add \(catSection.dropLast())") { activeSheet = .addCatalog(catSection) }.buttonStyle(GvButtonStyle(primary: true))
                Spacer()
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("\(catSection) (\(items.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(items.prefix(60).enumerated()), id: \.offset) { _, it in
                        HStack {
                            Text((it["title"] as? String) ?? (it["name"] as? String) ?? "").foregroundColor(.white)
                            Spacer()
                            Text((it["developer"] as? String) ?? (it["platform_type"] as? String) ?? (it["country"] as? String) ?? "")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            Button("Delete") {
                                Task {
                                    if catSection == "Games" {
                                        _ = await engine.postAction("/api/agent/catalog/game/\(it["game_id"] as? Int ?? 0)/delete", body: [:])
                                    } else {
                                        let pk = catSection == "Developers" ? "dev_id" : (catSection == "Genres" ? "genre_id" : "platform_id")
                                        _ = await engine.postAction("/api/agent/catalog/\(catSection.lowercased())/\(it[pk] as? Int ?? 0)/delete", body: [:])
                                    }
                                }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var friendsView: some View {
        let q = friendSearch.lowercased()
        let friends = (engine.overview["friends"] as? [[String: Any]] ?? []).filter { f in
            let nm = "\(f["first_name"] as? String ?? "") \(f["last_name"] as? String ?? "") \(f["handles"] as? String ?? "")".lowercased()
            return q.isEmpty || nm.contains(q)
        }
        let peers = (engine.overview["peers"] as? [[String: Any]] ?? []).filter { p in
            let nm = "\(p["peer_name"] as? String ?? "") \(p["game_title"] as? String ?? "")".lowercased()
            return q.isEmpty || nm.contains(q)
        }
        return VStack(alignment: .leading, spacing: 12) {
            HStack {
                TextField("Search friends, handles, or peers...", text: $friendSearch).textFieldStyle(.roundedBorder).frame(width: 240)
                Button("Search Accounts") { activeSheet = .searchAccounts }.buttonStyle(GvButtonStyle(primary: true))
                Button("+ Add Friend") { activeSheet = .addFriend }.buttonStyle(GvButtonStyle())
                Button("+ Tag Teammate") { activeSheet = .addPeer }.buttonStyle(GvButtonStyle())
                Spacer()
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Friends (\(friends.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(friends.enumerated()), id: \.offset) { _, f in
                        let fid = f["user_id"] as? Int ?? 0
                        HStack {
                            Text("\(f["first_name"] as? String ?? "") \(f["last_name"] as? String ?? "")").foregroundColor(.white)
                            Spacer()
                            Text("\(f["status"] as? String ?? "") • \(f["entries_count"] as? Int ?? 0) games • \(String(format: "%.1f h", f["hours_total"] as? Double ?? 0))")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            if (f["direction"] as? String) == "incoming" {
                                Button("Accept") {
                                    Task { _ = await engine.postAction("/api/agent/friends/add", body: ["friend_user_id": fid]) }
                                }.buttonStyle(GvButtonStyle(primary: true))
                            }
                            Button("Remove") {
                                Task { _ = await engine.postAction("/api/agent/friends/remove/\(fid)", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Detected Session Peers (\(peers.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(peers.enumerated()), id: \.offset) { _, p in
                        let pid = p["peer_id"] as? Int ?? 0
                        HStack {
                            Text(p["peer_name"] as? String ?? "").foregroundColor(.white)
                            Spacer()
                            Text("\(p["game_title"] as? String ?? "") • \(p["peer_source"] as? String ?? "")")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            Button("Remove") {
                                Task { _ = await engine.postAction("/api/agent/friends/peer/\(pid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var accountView: some View {
        let rigs = engine.overview["rigs"] as? [[String: Any]] ?? []
        let identities = engine.overview["identities"] as? [[String: Any]] ?? []
        let rules = (engine.overview["monitor"] as? [String: Any])?["custom_rules"] as? [[String: Any]] ?? []
        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Account & Mac Background Agent").font(.headline).foregroundColor(.white)
                        Text("Server: \(engine.serverUrl) • \(engine.userName) • Plan: \(engine.hasFounderPass ? "Founder's Pass" : "Free")")
                            .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                    }
                    Spacer()
                    Button("Edit Profile") { activeSheet = .editProfile }.buttonStyle(GvButtonStyle())
                    Button("Change Password") { activeSheet = .changePassword }.buttonStyle(GvButtonStyle())
                    Button("Check Updates") { Task { await engine.checkForUpdates(manual: true) } }.buttonStyle(GvButtonStyle())
                    Button("Download Updates") { engine.openUpdatesPage() }.buttonStyle(GvButtonStyle(primary: true))
                    if !engine.hasFounderPass {
                        Button("Buy Founder's Pass") { Task { await engine.buyFounderPass() } }.buttonStyle(GvButtonStyle(primary: true))
                    }
                    Toggle("Start at Login", isOn: Binding(get: { engine.launchAtLogin }, set: { engine.toggleLoginItem($0) })).foregroundColor(.white)
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Text("Hardware Rigs (\(rigs.count))").font(.headline).foregroundColor(.white)
                        Spacer()
                        Button("+ Add Rig") { activeSheet = .addRig }.buttonStyle(GvButtonStyle(primary: true))
                    }
                    ForEach(Array(rigs.enumerated()), id: \.offset) { _, r in
                        let rid = r["rig_id"] as? Int ?? 0
                        HStack {
                            Text(r["rig_name"] as? String ?? "").foregroundColor(.white).fontWeight(.semibold)
                            Spacer()
                            Text("\(r["cpu_model"] as? String ?? "") • \(r["gpu_model"] as? String ?? "") • \(r["ram_gb"] as? Int ?? 0) GB")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                            Button("Delete") {
                                Task { _ = await engine.postAction("/api/agent/account/rig/\(rid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Text("Player Identities (\(identities.count))").font(.headline).foregroundColor(.white)
                        Spacer()
                        Button("+ Link Handle") { activeSheet = .addIdentity }.buttonStyle(GvButtonStyle(primary: true))
                    }
                    ForEach(Array(identities.enumerated()), id: \.offset) { _, idd in
                        let iid = idd["identity_id"] as? Int ?? 0
                        HStack {
                            Text("\(idd["platform_name"] as? String ?? "") — \(idd["player_name"] as? String ?? "")").foregroundColor(.white)
                            Spacer()
                            Button("Remove") {
                                Task { _ = await engine.postAction("/api/agent/account/identity/\(iid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Text("Custom Process Rules (\(rules.count))").font(.headline).foregroundColor(.white)
                        Spacer()
                        Button("+ Add Rule") { activeSheet = .addRule }.buttonStyle(GvButtonStyle(primary: true))
                    }
                    ForEach(Array(rules.enumerated()), id: \.offset) { _, rr in
                        let rid = rr["id"] as? String ?? ""
                        HStack {
                            Text("\(rr["exe"] as? String ?? "") → \(rr["title"] as? String ?? "")").foregroundColor(.white)
                            Spacer()
                            Button("Delete") {
                                Task { _ = await engine.postAction("/api/agent/rules/\(rid)/delete", body: [:]) }
                            }.buttonStyle(GvButtonStyle())
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                let logins = engine.overview["logins"] as? [[String: Any]] ?? []
                VStack(alignment: .leading, spacing: 8) {
                    Text("Login History (\(logins.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(logins.enumerated()), id: \.offset) { _, lg in
                        HStack {
                            Text(lg["logged_in_at"] as? String ?? "").foregroundColor(.white)
                            Spacer()
                            Text("\(lg["rig_name"] as? String ?? "") • \((lg["is_active"] as? Bool) == true ? "Active" : "Ended")")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var adminView: some View {
        let q = adminSearch.lowercased()
        let users = (engine.overview["admin_users"] as? [[String: Any]] ?? []).filter { u in
            let txt = "#\(u["user_id"] as? Int ?? 0) \(u["first_name"] as? String ?? "") \(u["last_name"] as? String ?? "") \(u["email"] as? String ?? "")".lowercased()
            return q.isEmpty || txt.contains(q)
        }
        let ab = engine.overview["admin_billing"] as? [String: Any] ?? [:]
        let bk = ab["my_method"] as? [String: Any]
        let bankStr = bk != nil ? "\(bk?["institution_name"] as? String ?? "Method") (•••• \(bk?["last4"] as? String ?? ""))" : "No payout method"

        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Founder's Pass Revenue (50/50 Split: Tyler & Tejas)").font(.headline).foregroundColor(.white)
                        Text("Sales: \(ab["sales_count"] as? Int ?? 0) • Gross: $\(String(format: "%.2f", ab["gross_dollars"] as? Double ?? 0)) • Tyler 50%: $\(String(format: "%.2f", ab["tyler_avail_dollars"] as? Double ?? 0)) • Tejas 50%: $\(String(format: "%.2f", ab["tejas_avail_dollars"] as? Double ?? 0)) • Method: \(bankStr)")
                            .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                    }
                    Spacer()
                    if (ab["is_revenue_owner"] as? Bool) == true {
                        Button("Connect Bank / Debit") { activeSheet = .connectBank }.buttonStyle(GvButtonStyle())
                        Button("Pull My 50% Share") {
                            Task { _ = await engine.postAction("/api/agent/admin/payout", body: [:]) }
                        }.buttonStyle(GvButtonStyle(primary: true))
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 10) {
                    HStack {
                        Text("Admin Console — Users & Founder's Pass (\(users.count))").font(.headline).foregroundColor(.white)
                        Spacer()
                        TextField("Search account name, email, or #ID...", text: $adminSearch).textFieldStyle(.roundedBorder).frame(width: 260)
                    }
                    ForEach(Array(users.enumerated()), id: \.offset) { _, u in
                        let uid = u["user_id"] as? Int ?? 0
                        let isAdm = (u["is_admin"] as? Bool) ?? false
                        let isFnd = (u["has_founder_pass"] as? Bool) ?? false
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text("#\(uid) \(u["first_name"] as? String ?? "") \(u["last_name"] as? String ?? "")").foregroundColor(.white).fontWeight(.semibold)
                                Text("\(u["email"] as? String ?? "") • Rigs: \(u["rigs"] as? Int ?? 0) • Games: \(u["entries"] as? Int ?? 0)").font(.system(size: 11)).foregroundColor(GvTheme.muted)
                            }
                            Spacer()
                            let fullName = "\(u["first_name"] as? String ?? "") \(u["last_name"] as? String ?? "")".trimmingCharacters(in: .whitespaces).lowercased()
                            if uid == 1 || fullName == "tyler matheny" {
                                Text("Protected Owner").font(.system(size: 11, weight: .bold)).foregroundColor(.orange)
                            } else {
                                Button(isFnd ? "Revoke Founder Pass" : "Give Founder Pass") {
                                    Task { _ = await engine.postAction("/api/agent/admin/user/\(uid)/entitlement", body: ["field": "has_founder_pass"]) }
                                }.buttonStyle(GvButtonStyle(primary: !isFnd))
                                Button(isAdm ? "Revoke Admin" : "Make Admin") {
                                    Task { _ = await engine.postAction("/api/agent/admin/user/\(uid)/entitlement", body: ["field": "is_admin"]) }
                                }.buttonStyle(GvButtonStyle())
                            }
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    @ViewBuilder
    private func sheetBody(for sheet: GvActiveSheet) -> some View {
        switch sheet {
        case .signIn:
            SignInSheet(activeSheet: $activeSheet)
        case .addLibrary:
            GenericFormSheet(title: "Add Game to Library", fields: [
                ("game_id", "Game ID (from Catalog)", ""),
                ("platform_id", "Platform ID (1=PC)", "1"),
                ("storefront", "Storefront", "Steam"),
                ("status", "Status (Backlog/Playing/Completed)", "Backlog")
            ]) { v in
                await engine.postAction("/api/agent/library/add", body: [
                    "game_id": Int(v["game_id"] ?? "0") ?? 0,
                    "platform_id": Int(v["platform_id"] ?? "1") ?? 1,
                    "ownership_fmt": "Digital",
                    "storefront": v["storefront"] ?? "Steam",
                    "status": v["status"] ?? "Backlog"
                ])
            }
        case .editLibrary(let item):
            GenericFormSheet(title: "Edit \(item["title"] as? String ?? "Entry")", fields: [
                ("status", "Status (Backlog/Playing/Completed/Dropped)", item["status"] as? String ?? "Backlog"),
                ("rating", "Rating (1-10, blank to clear)", (item["rating"] as? Int).map { "\($0)" } ?? "")
            ]) { v in
                await engine.postAction("/api/agent/library/\(item["entry_id"] as? Int ?? 0)/edit", body: [
                    "status": v["status"] ?? "Backlog", "rating": v["rating"] ?? ""
                ])
            }
        case .logSession:
            GenericFormSheet(title: "Log Manual Play Session", fields: [
                ("entry_id", "PC Library Entry ID", ""),
                ("rig_id", "Rig ID", ""),
                ("start_time", "Start (YYYY-MM-DDTHH:MM)", ""),
                ("end_time", "End (YYYY-MM-DDTHH:MM)", ""),
                ("avg_fps", "Avg FPS", "60"),
                ("graphics_preset", "Preset (Low/Medium/High/Ultra)", "High")
            ]) { v in
                await engine.postAction("/api/agent/sessions/new", body: [
                    "entry_id": Int(v["entry_id"] ?? "0") ?? 0,
                    "rig_id": Int(v["rig_id"] ?? "0") ?? 0,
                    "start_time": v["start_time"] ?? "",
                    "end_time": v["end_time"] ?? "",
                    "avg_fps": Double(v["avg_fps"] ?? "60") ?? 60,
                    "graphics_preset": v["graphics_preset"] ?? "High"
                ])
            }
        case .addStat:
            GenericFormSheet(title: "Add Custom Stat", fields: [
                ("entry_id", "Library Entry ID", ""),
                ("stat_label", "Stat Label", ""),
                ("stat_value", "Stat Value", ""),
                ("stat_unit", "Unit (optional)", ""),
                ("category", "Category", "Gameplay")
            ]) { v in
                await engine.postAction("/api/agent/stats/add", body: [
                    "entry_id": Int(v["entry_id"] ?? "0") ?? 0,
                    "stat_label": v["stat_label"] ?? "",
                    "stat_value": v["stat_value"] ?? "",
                    "stat_unit": v["stat_unit"] ?? "",
                    "category": v["category"] ?? "Gameplay"
                ])
            }
        case .lookupStat:
            GenericFormSheet(title: "Online API Lookup", fields: [
                ("player_name", "Player Handle", ""),
                ("service", "Service (auto/roblox/minecraft/osrs/chesscom/lichess)", "auto")
            ]) { v in
                await engine.postAction("/api/agent/stats/lookup", body: [
                    "player_name": v["player_name"] ?? "", "service": v["service"] ?? "auto", "save": true
                ])
            }
        case .addWatcher:
            GenericFormSheet(title: "Add Stat Watcher", fields: [
                ("game_title", "Game Title (or *)", "*"),
                ("stat_label", "Stat Label", ""),
                ("source_type", "Type (file_regex/json_path/ini_key/http_json)", "json_path"),
                ("source_target", "File Path / URL", ""),
                ("extractor", "Extractor", "")
            ]) { v in
                await engine.postAction("/api/agent/stats/watcher/save", body: v)
            }
        case .addCatalog(let sec):
            GenericFormSheet(title: "Add \(sec.dropLast())", fields: sec == "Games" ? [
                ("title", "Title", ""),
                ("release_year", "Release Year", "2026"),
                ("est_hours", "Est. Hours", "20"),
                ("dev_id", "Developer ID", "1"),
                ("primary_genre", "Primary Genre ID", "1")
            ] : [
                ("name", "Name", ""),
                ("extra", sec == "Platforms" ? "Type (PC/Console/Handheld/Mobile)" : "Country (optional)", sec == "Platforms" ? "PC" : "")
            ]) { v in
                if sec == "Games" {
                    return await engine.postAction("/api/agent/catalog/game/save", body: [
                        "title": v["title"] ?? "",
                        "release_year": Int(v["release_year"] ?? "2026") ?? 2026,
                        "est_hours": Double(v["est_hours"] ?? "20") ?? 20,
                        "game_type": "BASE",
                        "dev_id": Int(v["dev_id"] ?? "1") ?? 1,
                        "primary_genre": Int(v["primary_genre"] ?? "1") ?? 1
                    ])
                } else {
                    var body: [String: Any] = ["name": v["name"] ?? ""]
                    if sec == "Developers" { body["country"] = v["extra"] ?? "" }
                    if sec == "Platforms" { body["platform_type"] = v["extra"] ?? "PC" }
                    return await engine.postAction("/api/agent/catalog/\(sec.lowercased())/save", body: body)
                }
            }
        case .searchAccounts:
            SearchAccountsSheet(activeSheet: $activeSheet)
        case .addFriend:
            GenericFormSheet(title: "Add Friend", fields: [
                ("email_or_handle", "Friend Email, Name, or Handle", ""),
                ("nickname", "Nickname (optional)", "")
            ]) { v in
                await engine.postAction("/api/agent/friends/add", body: v)
            }
        case .addPeer:
            GenericFormSheet(title: "Tag Multiplayer Teammate", fields: [
                ("entry_id", "Library Entry ID", ""),
                ("peer_name", "Teammate Username", ""),
                ("peer_source", "Source", "Manual")
            ]) { v in
                await engine.postAction("/api/agent/friends/peer/add", body: [
                    "entry_id": Int(v["entry_id"] ?? "0") ?? 0,
                    "peer_name": v["peer_name"] ?? "",
                    "peer_source": v["peer_source"] ?? "Manual"
                ])
            }
        case .editProfile:
            let usr = engine.overview["user"] as? [String: Any] ?? [:]
            GenericFormSheet(title: "Edit Profile", fields: [
                ("first_name", "First Name", usr["first_name"] as? String ?? ""),
                ("last_name", "Last Name", usr["last_name"] as? String ?? ""),
                ("email", "Email", usr["email"] as? String ?? "")
            ]) { v in
                await engine.postAction("/api/agent/account/profile", body: v)
            }
        case .changePassword:
            GenericFormSheet(title: "Change Password", fields: [
                ("current_password", "Current Password", ""),
                ("new_password", "New Password (min 6 chars)", "")
            ]) { v in
                await engine.postAction("/api/agent/account/password", body: v)
            }
        case .addRig:
            GenericFormSheet(title: "Add Hardware Rig", fields: [
                ("rig_name", "Rig Name", ""),
                ("cpu_model", "CPU Model", ""),
                ("gpu_model", "GPU Model", ""),
                ("ram_gb", "RAM (GB)", "16")
            ]) { v in
                await engine.postAction("/api/agent/account/rig/save", body: [
                    "rig_name": v["rig_name"] ?? "",
                    "cpu_model": v["cpu_model"] ?? "",
                    "gpu_model": v["gpu_model"] ?? "",
                    "ram_gb": Int(v["ram_gb"] ?? "16") ?? 16,
                    "resolutions": ["1080p", "1440p"]
                ])
            }
        case .addIdentity:
            GenericFormSheet(title: "Link Player Handle", fields: [
                ("platform_name", "Platform (Steam/Roblox/etc.)", "Steam"),
                ("player_name", "Player Handle", ""),
                ("external_id", "External ID (optional)", "")
            ]) { v in
                await engine.postAction("/api/agent/account/identity/save", body: v)
            }
        case .addRule:
            GenericFormSheet(title: "Add Custom Process Rule", fields: [
                ("exe", "Executable Name", ""),
                ("window_match", "Window Match (optional)", ""),
                ("title", "Game Title", ""),
                ("genre", "Genre", "Action")
            ]) { v in
                await engine.postAction("/api/agent/rules/save", body: v)
            }
        case .connectBank:
            ConnectPayoutMethodSheet()
        }
    }
}

struct ConnectPayoutMethodSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Environment(\.dismiss) private var dismiss
    @State private var method = "bank_account"
    @State private var holder = ""
    @State private var inst = ""
    @State private var number = ""
    @State private var detail = ""
    @State private var cvv = ""
    @State private var errorMsg = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Connect Payout Method").font(.headline).foregroundColor(.white)
            Picker("Method", selection: $method) {
                Text("Bank Account").tag("bank_account")
                Text("Debit Card").tag("debit_card")
            }.pickerStyle(.segmented).labelsHidden()

            Text(method == "bank_account" ? "Account Holder Name" : "Card Holder Name").font(.caption).foregroundColor(GvTheme.muted)
            TextField("Holder Name", text: $holder).textFieldStyle(.roundedBorder)

            Text(method == "bank_account" ? "Bank Name" : "Card / Bank Name").font(.caption).foregroundColor(GvTheme.muted)
            TextField("Institution", text: $inst).textFieldStyle(.roundedBorder)

            if method == "bank_account" {
                Text("9-Digit Routing Number").font(.caption).foregroundColor(GvTheme.muted)
                TextField("Routing #", text: $detail).textFieldStyle(.roundedBorder)
                Text("Checking Account Number").font(.caption).foregroundColor(GvTheme.muted)
                SecureField("Account #", text: $number).textFieldStyle(.roundedBorder)
            } else {
                Text("Debit Card Number").font(.caption).foregroundColor(GvTheme.muted)
                SecureField("Card #", text: $number).textFieldStyle(.roundedBorder)
                HStack {
                    VStack(alignment: .leading) {
                        Text("Expiration (MM/YY)").font(.caption).foregroundColor(GvTheme.muted)
                        TextField("12/28", text: $detail).textFieldStyle(.roundedBorder)
                    }
                    VStack(alignment: .leading) {
                        Text("Security Code (CVV)").font(.caption).foregroundColor(GvTheme.muted)
                        SecureField("123", text: $cvv).textFieldStyle(.roundedBorder)
                    }
                }
            }
            if !errorMsg.isEmpty { Text(errorMsg).foregroundColor(GvTheme.red).font(.caption) }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.buttonStyle(GvButtonStyle())
                Button(method == "bank_account" ? "Connect Bank" : "Connect Debit Card") {
                    Task {
                        var body: [String: Any] = [
                            "method_type": method, "account_holder": holder,
                            "institution_name": inst, "account_or_card_number": number, "detail_hint": detail
                        ]
                        if method == "debit_card" { body["security_code"] = cvv }
                        let res = await engine.postAction("/api/agent/admin/bank/connect", body: body)
                        if res.0 { dismiss() } else { errorMsg = res.1 ?? "Failed." }
                    }
                }.buttonStyle(GvButtonStyle(primary: true))
            }
        }
        .padding(20)
        .frame(width: 440)
        .background(GvTheme.bg)
        .onAppear { holder = engine.userName }
    }
}

struct GenericFormSheet: View {
    @Environment(\.dismiss) private var dismiss
    let title: String
    let fields: [(String, String, String)]
    let onSubmit: ([String: String]) async -> (Bool, String?)
    @State private var values: [String: String] = [:]
    @State private var errorMsg = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(title).font(.headline).foregroundColor(.white)
            ForEach(fields, id: \.0) { key, label, _ in
                Text(label).font(.caption).foregroundColor(GvTheme.muted)
                TextField(label, text: Binding(
                    get: { values[key] ?? "" },
                    set: { values[key] = $0 }
                )).textFieldStyle(.roundedBorder)
            }
            if !errorMsg.isEmpty {
                Text(errorMsg).foregroundColor(GvTheme.red).font(.caption)
            }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.buttonStyle(GvButtonStyle())
                Button("Save") {
                    Task {
                        let res = await onSubmit(values)
                        if res.0 { dismiss() }
                        else { errorMsg = res.1 ?? "Failed." }
                    }
                }.buttonStyle(GvButtonStyle(primary: true))
            }
        }
        .padding(20)
        .frame(width: 420)
        .background(GvTheme.bg)
        .onAppear {
            for (k, _, def) in fields { values[k] = def }
        }
    }
}

struct SearchAccountsSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var activeSheet: GvActiveSheet?
    @State private var query = ""
    @State private var results: [[String: Any]] = []

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Search GameVault Accounts").font(.headline).foregroundColor(.white)
            HStack {
                TextField("Name, email, handle, or #ID...", text: $query).textFieldStyle(.roundedBorder)
                Button("Search") {
                    Task {
                        let q = query.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
                        if let res = await engine.getRequest("/api/agent/users/search?q=\(q)"),
                           let arr = res["users"] as? [[String: Any]] {
                            results = arr
                        }
                    }
                }.buttonStyle(GvButtonStyle(primary: true))
            }
            ScrollView {
                ForEach(Array(results.enumerated()), id: \.offset) { _, u in
                    let uid = u["user_id"] as? Int ?? 0
                    HStack {
                        VStack(alignment: .leading) {
                            Text("#\(uid) \(u["first_name"] as? String ?? "") \(u["last_name"] as? String ?? "")").foregroundColor(.white)
                            Text("\(u["email"] as? String ?? "") • \(u["handles"] as? String ?? "")").font(.caption).foregroundColor(GvTheme.muted)
                        }
                        Spacer()
                        Button("+ Add Friend") {
                            Task {
                                _ = await engine.postAction("/api/agent/friends/add", body: ["friend_user_id": uid])
                                activeSheet = nil
                            }
                        }.buttonStyle(GvButtonStyle(primary: true))
                    }
                    Divider().background(GvTheme.line)
                }
            }.frame(height: 260)
            HStack { Spacer(); Button("Close") { activeSheet = nil }.buttonStyle(GvButtonStyle()) }
        }
        .padding(20)
        .frame(width: 520)
        .background(GvTheme.bg)
    }
}

struct SignInSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var activeSheet: GvActiveSheet?
    @State private var url = ""
    @State private var email = ""
    @State private var password = ""
    @State private var errorMsg = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Sign In to GameVault").font(.title2.bold()).foregroundColor(.white)
            TextField("Server URL", text: $url).textFieldStyle(.roundedBorder)
            TextField("Email", text: $email).textFieldStyle(.roundedBorder)
            SecureField("Password", text: $password).textFieldStyle(.roundedBorder)
            if !errorMsg.isEmpty {
                Text(errorMsg).foregroundColor(GvTheme.red).font(.caption)
            }
            HStack {
                Spacer()
                Button("Cancel") { activeSheet = nil }.buttonStyle(GvButtonStyle())
                Button("Sign In") {
                    engine.serverUrl = url
                    Task {
                        if let err = await engine.signIn(email: email, password: password) {
                            errorMsg = err
                        } else {
                            activeSheet = nil
                        }
                    }
                }.buttonStyle(GvButtonStyle(primary: true))
            }
        }
        .padding(20)
        .frame(width: 400)
        .background(GvTheme.bg)
        .onAppear { url = engine.serverUrl }
    }
}
