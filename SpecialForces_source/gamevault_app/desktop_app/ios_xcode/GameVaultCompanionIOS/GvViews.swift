import SwiftUI

struct GvStatusStrip: View {
    @EnvironmentObject var engine: GvMonitorEngine
    var onOpenSignIn: (() -> Void)? = nil

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Circle()
                    .fill(engine.cloudOnline ? (engine.isPlaying ? GvTheme.green : GvTheme.accent) : GvTheme.red)
                    .frame(width: 8, height: 8)
                Text(engine.cloudOnline ? (engine.isPlaying ? "Recording Live" : "Cloud Synced") : (engine.agentKey.isEmpty ? "Not Signed In" : "Offline"))
                    .font(.system(size: 12, weight: .bold))
                    .foregroundColor(engine.cloudOnline ? .white : GvTheme.red)
                Spacer()
                if engine.agentKey.isEmpty, let onOpenSignIn {
                    Button("Sign In", action: onOpenSignIn)
                        .font(.system(size: 12, weight: .bold))
                        .foregroundColor(GvTheme.accent)
                } else {
                    Text(engine.lastSyncText)
                        .font(.system(size: 11))
                        .foregroundColor(GvTheme.muted)
                }
            }
            if !engine.statusBanner.isEmpty {
                Text(engine.statusBanner)
                    .font(.system(size: 12))
                    .foregroundColor(engine.statusIsError ? GvTheme.amber : GvTheme.green)
            }
            if engine.pendingCount > 0 {
                HStack {
                    Image(systemName: "icloud.and.arrow.up")
                        .font(.system(size: 12))
                        .foregroundColor(GvTheme.amber)
                    Text("\(engine.pendingCount) offline session\(engine.pendingCount == 1 ? "" : "s") queued")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundColor(GvTheme.amber)
                    Spacer()
                    Button("Sync") {
                        Task { await engine.refreshNow() }
                    }
                    .font(.system(size: 12, weight: .bold))
                    .foregroundColor(GvTheme.accent)
                }
                .padding(.top, 2)
            }
        }
        .padding(12)
        .background(GvTheme.card2)
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(GvTheme.line, lineWidth: 1))
        .cornerRadius(10)
    }
}

// MARK: - Dashboard

struct GvDashboardView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    var onOpenSignIn: () -> Void

    private let grid = [GridItem(.flexible(), spacing: 10), GridItem(.flexible(), spacing: 10)]

    var body: some View {
        let dash = engine.overview["dashboard"] as? [String: Any] ?? [:]
        let genres = dash["genres"] as? [[String: Any]] ?? []
        let topGames = dash["top_games"] as? [[String: Any]] ?? []
        let maxGenreHours = max(0.1, genres.compactMap { $0["hours"] as? Double }.max() ?? 1.0)

        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                GvStatusStrip(onOpenSignIn: onOpenSignIn)

                LazyVGrid(columns: grid, spacing: 10) {
                    GvKpiCard(title: "Total Titles", value: "\(dash["total_entries"] as? Int ?? 0)", highlight: true)
                    GvKpiCard(title: "Completion Rate", value: String(format: "%.1f%%", dash["completion_rate"] as? Double ?? 0), valueColor: GvTheme.green)
                    GvKpiCard(title: "Avg Rating", value: (dash["avg_rating"] as? Double).map { String(format: "%.1f / 10", $0) } ?? "-")
                    GvKpiCard(title: "Total Hours", value: String(format: "%.1f h", dash["total_hours"] as? Double ?? 0))
                    GvKpiCard(title: "Playing Now", value: "\(dash["playing"] as? Int ?? 0)")
                    GvKpiCard(title: "Longest Played", value: String(format: "%.1f h", dash["longest_played"] as? Double ?? 0))
                }

                GvCard {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Playtime by Primary Genre")
                            .font(.headline)
                            .foregroundColor(.white)
                        if genres.isEmpty {
                            Text("Sign in or log sessions to see genre breakdowns.")
                                .font(.caption)
                                .foregroundColor(GvTheme.muted)
                        } else {
                            ForEach(Array(genres.enumerated()), id: \.offset) { _, g in
                                let hrs = g["hours"] as? Double ?? 0
                                let pct = min(1.0, max(0.03, hrs / maxGenreHours))
                                VStack(alignment: .leading, spacing: 4) {
                                    HStack {
                                        Text(g["name"] as? String ?? "")
                                            .font(.system(size: 13, weight: .semibold))
                                            .foregroundColor(GvTheme.text)
                                        Spacer()
                                        Text("\(g["games"] as? Int ?? 0) • \(String(format: "%.1f h", hrs))")
                                            .font(.system(size: 12))
                                            .foregroundColor(GvTheme.muted)
                                    }
                                    GeometryReader { geo in
                                        ZStack(alignment: .leading) {
                                            Capsule().fill(GvTheme.card2)
                                            Capsule().fill(GvTheme.accent).frame(width: geo.size.width * pct)
                                        }
                                    }
                                    .frame(height: 6)
                                }
                            }
                        }
                    }
                }

                GvCard {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Most Played Games")
                            .font(.headline)
                            .foregroundColor(.white)
                        if topGames.isEmpty {
                            Text("No recorded playtime yet.")
                                .font(.caption)
                                .foregroundColor(GvTheme.muted)
                        } else {
                            ForEach(Array(topGames.enumerated()), id: \.offset) { idx, t in
                                HStack {
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(t["title"] as? String ?? "")
                                            .font(.system(size: 13, weight: .semibold))
                                            .foregroundColor(.white)
                                        Text(t["status"] as? String ?? "")
                                            .font(.system(size: 11))
                                            .foregroundColor(GvTheme.muted)
                                    }
                                    Spacer()
                                    Text(String(format: "%.1f h", t["hours_played"] as? Double ?? 0))
                                        .font(.system(size: 13, weight: .bold, design: .rounded))
                                        .foregroundColor(GvTheme.accent)
                                }
                                if idx < topGames.count - 1 {
                                    Divider().background(GvTheme.line)
                                }
                            }
                        }
                    }
                }
            }
            .padding(14)
        }
        .background(GvTheme.bg.ignoresSafeArea())
        .navigationTitle("Dashboard")
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                Button {
                    Task { await engine.refreshNow() }
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
            }
        }
        .refreshable {
            await engine.refreshNow()
        }
    }
}

