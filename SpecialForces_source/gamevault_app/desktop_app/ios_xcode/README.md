# GameVault iOS Companion (Xcode / App Store)

Native SwiftUI iOS companion (`com.tyler-tejas.gamevault.ios`, iOS 16+) mirroring the desktop companion, formatted for iPhone.

## Features
- **Full Companion Parity**: Dashboard, Live Monitor, Library & Games (search/filter/add/edit/delete), Sessions & Performance, Player Stats, Catalog, Friends & Peers, and Account & Devices.
- **Game-Only Filtering**: `GvGameFilter.swift` blocks non-game apps (browsers, social/messaging, productivity, streaming, system apps, launchers, and GameVault itself) while recognizing popular games, your cloud GameVault library/catalog, and any custom games you add.
- **Background Tracking When App Is Closed (App Store-Compliant)**: iOS prevents third-party apps from silently scanning other apps in the background. `GvAppIntents.swift` provides silent (`openAppWhenRun = false`) **App Intents** (`Start Game Session`, `Stop Game Session`, `Log Game Session`, `GameVault Tracking Status`) designed for one-time **Apple Shortcuts App Automations** (*When `<Game>` is Opened / Closed → Run Immediately*). Sessions start/stop silently in the background even when GameVault isn't open, sync live to `/api/agent/heartbeat` and `/api/agent/session`, and buffer offline if needed.
- **Backend Sync & Offline Queue**: Uses `BGAppRefreshTask` plus foreground sync to flush queued offline sessions automatically.

## Uploading to App Store Connect

1. Create an App ID and App record in App Store Connect for bundle ID `com.tyler-tejas.gamevault.ios` (or change `PRODUCT_BUNDLE_IDENTIFIER` in `GameVaultCompanionIOS.xcodeproj`).
2. Complete Xcode first-launch setup on your Mac if prompted: `sudo xcodebuild -runFirstLaunch`.
3. Open `GameVaultCompanionIOS.xcodeproj` in Xcode → Signing & Capabilities → select your Apple Developer Team.
4. Set destination to **Any iOS Device (arm64)** → **Product → Archive** → **Distribute App → App Store Connect → Upload**.
5. Alternatively, set your Team ID in `ExportOptions.plist` or configure GitHub Actions secrets (`ASC_KEY_ID`, `ASC_ISSUER_ID`, `ASC_KEY_P8_BASE64`, `APPLE_TEAM_ID`) to run `.github/workflows/ios-appstore.yml`.
