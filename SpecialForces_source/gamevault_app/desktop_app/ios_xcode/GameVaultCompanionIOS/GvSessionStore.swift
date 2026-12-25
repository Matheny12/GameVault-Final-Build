import Foundation
import UIKit

struct GvActiveSession: Codable, Equatable {
    var title: String
    var storefront: String
    var genre: String
    var developer: String
    var startTime: Date
    var source: String // "shortcuts", "manual", "siri"
    var sessionNum: Int?
    var entryId: Int?
}

struct GvPendingSession: Codable, Identifiable {
    var id: String = UUID().uuidString
    var title: String
    var storefront: String
    var genre: String
    var developer: String
    var startTime: Date
    var endTime: Date
    var source: String
}

/// Shared persistence layer used by both the SwiftUI app and background App Intents.
final class GvSessionStore {
    static let shared = GvSessionStore()
    static let defaultServerUrl = "https://gamevault-tyler-tejas.vercel.app"

    private let defaults = UserDefaults.standard

    private enum Keys {
        static let serverUrl = "gv_ios_server_url"
        static let agentKey = "gv_ios_agent_key"
        static let userName = "gv_ios_user_name"
        static let userEmail = "gv_ios_user_email"
        static let activeSession = "gv_ios_active_session"
        static let pendingSessions = "gv_ios_pending_sessions"
        static let customGames = "gv_ios_custom_tracked_games"
        static let cachedLibraryTitles = "gv_ios_cached_library_titles"
        static let strictGameOnly = "gv_ios_strict_game_only"
        static let selectedRig = "gv_ios_selected_rig"
        static let lastSyncText = "gv_ios_last_sync_text"
    }

    var serverUrl: String {
        get {
            let v = defaults.string(forKey: Keys.serverUrl) ?? Self.defaultServerUrl
            return v.trimmingCharacters(in: CharacterSet(charactersIn: "/ "))
        }
        set { defaults.set(newValue.trimmingCharacters(in: CharacterSet(charactersIn: "/ ")), forKey: Keys.serverUrl) }
    }

    var agentKey: String {
        get { defaults.string(forKey: Keys.agentKey) ?? "" }
        set { defaults.set(newValue.trimmingCharacters(in: .whitespacesAndNewlines), forKey: Keys.agentKey) }
    }

    var userName: String {
        get { defaults.string(forKey: Keys.userName) ?? "Player" }
        set { defaults.set(newValue, forKey: Keys.userName) }
    }

    var userEmail: String {
        get { defaults.string(forKey: Keys.userEmail) ?? "" }
        set { defaults.set(newValue, forKey: Keys.userEmail) }
    }

    var selectedRig: String {
        get { defaults.string(forKey: Keys.selectedRig) ?? "Auto (Active / Latest)" }
        set { defaults.set(newValue, forKey: Keys.selectedRig) }
    }

    var lastSyncText: String {
        get { defaults.string(forKey: Keys.lastSyncText) ?? "Not synced yet" }
        set { defaults.set(newValue, forKey: Keys.lastSyncText) }
    }

    var strictGameOnly: Bool {
        get { defaults.object(forKey: Keys.strictGameOnly) == nil ? true : defaults.bool(forKey: Keys.strictGameOnly) }
        set { defaults.set(newValue, forKey: Keys.strictGameOnly) }
    }

