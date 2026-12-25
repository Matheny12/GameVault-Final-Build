import SwiftUI

// MARK: - Hub (Sessions & Perf, Player Stats, Catalog, Friends & Peers)

enum GvHubSection: String, CaseIterable, Identifiable {
    case sessions = "Sessions & Perf"
    case stats = "Stats"
    case friends = "Friends"
    case catalog = "Catalog"
    var id: String { rawValue }
}

struct GvHubView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @State private var section: GvHubSection = .sessions
    @State private var catalogTab = "Games"

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        ForEach(GvHubSection.allCases) { sec in
                            Button(sec.rawValue) { section = sec }
                                .buttonStyle(GvChipStyle(selected: section == sec))
                        }
                    }
                }

                switch section {
                case .sessions: sessionsSection
                case .stats: statsSection
                case .friends: friendsSection
                case .catalog: catalogSection
                }
            }
            .padding(14)
        }
        .background(GvTheme.bg.ignoresSafeArea())
        .navigationTitle(section.rawValue)
        .refreshable {
            await engine.refreshNow()
        }
    }

    private var sessionsSection: some View {
        let sessions = engine.overview["recent_sessions"] as? [[String: Any]] ?? []
        let perf = engine.overview["performance"] as? [[String: Any]] ?? []

        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Recent Play Sessions (\(sessions.count))")
                        .font(.headline)
                        .foregroundColor(.white)
                    if sessions.isEmpty {
                        Text("No sessions logged yet.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(sessions.enumerated()), id: \.offset) { idx, s in
                            VStack(alignment: .leading, spacing: 3) {
                                HStack {
                                    Text(s["title"] as? String ?? "")
                                        .font(.system(size: 14, weight: .semibold))
                                        .foregroundColor(.white)
                                    Spacer()
                                    Text("\(s["minutes"] as? Int ?? 0)m")
                                        .font(.system(size: 12, weight: .bold))
                                        .foregroundColor(GvTheme.accent)
                                }
                                Text("\(s["rig_name"] as? String ?? "") • \(String(format: "%.0f", s["avg_fps"] as? Double ?? 0)) FPS • \(s["start_time"] as? String ?? "")")
                                    .font(.system(size: 11))
                                    .foregroundColor(GvTheme.muted)
                            }
                            if idx < sessions.count - 1 { Divider().background(GvTheme.line) }
                        }
                    }
                }
            }

            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Performance & Bottlenecks (\(perf.count))")
                        .font(.headline)
                        .foregroundColor(.white)
                    if perf.isEmpty {
                        Text("No performance analytics yet.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(perf.enumerated()), id: \.offset) { idx, p in
                            HStack {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(p["title"] as? String ?? "").font(.system(size: 13, weight: .semibold)).foregroundColor(.white)
                                    Text(p["rig_name"] as? String ?? "").font(.system(size: 11)).foregroundColor(GvTheme.muted)
                                }
                                Spacer()
                                VStack(alignment: .trailing, spacing: 2) {
                                    Text(p["verdict"] as? String ?? "").font(.system(size: 12, weight: .bold)).foregroundColor(GvTheme.green)
                                    Text(String(format: "%.1f FPS", p["fps"] as? Double ?? 0)).font(.system(size: 11)).foregroundColor(GvTheme.muted)
                                }
                            }
                            if idx < perf.count - 1 { Divider().background(GvTheme.line) }
                        }
                    }
                }
            }
        }
    }

    private var statsSection: some View {
        let stats = engine.overview["game_stats"] as? [[String: Any]] ?? []
        return GvCard {
            VStack(alignment: .leading, spacing: 8) {
                Text("Player Stats (\(stats.count))")
                    .font(.headline)
                    .foregroundColor(.white)
                if stats.isEmpty {
                    Text("No player stats captured yet.").font(.caption).foregroundColor(GvTheme.muted)
                } else {
                    ForEach(Array(stats.enumerated()), id: \.offset) { idx, st in
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(st["game_title"] as? String ?? "").font(.system(size: 13, weight: .semibold)).foregroundColor(.white)
                                Text(st["stat_label"] as? String ?? "").font(.system(size: 11)).foregroundColor(GvTheme.muted)
                            }
                            Spacer()
                            Text("\(st["stat_value"] as? String ?? "") \(st["stat_unit"] as? String ?? "")")
                                .font(.system(size: 13, weight: .bold))
                                .foregroundColor(GvTheme.accent)
                        }
                        if idx < stats.count - 1 { Divider().background(GvTheme.line) }
                    }
                }
            }
        }
    }

    private var friendsSection: some View {
        let friends = engine.overview["friends"] as? [[String: Any]] ?? []
        let peers = engine.overview["peers"] as? [[String: Any]] ?? []
        return VStack(alignment: .leading, spacing: 12) {
            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Friends (\(friends.count))").font(.headline).foregroundColor(.white)
                    if friends.isEmpty {
                        Text("No friends linked yet.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(friends.enumerated()), id: \.offset) { idx, f in
                            HStack {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text("\(f["first_name"] as? String ?? "") \(f["last_name"] as? String ?? "")")
                                        .font(.system(size: 14, weight: .semibold)).foregroundColor(.white)
                                    Text("\(f["status"] as? String ?? "") • \(f["entries_count"] as? Int ?? 0) games")
                                        .font(.system(size: 11)).foregroundColor(GvTheme.muted)
                                }
                                Spacer()
                                Text(String(format: "%.1f h", f["hours_total"] as? Double ?? 0))
                                    .font(.system(size: 12, weight: .bold)).foregroundColor(GvTheme.accent)
                            }
                            if idx < friends.count - 1 { Divider().background(GvTheme.line) }
                        }
                    }
                }
            }

            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Detected Session Peers (\(peers.count))").font(.headline).foregroundColor(.white)
                    if peers.isEmpty {
                        Text("No peers detected yet.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(peers.enumerated()), id: \.offset) { idx, p in
                            HStack {
                                Text(p["peer_name"] as? String ?? "").font(.system(size: 13, weight: .semibold)).foregroundColor(.white)
                                Spacer()
                                Text(p["game_title"] as? String ?? "").font(.system(size: 11)).foregroundColor(GvTheme.muted)
                            }
                            if idx < peers.count - 1 { Divider().background(GvTheme.line) }
                        }
                    }
                }
            }
        }
    }

    private var catalogSection: some View {
        let cat = engine.overview["catalog"] as? [String: Any] ?? [:]
        let items = cat[catalogTab.lowercased()] as? [[String: Any]] ?? []
        return VStack(alignment: .leading, spacing: 10) {
            Picker("Catalog", selection: $catalogTab) {
                ForEach(["Games", "Developers", "Genres", "Platforms"], id: \.self) { Text($0) }
            }
            .pickerStyle(.segmented)

            GvCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text("\(catalogTab) (\(items.count))").font(.headline).foregroundColor(.white)
                    if items.isEmpty {
                        Text("No items loaded.").font(.caption).foregroundColor(GvTheme.muted)
                    } else {
                        ForEach(Array(items.prefix(60).enumerated()), id: \.offset) { idx, it in
                            HStack {
                                Text((it["title"] as? String) ?? (it["name"] as? String) ?? "")
                                    .font(.system(size: 13, weight: .semibold))
                                    .foregroundColor(.white)
                                Spacer()
                                Text((it["developer"] as? String) ?? (it["platform_type"] as? String) ?? (it["country"] as? String) ?? "")
                                    .font(.system(size: 11))
                                    .foregroundColor(GvTheme.muted)
                            }
                            if idx < min(items.count, 60) - 1 { Divider().background(GvTheme.line) }
                        }
                    }
                }
            }
        }
    }
}

