# GameVault — Web App & Desktop Companion (CS2300 Phase 3, Special Forces)

**Team:** Tyler Matheny & Tejas Jillella  
**Live Deployment:** https://gamevault-tyler-tejas.vercel.app (Vercel + Supabase PostgreSQL)  
**Phase 3 Report:** `SpecialForces_report.pdf`  
**Project Overview & DB Design PDFs:** `../GameVault_Features_Overview.pdf`, `../GameVault_Database_Architecture_and_Design_Choices.pdf`

GameVault is a full-stack Flask + PostgreSQL video game backlog, completion, hardware telemetry, and social companion platform paired with native desktop applications across **Windows, macOS, Linux / SteamOS, and Chromebook**.

---

## Web Application Pages & Capabilities

| Route | Feature Area | Description |
|---|---|---|
| `/` | Dashboard (F7) | Library KPIs (total titles, completion rate, avg 1–10 rating, total hours, longest played), genre playtime bars, recent sessions, and live status pill across all connected PCs. |
| `/library` | Library (F3 + F5) | Search and filter owned titles by name, genre, platform, status (`Playing`, `Backlog`, `Completed`, `Dropped`, `Unfinished`), and max estimated hours, with PostgreSQL-derived progress (`LIB_ENTRY_PROGRESS`). |
| `/library/<entry_id>` | Entry Details | Session history, live in-game telemetry stats, detected multiplayer teammates, stat watchers, and linked player identities. |
| `/sessions/new` | Session Logging (F4) | Log PC play sessions bound to owned rigs (`PLAY_SESSION`) with automatic trigger-assigned session numbering. |
| `/performance` | Performance Analytics (F6) | Per-rig bottleneck analysis (`GPU-bound`, `CPU-bound`, or `Balanced`), FPS/CPU/GPU/VRAM averages, and driver or game patch FPS regression tracking. |
| `/stats` | Player Stats Hub | Per-game & searchable telemetry tables, automated save/log/registry/HTTP **Stat Watchers**, and live public API lookups for **Roblox, Minecraft (Mojang), Old School RuneScape, Chess.com, and Lichess**. |
| `/friends` | Friends & Peer Discovery | Find users by name, email, or game handle, accept friend connections, and match multiplayer teammates discovered in logs/lobbies (`SESSION_PEER`). |
| `/catalog` | Master Catalog (F1) | Manage Base Games, DLC Expansions, Developers, Genres, and Platforms enforced by PostgreSQL constraints and triggers. |
| `/accounts` | Account & Rigs (F2) | Profile and password settings, linked hardware rigs (`RIG_PROFILE`), supported resolutions (`720p`–`4K`), player handles (`PLAYER_IDENTITY`), login audits, and DB storage metrics. |
| `/monitor` | Live Monitor & App Downloads | 24/7 cloud monitor dashboard, multi-PC **Switch Tracked PC** selector, custom executable matching rules, and native desktop application downloads. |
| `/companion` | Universal Companion | Standalone web/PWA app view (`manifest.webmanifest` + `/sw.js`) for live cross-device telemetry streaming. |

- **Mobile-Responsive Navigation:** Automatically detects mobile browsers (`gv-mobile-browser`) to collapse the top navigation bar into a compact `Menu` / `Close` drawer and adapt grids to single-column touch layouts while keeping the desktop layout unchanged.

---

## Cross-Platform Desktop Companion Applications

Download the native application for your OS directly from **Live Monitor (`/monitor`)** while signed in — no shell scripts or terminal commands required:

| Platform | Download Format | Key Features |
|---|---|---|
| **Windows 10/11** | `GameVault-Companion-Windows.exe` (`/monitor/download/windows.exe`) | Native C#/.NET WinForms app compiled from `desktop_app/windows/GameVaultCompanion.cs`. Embeds user config via `GVCFG001` PE overlay, self-installs to `%LOCALAPPDATA%\GameVault\`, adds Start Menu & Desktop shortcuts, registers startup cleanly without `.vbs`/PowerShell scripts, tracks **ETW DXGI/DxgKrnl FPS** (avg, 1% low, min/max, frame times), CPU%, GPU%, VRAM MB, and displays a System Tray icon + draggable Mini FPS Overlay. |
| **macOS** | `GameVault-Companion-macOS.zip` → `GameVault Companion.app` (`/monitor/download/macos.zip`) | Double-clickable `.app` bundle with `AppIcon.icns`, automatic `LaunchAgent` background tracking, Mac hardware & installed game detection, Tkinter desktop UI, and a built-in native Cocoa `WKWebView` JXA fallback (`mac_webview.js`) if Python/Tk is unavailable. |
| **Linux / SteamOS** | `GameVault-Companion.deb` & `GameVault-Companion-Linux.tar.gz` | `.deb` installer (with desktop launcher, XDG autostart, and `python3` / `python3-tk` dependencies) for Ubuntu/Debian/Mint/Pop!\_OS, plus a portable tarball containing a compiled static x86\_64 launcher binary (`desktop_app/linux/launcher.c`) for SteamOS (Steam Deck), Fedora, and Arch. |
| **Chromebook (ChromeOS)** | 1-Click ChromeOS App & `GameVault-Companion-Chromebook.deb` | One-click PWA app install right to the Chromebook Shelf (no Linux needed) via `/manifest.webmanifest` + `/sw.js`, plus a double-clickable `.deb` package for Chromebooks with Linux (Crostini) enabled. |