// MARK: - Live Monitor

struct GvLiveView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    var onStartGame: () -> Void
    var onOpenAutoTrack: () -> Void
    var onOpenSignIn: () -> Void

    @State private var showManualLog = false
    private let grid = [GridItem(.flexible(), spacing: 10), GridItem(.flexible(), spacing: 10)]

    var body: some View {
        let monitor = engine.overview["monitor"] as? [String: Any] ?? [:]
        let knownRigs = monitor["known_rigs"] as? [String] ?? []
        let remoteActive = monitor["active_session"] as? [String: Any]
        let remoteGameTitle = (remoteActive?["game"] as? [String: Any])?["title"] as? String

        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                GvStatusStrip(onOpenSignIn: onOpenSignIn)

                // Hero Active Session Card
                GvCard {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack {
                            GvBadge(
                                text: engine.isPlaying ? "LIVE • GAME ONLY" : "STANDBY • READY",
                                color: engine.isPlaying ? GvTheme.green : GvTheme.accent
                            )
                            Spacer()
                            if let s = engine.activeSession {
                                Text(s.source.uppercased())
                                    .font(.system(size: 10, weight: .bold))
                                    .foregroundColor(GvTheme.muted)
                            }
                        }

                        if let s = engine.activeSession {
                            Text(s.title)
                                .font(.system(size: 24, weight: .bold))
                                .foregroundColor(.white)
                            Text(formatElapsed(engine.elapsedSeconds))
                                .font(.system(size: 38, weight: .bold, design: .monospaced))
                                .foregroundColor(GvTheme.green)
                            Text("\(s.storefront) • \(s.genre) • \(engine.rigName)")
                                .font(.system(size: 12))
                                .foregroundColor(GvTheme.muted)
                            Button {
                                Task { await engine.stopGameSession() }
                            } label: {
                                Label("Stop & Save Session", systemImage: "stop.circle.fill")
                            }
                            .buttonStyle(GvButtonStyle(destructive: true, fullWidth: true))
                        } else {
                            Text("Ready on \(engine.rigName)")
                                .font(.system(size: 22, weight: .bold))
                                .foregroundColor(.white)
                            Text("Open any game linked in iOS Shortcuts to start tracking automatically — even when GameVault is closed. Non-game apps are filtered out.")
                                .font(.system(size: 13))
                                .foregroundColor(GvTheme.muted)
                            HStack(spacing: 10) {
                                Button {
                                    onStartGame()
                                } label: {
                                    Label("Track Game", systemImage: "play.fill")
                                }
                                .buttonStyle(GvButtonStyle(primary: true, fullWidth: true))

                                Button {
                                    showManualLog = true
                                } label: {
                                    Label("Log Time", systemImage: "clock.badge.plus")
                                }
                                .buttonStyle(GvButtonStyle(fullWidth: true))
                            }
                        }
                    }
                }

                // Auto-Tracking Banner (Background via Shortcuts App Intents)
                GvCard {
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            Image(systemName: "bolt.shield.fill")
                                .foregroundColor(GvTheme.green)
                            Text("Background Game-Only Auto-Tracking")
                                .font(.system(size: 14, weight: .bold))
                                .foregroundColor(.white)
                        }
                        Text("iOS prevents apps from silently spying on other apps. Link your games once in Apple Shortcuts so GameVault starts & stops silently when you open/close games — without ever tracking other apps.")
                            .font(.system(size: 12))
                            .foregroundColor(GvTheme.muted)
                        Button {
                            onOpenAutoTrack()
                        } label: {
                            Label("Set Up Auto-Tracking", systemImage: "arrow.up.right.square")
                        }
                        .buttonStyle(GvButtonStyle(fullWidth: true))
                    }
                }

                // KPI Grid
                LazyVGrid(columns: grid, spacing: 10) {
                    GvKpiCard(title: "Status", value: engine.isPlaying ? "Playing" : "Idle", highlight: true)
                    GvKpiCard(title: "Game-Only Filter", value: engine.strictGameOnly ? "Strict" : "Standard", valueColor: GvTheme.green)
                    GvKpiCard(title: "Custom Games", value: "\(engine.customTrackedGames.count)")
                    GvKpiCard(title: "Queued Offline", value: "\(engine.pendingCount)", valueColor: engine.pendingCount > 0 ? GvTheme.amber : .white)
                }

                // Remote Active PC / Device Card
                if let remoteGameTitle, !remoteGameTitle.isEmpty {
                    GvCard {
                        VStack(alignment: .leading, spacing: 6) {
                            Text("Active on Another Device")
                                .font(.system(size: 12, weight: .bold))
                                .foregroundColor(GvTheme.accent)
                            Text(remoteGameTitle)
                                .font(.system(size: 17, weight: .bold))
                                .foregroundColor(.white)
                            let fps = remoteActive?["avg_fps"] as? Double ?? 0
                            if fps > 0 {
                                Text(String(format: "Avg %.0f FPS", fps))
                                    .font(.caption)
                                    .foregroundColor(GvTheme.green)
                            }
                        }
                    }
                }

                // Multi-PC Switch Tracked Rig
                if !knownRigs.isEmpty {
                    GvCard {
                        VStack(alignment: .leading, spacing: 8) {
                            Text("Switch Tracked Device / PC")
                                .font(.headline)
                                .foregroundColor(.white)
                            Picker("Tracked Device", selection: Binding(
                                get: { engine.selectedRig },
                                set: { val in Task { await engine.selectTrackedRig(val) } }
                            )) {
                                Text("Auto").tag("Auto")
                                ForEach(knownRigs, id: \.self) { rig in
                                    Text(rig).tag(rig)
                                }
                            }
                            .pickerStyle(.menu)
                            .tint(GvTheme.accent)
                        }
                    }
                }

                // Quick Track from Cloud Library
                let library = (engine.overview["library"] as? [[String: Any]] ?? []).prefix(8)
                if !library.isEmpty && !engine.isPlaying {
                    GvCard {
                        VStack(alignment: .leading, spacing: 8) {
                            Text("Quick Start from Library")
                                .font(.headline)
                                .foregroundColor(.white)
                            ForEach(Array(library.enumerated()), id: \.offset) { idx, row in
                                let title = row["title"] as? String ?? ""
                                let genre = row["genre"] as? String ?? "Action"
                                HStack {
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(title).font(.system(size: 13, weight: .semibold)).foregroundColor(.white)
                                        Text("\(row["status"] as? String ?? "") • \(String(format: "%.1f h", row["hours_played"] as? Double ?? 0))")
                                            .font(.system(size: 11)).foregroundColor(GvTheme.muted)
                                    }
                                    Spacer()
                                    Button("Play") {
                                        Task { _ = await engine.startGameSession(title: title, storefront: "App Store (iOS)", genre: genre) }
                                    }
                                    .buttonStyle(GvButtonStyle(primary: true))
                                }
                                if idx < library.count - 1 {
                                    Divider().background(GvTheme.line)
                                }
                            }
                        }
                    }
                }
            }
            .padding(14)
        }
        .background(GvTheme.bg.ignoresSafeArea())
        .navigationTitle("Live Monitor")
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                Button {
                    Task { await engine.refreshNow() }
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
            }
        }
        .refreshable {
            await engine.refreshNow()
        }
        .sheet(isPresented: $showManualLog) {
            GvLogSessionSheet(isPresented: $showManualLog)
                .environmentObject(engine)
        }
    }
}

