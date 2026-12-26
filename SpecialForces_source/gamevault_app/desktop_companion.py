#!/usr/bin/env python3
"""GameVault Cross-Platform Desktop Companion & Live Telemetry Agent.

Runs natively on macOS, Linux (Ubuntu/Debian/Fedora/Arch/SteamOS), and Chromebook
(ChromeOS Crostini Linux), using only Python 3's standard library. Automatically
detects hardware specs, installed games, running games, CPU/GPU/VRAM/memory usage,
records sessions directly to GameVault's cloud API even when the browser is closed,
queues offline sessions locally, and renders a dark-mode Tkinter Desktop Companion
showing live play across ALL your connected devices.
"""
from datetime import datetime
import argparse
import glob
import hashlib
import http.server
import json
import os
import platform
import queue
import re
import secrets
import shutil
import signal
import socket
import sqlite3
import ssl
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import webbrowser

try:
    import fcntl
except ImportError:
    fcntl = None

try:
    import tkinter as tk
    from tkinter import ttk
    HAS_TK = True
except Exception:
    tk = None
    ttk = None
    HAS_TK = False


DEFAULT_SERVER_URL = "https://gamevault-tyler-tejas.vercel.app"
APP_VERSION = "2.1.0"
ALLOWED_RES = ("720p", "1080p", "1440p", "4K")

_MOJIBAKE_RUN_RE = re.compile(r"[^\x00-\x7F]+")
_ZERO_WIDTH_RE = re.compile(r"[\u200b\u200c\u200d\ufeff]+")
_TRADEMARK_GLYPH_RE = re.compile(
    r"[ \t]*[\u00ae\u2122\u2120]+|[ \t]*[\(\[]\s*(?:TM|R|SM|tm)\s*[\)\]]"
)
_CP1252_EXTRA_REVERSE = {
    "\u0081": 0x81,
    "\u008d": 0x8D,
    "\u008f": 0x8F,
    "\u0090": 0x90,
    "\u009d": 0x9D,
}


def _char_to_cp1252_byte(ch):
    code = ord(ch)
    if code < 128:
        return code
    if ch in _CP1252_EXTRA_REVERSE:
        return _CP1252_EXTRA_REVERSE[ch]
    try:
        b = ch.encode("cp1252")
        if len(b) == 1:
            return b[0]
    except UnicodeEncodeError:
        pass
    if 0x80 <= code <= 0xFF:
        return code
    return None


def _decode_mojibake_run(run):
    """Repair contiguous UTF-8 bytes misdecoded as cp1252/latin1 while preserving genuine Unicode."""
    segments = []
    cur_bytes = bytearray()
    cur_orig = []

    def flush_bytes():
        nonlocal cur_bytes, cur_orig
        if not cur_bytes:
            return
        raw = bytes(cur_bytes)
        n = len(raw)
        i = 0
        while i < n:
            b0 = raw[i]
            seq_len = 0
            if 0xC2 <= b0 <= 0xDF and i + 1 < n and 0x80 <= raw[i + 1] <= 0xBF:
                seq_len = 2
            elif 0xE0 <= b0 <= 0xEF and i + 2 < n and 0x80 <= raw[i + 1] <= 0xBF and 0x80 <= raw[i + 2] <= 0xBF:
                seq_len = 3
            elif 0xF0 <= b0 <= 0xF4 and i + 3 < n and all(0x80 <= raw[i + k] <= 0xBF for k in (1, 2, 3)):
                seq_len = 4
            if seq_len:
                try:
                    decoded = raw[i:i + seq_len].decode("utf-8", "strict")
                    if decoded and "\ufffd" not in decoded and not any(
                        ord(c) < 32 or (0x7F <= ord(c) <= 0x9F) for c in decoded
                    ):
                        segments.append(decoded)
                        i += seq_len
                        continue
                except UnicodeDecodeError:
                    pass
            segments.append(cur_orig[i])
            i += 1
        cur_bytes = bytearray()
        cur_orig = []

    for ch in run:
        b = _char_to_cp1252_byte(ch)
        if b is None:
            flush_bytes()
            segments.append(ch)
        else:
            cur_bytes.append(b)
            cur_orig.append(ch)
    flush_bytes()
    return "".join(segments)


def fix_mojibake(text):
    """Repair single- or double-encoded UTF-8-as-Windows-1252/Latin-1 strings."""
    if text is None:
        return ""
    s = str(text)
    if not s or all(ord(c) < 128 for c in s):
        return s
    for _ in range(3):
        updated = _MOJIBAKE_RUN_RE.sub(lambda m: _decode_mojibake_run(m.group(0)), s)
        if updated == s:
            break
        s = updated
    return s