### Companion Capabilities
- **10+ Storefront & Game Scanners:** Detects installed and running titles across **Steam, Epic Games Store, Xbox / Microsoft Store, itch.io (including `butler.db`), EA App / Origin, GOG Galaxy, Ubisoft Connect, Riot Client, Minecraft (Java & Bedrock), Roblox, Start Menu shortcuts, Heroic, and macOS apps**.
- **24/7 Cloud Sync & Multi-PC Switching:** Streams live telemetry to cloud PostgreSQL so every device you own can be monitored remotely from any other computer or mobile browser, while buffering offline sessions in `pending_sessions.jsonl`.
- **Game Name & Encoding Normalization:** Repairs UTF-8/Windows-1252 mojibake (such as `Rocket LeagueÂ®` or `HELLDIVERSâ„¢`) and strips trademark clutter across Windows, Unix companions, and backend ingestion.
- **Built-In App Authentication:** Pre-linked when downloaded while logged in, plus supports signing in or switching accounts directly inside the app via Email/Password (`POST /api/agent/login`) or 1-click browser authorization (`/authorize-companion`).
- **Silent Background Auto-Updates:** Installed Windows (`.exe`) and macOS / Linux / Chromebook (`desktop_companion.py`) companions automatically check SHA-256 hashes against `/api/agent/config` and `/api/agent/version`, download verified updates in the background when idle (`/api/agent/update/windows.exe` or `/api/agent/companion.py`), swap safely, and restart seamlessly.

---

## Project Layout

Inside `SpecialForces_source/gamevault_app/`:

- `app.py` — Flask web routes, session auth, cloud API (`/api/agent/*`, `/api/game/telemetry`), and OS app download endpoints.
- `monitor_service.py` — Database-backed `MONITOR_STATE`, multi-PC telemetry merging, catalog/library sync, title normalization, and public game API lookups.
- `desktop_packager.py` — Generates personalized `.exe` PE-overlay downloads, macOS `.app` zip bundles, Debian `.deb` installers, and Linux `.tar.gz` bundles in memory.
- `desktop_companion.py` — Cross-platform macOS / Linux / Chromebook live telemetry agent, Tkinter HUD, and in-app Sign-In dialog (`v2.1.0` SHA-256 auto-updater).
- `desktop_app/` — Native source and assets (`windows/GameVaultCompanion.cs`, `windows/app.manifest`, `linux/launcher.c`, `build_assets.py`, `.ico`/`.icns`/`.png` icons).
- `templates/` & `static/` — 18 HTML Jinja templates, CSS (`style.css`), compiled `static/downloads/GameVaultCompanion.exe`, SVG & PNG icons.
- `sql/` — Full PostgreSQL schema (`schema.sql` for local superuser init, `supabase_schema.sql` for Vercel + Supabase cloud deployment).

---

## Running Locally (Ubuntu / Debian)

Automated setup (installs PostgreSQL, Python venv, schema, and starts Flask on port `5000`):

```bash
cd SpecialForces_source/gamevault_app
./install.sh
```

Or manual setup:

```bash
cd SpecialForces_source/gamevault_app
sudo apt-get update && sudo apt-get install -y postgresql python3 python3-venv
sudo -u postgres psql -v ON_ERROR_STOP=1 -f sql/schema.sql
python3 -m venv .venv
. .venv/bin/activate
pip install -r requirements.txt
python app.py
```

Open `http://localhost:5000` and register or sign in.

---

## Environment Variables

| Variable | Default / Usage |
|---|---|
| `DATABASE_URL` / `POSTGRES_URL` | PostgreSQL connection URI (used for Supabase/Vercel cloud deployment; SSL enabled automatically for non-local hosts). |
| `GV_DB_HOST`, `GV_DB_PORT`, `GV_DB_NAME`, `GV_DB_USER`, `GV_DB_PASSWORD` | Local PostgreSQL fallback settings (`localhost`, `5432`, `gamevault`, `gamevault_app`, `GameVault#2300`). |
| `GV_SECRET` | Flask session secret (auto-generated and stored in `MONITOR_STATE` if unset). |
| `GV_AGENT_KEY` | Optional shared agent authentication key alongside per-user agent tokens. |
| `PORT` | HTTP bind port when running `app.py` directly (defaults to `5000`). |
| `GV_DEBUG` | Set to `1` to run Flask in debug mode locally. |