// MARK: - Account & Devices

struct GvAccountView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    var onOpenSignIn: () -> Void
    var onOpenAutoTrack: () -> Void

    @State private var newGameTitle = ""
    @State private var filterMsg = ""
    @State private var filterIsError = false
    @Environment(\.openURL) private var openURL

    var body: some View {
        let rigs = engine.overview["rigs"] as? [[String: Any]] ?? []

        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                // Account Card
                GvCard {
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            Image(systemName: "person.circle.fill")
                                .font(.system(size: 32))
                                .foregroundColor(GvTheme.accent)
                            VStack(alignment: .leading, spacing: 2) {
                                Text(engine.agentKey.isEmpty ? "Not Signed In" : engine.userName)
                                    .font(.headline)
                                    .foregroundColor(.white)
                                Text(engine.userEmail.isEmpty ? engine.serverUrl : engine.userEmail)
                                    .font(.caption)
                                    .foregroundColor(GvTheme.muted)
                            }
                            Spacer()
                        }
                        HStack(spacing: 10) {
                            Button(engine.agentKey.isEmpty ? "Sign In" : "Switch Account") {
                                onOpenSignIn()
                            }
                            .buttonStyle(GvButtonStyle(primary: true, fullWidth: true))
                            if !engine.agentKey.isEmpty {
                                Button("Sign Out") { engine.signOut() }
                                    .buttonStyle(GvButtonStyle(fullWidth: true))
                            }
                        }
                        Button {
                            if let url = URL(string: engine.serverUrl) { openURL(url) }
                        } label: {
                            Label("Open GameVault Web App", systemImage: "safari")
                        }
                        .buttonStyle(GvButtonStyle(fullWidth: true))
                    }
                }

                // Auto-Tracking Card
                GvCard {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("Background Game Auto-Tracking")
                            .font(.headline)
                            .foregroundColor(.white)
                        Text("Runs silently via Apple Shortcuts App Automations whenever you open or close selected games — even when GameVault is closed.")
                            .font(.system(size: 12))
                            .foregroundColor(GvTheme.muted)
                        Toggle("Strict Game-Only Filter", isOn: Binding(
                            get: { engine.strictGameOnly },
                            set: { engine.setStrictGameOnly($0) }
                        ))
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(.white)
                        Button {
                            onOpenAutoTrack()
                        } label: {
                            Label("Shortcuts Setup Guide", systemImage: "list.bullet.clipboard")
                        }
                        .buttonStyle(GvButtonStyle(primary: true, fullWidth: true))
                    }
                }

                // Custom Tracked Games Allowlist
                GvCard {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Tracked Custom Games (\(engine.customTrackedGames.count))")
                            .font(.headline)
                            .foregroundColor(.white)
                        Text("Popular games and your GameVault Library are recognized automatically. Add any extra indie/niche games here while non-game apps stay blocked.")
                            .font(.system(size: 11))
                            .foregroundColor(GvTheme.muted)
                        HStack {
                            TextField("Add game name...", text: $newGameTitle)
                                .textFieldStyle(.roundedBorder)
                            Button("Add") {
                                if let err = engine.addCustomTrackedGame(newGameTitle) {
                                    filterMsg = err
                                    filterIsError = true
                                } else {
                                    filterMsg = "Added to tracked games."
                                    filterIsError = false
                                    newGameTitle = ""
                                }
                            }
                            .buttonStyle(GvButtonStyle(primary: true))
                        }
                        if !filterMsg.isEmpty {
                            Text(filterMsg)
                                .font(.caption)
                                .foregroundColor(filterIsError ? GvTheme.red : GvTheme.green)
                        }
                        ForEach(engine.customTrackedGames, id: \.self) { g in
                            HStack {
                                Text(g).font(.system(size: 13)).foregroundColor(.white)
                                Spacer()
                                Button {
                                    engine.removeCustomTrackedGame(g)
                                } label: {
                                    Image(systemName: "trash").foregroundColor(GvTheme.red)
                                }
                            }
                        }
                    }
                }

                // Hardware Rigs
                GvCard {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("Registered Devices & PCs (\(rigs.count))")
                            .font(.headline)
                            .foregroundColor(.white)
                        if rigs.isEmpty {
                            Text("Your iPhone (\(engine.rigName)) registers automatically when your first session syncs.")
                                .font(.caption).foregroundColor(GvTheme.muted)
                        } else {
                            ForEach(Array(rigs.enumerated()), id: \.offset) { idx, r in
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(r["rig_name"] as? String ?? "")
                                        .font(.system(size: 13, weight: .semibold)).foregroundColor(.white)
                                    Text("\(r["cpu_model"] as? String ?? "") • \(r["gpu_model"] as? String ?? "") • \(r["ram_gb"] as? Int ?? 0) GB")
                                        .font(.system(size: 11)).foregroundColor(GvTheme.muted)
                                }
                                if idx < rigs.count - 1 { Divider().background(GvTheme.line) }
                            }
                        }
                    }
                }
            }
            .padding(14)
        }
        .background(GvTheme.bg.ignoresSafeArea())
        .navigationTitle("Account")
    }
}

