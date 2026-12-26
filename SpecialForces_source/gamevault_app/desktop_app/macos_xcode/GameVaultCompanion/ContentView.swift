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

struct ContentView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @State private var selectedTab: GvTab = .live
    @State private var showSignIn = false
    @State private var libSearch = ""
    @State private var libStatus = "All"
    @State private var catSection = "Games"
    @State private var adminSearch = ""
    @State private var friendSearch = ""

    var body: some View {
        VStack(spacing: 0) {
            topBar
            tabStrip
            Divider().background(GvTheme.line)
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
            if engine.agentKey.isEmpty { showSignIn = true }
        }
        .sheet(isPresented: $showSignIn) {
            SignInSheet(isPresented: $showSignIn)
                .environmentObject(engine)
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
                Button("Scan Games") { engine.scanInstalledGames() }
                    .buttonStyle(GvButtonStyle())
                Button("Sync Now") { Task { await engine.refreshNow() } }
                    .buttonStyle(GvButtonStyle())
                Button("Grant Games Folder") { engine.authorizeGamesFolder() }
                    .buttonStyle(GvButtonStyle())
                Button("Open Web App") {
                    if let url = URL(string: engine.serverUrl) { NSWorkspace.shared.open(url) }
                }
                .buttonStyle(GvButtonStyle(primary: true))
                Button("Switch Account") { showSignIn = true }
                    .buttonStyle(GvButtonStyle())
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
                            }
                            .font(.system(size: 12))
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
                            }
                            .font(.system(size: 12))
                        }
                    }
                }
            }
        }
    }

    private var liveView: some View {
        VStack(alignment: .leading, spacing: 12) {
            GvCard {
                VStack(alignment: .leading, spacing: 6) {
                    Text(engine.isPlaying ? "[LIVE] Tracking Active Session" : "Standby • Menu Bar Agent Active")
                        .font(.system(size: 12, weight: .bold))
                        .foregroundColor(engine.isPlaying ? GvTheme.green : GvTheme.accent)
                    Text(engine.activeGame?.title ?? "Ready on \(engine.rigName)")
                        .font(.system(size: 22, weight: .bold))
                        .foregroundColor(.white)
                    Text("Closing this window keeps GameVault running in your Mac menu bar alongside games.")
                        .font(.system(size: 12))
                        .foregroundColor(GvTheme.muted)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            HStack(spacing: 10) {
                GvKpiCard(title: "Status", value: engine.isPlaying ? "Playing" : "Idle", highlight: true)
                GvKpiCard(title: "Rig", value: engine.rigName)
                GvKpiCard(title: "Installed Scanned", value: "\(engine.installedGames.count)")
                GvKpiCard(title: "Auto-Start", value: engine.launchAtLogin ? "Enabled" : "Off")
            }
        }
    }

    private var libraryView: some View {
        let lib = (engine.overview["library"] as? [[String: Any]] ?? []).filter { item in
            let title = (item["title"] as? String ?? "").lowercased()
            let st = item["status"] as? String ?? ""
            let matchSearch = libSearch.isEmpty || title.contains(libSearch.lowercased())
            let matchStatus = libStatus == "All" || st == libStatus
            return matchSearch && matchStatus
        }

        return VStack(alignment: .leading, spacing: 10) {
            HStack {
                TextField("Filter library...", text: $libSearch)
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 220)
                Picker("Status", selection: $libStatus) {
                    ForEach(["All", "Playing", "Backlog", "Completed", "Dropped"], id: \.self) { Text($0) }
                }
                .frame(width: 150)
                Spacer()
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Cloud Library (\(lib.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(lib.enumerated()), id: \.offset) { _, row in
                        HStack {
                            Text(row["title"] as? String ?? "").foregroundColor(.white).fontWeight(.semibold)
                            Spacer()
                            Text("\(row["status"] as? String ?? "") • \(row["storefront"] as? String ?? "") • \(String(format: "%.1f h", row["hours_played"] as? Double ?? 0))")
                                .font(.system(size: 12))
                                .foregroundColor(GvTheme.muted)
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var sessionsView: some View {
        let sessions = engine.overview["recent_sessions"] as? [[String: Any]] ?? []
        let perf = engine.overview["performance"] as? [[String: Any]] ?? []

        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Recent Play Sessions").font(.headline).foregroundColor(.white)
                    ForEach(Array(sessions.enumerated()), id: \.offset) { _, s in
                        HStack {
                            Text(s["title"] as? String ?? "").foregroundColor(.white)
                            Spacer()
                            Text("\(s["start_time"] as? String ?? "") • \(s["minutes"] as? Int ?? 0)m • \(String(format: "%.0f", s["avg_fps"] as? Double ?? 0)) FPS • \(s["rig_name"] as? String ?? "")")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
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
        return GvCard {
            VStack(alignment: .leading, spacing: 8) {
                Text("Player Stats (\(stats.count))").font(.headline).foregroundColor(.white)
                ForEach(Array(stats.enumerated()), id: \.offset) { _, st in
                    HStack {
                        Text("\(st["game_title"] as? String ?? "") — \(st["stat_label"] as? String ?? "")").foregroundColor(.white)
                        Spacer()
                        Text("\(st["stat_value"] as? String ?? "") \(st["stat_unit"] as? String ?? "")")
                            .foregroundColor(GvTheme.accent)
                    }
                    .font(.system(size: 12))
                    Divider().background(GvTheme.line)
                }
            }
        }
    }

    private var catalogView: some View {
        let cat = engine.overview["catalog"] as? [String: Any] ?? [:]
        let items = cat[catSection.lowercased()] as? [[String: Any]] ?? []

        return VStack(alignment: .leading, spacing: 10) {
            Picker("Section", selection: $catSection) {
                ForEach(["Games", "Developers", "Genres", "Platforms"], id: \.self) { Text($0) }
            }
            .pickerStyle(.segmented)
            .frame(width: 360)

            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("\(catSection) (\(items.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(items.prefix(50).enumerated()), id: \.offset) { _, it in
                        HStack {
                            Text((it["title"] as? String) ?? (it["name"] as? String) ?? "").foregroundColor(.white)
                            Spacer()
                            Text((it["developer"] as? String) ?? (it["platform_type"] as? String) ?? (it["country"] as? String) ?? "")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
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
            TextField("Search friends, handles, or peers...", text: $friendSearch)
                .textFieldStyle(.roundedBorder)
                .frame(width: 280)
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Friends (\(friends.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(friends.enumerated()), id: \.offset) { _, f in
                        HStack {
                            Text("\(f["first_name"] as? String ?? "") \(f["last_name"] as? String ?? "")").foregroundColor(.white)
                            Spacer()
                            Text("\(f["status"] as? String ?? "") • \(f["entries_count"] as? Int ?? 0) games • \(String(format: "%.1f h", f["hours_total"] as? Double ?? 0))")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Detected Session Peers (\(peers.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(peers.enumerated()), id: \.offset) { _, p in
                        HStack {
                            Text(p["peer_name"] as? String ?? "").foregroundColor(.white)
                            Spacer()
                            Text("\(p["game_title"] as? String ?? "") • \(p["peer_source"] as? String ?? "")")
                                .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                        }
                        Divider().background(GvTheme.line)
                    }
                }
            }
        }
    }

    private var accountView: some View {
        let rigs = engine.overview["rigs"] as? [[String: Any]] ?? []
        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Mac Background Agent & App Store Sandbox").font(.headline).foregroundColor(.white)
                        Text("Server: \(engine.serverUrl) • \(engine.userName) • Plan: \(engine.hasFounderPass ? "Founder's Pass" : "Free")")
                            .font(.system(size: 12)).foregroundColor(GvTheme.muted)
                    }
                    Spacer()
                    if !engine.hasFounderPass {
                        Button("Buy Founder's Pass") {
                            Task { await engine.buyFounderPass() }
                        }
                        .buttonStyle(GvButtonStyle(primary: true))
                    }
                    Toggle("Start at Login", isOn: Binding(
                        get: { engine.launchAtLogin },
                        set: { engine.toggleLoginItem($0) }
                    ))
                    .foregroundColor(.white)
                }
            }
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Registered Hardware Rigs (\(rigs.count))").font(.headline).foregroundColor(.white)
                    ForEach(Array(rigs.enumerated()), id: \.offset) { _, r in
                        HStack {
                            Text(r["rig_name"] as? String ?? "").foregroundColor(.white).fontWeight(.semibold)
                            Spacer()
                            Text("\(r["cpu_model"] as? String ?? "") • \(r["gpu_model"] as? String ?? "") • \(r["ram_gb"] as? Int ?? 0) GB")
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
        return GvCard {
            VStack(alignment: .leading, spacing: 10) {
                HStack {
                    Text("Admin Console — Users & Founder's Pass (\(users.count))")
                        .font(.headline).foregroundColor(.white)
                    Spacer()
                    TextField("Search account name, email, or #ID...", text: $adminSearch)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 260)
                }
                ForEach(Array(users.enumerated()), id: \.offset) { _, u in
                    let uid = u["user_id"] as? Int ?? 0
                    let isAdm = (u["is_admin"] as? Bool) ?? false
                    let isFnd = (u["has_founder_pass"] as? Bool) ?? false
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("#\(uid) \(u["first_name"] as? String ?? "") \(u["last_name"] as? String ?? "")")
                                .foregroundColor(.white).fontWeight(.semibold)
                            Text("\(u["email"] as? String ?? "") • Rigs: \(u["rigs"] as? Int ?? 0) • Games: \(u["entries"] as? Int ?? 0)")
                                .font(.system(size: 11)).foregroundColor(GvTheme.muted)
                        }
                        Spacer()
                        let fullName = "\(u["first_name"] as? String ?? "") \(u["last_name"] as? String ?? "")".trimmingCharacters(in: .whitespaces).lowercased()
                        if uid == 1 || fullName == "tyler matheny" {
                            Text("Protected Owner")
                                .font(.system(size: 11, weight: .bold))
                                .foregroundColor(.orange)
                        } else {
                            Button(isFnd ? "Revoke Founder Pass" : "Give Founder Pass") {
                                Task { _ = await engine.postAction("/api/agent/admin/user/\(uid)/entitlement", body: ["field": "has_founder_pass"]) }
                            }
                            .buttonStyle(GvButtonStyle(primary: !isFnd))
                            Button(isAdm ? "Revoke Admin" : "Make Admin") {
                                Task { _ = await engine.postAction("/api/agent/admin/user/\(uid)/entitlement", body: ["field": "is_admin"]) }
                            }
                            .buttonStyle(GvButtonStyle())
                        }
                    }
                    Divider().background(GvTheme.line)
                }
            }
        }
    }
}

struct SignInSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var isPresented: Bool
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
                Button("Cancel") { isPresented = false }.buttonStyle(GvButtonStyle())
                Button("Sign In") {
                    engine.serverUrl = url
                    Task {
                        if let err = await engine.signIn(email: email, password: password) {
                            errorMsg = err
                        } else {
                            isPresented = false
                        }
                    }
                }
                .buttonStyle(GvButtonStyle(primary: true))
            }
        }
        .padding(20)
        .frame(width: 400)
        .background(GvTheme.bg)
        .onAppear { url = engine.serverUrl }
    }
}