def clean_game_title(raw, default=""):
    """Normalize a game title: repair mojibake, strip trademark clutter, and collapse spaces."""
    if raw is None:
        return default
    s = fix_mojibake(raw)
    s = _ZERO_WIDTH_RE.sub("", s).replace("\u00a0", " ")
    s = _TRADEMARK_GLYPH_RE.sub("", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s or default

EXCLUDED_NAMES = {
    "python", "python3", "bash", "sh", "zsh", "fish", "dash", "tmux", "screen",
    "systemd", "dbus-daemon", "pipewire", "wireplumber", "pulseaudio", "xorg", "xwayland",
    "wayland", "gnome-shell", "kwin_wayland", "kwin_x11", "plasmashell", "sway",
    "chrome", "chromium", "google-chrome", "brave", "firefox", "safari", "msedge",
    "code", "cursor", "antigravity", "terminal", "gnome-terminal", "konsole", "kitty",
    "alacritty", "wezterm", "iterm2", "finder", "dock", "windowserver", "loginwindow",
    "steam", "steamwebhelper", "steamservice", "steamerrorreporter", "gameoverlayui", "gamescope", "reaper", "pressure-vessel",
    "wineserver", "wine-preloader", "wine64-preloader", "heroic", "lutris", "bottles", "legendary", "rare", "playnite",
    "epicgameslauncher", "epicwebhelper", "eadesktop", "ealauncher", "eabackgroundservice", "origin",
    "galaxyclient", "goggalaxy", "riotclientservices", "riotclientux", "battle.net", "ubisoftconnect", "ubisoftgamelauncher",
    "minecraftlauncher", "prismlauncher", "modrinth", "modrinth-app", "curseforge", "atlauncher", "multimc", "itch",
    "xboxpcapp", "gamelaunchhelper", "robloxplayerlauncher", "rockstarlauncher", "socialclubhelper",
    "unrealcefsubprocess", "qtwebengineprocess", "crashpad_handler", "crashreportclient",
    "discord", "spotify", "slack", "obs", "eoshost", "beservice", "easyanticheat", "upc",
}


def data_dir():
    sys_name = platform.system()
    if sys_name == "Darwin":
        base = os.path.expanduser("~/Library/Application Support/GameVault")
    elif sys_name == "Windows":
        base = os.path.join(os.environ.get("LOCALAPPDATA") or os.path.expanduser("~"), "GameVault")
    else:
        xdg = os.environ.get("XDG_DATA_HOME") or os.path.expanduser("~/.local/share")
        base = os.path.join(xdg, "gamevault")
    os.makedirs(base, exist_ok=True)
    return base


def detect_os_kind():
    sys_name = platform.system()
    if sys_name == "Darwin":
        return "macOS"
    if sys_name == "Windows":
        return "Windows"
    rel = platform.release().lower()
    if (
        os.path.exists("/dev/.cros_milestone")
        or os.path.exists("/usr/bin/garcon")
        or (bool(re.search(r"(^|[-._])cros($|[-._])", rel)) and "microsoft" not in rel)
        or os.environ.get("SOMMELIER_VERSION")
    ):
        return "Chromebook"
    return "Linux"


def _run(cmd, timeout=3.0):
    try:
        out = subprocess.check_output(cmd, stderr=subprocess.DEVNULL, timeout=timeout)
        return out.decode("utf-8", errors="replace").strip()
    except Exception:
        return ""


def _parse_standard_resolutions(width, height):
    res = []
    if width >= 1280 and height >= 720:
        res.append("720p")
    if width >= 1920 and height >= 1080:
        res.append("1080p")
    if width >= 2560 and height >= 1440:
        res.append("1440p")
    if width >= 3840 and height >= 2160:
        res.append("4K")
    return res or ["1080p"]


def get_computer_specs():
    os_kind = detect_os_kind()
    host = (socket.gethostname() or platform.node() or os_kind).split(".")[0]
    cpu_model = "Unknown CPU"
    gpu_model = "Integrated / System GPU"
    driver_ver = platform.release()[:30] or os_kind
    ram_gb = 8
    max_w, max_h = 1920, 1080
    model_hint = os_kind

    if os_kind == "macOS":
        cpu_model = _run(["sysctl", "-n", "machdep.cpu.brand_string"]) or cpu_model
        mem_bytes = _run(["sysctl", "-n", "hw.memsize"])
        if mem_bytes.isdigit():
            ram_gb = max(1, round(int(mem_bytes) / (1024 ** 3)))
        mac_ver = _run(["sw_vers", "-productVersion"])
        if mac_ver:
            driver_ver = f"macOS {mac_ver}"[:30]
        hw_info = _run(["system_profiler", "SPHardwareDataType"], timeout=5.0)
        for line in hw_info.splitlines():
            if "Model Name:" in line:
                model_hint = line.split(":", 1)[1].strip()
            elif "Chip:" in line and cpu_model == "Unknown CPU":
                cpu_model = line.split(":", 1)[1].strip()
        disp_info = _run(["system_profiler", "SPDisplaysDataType"], timeout=5.0)
        for line in disp_info.splitlines():
            if "Chipset Model:" in line:
                gpu_model = line.split(":", 1)[1].strip()
            elif "Resolution:" in line:
                m = re.search(r"(\d{3,5})\s*x\s*(\d{3,5})", line)
                if m:
                    max_w = max(max_w, int(m.group(1)))
                    max_h = max(max_h, int(m.group(2)))
    else:
        # Linux / SteamOS / ChromeOS Crostini
        try:
            with open("/proc/cpuinfo", "r", encoding="utf-8", errors="replace") as f:
                txt = f.read()
            m = re.search(r"^(?:model name|Hardware|Processor)\s*:\s*(.+)$", txt, re.M)
            if m:
                cpu_model = m.group(1).strip()[:100]
        except OSError:
            cpu_model = platform.processor() or cpu_model

        try:
            with open("/proc/meminfo", "r", encoding="utf-8", errors="replace") as f:
                for line in f:
                    if line.startswith("MemTotal:"):
                        kb = int(re.findall(r"\d+", line)[0])
                        ram_gb = max(1, round(kb / (1024 * 1024)))
                        break
        except Exception:
            pass

        if os_kind == "Chromebook":
            model_hint = "Chromebook"
            ver = _run(["cat", "/etc/debian_version"])
            driver_ver = f"ChromeOS Linux {ver}".strip()[:30]
        else:
            try:
                with open("/sys/class/dmi/id/product_name", "r", encoding="utf-8") as f:
                    pn = f.read().strip()
                if pn:
                    model_hint = pn[:30]
            except OSError:
                if os.path.exists("/etc/os-release"):
                    with open("/etc/os-release", "r", encoding="utf-8", errors="replace") as f:
                        m = re.search(r'^NAME="?([^"\n]+)"?', f.read(), re.M)
                        if m:
                            model_hint = m.group(1).strip()[:25]

        nvidia_name = _run(["nvidia-smi", "--query-gpu=name,driver_version", "--format=csv,noheader,nounits"])
        if nvidia_name and "," in nvidia_name:
            parts = [x.strip() for x in nvidia_name.splitlines()[0].split(",", 1)]
            gpu_model = parts[0][:100] or gpu_model
            if len(parts) > 1 and parts[1]:
                driver_ver = parts[1][:30]
        else:
            lspci_out = _run(["lspci"])
            for line in lspci_out.splitlines():
                if any(k in line for k in ("VGA compatible controller", "3D controller", "Display controller")):
                    gpu_model = line.split(":", 2)[-1].strip()[:100]
                    break
            if gpu_model == "Integrated / System GPU" and os_kind == "Chromebook":
                gpu_model = "Chromebook Virtio/Integrated GPU"

        xr = _run(["xrandr", "--current"], timeout=2.0)
        for m in re.finditer(r"(\d{3,5})x(\d{3,5})\s+\d+\.\d+\*", xr):
            max_w = max(max_w, int(m.group(1)))
            max_h = max(max_h, int(m.group(2)))

    rig_name = f"{host} ({model_hint})"
    if len(rig_name) > 60:
        rig_name = rig_name[:60].strip()

    return {
        "rig_name": rig_name,
        "cpu_model": cpu_model[:100] or "Unknown CPU",
        "gpu_model": gpu_model[:100] or "Unknown GPU",
        "driver_version": driver_ver[:30] or os_kind,
        "ram_gb": int(max(1, min(2048, ram_gb))),
        "resolutions": _parse_standard_resolutions(max_w, max_h),
    }


def _parse_acf(path):
    try:
        with open(path, "r", encoding="utf-8", errors="replace") as f:
            txt = f.read()
        appid = re.search(r'"appid"\s+"(\d+)"', txt)
        name = re.search(r'"name"\s+"([^"]+)"', txt)
        inst = re.search(r'"installdir"\s+"([^"]+)"', txt)
        if name:
            cleaned = clean_game_title(name.group(1))[:150]
            if cleaned:
                return {
                    "steam_appid": appid.group(1) if appid else "",
                    "title": cleaned,
                    "installdir": inst.group(1).strip() if inst else "",
                }
    except OSError:
        pass
    return None


def get_installed_games():
    games = []
    seen = set()
    os_kind = detect_os_kind()

    def add_game(title, storefront, developer="", genre="Action", exe="", install_dir="", version="unknown", steam_appid=""):
        clean = clean_game_title(title)
        if not clean:
            return
        if any(skip in clean.lower() for skip in ("steamworks common redist", "proton ", "steam linux runtime")):
            return
        storefront_clean = re.sub(r"\s+", " ", fix_mojibake(storefront or "Direct")).strip() or "Direct"
        dev_clean = re.sub(r"\s+", " ", fix_mojibake(developer or storefront_clean)).strip()
        genre_clean = re.sub(r"\s+", " ", fix_mojibake(genre or "Action")).strip()
        k = f"{clean.lower()}|{storefront_clean.lower()}"
        if k in seen:
            return
        seen.add(k)
        games.append({
            "title": clean[:150],
            "storefront": storefront_clean[:50],
            "developer": dev_clean[:100],
            "genre": genre_clean[:40],
            "exe": exe[:100],
            "install_dir": install_dir,
            "game_version": (version or "unknown")[:30],
            "steam_appid": steam_appid,
        })

    # 1. Steam library manifests (macOS, Linux, SteamOS, Chromebook)
    steam_roots = [
        os.path.expanduser("~/Library/Application Support/Steam"),
        os.path.expanduser("~/.local/share/Steam"),
        os.path.expanduser("~/.steam/steam"),
        os.path.expanduser("~/.var/app/com.valvesoftware.Steam/data/Steam"),
    ]
    for root in steam_roots:
        sa = os.path.join(root, "steamapps")
        if not os.path.isdir(sa):
            continue
        libs = [sa]
        vdf = os.path.join(sa, "libraryfolders.vdf")
        if os.path.isfile(vdf):
            try:
                with open(vdf, "r", encoding="utf-8", errors="replace") as f:
                    for pm in re.finditer(r'"path"\s+"([^"]+)"', f.read()):
                        p = os.path.join(pm.group(1).replace("\\\\", "/"), "steamapps")
                        if os.path.isdir(p) and p not in libs:
                            libs.append(p)
            except OSError:
                pass
        for lib in libs:
            for acf in glob.glob(os.path.join(lib, "appmanifest_*.acf")):
                meta = _parse_acf(acf)
                if meta:
                    idir = os.path.join(lib, "common", meta["installdir"]) if meta["installdir"] else ""
                    add_game(meta["title"], "Steam", "Steam", "Action", meta["installdir"], idir, steam_appid=meta["steam_appid"])

    # 2. Minecraft Java Edition
    for mc_dir in (os.path.expanduser("~/Library/Application Support/minecraft"), os.path.expanduser("~/.minecraft")):
        if os.path.isdir(mc_dir):
            add_game("Minecraft: Java Edition", "Minecraft Launcher", "Mojang Studios", "Adventure", "java", mc_dir)
            break

    # 3. Heroic / Epic / GOG on Linux/macOS
    for hc in glob.glob(os.path.expanduser("~/.config/heroic/store_cache/legendary_library.json")) + glob.glob(os.path.expanduser("~/Library/Application Support/heroic/store_cache/legendary_library.json")):
        try:
            with open(hc, "r", encoding="utf-8") as f:
                data = json.load(f)
            for item in (data.get("library") or data if isinstance(data, list) else []):
                if isinstance(item, dict) and item.get("is_installed"):
                    add_game(item.get("title"), "Epic Games", item.get("developer") or "Epic Games", "Action", "", (item.get("install") or {}).get("install_path") or "")
        except Exception:
            pass

    # 4. macOS native game apps in /Applications
    if os_kind == "macOS":
        for app_path in glob.glob("/Applications/*.app") + glob.glob(os.path.expanduser("~/Applications/*.app")):
            bname = os.path.basename(app_path)[:-4]
            low = bname.lower()
            if "launcher" in low:
                continue
            if any(g in low for g in ("minecraft", "roblox", "balatro", "stardew", "terraria", "factorio", "hades", "celeste", "hollow knight", "league of legends")):
                add_game(bname, "macOS App", bname, "Indie", bname + ".app", app_path)

    return games


def get_player_identities():
    ids = []
    seen = set()
    for mc_dir in (os.path.expanduser("~/Library/Application Support/minecraft"), os.path.expanduser("~/.minecraft")):
        acc_file = os.path.join(mc_dir, "launcher_accounts.json")
        if os.path.isfile(acc_file):
            try:
                with open(acc_file, "r", encoding="utf-8") as f:
                    data = json.load(f)
                for acc in (data.get("accounts") or {}).values():
                    prof = acc.get("minecraftProfile") or {}
                    name = (prof.get("name") or "").strip()
                    if name and ("mc", name.lower()) not in seen:
                        seen.add(("mc", name.lower()))
                        ids.append({"platform_name": "Minecraft Launcher", "player_name": name, "external_id": prof.get("id"), "source": "auto"})
            except Exception:
                pass
    return ids


class TelemetrySampler:
    """Cross-platform CPU, GPU (where exposed), and memory/VRAM usage sampler."""

    def __init__(self):
        self.os_kind = detect_os_kind()
        self._prev_cpu = None
        self.ncpu = os.cpu_count() or 1
        self.has_nvidia = bool(_run(["which", "nvidia-smi"]))
        self.amd_busy_paths = sorted(glob.glob("/sys/class/drm/card*/device/gpu_busy_percent"))
        self.amd_vram_paths = sorted(glob.glob("/sys/class/drm/card*/device/mem_info_vram_used"))

    def sample(self):
        cpu_pct = 0.0
        gpu_pct = 0.0
        vram_mb = 0
        if self.os_kind in ("Linux", "Chromebook"):
            try:
                with open("/proc/stat", "r", encoding="utf-8") as f:
                    fields = [int(x) for x in f.readline().split()[1:8]]
                idle = fields[3] + fields[4]
                total = sum(fields)
                if self._prev_cpu is not None:
                    dt = total - self._prev_cpu[1]
                    di = idle - self._prev_cpu[0]
                    if dt > 0:
                        cpu_pct = max(0.0, min(100.0, 100.0 * (dt - di) / dt))
                self._prev_cpu = (idle, total)
            except Exception:
                pass
            if self.has_nvidia:
                out = _run(["nvidia-smi", "--query-gpu=utilization.gpu,memory.used", "--format=csv,noheader,nounits"])
                if out and "," in out:
                    parts = [x.strip() for x in out.splitlines()[0].split(",", 1)]
                    try:
                        gpu_pct = float(parts[0])
                        vram_mb = int(float(parts[1]))
                    except ValueError:
                        pass
            elif self.amd_busy_paths:
                try:
                    with open(self.amd_busy_paths[0], "r", encoding="utf-8") as f:
                        gpu_pct = max(0.0, min(100.0, float(f.read().strip())))
                except Exception:
                    pass
                if self.amd_vram_paths:
                    try:
                        with open(self.amd_vram_paths[0], "r", encoding="utf-8") as f:
                            vram_mb = int(int(f.read().strip()) / (1024 * 1024))
                    except Exception:
                        pass
        else:
            out = _run(["ps", "-A", "-o", "%cpu"])
            if out:
                vals = []
                for ln in out.splitlines()[1:]:
                    try:
                        vals.append(float(ln.strip()))
                    except ValueError:
                        pass
                cpu_pct = max(0.0, min(100.0, sum(vals) / max(1, self.ncpu)))
        return {
            "cpu": round(cpu_pct, 1),
            "gpu": round(gpu_pct, 1),
            "vram_mb": int(vram_mb),
            "perf_counters": True,
            "vram_counters": bool(self.has_nvidia or self.amd_vram_paths),
            "etw_fps": False,
        }


def _list_processes():
    """Return list of {'pid', 'name', 'cmd', 'rss_mb'} dicts across macOS/Linux/ChromeOS."""
    procs = []
    if platform.system() in ("Linux",):
        for pdir in glob.glob("/proc/[0-9]*"):
            try:
                pid = int(os.path.basename(pdir))
                if pid <= 2:
                    continue
                with open(os.path.join(pdir, "comm"), "r", encoding="utf-8", errors="replace") as f:
                    name = f.read().strip()
                with open(os.path.join(pdir, "cmdline"), "rb") as f:
                    cmd = f.read().replace(b"\x00", b" ").decode("utf-8", errors="replace").strip()
                rss_mb = 0
                with open(os.path.join(pdir, "statm"), "r", encoding="utf-8") as f:
                    parts = f.read().split()
                    if len(parts) >= 2:
                        rss_mb = int(int(parts[1]) * 4096 / (1024 * 1024))
                procs.append({"pid": pid, "name": name, "cmd": cmd, "rss_mb": rss_mb})
            except Exception:
                continue
    else:
        out = _run(["ps", "-axo", "pid=,rss=,comm=,args="])
        for ln in out.splitlines():
            m = re.match(r"^\s*(\d+)\s+(\d+)\s+(\S+)\s*(.*)$", ln)
            if m:
                procs.append({
                    "pid": int(m.group(1)),
                    "rss_mb": max(0, round(int(m.group(2)) / 1024)),
                    "name": os.path.basename(m.group(3)),
                    "cmd": m.group(4).strip(),
                })
    return procs


def detect_active_game(installed_games, custom_rules, known_games):
    procs = _list_processes()
    my_pid = os.getpid()

    def valid(p):
        if p["pid"] == my_pid:
            return False
        low = (p["name"] or "").lower()
        if low in EXCLUDED_NAMES or "launcher" in low:
            return False
        if "desktop_companion.py" in (p["cmd"] or ""):
            return False
        return True

    candidates = [p for p in procs if valid(p)]

    # 1. Custom Rules
    for rule in custom_rules or []:
        exe = os.path.splitext((rule.get("exe") or "").lower())[0]
        wmatch = (rule.get("window_match") or "").lower()
        for p in candidates:
            if exe and (p["name"].lower() == exe or exe in p["cmd"].lower()):
                if wmatch and wmatch not in p["cmd"].lower():
                    continue
                return {
                    "pid": p["pid"],
                    "process_name": p["name"],
                    "rss_mb": p["rss_mb"],
                    "game": {
                        "title": clean_game_title(rule.get("title") or p["name"], default=p["name"])[:150],
                        "storefront": fix_mojibake(rule.get("storefront") or "Direct").strip()[:50],
                        "developer": fix_mojibake(rule.get("developer") or "Unknown").strip()[:100],
                        "genre": fix_mojibake(rule.get("genre") or "Action").strip()[:40],
                    },
                    "game_version": "unknown",
                    "graphics_preset": rule.get("graphics_preset") or "Custom",
                }

    # 2. Installed games (Steam install dirs, macOS .app bundles, Minecraft)
    for p in candidates:
        cmd_low = p["cmd"].lower()
        if p["name"].lower() in ("java", "javaw") and any(k in cmd_low for k in (".minecraft", "net.minecraft", "prismlauncher", "modrinth")):
            ver = "unknown"
            vm = re.search(r"--version\s+([^\s]+)", p["cmd"])
            if vm:
                ver = vm.group(1)[:30]
            return {
                "pid": p["pid"],
                "process_name": p["name"],
                "rss_mb": p["rss_mb"],
                "game": {"title": "Minecraft: Java Edition", "storefront": "Minecraft Launcher", "developer": "Mojang Studios", "genre": "Adventure"},
                "game_version": ver,
                "graphics_preset": "Custom",
            }
        for ig in installed_games or []:
            idir = (ig.get("install_dir") or "").lower()
            if idir and len(idir) >= 6 and idir in cmd_low and not any(x in cmd_low for x in ("crash", "redist", "setup", "updater", "helper", "launcher")):
                return {
                    "pid": p["pid"],
                    "process_name": p["name"],
                    "rss_mb": p["rss_mb"],
                    "game": {
                        "title": clean_game_title(ig.get("title"), default=p["name"])[:150],
                        "storefront": ig.get("storefront") or "PC",
                        "developer": ig.get("developer") or "Unknown",
                        "genre": ig.get("genre") or "Action",
                    },
                    "game_version": ig.get("game_version") or "unknown",
                    "graphics_preset": "Custom",
                }

    # 3. Known catalog titles matching process / cmdline
    for p in candidates:
        comb = (p["name"] + " " + p["cmd"]).lower()
        for kg in known_games or []:
            kt = clean_game_title(kg.get("title")).lower()
            if len(kt) >= 5 and kt in comb and "python" not in p["name"].lower():
                return {
                    "pid": p["pid"],
                    "process_name": p["name"],
                    "rss_mb": p["rss_mb"],
                    "game": {"title": clean_game_title(kg.get("title"), default=p["name"])[:150], "storefront": "Direct", "developer": "Unknown", "genre": "Action"},
                    "game_version": "unknown",
                    "graphics_preset": "Custom",
                }
    return None


class ApiClient:
    def __init__(self, server_url, agent_key):
        self.server_url = server_url.rstrip("/")
        self.agent_key = agent_key.strip()
        self.last_ok = False

    def request(self, method, path, body=None, timeout=15):
        url = self.server_url + path
        headers = {"User-Agent": f"GameVaultCompanion/{APP_VERSION} ({detect_os_kind()})"}
        if self.agent_key:
            headers["X-GV-Agent-Key"] = self.agent_key
        data = None
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            headers["Content-Type"] = "application/json; charset=utf-8"
        req = urllib.request.Request(url, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                self.last_ok = True
                return json.loads(resp.read().decode("utf-8"))
        except Exception:
            self.last_ok = False
            return None

    def download_bytes(self, path_or_url, timeout=30):
        url = path_or_url if path_or_url.startswith("http") else (self.server_url + path_or_url)
        headers = {"User-Agent": f"GameVaultCompanion/{APP_VERSION} ({detect_os_kind()})"}
        if self.agent_key:
            headers["X-GV-Agent-Key"] = self.agent_key
        req = urllib.request.Request(url, headers=headers, method="GET")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return resp.read()
        except Exception:
            return None


def _file_sha256(path):
    try:
        h = hashlib.sha256()
        with open(path, "rb") as f:
            while True:
                chunk = f.read(65536)
                if not chunk:
                    break
                h.update(chunk)
        return h.hexdigest()
    except OSError:
        return ""


class CompanionAgent:
    def __init__(self, server_url, agent_key, user_name, show_ui=True, viewer_only=False):
        self.base_dir = data_dir()
        self.os_kind = detect_os_kind()
        self.api = ApiClient(server_url, agent_key)
        self.user_name = user_name or "Player"
        self.show_ui = show_ui
        self.viewer_only = viewer_only
        self.pending_file = os.path.join(self.base_dir, "pending_sessions.jsonl")
        self.cache_file = os.path.join(self.base_dir, "overview_cache.json")
        self.show_flag = os.path.join(self.base_dir, "show_ui.flag")

        self.specs = get_computer_specs()
        self.installed_games = get_installed_games()
        self.identities = get_player_identities()
        self.sampler = TelemetrySampler()

        self.custom_rules = []
        self.known_games = []
        self.cached_overview = self._load_cache()
        self.current_session = None
        self.last_overview_at = 0.0
        self.last_config_at = 0.0
        self.last_scan_at = 0.0
        self.last_idle_at = 0.0
        self.last_update_attempt = 0.0
        self.last_scan_id = 0
        self.local_sha256 = _file_sha256(os.path.abspath(__file__))
        self.pending_restart_exec = None
        self.ui_visible = bool(show_ui)

        self.lock = threading.Lock()
        self.snapshot = {}
        self.cmd_q = queue.Queue()
        self.stop_event = threading.Event()

    def _load_cache(self):
        if os.path.isfile(self.cache_file):
            try:
                with open(self.cache_file, "r", encoding="utf-8") as f:
                    return json.load(f)
            except Exception:
                pass
        return None

    def pending_count(self):
        if not os.path.isfile(self.pending_file):
            return 0
        try:
            with open(self.pending_file, "r", encoding="utf-8") as f:
                return sum(1 for ln in f if ln.strip())
        except OSError:
            return 0

    def queue_offline(self, payload):
        try:
            with open(self.pending_file, "a", encoding="utf-8") as f:
                f.write(json.dumps(payload) + "\n")
        except OSError:
            pass

    def flush_offline(self):
        if not os.path.isfile(self.pending_file):
            return
        try:
            with open(self.pending_file, "r", encoding="utf-8") as f:
                lines = [ln.strip() for ln in f if ln.strip()]
        except OSError:
            return
        if not lines:
            return
        rem = []
        for ln in lines:
            try:
                obj = json.loads(ln)
                res = self.api.request("POST", "/api/agent/session", obj)
                if not (res and res.get("ok")):
                    rem.append(ln)
            except Exception:
                rem.append(ln)
        if not rem:
            try:
                os.remove(self.pending_file)
            except OSError:
                pass
        else:
            try:
                with open(self.pending_file, "w", encoding="utf-8") as f:
                    for ln in rem:
                        f.write(ln + "\n")
            except OSError:
                pass

    def sync_rig_and_games(self, scan_id=None):
        self.specs = get_computer_specs()
        self.installed_games = get_installed_games()
        self.identities = get_player_identities()
        snap = self.sampler.sample()
        self.api.request("POST", "/api/agent/register-rig", {
            "rig_name": self.specs["rig_name"],
            "specs": self.specs,
            "readiness": {
                "perf_counters": snap["perf_counters"],
                "vram_counters": snap["vram_counters"],
                "etw_fps": snap["etw_fps"],
            },
            "player_identities": self.identities,
        })
        body = {
            "rig_name": self.specs["rig_name"],
            "games": self.installed_games,
            "player_identities": self.identities,
        }
        if scan_id is not None:
            body["scan_id"] = scan_id
        self.api.request("POST", "/api/agent/installed-games", body)
        self.last_scan_at = time.time()

    def try_self_update(self, cu, force=False):
        if not isinstance(cu, dict) or self.viewer_only or self.current_session:
            return False
        remote_sha = (cu.get("companion_py_sha256") or "").strip().lower()
        remote_url = (cu.get("companion_py_url") or "/api/agent/companion.py").strip()
        if not remote_sha or not self.local_sha256 or remote_sha == self.local_sha256.lower():
            return False
        now = time.time()
        if not force and (now - self.last_update_attempt) < 300.0:
            return False
        self.last_update_attempt = now

        data = self.api.download_bytes(remote_url)
        if not data or hashlib.sha256(data).hexdigest().lower() != remote_sha:
            return False
        try:
            compile(data.decode("utf-8"), "desktop_companion.py", "exec")
        except Exception:
            return False

        self_path = os.path.abspath(__file__)
        user_comp = os.path.join(self.base_dir, "desktop_companion.py")
        target_path = None
        for cand in (self_path, user_comp):
            tmp = cand + ".update.tmp"
            try:
                os.makedirs(os.path.dirname(cand), exist_ok=True)
                with open(tmp, "wb") as f:
                    f.write(data)
                os.chmod(tmp, 0o755)
                os.replace(tmp, cand)
                target_path = cand
                break
            except OSError:
                try:
                    if os.path.isfile(tmp):
                        os.remove(tmp)
                except OSError:
                    pass
        if not target_path:
            return False

        py_bin = sys.executable or shutil.which("python3") or "python3"
        next_args = ["--wait-pid", str(os.getpid())]
        next_args.append("--show-ui" if self.ui_visible else "--background")
        if not self.ui_visible:
            next_args.append("--no-gui")
        self.pending_restart_exec = [py_bin, target_path] + next_args
        self.stop_event.set()
        return True

    def refresh_overview(self, force=False):
        now = time.time()
        if force or (now - self.last_overview_at) >= 4.0:
            ov = self.api.request("GET", "/api/agent/overview")
            self.last_overview_at = now
            if ov and ov.get("ok"):
                self.cached_overview = ov
                if ov.get("user"):
                    badges = (" [ADMIN]" if ov["user"].get("is_admin") else "") + (" [FOUNDER]" if ov["user"].get("has_founder_pass") else "")
                    self.user_name = (f"{ov['user'].get('first_name', '')} {ov['user'].get('last_name', '')}".strip() or self.user_name) + badges
                try:
                    with open(self.cache_file, "w", encoding="utf-8") as f:
                        json.dump(ov, f)
                except OSError:
                    pass

    def flush_session(self, sess):
        if not sess:
            return
        end_dt = datetime.now().replace(microsecond=0)
        if end_dt <= sess["start_dt"]:
            end_dt = datetime.fromtimestamp(sess["start_dt"].timestamp() + 1)
        n = max(1, sess["samples"])
        payload = {
            "rig": self.specs,
            "rig_name": self.specs["rig_name"],
            "game": sess["game"],
            "start_time": sess["start_dt"].isoformat(timespec="seconds"),
            "end_time": end_dt.isoformat(timespec="seconds"),
            "avg_fps": 0.0,
            "avg_cpu": round(sess["sum_cpu"] / n, 2),
            "avg_gpu": round(sess["sum_gpu"] / n, 2),
            "peak_vram": int(sess["peak_vram"]),
            "driver_version": self.specs["driver_version"],
            "game_version": sess["game_version"],
            "graphics_preset": sess["graphics_preset"],
            "player_name": sess["player_name"],
            "session_num": sess.get("session_num"),
        }
        res = self.api.request("POST", "/api/agent/session", payload)
        if res and res.get("ok"):
            self.refresh_overview(force=True)
        else:
            self.queue_offline(payload)

    def _update_snapshot(self, snap):
        ov = self.cached_overview or {}
        mon = ov.get("monitor") or {}
        with self.lock:
            self.snapshot = {
                "server_url": self.api.server_url,
                "os_kind": self.os_kind,
                "user_name": self.user_name,
                "rig_name": self.specs["rig_name"],
                "specs": self.specs,
                "cloud_online": self.api.last_ok,
                "pending_count": self.pending_count(),
                "last_sync": datetime.now().strftime("%H:%M:%S"),
                "local_snap": snap,
                "local_session": dict(self.current_session) if self.current_session else None,
                "overview": ov,
                "installed": self.installed_games,
                "monitor": mon,
            }

    def run_loop(self):
        if not self.viewer_only:
            cfg = self.api.request("GET", "/api/agent/config")
            if cfg and cfg.get("ok"):
                self.custom_rules = cfg.get("custom_rules") or []
                self.known_games = cfg.get("known_games") or []
                if cfg.get("active_user"):
                    u = cfg["active_user"]
                    self.user_name = f"{u.get('first_name', '')} {u.get('last_name', '')}".strip() or self.user_name
                if self.try_self_update(cfg.get("companion_update") or {}):
                    return
                self.last_config_at = time.time()
            self.sync_rig_and_games()
        self.refresh_overview(force=True)

        while not self.stop_event.is_set():
            try:
                while True:
                    cmd, arg = self.cmd_q.get_nowait()
                    if cmd == "refresh":
                        self.refresh_overview(force=True)
                    elif cmd == "scan" and not self.viewer_only:
                        self.sync_rig_and_games(self.last_scan_id)
                        self.refresh_overview(force=True)
                    elif cmd == "switch_rig":
                        self.api.request("POST", "/api/agent/select-rig", {"rig_name": arg})
                        self.refresh_overview(force=True)
            except queue.Empty:
                pass

            now = time.time()
            if not self.viewer_only:
                if now - self.last_config_at >= 10.0:
                    cfg = self.api.request("GET", "/api/agent/config")
                    if cfg and cfg.get("ok"):
                        self.custom_rules = cfg.get("custom_rules") or []
                        self.known_games = cfg.get("known_games") or []
                        self.flush_offline()
                        if self.try_self_update(cfg.get("companion_update") or {}):
                            return
                    self.last_config_at = now

                if now - self.last_scan_at >= 60.0:
                    self.sync_rig_and_games()

                snap = self.sampler.sample()
                det = detect_active_game(self.installed_games, self.custom_rules, self.known_games)

                if det and self.current_session and (det["pid"] != self.current_session["pid"] or det["game"]["title"] != self.current_session["game"]["title"]):
                    self.flush_session(self.current_session)
                    self.current_session = None
                if not det and self.current_session:
                    self.flush_session(self.current_session)
                    self.current_session = None

                if det:
                    if not self.current_session:
                        pname = self.identities[0]["player_name"] if self.identities else self.user_name.split()[0]
                        self.current_session = {
                            "pid": det["pid"],
                            "process_name": det["process_name"],
                            "game": det["game"],
                            "game_version": det["game_version"],
                            "graphics_preset": det["graphics_preset"],
                            "player_name": pname,
                            "start_dt": datetime.now().replace(microsecond=0),
                            "samples": 0,
                            "live_cpu": 0.0,
                            "live_gpu": 0.0,
                            "sum_cpu": 0.0,
                            "sum_gpu": 0.0,
                            "peak_vram": 0,
                            "session_num": None,
                            "entry_id": None,
                        }
                    cs = self.current_session
                    cs["samples"] += 1
                    cs["live_cpu"] = snap["cpu"]
                    cs["live_gpu"] = snap["gpu"]
                    cs["sum_cpu"] += snap["cpu"]
                    cs["sum_gpu"] += snap["gpu"]
                    vram_val = snap["vram_mb"] if snap["vram_mb"] > 0 else det.get("rss_mb", 0)
                    cs["peak_vram"] = max(cs["peak_vram"], int(vram_val))
                    elapsed = round(time.time() - cs["start_dt"].timestamp(), 1)
                    n = max(1, cs["samples"])
                    end_now = datetime.now().replace(microsecond=0)
                    if end_now <= cs["start_dt"]:
                        end_now = datetime.fromtimestamp(cs["start_dt"].timestamp() + 1)
                    hb = self.api.request("POST", "/api/agent/heartbeat", {
                        "rig_name": self.specs["rig_name"],
                        "specs": self.specs,
                        "readiness": {
                            "perf_counters": snap["perf_counters"],
                            "vram_counters": snap["vram_counters"],
                            "etw_fps": snap["etw_fps"],
                        },
                        "active_session": {
                            "open_now": cs["samples"] == 1,
                            "pid": cs["pid"],
                            "process_name": cs["process_name"],
                            "game": cs["game"],
                            "game_version": cs["game_version"],
                            "driver_version": self.specs["driver_version"],
                            "graphics_preset": cs["graphics_preset"],
                            "player_name": cs["player_name"],
                            "start_time": cs["start_dt"].isoformat(timespec="seconds"),
                            "end_time": end_now.isoformat(timespec="seconds"),
                            "elapsed_sec": elapsed,
                            "live_fps": 0.0,
                            "live_cpu": cs["live_cpu"],
                            "live_gpu": cs["live_gpu"],
                            "live_vram": cs["peak_vram"],
                            "avg_fps": 0.0,
                            "avg_cpu": round(cs["sum_cpu"] / n, 2),
                            "avg_gpu": round(cs["sum_gpu"] / n, 2),
                            "peak_vram": cs["peak_vram"],
                            "session_num": cs.get("session_num"),
                            "entry_id": cs.get("entry_id"),
                        },
                    })
                    if hb and hb.get("ok"):
                        if hb.get("session_num"):
                            cs["session_num"] = hb["session_num"]
                        if hb.get("entry_id"):
                            cs["entry_id"] = hb["entry_id"]
                        req_scan = int(hb.get("scan_requested_id") or 0)
                        if req_scan > self.last_scan_id:
                            self.last_scan_id = req_scan
                            self.sync_rig_and_games(req_scan)
                else:
                    if now - self.last_idle_at >= 2.0:
                        hb = self.api.request("POST", "/api/agent/heartbeat", {
                            "rig_name": self.specs["rig_name"],
                            "specs": self.specs,
                            "readiness": {
                                "perf_counters": snap["perf_counters"],
                                "vram_counters": snap["vram_counters"],
                                "etw_fps": snap["etw_fps"],
                            },
                            "active_session": None,
                        })
                        if hb and hb.get("ok"):
                            req_scan = int(hb.get("scan_requested_id") or 0)
                            if req_scan > self.last_scan_id:
                                self.last_scan_id = req_scan
                                self.sync_rig_and_games(req_scan)
                        self.last_idle_at = now
            else:
                snap = self.sampler.sample()

            self.refresh_overview(force=False)
            self._update_snapshot(snap)
            self.stop_event.wait(1.0)

        if self.current_session and not self.viewer_only:
            self.flush_session(self.current_session)


def run_tk_companion(agent):
    root = tk.Tk()
    root.title(f"GameVault Desktop Companion ({agent.os_kind})")
    root.geometry("980x650")
    root.minsize(740, 500)
    BG, CARD, CARD2, TEXT, MUTED, ACCENT, GREEN, RED = (
        "#0b1020", "#141b33", "#1a2240", "#ecf0ff", "#98a4c9", "#5c7cfa", "#34d399", "#f87171"
    )
    root.configure(bg=BG)

    style = ttk.Style(root)
    try:
        style.theme_use("clam")
    except Exception:
        pass
    style.configure("TNotebook", background=BG, borderwidth=0)
    style.configure("TNotebook.Tab", background=CARD2, foreground=MUTED, padding=(12, 6))
    style.map("TNotebook.Tab", background=[("selected", ACCENT)], foreground=[("selected", "#ffffff")])
    style.configure("Treeview", background=CARD, foreground=TEXT, fieldbackground=CARD, rowheight=26, borderwidth=0)
    style.configure("Treeview.Heading", background=CARD2, foreground=MUTED, relief="flat")

    top = tk.Frame(root, bg=CARD, padx=14, pady=10)
    top.pack(fill="x")
    r1 = tk.Frame(top, bg=CARD)
    r1.pack(fill="x")
    tk.Label(r1, text="GameVault Desktop Companion", bg=CARD, fg="#ffffff", font=("Segoe UI", 13, "bold")).pack(side="left")
    lbl_cloud = tk.Label(r1, text="[SYNC] Connecting...", bg=CARD, fg=GREEN, font=("Segoe UI", 10, "bold"), padx=14)
    lbl_cloud.pack(side="left")
    lbl_meta = tk.Label(r1, text="", bg=CARD, fg=MUTED, font=("Segoe UI", 9))
    lbl_meta.pack(side="right")

    r2 = tk.Frame(top, bg=CARD, pady=6)
    r2.pack(fill="x")
    tk.Label(r2, text="Tracked PC:", bg=CARD, fg=MUTED, font=("Segoe UI", 9, "bold")).pack(side="left", padx=(0, 6))
    rig_var = tk.StringVar(value="Auto (Active / Latest PC)")
    cbo_rig = ttk.Combobox(r2, textvariable=rig_var, state="readonly", width=34)
    cbo_rig.pack(side="left", padx=(0, 10))
    pending_rig_until = [0.0, ""]

    def on_rig_change(_ev=None):
        val = rig_var.get()
        pending_rig_until[0] = time.time() + 4.0
        pending_rig_until[1] = val
        agent.cmd_q.put(("switch_rig", "auto" if val.startswith("Auto") else val))

    cbo_rig.bind("<<ComboboxSelected>>", on_rig_change)

    def dark_btn(parent, text, cmd, primary=False, padx=10, pady=5):
        bg_c = ACCENT if primary else CARD2
        bd_c = ACCENT if primary else "#2a3150"
        lbl = tk.Label(
            parent, text=text, bg=bg_c, fg="#ffffff",
            font=("Segoe UI", 9, "bold"), padx=padx, pady=pady, cursor="hand2",
            highlightbackground=bd_c, highlightthickness=1,
        )
        lbl.bind("<Button-1>", lambda _e: cmd())
        lbl.bind("<Enter>", lambda _e: lbl.config(bg="#6f8cff" if primary else "#263159"))
        lbl.bind("<Leave>", lambda _e: lbl.config(bg=bg_c))
        return lbl

    def make_tab_switcher(parent):
        bar = tk.Frame(parent, bg=CARD2, padx=6, pady=4)
        bar.pack(fill="x")
        host = tk.Frame(parent, bg=BG)
        host.pack(fill="both", expand=True)
        pages = []
        active = [None]

        def select(name):
            for nm, fr, btn in pages:
                if nm == name:
                    fr.pack(fill="both", expand=True)
                    btn.config(bg=ACCENT, fg="#ffffff")
                    active[0] = nm
                else:
                    fr.pack_forget()
                    btn.config(bg=CARD2, fg=MUTED)

        def add(fr, name):
            for nm, _, _ in pages:
                if nm == name:
                    return
            btn = tk.Label(bar, text=name, bg=CARD2, fg=MUTED, font=("Segoe UI", 9, "bold"),
                           padx=12, pady=6, cursor="hand2")
            btn.pack(side="left", padx=(0, 4))
            btn.bind("<Button-1>", lambda _e, n=name: select(n))
            pages.append((name, fr, btn))
            if active[0] is None:
                select(name)

        def remove(name):
            for i, (nm, fr, btn) in enumerate(pages):
                if nm == name:
                    fr.pack_forget()
                    btn.destroy()
                    pages.pop(i)
                    if active[0] == name and pages:
                        select(pages[0][0])
                    break

        return host, add, remove, select

    def mk_btn(text, cmd, primary=False):
        return dark_btn(r2, text, cmd, primary=primary, padx=10, pady=4)

    mk_btn("Scan Games", lambda: agent.cmd_q.put(("scan", None))).pack(side="left", padx=4)
    mk_btn("Sync Now", lambda: agent.cmd_q.put(("refresh", None))).pack(side="left", padx=4)
    mk_btn("Open Web App", lambda: webbrowser.open(agent.api.server_url), primary=True).pack(side="left", padx=4)

    def on_switch_account():
        new_cfg = prompt_tk_sign_in(agent.api.server_url, parent=root)
        if new_cfg and new_cfg.get("agent_key"):
            save_config(new_cfg["server_url"], new_cfg["agent_key"], new_cfg.get("user_name") or "Player")
            agent.api.server_url = new_cfg["server_url"].rstrip("/")
            agent.api.agent_key = new_cfg["agent_key"]
            agent.user_name = new_cfg.get("user_name") or agent.user_name
            agent.cmd_q.put(("scan", None))
            agent.cmd_q.put(("refresh", None))

    def on_check_updates():
        ver = agent.api.request("GET", "/api/agent/version")
        if not ver or not ver.get("ok"):
            messagebox.showwarning("GameVault Updates", f"Could not reach {agent.api.server_url}.", parent=root)
            return
        r_sha = (ver.get("companion_py_sha256") or "").strip().lower()
        if r_sha and agent.local_sha256 and r_sha == agent.local_sha256.lower():
            messagebox.showinfo("GameVault Updates", f"You are up to date (v{ver.get('version', APP_VERSION)}).", parent=root)
            return
        if messagebox.askyesno("Update Available", f"A newer version is available on {agent.api.server_url}. Download and restart now?", parent=root):
            if agent.try_self_update(ver, force=True):
                root.destroy()
            else:
                messagebox.showerror("GameVault Updates", "Update download/verification failed (or a session is currently active).", parent=root)

    mk_btn("Check Updates", on_check_updates).pack(side="left", padx=4)
    mk_btn("Switch Account", on_switch_account).pack(side="left", padx=4)

    nb_wrap = tk.Frame(root, bg=BG, padx=10, pady=10)
    nb_wrap.pack(fill="both", expand=True)
    nb_host, nb_add, nb_remove, nb_select = make_tab_switcher(nb_wrap)

    def api_action(method, path, body=None, ok_msg=None):
        res = agent.api.request(method, path, body or {})
        if not res or not res.get("ok"):
            err = (res or {}).get("error") or "Request failed (server unreachable)."
            messagebox.showwarning("GameVault", err, parent=root)
            return False
        agent.cmd_q.put(("refresh", None))
        if ok_msg:
            messagebox.showinfo("GameVault", ok_msg, parent=root)
        return True

    def open_form_dialog(title, fields, on_submit):
        dlg = tk.Toplevel(root)
        dlg.title(title)
        dlg.configure(bg=BG)
        dlg.resizable(False, False)
        dlg.transient(root)
        dlg.grab_set()
        widgets = {}
        for f in fields:
            tk.Label(dlg, text=f["label"], bg=BG, fg=MUTED, font=("Segoe UI", 8, "bold"), anchor="w").pack(fill="x", padx=16, pady=(10, 2))
            if f.get("choices"):
                var = tk.StringVar(value=f.get("value") or f["choices"][0])
                w = ttk.Combobox(dlg, textvariable=var, values=f["choices"], state="readonly", width=40)
                w.pack(fill="x", padx=16)
                widgets[f["key"]] = var
            else:
                var = tk.StringVar(value=str(f.get("value") or ""))
                w = tk.Entry(dlg, textvariable=var, bg=CARD2, fg="#ffffff", insertbackground="#ffffff",
                             relief="flat", show="*" if f.get("password") else "", width=42)
                w.pack(fill="x", padx=16, ipady=4)
                widgets[f["key"]] = var

        def submit():
            vals = {k: v.get().strip() for k, v in widgets.items()}
            if on_submit(vals, dlg):
                dlg.destroy()

        bf = tk.Frame(dlg, bg=BG, pady=12)
        bf.pack(fill="x", padx=16)
        dark_btn(bf, "Save", submit, primary=True, padx=14, pady=5).pack(side="right")
        dark_btn(bf, "Cancel", dlg.destroy, padx=12, pady=5).pack(side="right", padx=(0, 8))

    def make_tree(parent, cols):
        tr = ttk.Treeview(parent, columns=cols, show="headings")
        for c in cols:
            tr.heading(c, text=c)
            tr.column(c, width=110, anchor="w")
        tr.pack(fill="both", expand=True, pady=(6, 0))
        return tr

    def fill_tree(tr, rows):
        sel_key = None
        sel = tr.selection()
        if sel:
            vals = tr.item(sel[0], "values")
            if vals:
                sel_key = (str(vals[0]), str(vals[1]) if len(vals) > 1 else "")
        y0 = tr.yview()[0] if tr.get_children() else 0.0
        tr.delete(*tr.get_children())
        target_iid = None
        for r in rows:
            iid = tr.insert("", "end", values=r)
            if sel_key and r and (str(r[0]), str(r[1]) if len(r) > 1 else "") == sel_key:
                target_iid = iid
        if target_iid:
            tr.selection_set(target_iid)
            tr.focus(target_iid)
        if y0 > 0:
            tr.yview_moveto(y0)

    def selected_idx(tr):
        sel = tr.selection()
        if not sel:
            return -1
        return tr.index(sel[0])

    # State caches for interactive tabs
    state_cache = {
        "ov": {}, "lib": [], "sess": [], "stats": [], "watchers": [],
        "cat": [], "friends": [], "peers": [], "rigs": [], "ids": [], "rules": [], "admin": []
    }

    # 1. Dashboard Tab
    t_dash = tk.Frame(nb_host, bg=BG, padx=10, pady=10)
    nb_add(t_dash, "Dashboard")
    dash_kpis = tk.Frame(t_dash, bg=BG)
    dash_kpis.pack(fill="x")
    dash_vals = {}
    for idx, (k, cap) in enumerate([("total", "Total Titles"), ("rate", "Completion Rate"), ("rating", "Avg Rating (1-10)"), ("hours", "Total Hours"), ("longest", "Longest Played")]):
        f = tk.Frame(dash_kpis, bg=CARD, padx=10, pady=8)
        f.pack(side="left", fill="both", expand=True, padx=(0 if idx == 0 else 6, 0))
        v = tk.Label(f, text="-", bg=CARD, fg=ACCENT if idx == 0 else "#ffffff", font=("Segoe UI", 13, "bold"), anchor="w")
        v.pack(fill="x")
        tk.Label(f, text=cap, bg=CARD, fg=MUTED, font=("Segoe UI", 8), anchor="w").pack(fill="x")
        dash_vals[k] = v
    lbl_dash_sub = tk.Label(t_dash, text="", bg=CARD, fg=MUTED, font=("Segoe UI", 9, "bold"), anchor="w", padx=12, pady=8)
    lbl_dash_sub.pack(fill="x", pady=8)
    dash_split = tk.Frame(t_dash, bg=BG)
    dash_split.pack(fill="both", expand=True)
    dg_left = tk.Frame(dash_split, bg=CARD, padx=10, pady=8)
    dg_left.pack(side="left", fill="both", expand=True, padx=(0, 8))
    tk.Label(dg_left, text="Playtime by Primary Genre", bg=CARD, fg="#ffffff", font=("Segoe UI", 10, "bold"), anchor="w").pack(fill="x")
    tr_dash_genres = make_tree(dg_left, ("Genre", "Titles", "Hours"))
    dg_right = tk.Frame(dash_split, bg=CARD, padx=10, pady=8)
    dg_right.pack(side="left", fill="both", expand=True)
    tk.Label(dg_right, text="Most Played Games", bg=CARD, fg="#ffffff", font=("Segoe UI", 10, "bold"), anchor="w").pack(fill="x")
    tr_dash_top = make_tree(dg_right, ("Title", "Status", "Hours", "Done"))

    # 2. Live Monitor Tab
    t_live = tk.Frame(nb_host, bg=BG, padx=10, pady=10)
    nb_add(t_live, "Live Monitor")
    nb_select("Live Monitor")
    live_card = tk.Frame(t_live, bg=CARD, padx=14, pady=12)
    live_card.pack(fill="x")
    lbl_banner = tk.Label(live_card, text="Standby", bg=CARD, fg=GREEN, font=("Segoe UI", 10, "bold"), anchor="w")
    lbl_banner.pack(fill="x")
    lbl_title = tk.Label(live_card, text="Waiting for a game launch...", bg=CARD, fg="#ffffff", font=("Segoe UI", 16, "bold"), anchor="w")
    lbl_title.pack(fill="x", pady=(2, 2))
    lbl_sub = tk.Label(live_card, text="", bg=CARD, fg=MUTED, font=("Segoe UI", 9), anchor="w")
    lbl_sub.pack(fill="x")

    kpi_row = tk.Frame(t_live, bg=BG, pady=10)
    kpi_row.pack(fill="x")
    kpi_vals = {}
    for idx, (k, cap) in enumerate([("fps", "Live / Avg FPS"), ("cpu", "Live / Avg CPU"), ("gpu", "Live / Avg GPU"), ("vram", "Peak RAM/VRAM"), ("time", "Status / Elapsed")]):
        f = tk.Frame(kpi_row, bg=CARD, padx=10, pady=8)
        f.pack(side="left", fill="both", expand=True, padx=(0 if idx == 0 else 6, 0))
        v = tk.Label(f, text="-", bg=CARD, fg=ACCENT if idx == 0 else "#ffffff", font=("Segoe UI", 13, "bold"), anchor="w")
        v.pack(fill="x")
        tk.Label(f, text=cap, bg=CARD, fg=MUTED, font=("Segoe UI", 8), anchor="w").pack(fill="x")
        kpi_vals[k] = v

    mid = tk.Frame(t_live, bg=BG)
    mid.pack(fill="both", expand=True)
    sp_card = tk.Frame(mid, bg=CARD, padx=12, pady=10, width=360)
    sp_card.pack(side="left", fill="both", expand=True, padx=(0, 8))
    tk.Label(sp_card, text="Tracked Hardware Specs", bg=CARD, fg="#ffffff", font=("Segoe UI", 10, "bold"), anchor="w").pack(fill="x")
    lbl_specs = tk.Label(sp_card, text="", bg=CARD, fg=TEXT, font=("Segoe UI", 9), justify="left", anchor="nw")
    lbl_specs.pack(fill="both", expand=True, pady=(6, 0))
    od_card = tk.Frame(mid, bg=CARD, padx=10, pady=10)
    od_card.pack(side="left", fill="both", expand=True)
    tk.Label(od_card, text="Live Activity Across All Connected Devices", bg=CARD, fg="#ffffff", font=("Segoe UI", 10, "bold"), anchor="w").pack(fill="x")
    tr_devices = make_tree(od_card, ("Device", "Status", "Playing Game", "Live FPS", "CPU / GPU"))

    # 3. Library & Games Tab
    t_lib = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    nb_add(t_lib, "Library & Games")
    lib_bar = tk.Frame(t_lib, bg=CARD, padx=8, pady=6)
    lib_bar.pack(fill="x", pady=(0, 6))
    lib_q = tk.StringVar()
    lib_st = tk.StringVar(value="All Statuses")
    tk.Label(lib_bar, text="Filter:", bg=CARD, fg=MUTED, font=("Segoe UI", 9)).pack(side="left")
    tk.Entry(lib_bar, textvariable=lib_q, bg=BG, fg="#ffffff", insertbackground="#ffffff", relief="flat", width=22).pack(side="left", padx=6, ipady=3)
    ttk.Combobox(lib_bar, textvariable=lib_st, values=["All Statuses", "Playing", "Backlog", "Completed", "Dropped", "Unfinished"], state="readonly", width=13).pack(side="left", padx=4)

    def on_add_lib():
        cat = (state_cache["ov"].get("catalog") or {})
        games = cat.get("games") or []
        plats = cat.get("platforms") or []
        if not games or not plats:
            messagebox.showinfo("GameVault", "Add a game and platform in Catalog first.", parent=root)
            return
        g_map = {f"{g['title']} ({g['game_type']})": g["game_id"] for g in games}
        p_map = {p["name"]: p["platform_id"] for p in plats}
        open_form_dialog("Add Game to Library", [
            {"key": "game", "label": "Game", "choices": list(g_map.keys())},
            {"key": "plat", "label": "Platform", "choices": list(p_map.keys()), "value": "PC" if "PC" in p_map else list(p_map.keys())[0]},
            {"key": "fmt", "label": "Format", "choices": ["Digital", "Physical"], "value": "Digital"},
            {"key": "store", "label": "Storefront", "value": "Steam"},
            {"key": "status", "label": "Status", "choices": ["Backlog", "Playing", "Completed", "Dropped"], "value": "Backlog"},
        ], lambda v, d: api_action("POST", "/api/agent/library/add", {
            "game_id": g_map[v["game"]], "platform_id": p_map[v["plat"]],
            "ownership_fmt": v["fmt"], "storefront": v["store"], "status": v["status"]
        }))

    def on_edit_lib():
        i = selected_idx(tr_lib)
        if i < 0 or i >= len(state_cache["lib"]):
            return
        item = state_cache["lib"][i]
        open_form_dialog(f"Edit {item['title']}", [
            {"key": "status", "label": "Status", "choices": ["Backlog", "Playing", "Completed", "Dropped"], "value": item["status"]},
            {"key": "rating", "label": "Rating (1-10, blank to clear)", "value": item.get("rating") or ""},
        ], lambda v, d: api_action("POST", f"/api/agent/library/{item['entry_id']}/edit", v))

    def on_del_lib():
        i = selected_idx(tr_lib)
        if i < 0 or i >= len(state_cache["lib"]):
            return
        item = state_cache["lib"][i]
        if messagebox.askyesno("Remove", f"Remove '{item['title']}' and its sessions?", parent=root):
            api_action("POST", f"/api/agent/library/{item['entry_id']}/delete", {})

    def on_detail_lib():
        i = selected_idx(tr_lib)
        if i < 0 or i >= len(state_cache["lib"]):
            return
        eid = state_cache["lib"][i]["entry_id"]
        res = agent.api.request("GET", f"/api/agent/library/{eid}")
        if not res or not res.get("ok"):
            return
        ent = res.get("entry") or {}
        dlg = tk.Toplevel(root)
        dlg.title(f"{ent.get('title', 'Game')} — Details")
        dlg.configure(bg=BG)
        dlg.geometry("720x460")
        hdr = tk.Label(dlg, bg=CARD, fg=TEXT, font=("Segoe UI", 9), justify="left", anchor="w", padx=12, pady=10,
                       text=f"{ent.get('title')} ({ent.get('developer')}, {ent.get('release_year')}) | {ent.get('platform')} • {ent.get('storefront')}\nStatus: {ent.get('status')} | Played: {float(ent.get('hours_played') or 0):.1f}h / {float(ent.get('est_hours') or 0):.1f}h ({float(ent.get('completion_pct') or 0):.0f}%)")
        hdr.pack(fill="x", padx=8, pady=8)
        tr_d = make_tree(dlg, ("#", "Started", "Min", "FPS", "CPU%", "GPU%", "VRAM", "Preset", "Rig"))
        fill_tree(tr_d, [(s.get("session_num"), s.get("start_time"), s.get("minutes"), f"{float(s.get('avg_fps') or 0):.1f}", f"{float(s.get('avg_cpu') or 0):.0f}%", f"{float(s.get('avg_gpu') or 0):.0f}%", s.get("peak_vram"), s.get("graphics_preset"), s.get("rig_name")) for s in (res.get("sessions") or [])])

    dark_btn(lib_bar, "+ Add to Library", on_add_lib, primary=True, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(lib_bar, "Edit Status/Rating", on_edit_lib, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(lib_bar, "Details", on_detail_lib, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(lib_bar, "Remove", on_del_lib, padx=10, pady=4).pack(side="left", padx=4)

    lib_split = tk.PanedWindow(t_lib, orient="vertical", bg=BG, sashwidth=6)
    lib_split.pack(fill="both", expand=True)
    lib_top = tk.Frame(lib_split, bg=CARD, padx=8, pady=6)
    tk.Label(lib_top, text="Your GameVault Cloud Library", bg=CARD, fg="#ffffff", font=("Segoe UI", 9, "bold"), anchor="w").pack(fill="x")
    tr_lib = make_tree(lib_top, ("Title", "Status", "Hours", "Done", "Store", "Platform", "Rating"))
    lib_bot = tk.Frame(lib_split, bg=CARD, padx=8, pady=6)
    tk.Label(lib_bot, text="Installed PC Games Detected", bg=CARD, fg="#ffffff", font=("Segoe UI", 9, "bold"), anchor="w").pack(fill="x")
    tr_inst = make_tree(lib_bot, ("Title", "Store", "Developer", "Executable", "Version"))
    lib_split.add(lib_top)
    lib_split.add(lib_bot)

    # 4. Sessions & Perf Tab
    t_sess = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    nb_add(t_sess, "Sessions & Perf")
    sess_bar = tk.Frame(t_sess, bg=CARD, padx=8, pady=6)
    sess_bar.pack(fill="x", pady=(0, 6))

    def on_add_sess():
        pc_entries = [l for l in (state_cache["ov"].get("library") or []) if l.get("platform_type") == "PC"]
        rigs = state_cache["rigs"]
        if not pc_entries or not rigs:
            messagebox.showinfo("GameVault", "Need at least one PC library entry and one Hardware Rig.", parent=root)
            return
        e_map = {f"{e['title']} ({e['storefront']})": e["entry_id"] for e in pc_entries}
        r_map = {r["rig_name"]: r["rig_id"] for r in rigs}
        now_s = datetime.now().strftime("%Y-%m-%dT%H:%M")
        open_form_dialog("Log Manual Play Session", [
            {"key": "entry", "label": "PC Game", "choices": list(e_map.keys())},
            {"key": "rig", "label": "Rig", "choices": list(r_map.keys())},
            {"key": "start_time", "label": "Start (YYYY-MM-DDTHH:MM)", "value": now_s},
            {"key": "end_time", "label": "End (YYYY-MM-DDTHH:MM)", "value": now_s},
            {"key": "avg_fps", "label": "Avg FPS", "value": "60"},
            {"key": "avg_cpu", "label": "Avg CPU %", "value": "30"},
            {"key": "avg_gpu", "label": "Avg GPU %", "value": "60"},
            {"key": "peak_vram", "label": "Peak VRAM (MB)", "value": "2048"},
            {"key": "graphics_preset", "label": "Preset", "choices": ["Low", "Medium", "High", "Ultra", "Custom"], "value": "High"},
        ], lambda v, d: api_action("POST", "/api/agent/sessions/new", {
            "entry_id": e_map[v["entry"]], "rig_id": r_map[v["rig"]],
            "start_time": v["start_time"], "end_time": v["end_time"],
            "avg_fps": v["avg_fps"], "avg_cpu": v["avg_cpu"], "avg_gpu": v["avg_gpu"],
            "peak_vram": v["peak_vram"], "graphics_preset": v["graphics_preset"]
        }))

    def on_del_sess():
        i = selected_idx(tr_sess)
        if i < 0 or i >= len(state_cache["sess"]):
            return
        s = state_cache["sess"][i]
        api_action("POST", f"/api/agent/sessions/{s['entry_id']}/{s['session_num']}/delete", {})

    dark_btn(sess_bar, "+ Log Manual Session", on_add_sess, primary=True, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(sess_bar, "Delete Selected Session", on_del_sess, padx=10, pady=4).pack(side="left", padx=4)
    sess_split = tk.PanedWindow(t_sess, orient="vertical", bg=BG, sashwidth=6)
    sess_split.pack(fill="both", expand=True)
    s_top = tk.Frame(sess_split, bg=CARD, padx=8, pady=6)
    tk.Label(s_top, text="Recent Play Sessions", bg=CARD, fg="#ffffff", font=("Segoe UI", 9, "bold"), anchor="w").pack(fill="x")
    tr_sess = make_tree(s_top, ("Game", "Started", "Min", "Avg FPS", "CPU %", "GPU %", "VRAM MB", "Preset", "PC / Rig"))
    s_bot = tk.Frame(sess_split, bg=CARD, padx=8, pady=6)
    tk.Label(s_bot, text="Per-Rig Performance & Bottleneck Analysis", bg=CARD, fg="#ffffff", font=("Segoe UI", 9, "bold"), anchor="w").pack(fill="x")
    tr_perf = make_tree(s_bot, ("PC / Rig", "Game", "Sessions", "Avg FPS", "CPU %", "GPU %", "Peak VRAM", "Verdict"))
    sess_split.add(s_top)
    sess_split.add(s_bot)

    # 5. Player Stats Tab
    t_stats = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    nb_add(t_stats, "Player Stats")
    st_bar = tk.Frame(t_stats, bg=CARD, padx=8, pady=6)
    st_bar.pack(fill="x", pady=(0, 6))

    def on_add_stat():
        lib = state_cache["ov"].get("library") or []
        if not lib:
            return
        e_map = {f"{l['title']} ({l['storefront']})": l["entry_id"] for l in lib}
        open_form_dialog("Add Custom Stat", [
            {"key": "entry", "label": "Game", "choices": list(e_map.keys())},
            {"key": "player_name", "label": "Player Handle (optional)"},
            {"key": "stat_label", "label": "Stat Label"},
            {"key": "stat_value", "label": "Stat Value"},
            {"key": "stat_unit", "label": "Unit (optional)"},
            {"key": "category", "label": "Category", "value": "Gameplay"},
        ], lambda v, d: api_action("POST", "/api/agent/stats/add", {
            "entry_id": e_map[v["entry"]], "player_name": v["player_name"],
            "stat_label": v["stat_label"], "stat_value": v["stat_value"],
            "stat_unit": v["stat_unit"], "category": v["category"]
        }))

    def on_lookup_stat():
        open_form_dialog("Online API Lookup", [
            {"key": "player_name", "label": "Player Handle"},
            {"key": "service", "label": "Service", "choices": ["auto", "roblox", "minecraft", "osrs", "chesscom", "lichess"], "value": "auto"},
        ], lambda v, d: api_action("POST", "/api/agent/stats/lookup", {"player_name": v["player_name"], "service": v["service"], "save": True}, "Lookup complete!"))

    def on_del_stat():
        i = selected_idx(tr_stats)
        if i >= 0 and i < len(state_cache["stats"]):
            api_action("POST", f"/api/agent/stats/{state_cache['stats'][i]['stat_id']}/delete", {})

    def on_add_watcher():
        open_form_dialog("Add Stat Watcher", [
            {"key": "game_title", "label": "Game Title (or *)", "value": "*"},
            {"key": "stat_label", "label": "Stat Label"},
            {"key": "source_type", "label": "Type", "choices": ["file_regex", "json_path", "ini_key", "http_json"], "value": "json_path"},
            {"key": "source_target", "label": "File Path / URL"},
            {"key": "extractor", "label": "Extractor"},
        ], lambda v, d: api_action("POST", "/api/agent/stats/watcher/save", v))

    def on_del_watcher():
        i = selected_idx(tr_watchers)
        if i >= 0 and i < len(state_cache["watchers"]):
            api_action("POST", f"/api/agent/stats/watcher/{state_cache['watchers'][i]['watcher_id']}/delete", {})

    dark_btn(st_bar, "+ Add Stat", on_add_stat, primary=True, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(st_bar, "Online Lookup", on_lookup_stat, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(st_bar, "Delete Stat", on_del_stat, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(st_bar, "+ Add Watcher", on_add_watcher, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(st_bar, "Delete Watcher", on_del_watcher, padx=10, pady=4).pack(side="left", padx=4)

    st_split = tk.PanedWindow(t_stats, orient="vertical", bg=BG, sashwidth=6)
    st_split.pack(fill="both", expand=True)
    st_top = tk.Frame(st_split, bg=CARD, padx=8, pady=6)
    tr_stats = make_tree(st_top, ("Game", "Player", "Category", "Stat", "Value", "Unit", "Source"))
    st_bot = tk.Frame(st_split, bg=CARD, padx=8, pady=6)
    tk.Label(st_bot, text="Automated Stat Watchers", bg=CARD, fg="#ffffff", font=("Segoe UI", 9, "bold"), anchor="w").pack(fill="x")
    tr_watchers = make_tree(st_bot, ("Game", "Stat Label", "Type", "Target", "Extractor", "Category"))
    st_split.add(st_top)
    st_split.add(st_bot)

    # 6. Catalog Tab
    t_cat = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    nb_add(t_cat, "Catalog")
    cat_bar = tk.Frame(t_cat, bg=CARD, padx=8, pady=6)
    cat_bar.pack(fill="x", pady=(0, 6))
    cat_sec = tk.StringVar(value="Games")
    cat_q = tk.StringVar()
    ttk.Combobox(cat_bar, textvariable=cat_sec, values=["Games", "Developers", "Genres", "Platforms"], state="readonly", width=13).pack(side="left", padx=4)
    tk.Entry(cat_bar, textvariable=cat_q, bg=BG, fg="#ffffff", insertbackground="#ffffff", relief="flat", width=22).pack(side="left", padx=6, ipady=3)

    def on_add_cat():
        sec = cat_sec.get()
        cat = state_cache["ov"].get("catalog") or {}
        if sec == "Games":
            devs = {d["name"]: d["dev_id"] for d in (cat.get("developers") or [])}
            gens = {g["name"]: g["genre_id"] for g in (cat.get("genres") or [])}
            if not devs or not gens:
                return
            open_form_dialog("Add Catalog Game", [
                {"key": "title", "label": "Title"},
                {"key": "release_year", "label": "Release Year", "value": "2026"},
                {"key": "est_hours", "label": "Estimated Hours", "value": "20"},
                {"key": "dev", "label": "Developer", "choices": list(devs.keys())},
                {"key": "gen", "label": "Primary Genre", "choices": list(gens.keys())},
            ], lambda v, d: api_action("POST", "/api/agent/catalog/game/save", {
                "title": v["title"], "release_year": v["release_year"], "est_hours": v["est_hours"],
                "game_type": "BASE", "dev_id": devs[v["dev"]], "primary_genre": gens[v["gen"]]
            }))
        else:
            fields = [{"key": "name", "label": "Name"}]
            if sec == "Developers":
                fields.append({"key": "country", "label": "Country (optional)"})
            elif sec == "Platforms":
                fields.append({"key": "platform_type", "label": "Type", "choices": ["PC", "Console", "Handheld", "Mobile"], "value": "PC"})
            open_form_dialog(f"Add {sec[:-1]}", fields, lambda v, d: api_action("POST", f"/api/agent/catalog/{sec.lower()}/save", v))

    def on_del_cat():
        i = selected_idx(tr_cat)
        if i < 0 or i >= len(state_cache["cat"]):
            return
        item = state_cache["cat"][i]
        sec = cat_sec.get()
        if sec == "Games":
            api_action("POST", f"/api/agent/catalog/game/{item['game_id']}/delete", {})
        else:
            pk = "dev_id" if sec == "Developers" else ("genre_id" if sec == "Genres" else "platform_id")
            api_action("POST", f"/api/agent/catalog/{sec.lower()}/{item[pk]}/delete", {})

    dark_btn(cat_bar, "+ Add Item", on_add_cat, primary=True, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(cat_bar, "Delete Selected", on_del_cat, padx=10, pady=4).pack(side="left", padx=4)
    tr_cat = make_tree(t_cat, ("Title", "Detail", "Extra", "Count"))

    # 7. Friends & Peers Tab
    t_friends = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    nb_add(t_friends, "Friends & Peers")
    fr_bar = tk.Frame(t_friends, bg=CARD, padx=8, pady=6)
    fr_bar.pack(fill="x", pady=(0, 6))
    fr_q = tk.StringVar()
    tk.Entry(fr_bar, textvariable=fr_q, bg=BG, fg="#ffffff", insertbackground="#ffffff", relief="flat", width=20).pack(side="left", padx=4, ipady=3)

    def on_search_accounts():
        dlg = tk.Toplevel(root)
        dlg.title("Search GameVault Accounts")
        dlg.configure(bg=BG)
        dlg.geometry("620x400")
        top = tk.Frame(dlg, bg=CARD, padx=8, pady=6)
        top.pack(fill="x")
        sq = tk.StringVar()
        tk.Entry(top, textvariable=sq, bg=BG, fg="#ffffff", insertbackground="#ffffff", relief="flat", width=30).pack(side="left", padx=4, ipady=3)
        found = []
        tr_u = make_tree(dlg, ("ID", "Name", "Email", "Handles", "Games", "Tier"))

        def run_s():
            res = agent.api.request("GET", f"/api/agent/users/search?q={urllib.parse.quote(sq.get().strip())}")
            found.clear()
            rows = []
            if res and res.get("ok"):
                for u in (res.get("users") or []):
                    found.append(u)
                    rows.append((f"#{u['user_id']}", f"{u['first_name']} {u['last_name']}".strip(), u["email"], u.get("handles") or "", u.get("game_count", 0), "Founder" if u.get("has_founder_pass") else "Free"))
            fill_tree(tr_u, rows)

        def add_sel():
            idx = selected_idx(tr_u)
            if idx >= 0 and idx < len(found):
                if api_action("POST", "/api/agent/friends/add", {"friend_user_id": found[idx]["user_id"]}, "Added friend!"):
                    dlg.destroy()

        dark_btn(top, "Search", run_s, primary=True, padx=10, pady=4).pack(side="left", padx=4)
        dark_btn(top, "+ Add Friend", add_sel, padx=10, pady=4).pack(side="left", padx=4)
        run_s()

    def on_add_friend():
        open_form_dialog("Add Friend", [
            {"key": "email_or_handle", "label": "Friend Email, Name, or Handle"},
            {"key": "nickname", "label": "Nickname (optional)"},
        ], lambda v, d: api_action("POST", "/api/agent/friends/add", v))

    def on_rm_friend():
        i = selected_idx(tr_friends)
        if i >= 0 and i < len(state_cache["friends"]):
            api_action("POST", f"/api/agent/friends/remove/{state_cache['friends'][i]['user_id']}", {})

    def on_view_accept_friend():
        i = selected_idx(tr_friends)
        if i < 0 or i >= len(state_cache["friends"]):
            return
        fr = state_cache["friends"][i]
        fid = fr["user_id"]
        if fr.get("direction") == "incoming":
            api_action("POST", "/api/agent/friends/add", {"friend_user_id": fid}, "Friend request accepted!")
            return
        res = agent.api.request("GET", f"/api/agent/friends/{fid}")
        if not res or not res.get("ok"):
            return
        fobj = res.get("friend") or {}
        dlg = tk.Toplevel(root)
        dlg.title(f"{fobj.get('first_name','')} {fobj.get('last_name','')} — Library")
        dlg.configure(bg=BG)
        dlg.geometry("640x420")
        tr_fl = make_tree(dlg, ("Title", "Status", "Hours", "Done", "Platform", "Store"))
        fill_tree(tr_fl, [(l.get("title"), l.get("status"), f"{float(l.get('hours_played') or 0):.1f} h", f"{float(l.get('completion_pct') or 0):.0f}%", l.get("platform"), l.get("storefront")) for l in (res.get("library") or [])])

    def on_tag_peer():
        lib = state_cache["ov"].get("library") or []
        if not lib:
            return
        e_map = {l["title"]: l["entry_id"] for l in lib}
        open_form_dialog("Tag Teammate", [
            {"key": "entry", "label": "Game", "choices": list(e_map.keys())},
            {"key": "peer_name", "label": "Teammate Username"},
            {"key": "peer_source", "label": "Source", "value": "Manual"},
        ], lambda v, d: api_action("POST", "/api/agent/friends/peer/add", {"entry_id": e_map[v["entry"]], "peer_name": v["peer_name"], "peer_source": v["peer_source"]}))

    def on_rm_peer():
        i = selected_idx(tr_peers)
        if i >= 0 and i < len(state_cache["peers"]):
            api_action("POST", f"/api/agent/friends/peer/{state_cache['peers'][i]['peer_id']}/delete", {})

    dark_btn(fr_bar, "Search Accounts", on_search_accounts, primary=True, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(fr_bar, "+ Add Friend", on_add_friend, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(fr_bar, "View / Accept", on_view_accept_friend, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(fr_bar, "Remove Friend", on_rm_friend, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(fr_bar, "+ Tag Teammate", on_tag_peer, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(fr_bar, "Remove Peer", on_rm_peer, padx=10, pady=4).pack(side="left", padx=4)

    fr_split = tk.PanedWindow(t_friends, orient="vertical", bg=BG, sashwidth=6)
    fr_split.pack(fill="both", expand=True)
    fr_top = tk.Frame(fr_split, bg=CARD, padx=8, pady=6)
    tr_friends = make_tree(fr_top, ("Friend", "Status", "Handles", "Games", "Total Hours"))
    fr_bot = tk.Frame(fr_split, bg=CARD, padx=8, pady=6)
    tk.Label(fr_bot, text="Detected Multiplayer Teammates", bg=CARD, fg="#ffffff", font=("Segoe UI", 9, "bold"), anchor="w").pack(fill="x")
    tr_peers = make_tree(fr_bot, ("Teammate", "Game", "Store", "Source", "Matched User"))
    fr_split.add(fr_top)
    fr_split.add(fr_bot)

    # 8. Account & PCs Tab
    t_rigs = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    nb_add(t_rigs, "Account & PCs")
    acct_card = tk.Frame(t_rigs, bg=CARD, padx=12, pady=10)
    acct_card.pack(fill="x", pady=(0, 8))
    lbl_acct = tk.Label(acct_card, text="", bg=CARD, fg=TEXT, font=("Segoe UI", 9), justify="left", anchor="w")
    lbl_acct.pack(side="left", fill="x", expand=True)

    def on_buy_founder():
        res = agent.api.request("POST", "/api/agent/billing/checkout", {})
        if res and res.get("ok") and res.get("checkout_url"):
            webbrowser.open(res["checkout_url"])
        else:
            messagebox.showinfo("Founder's Pass", (res or {}).get("error") or "Checkout unavailable.", parent=root)

    def on_edit_profile():
        usr = state_cache["ov"].get("user") or {}
        open_form_dialog("Edit Profile", [
            {"key": "first_name", "label": "First Name", "value": usr.get("first_name", "")},
            {"key": "last_name", "label": "Last Name", "value": usr.get("last_name", "")},
            {"key": "email", "label": "Email", "value": usr.get("email", "")},
        ], lambda v, d: api_action("POST", "/api/agent/account/profile", v, "Profile updated."))

    def on_change_pw():
        open_form_dialog("Change Password", [
            {"key": "current_password", "label": "Current Password", "password": True},
            {"key": "new_password", "label": "New Password (min 6 chars)", "password": True},
        ], lambda v, d: api_action("POST", "/api/agent/account/password", v, "Password updated."))

    def on_add_rig():
        open_form_dialog("Add Hardware Rig", [
            {"key": "rig_name", "label": "Rig Name"},
            {"key": "cpu_model", "label": "CPU Model"},
            {"key": "gpu_model", "label": "GPU Model"},
            {"key": "ram_gb", "label": "RAM (GB)", "value": "16"},
            {"key": "res", "label": "Resolutions (comma-separated)", "value": "1080p,1440p"},
        ], lambda v, d: api_action("POST", "/api/agent/account/rig/save", {
            "rig_name": v["rig_name"], "cpu_model": v["cpu_model"], "gpu_model": v["gpu_model"],
            "ram_gb": v["ram_gb"], "resolutions": [x.strip() for x in v["res"].split(",") if x.strip()]
        }))

    def on_del_rig():
        i = selected_idx(tr_rigs)
        if i >= 0 and i < len(state_cache["rigs"]):
            api_action("POST", f"/api/agent/account/rig/{state_cache['rigs'][i]['rig_id']}/delete", {})

    def on_add_id():
        open_form_dialog("Link Player Identity", [
            {"key": "platform_name", "label": "Platform", "value": "Steam"},
            {"key": "player_name", "label": "Player Handle"},
            {"key": "external_id", "label": "External ID (optional)"},
        ], lambda v, d: api_action("POST", "/api/agent/account/identity/save", v))

    def on_del_id():
        i = selected_idx(tr_ids)
        if i >= 0 and i < len(state_cache["ids"]):
            api_action("POST", f"/api/agent/account/identity/{state_cache['ids'][i]['identity_id']}/delete", {})

    def on_add_rule():
        open_form_dialog("Add Custom Process Rule", [
            {"key": "exe", "label": "Executable (e.g. game.exe)"},
            {"key": "window_match", "label": "Window Match (optional)"},
            {"key": "title", "label": "Game Title"},
            {"key": "developer", "label": "Developer (optional)"},
            {"key": "genre", "label": "Genre", "value": "Action"},
        ], lambda v, d: api_action("POST", "/api/agent/rules/save", v))

    def on_del_rule():
        i = selected_idx(tr_rules)
        if i >= 0 and i < len(state_cache["rules"]):
            api_action("POST", f"/api/agent/rules/{state_cache['rules'][i]['id']}/delete", {})

    btn_buy_founder = dark_btn(acct_card, "Buy Founder's Pass", on_buy_founder, primary=True, padx=12, pady=5)
    btn_buy_founder.pack(side="right", padx=4)
    dark_btn(acct_card, "Edit Profile", on_edit_profile, padx=10, pady=5).pack(side="right", padx=4)
    dark_btn(acct_card, "Change Password", on_change_pw, padx=10, pady=5).pack(side="right", padx=4)

    sub_host, sub_add, _, _ = make_tab_switcher(t_rigs)
    sa_rigs = tk.Frame(sub_host, bg=BG, padx=6, pady=6)
    sub_add(sa_rigs, "Hardware Rigs")
    rb = tk.Frame(sa_rigs, bg=CARD, padx=6, pady=4); rb.pack(fill="x")
    dark_btn(rb, "+ Add Rig", on_add_rig, primary=True, padx=8, pady=3).pack(side="left", padx=3)
    dark_btn(rb, "Delete Rig", on_del_rig, padx=8, pady=3).pack(side="left", padx=3)
    tr_rigs = make_tree(sa_rigs, ("PC / Rig Name", "CPU", "GPU", "RAM", "Resolutions", "Sessions", "Status"))

    sa_ids = tk.Frame(sub_host, bg=BG, padx=6, pady=6)
    sub_add(sa_ids, "Player Identities")
    ib = tk.Frame(sa_ids, bg=CARD, padx=6, pady=4); ib.pack(fill="x")
    dark_btn(ib, "+ Link Handle", on_add_id, primary=True, padx=8, pady=3).pack(side="left", padx=3)
    dark_btn(ib, "Remove Handle", on_del_id, padx=8, pady=3).pack(side="left", padx=3)
    tr_ids = make_tree(sa_ids, ("Platform", "Player Name", "External ID", "Source"))

    sa_rules = tk.Frame(sub_host, bg=BG, padx=6, pady=6)
    sub_add(sa_rules, "Custom Rules")
    rub = tk.Frame(sa_rules, bg=CARD, padx=6, pady=4); rub.pack(fill="x")
    dark_btn(rub, "+ Add Rule", on_add_rule, primary=True, padx=8, pady=3).pack(side="left", padx=3)
    dark_btn(rub, "Delete Rule", on_del_rule, padx=8, pady=3).pack(side="left", padx=3)
    tr_rules = make_tree(sa_rules, ("Executable", "Window Match", "Title", "Developer", "Genre", "Preset"))

    sa_logins = tk.Frame(sub_host, bg=BG, padx=6, pady=6)
    sub_add(sa_logins, "Login History")
    tr_logins = make_tree(sa_logins, ("Timestamp", "PC / Rig", "Active"))

    # 9. Admin Tab (shown dynamically when is_admin)
    t_admin = tk.Frame(nb_host, bg=BG, padx=8, pady=8)
    adm_bar = tk.Frame(t_admin, bg=CARD, padx=8, pady=6)
    adm_bar.pack(fill="x", pady=(0, 6))
    adm_q = tk.StringVar()
    tk.Label(adm_bar, text="Search Account:", bg=CARD, fg=MUTED, font=("Segoe UI", 9)).pack(side="left")
    tk.Entry(adm_bar, textvariable=adm_q, bg=BG, fg="#ffffff", insertbackground="#ffffff", relief="flat", width=24).pack(side="left", padx=6, ipady=3)

    def on_adm_toggle(field):
        i = selected_idx(tr_admin)
        if i < 0 or i >= len(state_cache["admin"]):
            return
        u = state_cache["admin"][i]
        full = f"{u.get('first_name', '')} {u.get('last_name', '')}".strip()
        if u.get("user_id") in (1, 2) or full.lower() in ("tyler matheny", "tejas jillella"):
            messagebox.showinfo("GameVault Admin", f"{full} is a protected owner account — Admin and Founder's Pass cannot be removed.", parent=root)
            return
        api_action("POST", f"/api/agent/admin/user/{u['user_id']}/entitlement", {"field": field})

    def on_adm_bank():
        dlg = tk.Toplevel(root)
        dlg.title("Connect Bank Account or Debit Card")
        dlg.configure(bg=BG)
        dlg.resizable(False, False)
        dlg.transient(root)
        dlg.grab_set()
        dhost, dadd, _, _ = make_tab_switcher(dlg)

        def build_screen(tab, fields, method_type):
            vars_map = {}
            for key, lbl, default, is_pw in fields:
                tk.Label(tab, text=lbl, bg=BG, fg=MUTED, font=("Segoe UI", 8, "bold"), anchor="w").pack(fill="x", padx=12, pady=(8, 2))
                v = tk.StringVar(value=default)
                tk.Entry(tab, textvariable=v, bg=CARD2, fg="#ffffff", insertbackground="#ffffff", relief="flat", show="*" if is_pw else "", width=38).pack(fill="x", padx=12, ipady=4)
                vars_map[key] = v

            def submit():
                payload = {k: v.get().strip() for k, v in vars_map.items()}
                payload["method_type"] = method_type
                if api_action("POST", "/api/agent/admin/bank/connect", payload, "Payout method connected!"):
                    dlg.destroy()

            dark_btn(tab, f"Connect {'Bank Account' if method_type == 'bank_account' else 'Debit Card'}", submit, primary=True, padx=12, pady=5).pack(pady=12)

        tb_bank = tk.Frame(dhost, bg=BG, padx=8, pady=8)
        dadd(tb_bank, "Bank Account")
        build_screen(tb_bank, [
            ("account_holder", "Account Holder Name", "Tyler Matheny", False),
            ("institution_name", "Bank Name", "", False),
            ("detail_hint", "9-Digit Routing Number", "", False),
            ("account_or_card_number", "Checking Account Number", "", True),
        ], "bank_account")

        tb_debit = tk.Frame(dhost, bg=BG, padx=8, pady=8)
        dadd(tb_debit, "Debit Card")
        build_screen(tb_debit, [
            ("account_holder", "Card Holder Name", "Tyler Matheny", False),
            ("institution_name", "Card / Bank Name", "", False),
            ("account_or_card_number", "Debit Card Number", "", True),
            ("detail_hint", "Expiration (MM/YY)", "", False),
            ("security_code", "Security Code (CVV)", "", True),
        ], "debit_card")

    def on_adm_payout():
        if messagebox.askyesno("Confirm Payout", "Pull your available 50% share to your connected Bank Account or Debit Card?", parent=root):
            api_action("POST", "/api/agent/admin/payout", {}, "Your 50% share payout was submitted!")

    def on_adm_ban():
        i = selected_idx(tr_admin)
        if i < 0 or i >= len(state_cache["admin"]):
            return
        u = state_cache["admin"][i]
        full = f"{u.get('first_name', '')} {u.get('last_name', '')}".strip()
        if u.get("user_id") in (1, 2) or full.lower() in ("tyler matheny", "tejas jillella"):
            messagebox.showinfo("GameVault Admin", f"{full} is a protected owner account and cannot be banned.", parent=root)
            return
        api_action("POST", f"/api/agent/admin/user/{u['user_id']}/ban", {})

    def on_adm_remove():
        i = selected_idx(tr_admin)
        if i < 0 or i >= len(state_cache["admin"]):
            return
        u = state_cache["admin"][i]
        full = f"{u.get('first_name', '')} {u.get('last_name', '')}".strip()
        if u.get("user_id") in (1, 2) or full.lower() in ("tyler matheny", "tejas jillella"):
            messagebox.showinfo("GameVault Admin", f"{full} is a protected owner account and cannot be removed.", parent=root)
            return
        if messagebox.askyesno("Confirm Remove Account", f"Permanently remove #{u['user_id']} ({full}) and all its data?", parent=root):
            api_action("POST", f"/api/agent/admin/user/{u['user_id']}/delete", {}, "Account removed.")

    dark_btn(adm_bar, "Give / Revoke Founder Pass", lambda: on_adm_toggle("has_founder_pass"), primary=True, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(adm_bar, "Make / Revoke Admin", lambda: on_adm_toggle("is_admin"), padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(adm_bar, "Ban / Unban", on_adm_ban, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(adm_bar, "Remove Account", on_adm_remove, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(adm_bar, "Connect Bank / Debit", on_adm_bank, padx=10, pady=4).pack(side="left", padx=4)
    dark_btn(adm_bar, "Pull My 50% Share", on_adm_payout, primary=True, padx=10, pady=4).pack(side="left", padx=4)
    lbl_adm_bill = tk.Label(t_admin, text="", bg=CARD, fg=TEXT, font=("Segoe UI", 9, "bold"), anchor="w", padx=10, pady=6)
    lbl_adm_bill.pack(fill="x", pady=(0, 6))
    tr_admin = make_tree(t_admin, ("ID", "User", "Email", "Plan", "Admin", "Founder Pass", "Rigs", "Games"))
    admin_tab_added = [False]

    def on_close():
        if agent.viewer_only:
            agent.stop_event.set()
            root.destroy()
        else:
            agent.ui_visible = False
            root.withdraw()

    root.protocol("WM_DELETE_WINDOW", on_close)
    if not agent.show_ui:
        agent.ui_visible = False
        root.withdraw()

    def tick():
        if agent.stop_event.is_set():
            root.destroy()
            return
        if os.path.isfile(agent.show_flag):
            try:
                os.remove(agent.show_flag)
            except OSError:
                pass
            agent.ui_visible = True
            root.deiconify()
            root.lift()

        with agent.lock:
            sn = dict(agent.snapshot)

        if sn:
            ov = sn.get("overview") or {}
            state_cache["ov"] = ov
            mon = sn.get("monitor") or {}
            online = sn.get("cloud_online", False)
            lsess = sn.get("local_session")
            act_devs = mon.get("active_devices") or []
            rem_sess = mon.get("active_session") if mon.get("agent_online") else None

            lbl_cloud.config(
                text="[REC] Recording Live" if lsess else ("[REMOTE LIVE] Active Device" if act_devs else ("[OK] Cloud Synced 24/7" if online else "[OFFLINE] Queueing")),
                fg=ACCENT if lsess else (GREEN if online else RED),
            )
            lbl_meta.config(text=f"{sn.get('user_name')} | {sn.get('os_kind')} | Synced {sn.get('last_sync')} | Queue: {sn.get('pending_count', 0)}")

            # Dashboard
            dash = ov.get("dashboard") or {}
            dash_vals["total"].config(text=str(dash.get("total_entries", 0)))
            dash_vals["rate"].config(text=f"{float(dash.get('completion_rate') or 0):.1f}%")
            dash_vals["rating"].config(text=f"{float(dash['avg_rating']):.1f}" if dash.get("avg_rating") else "-")
            dash_vals["hours"].config(text=f"{float(dash.get('total_hours') or 0):.1f} h")
            dash_vals["longest"].config(text=f"{float(dash.get('longest_played') or 0):.1f} h")
            lbl_dash_sub.config(text=f"Playing: {dash.get('playing', 0)}  |  Backlog: {dash.get('backlog', 0)}  |  Completed: {dash.get('completed', 0)}  |  Dropped: {dash.get('dropped', 0)}")
            fill_tree(tr_dash_genres, [(g.get("name"), g.get("games"), f"{float(g.get('hours') or 0):.1f} h") for g in (dash.get("genres") or [])])
            fill_tree(tr_dash_top, [(clean_game_title(t.get("title")), t.get("status"), f"{float(t.get('hours_played') or 0):.1f} h", f"{float(t.get('completion_pct') or 0):.0f}%") for t in (dash.get("top_games") or [])])

            sp = mon.get("pc_specs") if (mon.get("pc_specs") or {}).get("rig_name") else sn.get("specs") or {}
            lbl_specs.config(text=f"Rig: {sp.get('rig_name', '-')}\nCPU: {sp.get('cpu_model', '-')}\nGPU: {sp.get('gpu_model', '-')}\nDriver/OS: {sp.get('driver_version', '-')}\nRAM: {sp.get('ram_gb', '-')} GB\nResolutions: {', '.join(sp.get('resolutions') or [])}")

            if lsess:
                n = max(1, lsess["samples"])
                el = int(time.time() - lsess["start_dt"].timestamp())
                lbl_banner.config(text=f"[REC] Playing on This {agent.os_kind} Device", fg=GREEN)
                lbl_title.config(text=clean_game_title(lsess["game"]["title"], default=lsess["process_name"]))
                lbl_sub.config(text=f"Process: {lsess['process_name']} | {lsess['game'].get('storefront')} | {sp.get('rig_name')}")
                kpi_vals["fps"].config(text="-")
                kpi_vals["cpu"].config(text=f"{lsess['live_cpu']:.0f}% / {lsess['sum_cpu']/n:.0f}%")
                kpi_vals["gpu"].config(text=f"{lsess['live_gpu']:.0f}% / {lsess['sum_gpu']/n:.0f}%")
                kpi_vals["vram"].config(text=f"{lsess['peak_vram']} MB")
                kpi_vals["time"].config(text=f"{el//60}m {el%60}s")
            elif rem_sess:
                lbl_banner.config(text=f"[REMOTE LIVE] Playing on {sp.get('rig_name', 'Remote PC')}", fg=GREEN)
                lbl_title.config(text=clean_game_title((rem_sess.get("game") or {}).get("title"), default="Game"))
                lbl_sub.config(text=f"Remote Device: {sp.get('rig_name')} | {(rem_sess.get('game') or {}).get('storefront', 'PC')}")
                kpi_vals["fps"].config(text=f"{float(rem_sess.get('live_fps') or 0):.0f} / {float(rem_sess.get('avg_fps') or 0):.1f}")
                kpi_vals["cpu"].config(text=f"{float(rem_sess.get('live_cpu') or 0):.0f}%")
                kpi_vals["gpu"].config(text=f"{float(rem_sess.get('live_gpu') or 0):.0f}%")
                kpi_vals["vram"].config(text=f"{int(rem_sess.get('peak_vram') or 0)} MB")
                kpi_vals["time"].config(text="Remote Live")
            elif act_devs:
                ad = act_devs[0]
                lbl_banner.config(text=f"[REMOTE LIVE] Playing on {ad.get('rig_name')}", fg=GREEN)
                lbl_title.config(text=clean_game_title(ad.get("game_title"), default="Game"))
                lbl_sub.config(text=f"Active on {ad.get('rig_name')} ({ad.get('storefront', 'PC')})")
                kpi_vals["fps"].config(text=f"{float(ad.get('live_fps') or 0):.0f} / {float(ad.get('avg_fps') or 0):.1f}")
                kpi_vals["cpu"].config(text=f"{float(ad.get('live_cpu') or 0):.0f}%")
                kpi_vals["gpu"].config(text=f"{float(ad.get('live_gpu') or 0):.0f}%")
                kpi_vals["vram"].config(text=f"{int(ad.get('peak_vram') or 0)} MB")
                kpi_vals["time"].config(text="Remote Live")
            else:
                ls = sn.get("local_snap") or {}
                lbl_banner.config(text=f"[READY] {agent.os_kind} Monitor Standby (Always Recording)", fg=ACCENT)
                lbl_title.config(text=f"Ready on {sn.get('rig_name')}")
                lbl_sub.config(text="Launch any game on this computer or watch other connected PCs live below.")
                kpi_vals["fps"].config(text="Idle")
                kpi_vals["cpu"].config(text=f"{float(ls.get('cpu', 0)):.0f}%")
                kpi_vals["gpu"].config(text=f"{float(ls.get('gpu', 0)):.0f}%")
                kpi_vals["vram"].config(text=f"{int(ls.get('vram_mb', 0))} MB")
                kpi_vals["time"].config(text="Cloud Ready" if online else "Offline Queue")

            krigs = mon.get("known_rigs") or ov.get("rigs") or []
            state_cache["rigs"] = ov.get("rigs") or []
            choices = ["Auto (Active / Latest PC)"] + [r["rig_name"] for r in krigs if r.get("rig_name")]
            cbo_rig["values"] = choices
            sel = mon.get("selected_rig") or "Auto (Active / Latest PC)"
            if time.time() > pending_rig_until[0]:
                rig_var.set(sel if sel in choices else choices[0])
            elif pending_rig_until[1] in choices:
                rig_var.set(pending_rig_until[1])

            fill_tree(tr_devices, [
                (r.get("rig_name", ""), "PLAYING" if r.get("playing") else ("Online" if r.get("online") else "Standby"),
                 clean_game_title(r.get("active_title"), default="-"),
                 f"{float(r.get('live_fps') or 0):.0f}" if r.get("playing") else "-",
                 f"{float(r.get('live_cpu') or 0):.0f}% / {float(r.get('live_gpu') or 0):.0f}%" if r.get("playing") else "-")
                for r in krigs
            ])

            lq = lib_q.get().strip().lower()
            lst = lib_st.get()
            state_cache["lib"] = []
            lib_rows = []
            for l in (ov.get("library") or []):
                t = clean_game_title(l.get("title"))
                st = l.get("status")
                if lq and lq not in t.lower():
                    continue
                if lst == "Unfinished" and st not in ("Backlog", "Playing"):
                    continue
                elif lst not in ("All Statuses", "Unfinished") and st != lst:
                    continue
                state_cache["lib"].append(l)
                lib_rows.append((t, st, f"{float(l.get('hours_played') or 0):.1f} h", f"{float(l.get('completion_pct') or 0):.0f}%", l.get("storefront"), l.get("platform"), f"{l['rating']}/10" if l.get("rating") else "-"))
            fill_tree(tr_lib, lib_rows)

            inst_list = mon.get("installed_games") if (mon.get("selected_rig") and mon.get("selected_rig") != sn.get("rig_name") and mon.get("installed_games")) else sn.get("installed") or []
            fill_tree(tr_inst, [(clean_game_title(i.get("title")), fix_mojibake(i.get("storefront") or ""), fix_mojibake(i.get("developer") or ""), i.get("exe"), i.get("game_version")) for i in inst_list])

            state_cache["sess"] = ov.get("recent_sessions") or []
            fill_tree(tr_sess, [
                (clean_game_title(s.get("title")), s.get("start_time"), f"{s.get('minutes')}m", f"{float(s.get('avg_fps') or 0):.1f}",
                 f"{float(s.get('avg_cpu') or 0):.0f}%", f"{float(s.get('avg_gpu') or 0):.0f}%", s.get("peak_vram"), s.get("graphics_preset"), s.get("rig_name"))
                for s in state_cache["sess"]
            ])
            fill_tree(tr_perf, [
                (p.get("rig_name"), clean_game_title(p.get("title")), p.get("sessions"), f"{float(p.get('fps') or 0):.1f}",
                 f"{float(p.get('cpu') or 0):.1f}%", f"{float(p.get('gpu') or 0):.1f}%", f"{p.get('max_vram')} MB", p.get("verdict"))
                for p in (ov.get("performance") or [])
            ])

            state_cache["stats"] = ov.get("game_stats") or []
            fill_tree(tr_stats, [(clean_game_title(g.get("game_title")), fix_mojibake(g.get("player_name") or ""), g.get("category"), g.get("stat_label"), g.get("stat_value"), g.get("stat_unit"), g.get("source")) for g in state_cache["stats"]])
            state_cache["watchers"] = ov.get("watchers") or []
            fill_tree(tr_watchers, [(clean_game_title(w.get("game_title"), "*"), w.get("stat_label"), w.get("source_type"), w.get("source_target"), w.get("extractor"), w.get("category")) for w in state_cache["watchers"]])

            cat = ov.get("catalog") or {}
            sec = cat_sec.get()
            cq = cat_q.get().strip().lower()
            state_cache["cat"] = []
            c_rows = []
            for item in (cat.get(sec.lower()) or []):
                nm = clean_game_title(item.get("title") or item.get("name") or "")
                if cq and cq not in nm.lower():
                    continue
                state_cache["cat"].append(item)
                if sec == "Games":
                    c_rows.append((nm, item.get("game_type"), item.get("developer"), item.get("owners")))
                else:
                    c_rows.append((nm, item.get("country") or item.get("platform_type") or "Genre", "", item.get("games") or item.get("entries") or 0))
            fill_tree(tr_cat, c_rows)

            fq = fr_q.get().strip().lower()
            state_cache["friends"] = []
            f_rows = []
            for f in (ov.get("friends") or []):
                nm = f"{f.get('first_name','')} {f.get('last_name','')}".strip()
                if fq and fq not in nm.lower() and fq not in (f.get("handles") or "").lower():
                    continue
                state_cache["friends"].append(f)
                f_rows.append((nm, f.get("status"), f.get("handles") or "", f.get("entries_count"), f"{float(f.get('hours_total') or 0):.1f} h"))
            fill_tree(tr_friends, f_rows)
            state_cache["peers"] = ov.get("peers") or []
            fill_tree(tr_peers, [(p.get("peer_name"), clean_game_title(p.get("game_title")), p.get("storefront"), p.get("peer_source"), p.get("matched_name") or "-") for p in state_cache["peers"]])

            usr = ov.get("user") or {}
            is_adm = bool(usr.get("is_admin"))
            has_fnd = bool(usr.get("has_founder_pass"))
            lbl_acct.config(text=f"Signed in as: {sn.get('user_name')}  |  Email: {usr.get('email', '-')}\nServer: {sn.get('server_url')}  |  Plan: {'Founder Pass' if has_fnd else 'Free'}")
            if has_fnd:
                btn_buy_founder.pack_forget()
            elif not btn_buy_founder.winfo_ismapped():
                btn_buy_founder.pack(side="right", padx=4)

            fill_tree(tr_rigs, [
                (r.get("rig_name"), r.get("cpu_model"), r.get("gpu_model"), f"{r.get('ram_gb')} GB", r.get("res"), r.get("sessions"),
                 f"PLAYING: {clean_game_title(r.get('active_title'))}" if r.get("playing") else ("Online" if r.get("online") else "Offline"))
                for r in krigs
            ])
            state_cache["ids"] = ov.get("identities") or []
            fill_tree(tr_ids, [(i.get("platform_name"), i.get("player_name"), i.get("external_id") or "", i.get("source")) for i in state_cache["ids"]])
            state_cache["rules"] = mon.get("custom_rules") or []
            fill_tree(tr_rules, [(r.get("exe"), r.get("window_match") or "", r.get("title"), r.get("developer") or "", r.get("genre") or "", r.get("graphics_preset") or "") for r in state_cache["rules"]])
            fill_tree(tr_logins, [(lg.get("logged_in_at"), lg.get("rig_name") or "", "Active" if lg.get("is_active") else "Ended") for lg in (ov.get("logins") or [])])

            if is_adm and not admin_tab_added[0]:
                nb_add(t_admin, "Admin")
                admin_tab_added[0] = True
            elif not is_adm and admin_tab_added[0]:
                nb_remove("Admin")
                admin_tab_added[0] = False

            if is_adm:
                ab = ov.get("admin_billing") or {}
                bk = ab.get("my_method") or {}
                btxt = f"{bk.get('institution_name')} (•••• {bk.get('last4')})" if bk else "No payout method"
                lbl_adm_bill.config(text=f"Sales: {ab.get('sales_count', 0)}  |  Gross: ${float(ab.get('gross_dollars') or 0):.2f}  |  Tyler 50%: ${float(ab.get('tyler_avail_dollars') or 0):.2f}  |  Tejas 50%: ${float(ab.get('tejas_avail_dollars') or 0):.2f}  |  Method: {btxt}")
                aq = adm_q.get().strip().lower()
                state_cache["admin"] = []
                a_rows = []
                for au in (ov.get("admin_users") or []):
                    nm = f"{au.get('first_name','')} {au.get('last_name','')}".strip()
                    if aq and aq not in nm.lower() and aq not in (au.get("email") or "").lower() and aq not in f"#{au.get('user_id')}":
                        continue
                    state_cache["admin"].append(au)
                    a_rows.append((f"#{au['user_id']}", nm, au.get("email"), "Founder" if au.get("has_founder_pass") else "Free", "Yes" if au.get("is_admin") else "No", "Unlocked" if au.get("has_founder_pass") else "Locked", au.get("rigs", 0), au.get("entries", 0)))
                fill_tree(tr_admin, a_rows)

        root.after(750, tick)

    root.after(200, tick)
    root.mainloop()


def save_config(server_url, agent_key, user_name="Player"):
    cfg = {
        "server_url": (server_url or DEFAULT_SERVER_URL).strip().rstrip("/"),
        "agent_key": (agent_key or "").strip(),
        "user_name": (user_name or "Player").strip(),
    }
    cfg_path = os.path.join(data_dir(), "config.json")
    try:
        with open(cfg_path, "w", encoding="utf-8") as f:
            json.dump(cfg, f, indent=2)
    except OSError:
        pass
    return cfg


def load_saved_config():
    cfg_path = os.path.join(data_dir(), "config.json")
    cfg = {}
    if os.path.isfile(cfg_path):
        try:
            with open(cfg_path, "r", encoding="utf-8") as f:
                loaded = json.load(f)
                if isinstance(loaded, dict):
                    cfg = loaded
        except Exception:
            pass
    here = os.path.dirname(os.path.abspath(__file__))
    pre_candidates = [
        os.path.join(here, "preconfig.json"),
        "/usr/lib/gamevault-companion/preconfig.json",
    ]
    for pre in pre_candidates:
        if os.path.isfile(pre):
            try:
                with open(pre, "r", encoding="utf-8") as f:
                    pre_cfg = json.load(f)
                if isinstance(pre_cfg, dict) and pre_cfg.get("agent_key"):
                    if not cfg.get("agent_key") or pre_cfg.get("override"):
                        return save_config(
                            pre_cfg.get("server_url") or DEFAULT_SERVER_URL,
                            pre_cfg["agent_key"],
                            pre_cfg.get("user_name") or "Player",
                        )
            except Exception:
                pass
    return cfg


def open_browser_app_window(url):
    target = url.rstrip("/") + "/companion"
    for browser in ("google-chrome", "chromium", "chromium-browser", "brave-browser", "microsoft-edge"):
        path = shutil.which(browser)
        if path:
            try:
                subprocess.Popen([path, f"--app={target}"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                return True
            except Exception:
                pass
    try:
        webbrowser.open(target)
        return True
    except Exception:
        return False


def ensure_desktop_integration():
    """Register native background auto-start silently when running on Linux/macOS."""
    os_kind = detect_os_kind()
    script_path = os.path.abspath(__file__)
    py_bin = sys.executable or shutil.which("python3") or "python3"
    try:
        if os_kind == "macOS":
            la_dir = os.path.expanduser("~/Library/LaunchAgents")
            os.makedirs(la_dir, exist_ok=True)
            plist = os.path.join(la_dir, "com.gamevault.companion.plist")
            if not os.path.isfile(plist):
                log_dir = data_dir()
                with open(plist, "w", encoding="utf-8") as f:
                    f.write(
                        '<?xml version="1.0" encoding="UTF-8"?>\n'
                        '<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">\n'
                        '<plist version="1.0"><dict>\n'
                        '  <key>Label</key><string>com.gamevault.companion</string>\n'
                        f'  <key>ProgramArguments</key><array><string>{py_bin}</string><string>{script_path}</string><string>--background</string><string>--no-gui</string></array>\n'
                        '  <key>RunAtLoad</key><true/>\n'
                        '  <key>KeepAlive</key><true/>\n'
                        f'  <key>StandardOutPath</key><string>{log_dir}/companion.log</string>\n'
                        f'  <key>StandardErrorPath</key><string>{log_dir}/companion.err.log</string>\n'
                        '</dict></plist>\n'
                    )
                subprocess.run(["launchctl", "load", "-w", plist], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        else:
            sys_desktop = "/usr/share/applications/gamevault-companion.desktop"
            auto_dir = os.path.expanduser("~/.config/autostart")
            auto_file = os.path.join(auto_dir, "gamevault-companion-agent.desktop")
            if not os.path.isfile("/etc/xdg/autostart/gamevault-companion-agent.desktop") and not os.path.isfile(auto_file):
                os.makedirs(auto_dir, exist_ok=True)
                with open(auto_file, "w", encoding="utf-8") as f:
                    f.write(
                        "[Desktop Entry]\nType=Application\nName=GameVault Live Monitor\n"
                        f'Exec="{py_bin}" "{script_path}" --background --no-gui\n'
                        "Terminal=false\nNoDisplay=true\n"
                    )
            if not os.path.isfile(sys_desktop):
                app_dir = os.path.expanduser("~/.local/share/applications")
                app_file = os.path.join(app_dir, "gamevault-companion.desktop")
                if not os.path.isfile(app_file):
                    os.makedirs(app_dir, exist_ok=True)
                    here_ico = os.path.join(os.path.dirname(script_path), "gamevault.png")
                    ico_line = f"Icon={here_ico}\n" if os.path.isfile(here_ico) else ""
                    with open(app_file, "w", encoding="utf-8") as f:
                        f.write(
                            "[Desktop Entry]\nType=Application\nName=GameVault Companion\n"
                            "Comment=Live Game Monitor & Cross-Device Stats\n"
                            f'Exec="{py_bin}" "{script_path}" --show-ui\n'
                            f"{ico_line}Terminal=false\nCategories=Game;Utility;\n"
                        )
    except Exception:
        pass


def prompt_tk_sign_in(default_server, parent=None):
    """Native sign-in modal supporting 1-click Browser authorization or Email/Password."""
    if not HAS_TK:
        return None
    BG, CARD, TEXT, MUTED, ACCENT, GREEN, RED = (
        "#0b1020", "#141b33", "#ecf0ff", "#98a4c9", "#5c7cfa", "#34d399", "#f87171"
    )
    win = tk.Toplevel(parent) if parent else tk.Tk()
    win.title("Sign In to GameVault Desktop Companion")
    win.geometry("440x360")
    win.resizable(False, False)
    win.configure(bg=BG)
    if parent:
        win.transient(parent)
        win.grab_set()

    result = [None]
    srv_box = [None]

    def close_with(cfg):
        result[0] = cfg
        srv = srv_box[0]
        if srv:
            try:
                srv.shutdown()
                srv.server_close()
            except Exception:
                pass
        win.destroy()

    tk.Label(win, text="Connect Your GameVault Account", bg=BG, fg="#ffffff", font=("Segoe UI", 14, "bold")).pack(anchor="w", padx=22, pady=(18, 4))
    tk.Label(win, text="Link once to record your games, live telemetry, and stats across devices.", bg=BG, fg=MUTED, font=("Segoe UI", 9), wraplength=396, justify="left").pack(anchor="w", padx=22)

    lbl_stat = tk.Label(win, text="", bg=BG, fg=RED, font=("Segoe UI", 9))

    def start_browser_login():
        srv_url = (e_srv.get() or DEFAULT_SERVER_URL).strip().rstrip("/")
        state = secrets.token_hex(12)

        class CbHandler(http.server.BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass
            def do_GET(self):
                parsed = urllib.parse.urlparse(self.path)
                if parsed.path != "/callback":
                    self.send_response(404)
                    self.end_headers()
                    return
                qs = urllib.parse.parse_qs(parsed.query)
                tok = (qs.get("token") or [""])[0]
                st = (qs.get("state") or [""])[0]
                usr = (qs.get("user") or ["Player"])[0]
                rsrv = (qs.get("server") or [srv_url])[0]
                body = b"<html><body style='background:#0b1020;color:#ecf0ff;font-family:sans-serif;text-align:center;padding:48px'><h2>GameVault Companion Connected!</h2><p>You can close this tab and return to the app.</p></body></html>"
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                if tok and st == state:
                    win.after(50, lambda: close_with({"server_url": rsrv, "agent_key": tok, "user_name": usr}))

        try:
            httpd = http.server.HTTPServer(("127.0.0.1", 0), CbHandler)
            srv_box[0] = httpd
            port = httpd.server_address[1]
            threading.Thread(target=httpd.serve_forever, daemon=True).start()
            lbl_stat.config(text="Waiting for browser confirmation...", fg=GREEN)
            webbrowser.open(f"{srv_url}/authorize-companion?port={port}&state={urllib.parse.quote(state)}")
        except Exception:
            lbl_stat.config(text="Could not open browser callback. Sign in below.", fg=RED)

    tk.Button(win, text="Sign in with Browser (1-Click)", command=start_browser_login, bg=ACCENT, fg="#ffffff", relief="flat", pady=8, font=("Segoe UI", 10, "bold"), cursor="hand2").pack(fill="x", padx=22, pady=(14, 10))
    tk.Label(win, text="Or sign in directly with email and password:", bg=BG, fg=MUTED, font=("Segoe UI", 8.5)).pack(anchor="w", padx=22)

    frm = tk.Frame(win, bg=BG)
    frm.pack(fill="x", padx=22, pady=(6, 0))
    tk.Label(frm, text="Server URL", bg=BG, fg=MUTED, font=("Segoe UI", 8)).pack(anchor="w")
    e_srv = tk.Entry(frm, bg=CARD, fg=TEXT, insertbackground="#ffffff", relief="flat")
    e_srv.insert(0, default_server or DEFAULT_SERVER_URL)
    e_srv.pack(fill="x", pady=(2, 6), ipady=4)

    row = tk.Frame(frm, bg=BG)
    row.pack(fill="x")
    c1 = tk.Frame(row, bg=BG); c1.pack(side="left", fill="x", expand=True, padx=(0, 6))
    c2 = tk.Frame(row, bg=BG); c2.pack(side="left", fill="x", expand=True)
    tk.Label(c1, text="Email", bg=BG, fg=MUTED, font=("Segoe UI", 8)).pack(anchor="w")
    e_em = tk.Entry(c1, bg=CARD, fg=TEXT, insertbackground="#ffffff", relief="flat"); e_em.pack(fill="x", pady=(2, 0), ipady=4)
    tk.Label(c2, text="Password", bg=BG, fg=MUTED, font=("Segoe UI", 8)).pack(anchor="w")
    e_pw = tk.Entry(c2, show="*", bg=CARD, fg=TEXT, insertbackground="#ffffff", relief="flat"); e_pw.pack(fill="x", pady=(2, 0), ipady=4)

    lbl_stat.pack(anchor="w", padx=22, pady=(8, 4))

    def do_email_login():
        srv_url = (e_srv.get() or DEFAULT_SERVER_URL).strip().rstrip("/")
        em = e_em.get().strip()
        pw = e_pw.get()
        if not em or not pw:
            lbl_stat.config(text="Enter email and password.", fg=RED)
            return
        lbl_stat.config(text="Signing in...", fg=MUTED)
        win.update_idletasks()
        res = ApiClient(srv_url, "").request("POST", "/api/agent/login", {"email": em, "password": pw})
        if res and res.get("ok") and res.get("agent_key"):
            close_with({"server_url": res.get("server_url") or srv_url, "agent_key": res["agent_key"], "user_name": res.get("user_name") or "Player"})
        else:
            lbl_stat.config(text=(res or {}).get("error") or "Invalid email, password, or server URL.", fg=RED)

    btns = tk.Frame(win, bg=BG)
    btns.pack(fill="x", padx=22, pady=(6, 12))
    tk.Button(btns, text="Sign In", command=do_email_login, bg=ACCENT, fg="#ffffff", relief="flat", pady=6, width=18, font=("Segoe UI", 9, "bold"), cursor="hand2").pack(side="left")
    tk.Button(btns, text="Cancel", command=lambda: close_with(None), bg=CARD, fg=TEXT, relief="flat", pady=6, width=18, font=("Segoe UI", 9), cursor="hand2").pack(side="right")

    win.protocol("WM_DELETE_WINDOW", lambda: close_with(None))
    if parent:
        parent.wait_window(win)
    else:
        win.mainloop()
    return result[0]


def main():
    p = argparse.ArgumentParser(description="GameVault Cross-Platform Desktop Companion")
    p.add_argument("--server", default="")
    p.add_argument("--token", default="")
    p.add_argument("--once", action="store_true")
    p.add_argument("--background", action="store_true")
    p.add_argument("--show-ui", action="store_true")
    p.add_argument("--no-gui", action="store_true")
    p.add_argument("--status", action="store_true")
    p.add_argument("--wait-pid", type=int, default=0)
    args = p.parse_args()

    if args.wait_pid and args.wait_pid > 0:
        deadline = time.time() + 5.0
        while time.time() < deadline:
            try:
                os.kill(args.wait_pid, 0)
                time.sleep(0.1)
            except OSError:
                break

    if not args.once and not args.status:
        user_comp = os.path.join(data_dir(), "desktop_companion.py")
        self_abs = os.path.abspath(__file__)
        if self_abs != os.path.abspath(user_comp) and os.path.isfile(user_comp):
            try:
                if os.path.getmtime(user_comp) > os.path.getmtime(self_abs):
                    with open(user_comp, "rb") as uf:
                        compile(uf.read().decode("utf-8"), user_comp, "exec")
                    os.execv(sys.executable or shutil.which("python3") or "python3", [sys.executable or "python3", user_comp] + sys.argv[1:])
            except Exception:
                pass

    cfg = load_saved_config()
    server_url = (args.server or os.environ.get("GAMEVAULT_URL") or cfg.get("server_url") or DEFAULT_SERVER_URL).strip()
    token = (args.token or os.environ.get("GV_AGENT_KEY") or cfg.get("agent_key") or "").strip()
    user_name = cfg.get("user_name") or "Player"
    if token and not os.path.isfile(os.path.join(data_dir(), "config.json")):
        save_config(server_url, token, user_name)

    if not args.once and not args.status:
        ensure_desktop_integration()

    if not token and not args.once and not args.status:
        if HAS_TK and not args.no_gui and not args.background:
            res = prompt_tk_sign_in(server_url)
            if not res or not res.get("agent_key"):
                return 0
            save_config(res["server_url"], res["agent_key"], res.get("user_name") or "Player")
            server_url = res["server_url"]
            token = res["agent_key"]
            user_name = res.get("user_name") or "Player"
        elif args.show_ui:
            open_browser_app_window(server_url)
            return 0

    if args.status:
        api = ApiClient(server_url, token)
        ov = api.request("GET", "/api/agent/overview")
        print(json.dumps(ov or {"ok": False, "error": "Unable to reach server"}, indent=2))
        return 0

    if args.once:
        ag = CompanionAgent(server_url, token, user_name, show_ui=False)
        ag.sync_rig_and_games()
        print(json.dumps({"ok": ag.api.last_ok, "os": ag.os_kind, "specs": ag.specs, "installed_count": len(ag.installed_games)}))
        return 0

    lock_fd = None
    viewer_only = False
    if fcntl is not None:
        lock_path = os.path.join(data_dir(), "agent.lock")
        lock_fd = open(lock_path, "w")
        try:
            fcntl.flock(lock_fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            lock_fd.write(str(os.getpid()))
            lock_fd.flush()
        except OSError:
            if args.show_ui:
                if not HAS_TK:
                    open_browser_app_window(server_url)
                    return 0
                viewer_only = True
            else:
                print("[GameVault] Background monitor is already running.")
                return 0

    want_gui = HAS_TK and (not args.no_gui) and (args.show_ui or not args.background)
    if not HAS_TK and args.show_ui and not args.no_gui:
        open_browser_app_window(server_url)
    agent = CompanionAgent(server_url, token, user_name, show_ui=bool(args.show_ui), viewer_only=viewer_only)

    def _sig_stop(_s, _f):
        agent.stop_event.set()

    signal.signal(signal.SIGTERM, _sig_stop)
    signal.signal(signal.SIGINT, _sig_stop)

    t = threading.Thread(target=agent.run_loop, daemon=True)
    t.start()

    if want_gui:
        run_tk_companion(agent)
        agent.stop_event.set()
    else:
        while not agent.stop_event.is_set():
            time.sleep(0.5)

    t.join(timeout=2.0)
    if agent.pending_restart_exec:
        if lock_fd is not None:
            try:
                fcntl.flock(lock_fd, fcntl.LOCK_UN)
                lock_fd.close()
            except OSError:
                pass
        os.execv(agent.pending_restart_exec[0], agent.pending_restart_exec)
    return 0


if __name__ == "__main__":
    sys.exit(main())