// MARK: - Sheets

struct GvSignInSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var isPresented: Bool
    @State private var url = ""
    @State private var email = ""
    @State private var password = ""
    @State private var errorMsg = ""
    @State private var loading = false

    var body: some View {
        NavigationStack {
            Form {
                Section("Server") {
                    TextField("Server URL", text: $url)
                        .keyboardType(.URL)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                }
                Section("GameVault Account") {
                    TextField("Email", text: $email)
                        .keyboardType(.emailAddress)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                    SecureField("Password", text: $password)
                }
                if !errorMsg.isEmpty {
                    Section {
                        Text(errorMsg).foregroundColor(GvTheme.red).font(.caption)
                    }
                }
                Section {
                    Button {
                        loading = true
                        errorMsg = ""
                        Task {
                            if let err = await engine.signIn(url: url, email: email, password: password) {
                                errorMsg = err
                            } else {
                                isPresented = false
                            }
                            loading = false
                        }
                    } label: {
                        HStack {
                            Spacer()
                            if loading { ProgressView() } else { Text("Sign In").bold() }
                            Spacer()
                        }
                    }
                    .disabled(loading || email.isEmpty || password.isEmpty)
                }
            }
            .scrollContentBackground(.hidden)
            .background(GvTheme.bg)
            .navigationTitle("Sign In")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { isPresented = false }
                }
            }
            .onAppear { url = engine.serverUrl }
        }
    }
}

