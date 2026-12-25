import SwiftUI

enum GvPhoneTab: Hashable {
    case dashboard
    case live
    case library
    case hub
    case account
}

struct ContentView: View {
    @EnvironmentObject var engine: GvMonitorEngine
    @State private var selectedTab: GvPhoneTab = .live
    @State private var showSignIn = false
    @State private var showStartGame = false
    @State private var showAutoTrackGuide = false

    var body: some View {
        TabView(selection: $selectedTab) {
            NavigationStack {
                GvDashboardView(onOpenSignIn: { showSignIn = true })
            }
            .tabItem { Label("Dashboard", systemImage: "chart.bar.fill") }
            .tag(GvPhoneTab.dashboard)

            NavigationStack {
                GvLiveView(
                    onStartGame: { showStartGame = true },
                    onOpenAutoTrack: { showAutoTrackGuide = true },
                    onOpenSignIn: { showSignIn = true }
                )
            }
            .tabItem { Label("Live", systemImage: engine.isPlaying ? "dot.radiowaves.left.and.right" : "gamecontroller.fill") }
            .tag(GvPhoneTab.live)

            NavigationStack {
                GvLibraryView()
            }
            .tabItem { Label("Library", systemImage: "books.vertical.fill") }
            .tag(GvPhoneTab.library)

            NavigationStack {
                GvHubView()
            }
            .tabItem { Label("Hub", systemImage: "square.grid.2x2.fill") }
            .tag(GvPhoneTab.hub)

            NavigationStack {
                GvAccountView(
                    onOpenSignIn: { showSignIn = true },
                    onOpenAutoTrack: { showAutoTrackGuide = true }
                )
            }
            .tabItem { Label("Account", systemImage: "person.crop.circle.fill") }
            .tag(GvPhoneTab.account)
        }
        .background(GvTheme.bg.ignoresSafeArea())
        .toolbarBackground(GvTheme.card, for: .tabBar)
        .toolbarBackground(.visible, for: .tabBar)
        .onAppear {
            if engine.agentKey.isEmpty {
                showSignIn = true
            }
        }
        .sheet(isPresented: $showSignIn) {
            GvSignInSheet(isPresented: $showSignIn)
                .environmentObject(engine)
        }
        .sheet(isPresented: $showStartGame) {
            GvStartGameSheet(isPresented: $showStartGame)
                .environmentObject(engine)
        }
        .sheet(isPresented: $showAutoTrackGuide) {
            GvAutoTrackGuideSheet(isPresented: $showAutoTrackGuide)
                .environmentObject(engine)
        }
    }
}
