import Foundation

enum GvGameFilterResult {
    case allowed(normalizedTitle: String, reason: String)
    case blocked(reason: String)
}

enum GvGameFilter {
    /// Non-game apps that must never be tracked even if passed into an automation.
    static let blockedNonGameApps: Set<String> = [
        // Browsers & web
        "safari", "chrome", "google chrome", "firefox", "edge", "microsoft edge", "brave", "opera", "arc", "duckduckgo",
        // Messaging & social
        "messages", "imessage", "phone", "facetime", "whatsapp", "telegram", "signal", "messenger",
        "instagram", "tiktok", "snapchat", "facebook", "twitter", "x", "threads", "reddit", "pinterest",
        "linkedin", "discord", "slack", "teams", "microsoft teams", "zoom", "skype", "groupme",
        // Email & productivity
        "mail", "gmail", "outlook", "spark", "calendar", "fantastical", "reminders", "notes", "notion",
        "obsidian", "pages", "numbers", "keynote", "word", "excel", "powerpoint", "google docs",
        "google sheets", "google drive", "dropbox", "onedrive", "files", "calculator", "contacts",
        "voice memos", "translate", "books", "kindle", "canvas", "blackboard",
        // Media & streaming
        "youtube", "youtube music", "netflix", "hulu", "disney+", "disney plus", "max", "hbo max",
        "prime video", "amazon prime", "apple tv", "twitch", "spotify", "apple music", "music",
        "podcasts", "audible", "soundcloud", "pandora", "shazam", "vlc", "plex",
        // System & utilities
        "settings", "app store", "shortcuts", "clock", "weather", "maps", "google maps", "waze",
        "photos", "camera", "wallet", "health", "fitness", "home", "find my", "tips", "compass",
        "measure", "magnifier", "stocks", "news", "journal", "freeform", "passwords", "authenticator",
        "gamevault", "gamevault companion", "gamevaultcompanionios",
        // Storefronts / launchers (not games)
        "steam", "steam mobile", "xbox", "playstation", "ps app", "epic games", "nintendo switch online",
        "roblox studio", "minecraft launcher", "curseforge",
        // Shopping, finance, travel
        "amazon", "ebay", "uber", "lyft", "doordash", "ubereats", "venmo", "cash app", "paypal", "chase"
    ]

    /// Popular iOS & cross-platform games recognized automatically out of the box.
    static let knownGames: [String] = [
        "minecraft", "roblox", "fortnite", "genshin impact", "honkai", "star rail", "zenless zone zero",
        "wuthering waves", "call of duty", "cod mobile", "warzone", "pubg", "apex legends", "free fire",
        "brawl stars", "clash royale", "clash of clans", "boom beach", "hay day", "squad busters",
        "pokemon go", "pokemon tcg", "pokemon unite", "mario kart", "super mario", "animal crossing",
        "balatro", "stardew valley", "terraria", "hades", "dead cells", "slay the spire", "among us",
        "rocket league", "sideswipe", "wild rift", "league of legends", "teamfight tactics", "tft",
        "hearthstone", "marvel snap", "diablo immortal", "grand theft auto", "gta", "red dead",
        "subway surfers", "temple run", "candy crush", "royal match", "monopoly go", "angry birds",
        "chess.com", "lichess", "old school runescape", "osrs", "runescape", "albion online",
        "valorant", "vampire survivors", "brotato", "bloons", "btd6", "geometry dash", "retro bowl",
        "ea sports fc", "ea fc", "efootball", "nba 2k", "madden", "asphalt", "real racing",
        "hollow knight", "celeste", "factorio", "subnautica", "cuphead", "don't starve", "risk of rain",
        "world of warcraft", "sonic", "zelda", "elden ring", "dark souls", "cyberpunk", "witcher",
        "stumble guys", "fall guys", "polytopia", "plague inc", "rebel inc", "altos", "monument valley",
        "sky children", "infinity nikki", "arknights", "fate grand order", "blue archive", "cookie run",
        "8 ball pool", "golf battle", "wordle", "crossword", "sudoku", "solitaire", "mahjong",
        "cut the rope", "fruit ninja", "jetpack joyride", "crossy road", "hill climb", "smash hit",
        "shadow fight", "mortal kombat", "injustice", "plants vs zombies", "pvz", "dragon ball",
        "one piece", "brawl", "archero", "survivor.io", "magic the gathering", "mtg arena", "yu-gi-oh",
        "counter-strike", "cs2", "csgo", "overwatch", "destiny", "halo", "helldivers", "warframe",
        "palworld", "lethal company", "phasmophobia", "rusted warfare", "into the breach", "mini metro",
        "ftl", "papers please", "citizen sleeper", "dredge", "dave the diver", "cult of the lamb"
    ]

    static func evaluate(
        rawTitle: String,
        allowCustomGames: Set<String> = [],
        libraryTitles: Set<String> = [],
        strictGameOnly: Bool = true
    ) -> GvGameFilterResult {
        let cleaned = rawTitle
            .replacingOccurrences(of: "™", with: "")
            .replacingOccurrences(of: "®", with: "")
            .trimmingCharacters(in: .whitespacesAndNewlines)

        guard !cleaned.isEmpty else {
            return .blocked(reason: "Please provide a game name.")
        }

        let low = cleaned.lowercased()

        // 1. Explicitly user-approved games always pass (unless it's literally GameVault itself).
        if low.contains("gamevault") {
            return .blocked(reason: "GameVault itself is excluded from game tracking.")
        }
        if allowCustomGames.contains(low) {
            return .allowed(normalizedTitle: cleaned, reason: "Matched your tracked games list")
        }

        // 2. Hard-block non-game apps so browsers/social/utilities never pollute sessions.
        if blockedNonGameApps.contains(low) || low.hasSuffix("launcher") || low.hasSuffix("settings") {
            return .blocked(reason: "\"\(cleaned)\" looks like a non-game app. GameVault only tracks games.")
        }

        // 3. Match user's cloud GameVault Library / Catalog.
        if libraryTitles.contains(where: { !$0.isEmpty && ($0 == low || (low.count >= 4 && $0.contains(low)) || ($0.count >= 4 && low.contains($0))) }) {
            return .allowed(normalizedTitle: cleaned, reason: "Matched your GameVault library/catalog")
        }

        // 4. Match built-in known game list.
        if knownGames.contains(where: { low == $0 || low.contains($0) }) {
            return .allowed(normalizedTitle: cleaned, reason: "Recognized game")
        }

        // 5. If strict game-only mode is on, block unknown titles until user adds them to Tracked Games.
        if strictGameOnly {
            return .blocked(reason: "\"\(cleaned)\" is not yet recognized as a game. Add it under Account → Tracked Games to enable auto-tracking while blocking non-game apps.")
        }

        return .allowed(normalizedTitle: cleaned, reason: "Custom game")
    }
}