struct GvStartGameSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var isPresented: Bool
    @State private var title = ""
    @State private var genre = "Action"
    @State private var errorMsg = ""

    private let genres = ["Action", "RPG", "FPS", "Strategy", "Adventure", "Indie", "Sports", "Simulation", "Puzzle"]

    var body: some View {
        NavigationStack {
            Form {
                Section("Game to Track") {
                    TextField("e.g., Roblox, Balatro, Minecraft", text: $title)
                    Picker("Genre", selection: $genre) {
                        ForEach(genres, id: \.self) { Text($0) }
                    }
                }
                if !errorMsg.isEmpty {
                    Section {
                        Text(errorMsg).foregroundColor(GvTheme.red).font(.caption)
                    }
                }
                Section {
                    Button {
                        Task {
                            if let err = await engine.startGameSession(title: title, storefront: "App Store (iOS)", genre: genre) {
                                errorMsg = err
                            } else {
                                isPresented = false
                            }
                        }
                    } label: {
                        HStack { Spacer(); Text("Start Tracking").bold(); Spacer() }
                    }
                    .disabled(title.trimmingCharacters(in: .whitespaces).isEmpty)
                } footer: {
                    Text("Non-game apps (Safari, Messages, TikTok, etc.) are automatically blocked by the game-only filter.")
                }
            }
            .scrollContentBackground(.hidden)
            .background(GvTheme.bg)
            .navigationTitle("Track Game")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { isPresented = false }
                }
            }
        }
    }
}