    var customTrackedGames: [String] {
        get { defaults.stringArray(forKey: Keys.customGames) ?? [] }
        set {
            let cleaned = Array(Set(newValue.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty })).sorted()
            defaults.set(cleaned, forKey: Keys.customGames)
        }
    }

    var cachedLibraryTitles: [String] {
        get { defaults.stringArray(forKey: Keys.cachedLibraryTitles) ?? [] }
        set { defaults.set(newValue, forKey: Keys.cachedLibraryTitles) }
    }

    var activeSession: GvActiveSession? {
        get {
            guard let data = defaults.data(forKey: Keys.activeSession) else { return nil }
            return try? JSONDecoder().decode(GvActiveSession.self, from: data)
        }
        set {
            if let s = newValue, let data = try? JSONEncoder().encode(s) {
                defaults.set(data, forKey: Keys.activeSession)
            } else {
                defaults.removeObject(forKey: Keys.activeSession)
            }
        }
    }

    var pendingSessions: [GvPendingSession] {
        get {
            guard let data = defaults.data(forKey: Keys.pendingSessions) else { return [] }
            return (try? JSONDecoder().decode([GvPendingSession].self, from: data)) ?? []
        }
        set {
            if let data = try? JSONEncoder().encode(newValue) {
                defaults.set(data, forKey: Keys.pendingSessions)
            }
        }
    }

    func enqueuePending(_ session: GvPendingSession) {
        var list = pendingSessions
        list.append(session)
        pendingSessions = list
    }

    func removePending(id: String) {
        pendingSessions = pendingSessions.filter { $0.id != id }
    }

    func addCustomGame(_ title: String) {
        let trimmed = title.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        var list = customTrackedGames
        if !list.contains(where: { $0.lowercased() == trimmed.lowercased() }) {
            list.append(trimmed)
            customTrackedGames = list
        }
    }

    func removeCustomGame(_ title: String) {
        customTrackedGames = customTrackedGames.filter { $0.lowercased() != title.lowercased() }
    }

    var rigName: String {
        let model = UIDevice.current.model
        let raw = UIDevice.current.name.trimmingCharacters(in: .whitespacesAndNewlines)
        if !raw.isEmpty { return String(raw.prefix(60)) }
        return "\(model) (iOS)"
    }

    var rigSpecs: [String: Any] {
        let ramGb = max(2, Int(round(Double(ProcessInfo.processInfo.physicalMemory) / (1024 * 1024 * 1024))))
        return [
            "rig_name": rigName,
            "cpu_model": "Apple Mobile SoC",
            "gpu_model": "Apple GPU (Metal)",
            "ram_gb": ramGb,
            "os_name": "iOS \(UIDevice.current.systemVersion)",
            "driver_version": "iOS \(UIDevice.current.systemVersion)",
            "resolutions": ["1080p"]
        ]
    }

    static func isoTimestamp(_ date: Date) -> String {
        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.dateFormat = "yyyy-MM-dd'T'HH:mm:ss"
        return fmt.string(from: date)
    }

    func makeSessionPayload(
        title: String,
        storefront: String,
        genre: String,
        developer: String,
        startTime: Date,
        endTime: Date
    ) -> [String: Any] {
        [
            "rig": rigSpecs,
            "rig_name": rigName,
            "game": [
                "title": title,
                "storefront": storefront,
                "developer": developer.isEmpty ? title : developer,
                "genre": genre.isEmpty ? "Action" : genre,
                "ownership_fmt": "Digital"
            ],
            "start_time": Self.isoTimestamp(startTime),
            "end_time": Self.isoTimestamp(max(endTime, startTime.addingTimeInterval(1))),
            "avg_fps": 60.0,
            "avg_cpu": 0.0,
            "avg_gpu": 0.0,
            "peak_vram": 0,
            "driver_version": "iOS \(UIDevice.current.systemVersion)",
            "game_version": "mobile",
            "graphics_preset": "Custom"
        ]
    }

    func makeHeartbeatPayload(active: GvActiveSession?, openNow: Bool = false) -> [String: Any] {
        var activeDict: Any = NSNull()
        if let s = active {
            var d: [String: Any] = [
                "game": [
                    "title": s.title,
                    "storefront": s.storefront,
                    "developer": s.developer.isEmpty ? s.title : s.developer,
                    "genre": s.genre.isEmpty ? "Action" : s.genre,
                    "ownership_fmt": "Digital"
                ],
                "start_time": Self.isoTimestamp(s.startTime),
                "end_time": Self.isoTimestamp(Date()),
                "open_now": openNow,
                "avg_fps": 60.0,
                "avg_cpu": 0.0,
                "avg_gpu": 0.0,
                "peak_vram": 0,
                "driver_version": "iOS \(UIDevice.current.systemVersion)",
                "game_version": "mobile",
                "graphics_preset": "Custom"
            ]
            if let sn = s.sessionNum { d["session_num"] = sn }
            if let eid = s.entryId { d["entry_id"] = eid }
            activeDict = d
        }
        return [
            "specs": rigSpecs,
            "rig_name": rigName,
            "readiness": [
                "platform": "iOS",
                "background_shortcuts_ready": true,
                "game_only_filter": strictGameOnly,
                "tracked_custom_games": customTrackedGames.count
            ],
            "active_session": activeDict
        ]
    }
}