// MARK: - Library & Games

struct GvLibraryView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @State private var search = ""
    @State private var statusFilter = "All"
    @State private var showAddGame = false
    @State private var editingEntry: [String: Any]?

    private let statuses = ["All", "Playing", "Backlog", "Completed", "Dropped", "Unfinished"]

    var body: some View {
        let all = engine.overview["library"] as? [[String: Any]] ?? []
        let filtered = all.filter { item in
            let title = (item["title"] as? String ?? "").lowercased()
            let st = item["status"] as? String ?? ""
            let matchSearch = search.isEmpty || title.contains(search.lowercased())
            let matchStatus = statusFilter == "All" || st == statusFilter
            return matchSearch && matchStatus
        }

        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        ForEach(statuses, id: \.self) { st in
                            Button(st) { statusFilter = st }
                                .buttonStyle(GvChipStyle(selected: statusFilter == st))
                        }
                    }
                }

                if filtered.isEmpty {
                    GvCard {
                        Text(all.isEmpty ? "No games in your library yet. Tap + to add a catalog game or start tracking a game on Live Monitor." : "No games match your filter.")
                            .font(.system(size: 13))
                            .foregroundColor(GvTheme.muted)
                    }
                } else {
                    ForEach(Array(filtered.enumerated()), id: \.offset) { _, row in
                        let title = row["title"] as? String ?? ""
                        let status = row["status"] as? String ?? ""
                        let hours = row["hours_played"] as? Double ?? 0
                        let pct = min(100, max(0, row["completion_pct"] as? Double ?? 0))
                        let rating = row["rating"] as? Int
                        let entryId = row["entry_id"] as? Int

                        GvCard {
                            VStack(alignment: .leading, spacing: 8) {
                                HStack(alignment: .top) {
                                    VStack(alignment: .leading, spacing: 3) {
                                        Text(title)
                                            .font(.system(size: 15, weight: .bold))
                                            .foregroundColor(.white)
                                        Text("\(row["storefront"] as? String ?? "") • \(row["platform"] as? String ?? "") • \(row["genre"] as? String ?? "")")
                                            .font(.system(size: 11))
                                            .foregroundColor(GvTheme.muted)
                                    }
                                    Spacer()
                                    GvBadge(text: status, color: status == "Completed" ? GvTheme.green : (status == "Playing" ? GvTheme.accent : GvTheme.muted))
                                }

                                GeometryReader { geo in
                                    ZStack(alignment: .leading) {
                                        Capsule().fill(GvTheme.card2)
                                        Capsule().fill(status == "Completed" ? GvTheme.green : GvTheme.accent)
                                            .frame(width: geo.size.width * CGFloat(pct / 100.0))
                                    }
                                }
                                .frame(height: 6)

                                HStack {
                                    Text(String(format: "%.1f h • %.0f%%", hours, pct))
                                        .font(.system(size: 12))
                                        .foregroundColor(GvTheme.muted)
                                    if let rating {
                                        Text("• ★ \(rating)/10")
                                            .font(.system(size: 12, weight: .semibold))
                                            .foregroundColor(GvTheme.amber)
                                    }
                                    Spacer()
                                    if entryId != nil {
                                        Button("Edit") {
                                            editingEntry = row
                                        }
                                        .font(.system(size: 12, weight: .bold))
                                        .foregroundColor(GvTheme.accent)
                                    }
                                    Button("Play") {
                                        Task { _ = await engine.startGameSession(title: title, storefront: "App Store (iOS)", genre: row["genre"] as? String ?? "Action") }
                                    }
                                    .font(.system(size: 12, weight: .bold))
                                    .foregroundColor(GvTheme.green)
                                }
                            }
                        }
                    }
                }
            }
            .padding(14)
        }
        .background(GvTheme.bg.ignoresSafeArea())
        .navigationTitle("Library (\(filtered.count))")
        .searchable(text: $search, prompt: "Search games...")
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                Button {
                    showAddGame = true
                } label: {
                    Image(systemName: "plus.circle.fill")
                }
            }
        }
        .refreshable {
            await engine.refreshNow()
        }
        .sheet(isPresented: $showAddGame) {
            GvAddLibraryGameSheet(isPresented: $showAddGame)
                .environmentObject(engine)
        }
        .sheet(isPresented: Binding(
            get: { editingEntry != nil },
            set: { if !$0 { editingEntry = nil } }
        )) {
            if let entry = editingEntry {
                GvEditLibrarySheet(entry: entry, isPresented: Binding(
                    get: { editingEntry != nil },
                    set: { if !$0 { editingEntry = nil } }
                ))
                .environmentObject(engine)
            }
        }
    }
}