struct GvLogSessionSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var isPresented: Bool
    @State private var title = ""
    @State private var minutes = 30
    @State private var errorMsg = ""

    var body: some View {
        NavigationStack {
            Form {
                Section("Session Details") {
                    TextField("Game Title", text: $title)
                    Stepper("Minutes: \(minutes)", value: $minutes, in: 5...600, step: 5)
                }
                if !errorMsg.isEmpty {
                    Section { Text(errorMsg).foregroundColor(GvTheme.red).font(.caption) }
                }
                Section {
                    Button {
                        Task {
                            if let err = await engine.logManualSession(title: title, minutes: minutes) {
                                errorMsg = err
                            } else {
                                isPresented = false
                            }
                        }
                    } label: {
                        HStack { Spacer(); Text("Save Session").bold(); Spacer() }
                    }
                    .disabled(title.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            }
            .scrollContentBackground(.hidden)
            .background(GvTheme.bg)
            .navigationTitle("Log Session")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { isPresented = false }
                }
            }
        }
    }
}

struct GvAddLibraryGameSheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @Binding var isPresented: Bool
    @State private var selectedGameId: Int = 0
    @State private var selectedPlatformId: Int = 0
    @State private var storefront = "App Store (iOS)"
    @State private var status = "Backlog"
    @State private var errorMsg = ""

    var body: some View {
        let cat = engine.overview["catalog"] as? [String: Any] ?? [:]
        let games = cat["games"] as? [[String: Any]] ?? []
        let platforms = cat["platforms"] as? [[String: Any]] ?? []

        NavigationStack {
            Form {
                if games.isEmpty || platforms.isEmpty {
                    Text("Sign in and sync to load catalog games and platforms. Tip: starting a session for any new game on Live Monitor automatically adds it to your library.")
                        .font(.caption)
                        .foregroundColor(GvTheme.muted)
                } else {
                    Section("Select from Catalog") {
                        Picker("Game", selection: $selectedGameId) {
                            ForEach(games.compactMap { g -> (Int, String)? in
                                guard let id = g["game_id"] as? Int, let t = g["title"] as? String else { return nil }
                                return (id, t)
                            }, id: \.0) { pair in
                                Text(pair.1).tag(pair.0)
                            }
                        }
                        Picker("Platform", selection: $selectedPlatformId) {
                            ForEach(platforms.compactMap { p -> (Int, String)? in
                                guard let id = p["platform_id"] as? Int, let n = p["name"] as? String else { return nil }
                                return (id, n)
                            }, id: \.0) { pair in
                                Text(pair.1).tag(pair.0)
                            }
                        }
                        TextField("Storefront", text: $storefront)
                        Picker("Status", selection: $status) {
                            ForEach(["Backlog", "Playing", "Completed", "Dropped", "Unfinished"], id: \.self) { Text($0) }
                        }
                    }
                    if !errorMsg.isEmpty {
                        Section { Text(errorMsg).foregroundColor(GvTheme.red).font(.caption) }
                    }
                    Section {
                        Button {
                            Task {
                                if let err = await engine.addLibraryGame(
                                    gameId: selectedGameId,
                                    platformId: selectedPlatformId,
                                    storefront: storefront,
                                    status: status
                                ) {
                                    errorMsg = err
                                } else {
                                    isPresented = false
                                }
                            }
                        } label: {
                            HStack { Spacer(); Text("Add to Library").bold(); Spacer() }
                        }
                    }
                }
            }
            .scrollContentBackground(.hidden)
            .background(GvTheme.bg)
            .navigationTitle("Add Game")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { isPresented = false }
                }
            }
            .onAppear {
                if selectedGameId == 0, let first = games.first?["game_id"] as? Int { selectedGameId = first }
                if selectedPlatformId == 0, let firstP = platforms.first?["platform_id"] as? Int { selectedPlatformId = firstP }
            }
        }
    }
}

struct GvEditLibrarySheet: View {
    @EnvironmentObject var engine: GvMonitorEngine
    let entry: [String: Any]
    @Binding var isPresented: Bool
    @State private var status = "Playing"
    @State private var hasRating = false
    @State private var rating = 8
    @State private var errorMsg = ""

    var body: some View {
        let entryId = entry["entry_id"] as? Int ?? 0
        NavigationStack {
            Form {
                Section(entry["title"] as? String ?? "Game") {
                    Picker("Status", selection: $status) {
                        ForEach(["Backlog", "Playing", "Completed", "Dropped", "Unfinished"], id: \.self) { Text($0) }
                    }
                    Toggle("Rate Game", isOn: $hasRating)
                    if hasRating {
                        Stepper("Rating: \(rating) / 10", value: $rating, in: 1...10)
                    }
                }
                if !errorMsg.isEmpty {
                    Section { Text(errorMsg).foregroundColor(GvTheme.red).font(.caption) }
                }
                Section {
                    Button("Save Changes") {
                        Task {
                            if let err = await engine.updateLibraryEntry(entryId: entryId, status: status, rating: hasRating ? rating : nil) {
                                errorMsg = err
                            } else {
                                isPresented = false
                            }
                        }
                    }
                    Button("Remove from Library", role: .destructive) {
                        Task {
                            if let err = await engine.deleteLibraryEntry(entryId: entryId) {
                                errorMsg = err
                            } else {
                                isPresented = false
                            }
                        }
                    }
                }
            }
            .scrollContentBackground(.hidden)
            .background(GvTheme.bg)
            .navigationTitle("Edit Entry")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { isPresented = false }
                }
            }
            .onAppear {
                status = entry["status"] as? String ?? "Playing"
                if let r = entry["rating"] as? Int {
                    hasRating = true
                    rating = r
                }
            }
        }
    }
}

struct GvAutoTrackGuideSheet: View {
    @Binding var isPresented: Bool
    @Environment(\.openURL) private var openURL

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    GvCard {
                        VStack(alignment: .leading, spacing: 6) {
                            Text("Automatic Background Tracking")
                                .font(.headline)
                                .foregroundColor(.white)
                            Text("Because iOS sandboxes apps, no App Store app can passively scan other apps you open. Apple's official solution is a one-time Shortcuts App Automation — once set up, GameVault runs silently in the background when you open or close a game, even when GameVault isn't open.")
                                .font(.system(size: 13))
                                .foregroundColor(GvTheme.muted)
                        }
                    }

                    stepCard(num: "1", title: "Open the Shortcuts App", detail: "Go to the Automation tab at the bottom, then tap + (New Automation).")
                    stepCard(num: "2", title: "Choose \"App\"", detail: "Tap Choose and pick ONLY your games (e.g., Roblox, Balatro, Minecraft). Select \"Is Opened\" and \"Run Immediately\" (turn off Notify When Run).")
                    stepCard(num: "3", title: "Add \"Start Game Session\"", detail: "Tap Add Action → search GameVault → select Start Game Session → enter the game name. It runs silently with the app closed.")
                    stepCard(num: "4", title: "Add \"Stop Game Session\"", detail: "Create a second automation for the same game(s) with \"Is Closed\" → \"Run Immediately\" → GameVault → Stop Game Session.")
                    stepCard(num: "5", title: "Game-Only Safety Filter", detail: "Even if a non-game app is accidentally added, GameVault blocks browsers, social apps, utilities, and launchers automatically.")

                    Button {
                        if let url = URL(string: "shortcuts://") { openURL(url) }
                    } label: {
                        Label("Open Apple Shortcuts App", systemImage: "arrow.up.right.square.fill")
                    }
                    .buttonStyle(GvButtonStyle(primary: true, fullWidth: true))
                }
                .padding(14)
            }
            .background(GvTheme.bg.ignoresSafeArea())
            .navigationTitle("Auto-Tracking Setup")
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { isPresented = false }
                }
            }
        }
    }

    private func stepCard(num: String, title: String, detail: String) -> some View {
        GvCard {
            HStack(alignment: .top, spacing: 12) {
                Text(num)
                    .font(.system(size: 14, weight: .bold))
                    .foregroundColor(.white)
                    .frame(width: 26, height: 26)
                    .background(GvTheme.accent)
                    .clipShape(Circle())
                VStack(alignment: .leading, spacing: 3) {
                    Text(title).font(.system(size: 14, weight: .bold)).foregroundColor(.white)
                    Text(detail).font(.system(size: 12)).foregroundColor(GvTheme.muted)
                }
            }
        }
    }
}
