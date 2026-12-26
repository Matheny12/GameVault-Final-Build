"""Generate native Desktop Companion app installers & bundles across Windows, macOS, Linux, and Chromebook."""
import io
import json
import os
import stat
import struct
import tarfile
import time
import zipfile

ROOT_DIR = os.path.dirname(os.path.abspath(__file__))
ASSETS_DIR = os.path.join(ROOT_DIR, "desktop_app", "assets")
STATIC_DIR = os.path.join(ROOT_DIR, "static")
WIN_TEMPLATE_EXE = os.path.join(STATIC_DIR, "downloads", "GameVaultCompanion.exe")
LINUX_LAUNCHER_BIN = os.path.join(ASSETS_DIR, "gamevault-launcher-linux-x86_64")
ICNS_PATH = os.path.join(ASSETS_DIR, "AppIcon.icns")
PNG_PATH = os.path.join(ASSETS_DIR, "gamevault.png")
SVG_PATH = os.path.join(STATIC_DIR, "icon.svg")
COMPANION_PY_PATH = os.path.join(ROOT_DIR, "desktop_companion.py")

OVERLAY_MAGIC = b"GVCFG001"


def _preconfig_bytes(server_url: str, agent_key: str, user_name: str, override: bool = True) -> bytes:
    payload = {
        "server_url": (server_url or "https://gamevault-tyler-tejas.vercel.app").strip().rstrip("/"),
        "agent_key": (agent_key or "").strip(),
        "user_name": (user_name or "Player").strip(),
        "override": bool(override and agent_key),
    }
    return json.dumps(payload, indent=2).encode("utf-8")


def build_windows_exe(server_url: str, agent_key: str = "", user_name: str = "Player") -> bytes:
    """Return compiled native GameVaultCompanion.exe, embedding pre-linked PE overlay when logged in."""
    with open(WIN_TEMPLATE_EXE, "rb") as f:
        exe_bytes = f.read()
    if not agent_key:
        return exe_bytes
    cfg = json.dumps({
        "server_url": (server_url or "https://gamevault-tyler-tejas.vercel.app").strip().rstrip("/"),
        "agent_key": agent_key.strip(),
        "user_name": (user_name or "Player").strip(),
    }, separators=(",", ":")).encode("utf-8")
    return exe_bytes + cfg + struct.pack("<I", len(cfg)) + OVERLAY_MAGIC


def _zip_add_bytes(zf: zipfile.ZipFile, arcname: str, data: bytes, mode: int = 0o644, now_tuple=(2026, 12, 4, 12, 0, 0)):
    zi = zipfile.ZipInfo(arcname, date_time=now_tuple)
    zi.compress_type = zipfile.ZIP_DEFLATED
    zi.create_system = 3  # Unix permissions preserved on macOS Finder / unzip
    zi.external_attr = (stat.S_IFREG | mode) << 16
    zf.writestr(zi, data)


_MAC_WEBVIEW_JXA = r"""ObjC.import('Cocoa');
ObjC.import('WebKit');
ObjC.import('stdlib');

function run(argv) {
    var targetUrl = (argv && argv.length > 0 && argv[0]) ? argv[0] : 'https://gamevault-tyler-tejas.vercel.app/companion';
    var app = $.NSApplication.sharedApplication;
    app.setActivationPolicy($.NSApplicationActivationPolicyRegular);

    var frame = $.NSMakeRect(0, 0, 1060, 700);
    var style = $.NSWindowStyleMaskTitled | $.NSWindowStyleMaskClosable | $.NSWindowStyleMaskMiniaturizable | $.NSWindowStyleMaskResizable;
    var win = $.NSWindow.alloc.initWithContentRectStyleMaskBackingDefer(frame, style, $.NSBackingStoreBuffered, false);
    win.title = 'GameVault Desktop Companion';
    win.center;

    var cfg = $.WKWebViewConfiguration.alloc.init;
    var web = $.WKWebView.alloc.initWithFrameConfiguration(frame, cfg);
    var url = $.NSURL.URLWithString(targetUrl);
    web.loadRequest($.NSURLRequest.requestWithURL(url));
    win.setContentView(web);
    win.makeKeyAndOrderFront(null);
    app.activateIgnoringOtherApps(true);
    app.run;
}
"""


def build_macos_app_zip(server_url: str, agent_key: str = "", user_name: str = "Player") -> bytes:
    """Build a double-clickable GameVault Companion.app zipped bundle for macOS."""
    safe_url = (server_url or "https://gamevault-tyler-tejas.vercel.app").strip().rstrip("/")
    target_companion = f"{safe_url}/companion"

    info_plist = f"""<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleDisplayName</key><string>GameVault Companion</string>
  <key>CFBundleExecutable</key><string>GameVaultCompanion</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleIdentifier</key><string>com.gamevault.companion</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleName</key><string>GameVault Companion</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>2.1.0</string>
  <key>CFBundleVersion</key><string>2.1.0</string>
  <key>LSMinimumSystemVersion</key><string>11.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
""".encode("utf-8")

    launcher_sh = f"""#!/bin/bash
HERE="$(cd "$(dirname "$0")/.." && pwd)"
RES="$HERE/Resources"
APP_SUP="$HOME/Library/Application Support/GameVault"
mkdir -p "$APP_SUP"

if [ -f "$RES/preconfig.json" ] && [ ! -f "$APP_SUP/config.json" ]; then
  cp "$RES/preconfig.json" "$APP_SUP/config.json"
fi
if [ ! -f "$APP_SUP/desktop_companion.py" ] || ! cmp -s "$RES/desktop_companion.py" "$APP_SUP/desktop_companion.py"; then
  cp "$RES/desktop_companion.py" "$APP_SUP/desktop_companion.py"
  chmod +x "$APP_SUP/desktop_companion.py"
fi
if [ -f "$RES/preconfig.json" ]; then
  cp "$RES/preconfig.json" "$APP_SUP/preconfig.json"
fi

# Find real Python 3 without triggering macOS Xcode Developer Tools dialog
PY_BIN=""
for CAND in /Library/Frameworks/Python.framework/Versions/Current/bin/python3 /opt/homebrew/bin/python3 /usr/local/bin/python3; do
  if [ -x "$CAND" ]; then
    PY_BIN="$CAND"
    break
  fi
done
if [ -z "$PY_BIN" ] && xcode-select -p >/dev/null 2>&1 && [ -x /usr/bin/python3 ]; then
  PY_BIN="/usr/bin/python3"
fi

if [ -n "$PY_BIN" ]; then
  if "$PY_BIN" -c "import tkinter" >/dev/null 2>&1; then
    exec "$PY_BIN" "$APP_SUP/desktop_companion.py" --show-ui
  fi
  "$PY_BIN" "$APP_SUP/desktop_companion.py" --background --no-gui >/dev/null 2>&1 &
fi

exec /usr/bin/osascript -l JavaScript "$RES/mac_webview.js" "{target_companion}"
""".encode("utf-8")

    with open(COMPANION_PY_PATH, "rb") as f:
        comp_py_bytes = f.read()
    icns_bytes = open(ICNS_PATH, "rb").read() if os.path.isfile(ICNS_PATH) else b""

    buf = io.BytesIO()
    base = "GameVault Companion.app/Contents"
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        _zip_add_bytes(zf, f"{base}/Info.plist", info_plist, 0o644)
        _zip_add_bytes(zf, f"{base}/PkgInfo", b"APPL????", 0o644)
        _zip_add_bytes(zf, f"{base}/MacOS/GameVaultCompanion", launcher_sh, 0o755)
        _zip_add_bytes(zf, f"{base}/Resources/desktop_companion.py", comp_py_bytes, 0o755)
        _zip_add_bytes(zf, f"{base}/Resources/mac_webview.js", _MAC_WEBVIEW_JXA.encode("utf-8"), 0o644)
        _zip_add_bytes(zf, f"{base}/Resources/preconfig.json", _preconfig_bytes(safe_url, agent_key, user_name), 0o644)
        if icns_bytes:
            _zip_add_bytes(zf, f"{base}/Resources/AppIcon.icns", icns_bytes, 0o644)
    return buf.getvalue()


def _tar_add_bytes(tf: tarfile.TarFile, name: str, data: bytes, mode: int = 0o644, mtime: int = 1796400000):
    ti = tarfile.TarInfo(name=name)
    ti.size = len(data)
    ti.mode = mode
    ti.uid = 0
    ti.gid = 0
    ti.uname = "root"
    ti.gname = "root"
    ti.mtime = mtime
    tf.addfile(ti, io.BytesIO(data))


def _tar_add_dir(tf: tarfile.TarFile, name: str, mode: int = 0o755, mtime: int = 1796400000):
    ti = tarfile.TarInfo(name=name)
    ti.type = tarfile.DIRTYPE
    ti.mode = mode
    ti.uid = 0
    ti.gid = 0
    ti.uname = "root"
    ti.gname = "root"
    ti.mtime = mtime
    tf.addfile(ti)


def _ar_member(name: str, data: bytes, mtime: int = 1796400000, mode: int = 0o100644) -> bytes:
    hdr = f"{name:<16}{mtime:<12}0     0     {oct(mode)[2:]:<8}{len(data):<10}`\n".encode("ascii")
    assert len(hdr) == 60
    pad = b"\n" if (len(data) % 2 == 1) else b""
    return hdr + data + pad


def build_linux_deb(server_url: str, agent_key: str = "", user_name: str = "Player") -> bytes:
    """Build a valid Debian/Ubuntu/ChromeOS .deb package in pure Python (no external tools required)."""
    safe_url = (server_url or "https://gamevault-tyler-tejas.vercel.app").strip().rstrip("/")
    now = int(time.time())

    # 1. control.tar.gz
    control_txt = (
        "Package: gamevault-companion\n"
        "Version: 2.0.0\n"
        "Section: games\n"
        "Priority: optional\n"
        "Architecture: all\n"
        "Depends: python3, python3-tk\n"
        "Maintainer: GameVault <support@gamevault.local>\n"
        "Description: GameVault Live Monitor & Cross-Device Desktop Companion\n"
        " Native desktop companion tracking installed games, hardware specs,\n"
        " CPU/GPU/VRAM usage, and live cross-device gameplay telemetry.\n"
    ).encode("utf-8")

    postinst_sh = (
        "#!/bin/sh\n"
        "set -e\n"
        "if command -v update-desktop-database >/dev/null 2>&1; then\n"
        "  update-desktop-database -q /usr/share/applications || true\n"
        "fi\n"
        "if command -v gtk-update-icon-cache >/dev/null 2>&1; then\n"
        "  gtk-update-icon-cache -q -f -t /usr/share/icons/hicolor || true\n"
        "fi\n"
        "exit 0\n"
    ).encode("utf-8")

    ctrl_buf = io.BytesIO()
    with tarfile.open(fileobj=ctrl_buf, mode="w:gz") as tf:
        _tar_add_bytes(tf, "./control", control_txt, 0o644, now)
        _tar_add_bytes(tf, "./postinst", postinst_sh, 0o755, now)

    # 2. data.tar.gz
    with open(COMPANION_PY_PATH, "rb") as f:
        comp_bytes = f.read()
    comp_mtime = int(os.path.getmtime(COMPANION_PY_PATH))
    png_bytes = open(PNG_PATH, "rb").read() if os.path.isfile(PNG_PATH) else b""
    svg_bytes = open(SVG_PATH, "rb").read() if os.path.isfile(SVG_PATH) else b""

    bin_wrapper = (
        "#!/bin/sh\n"
        'USER_COMP="${XDG_DATA_HOME:-$HOME/.local/share}/gamevault/desktop_companion.py"\n'
        'if [ -f "$USER_COMP" ] && [ "$USER_COMP" -nt /usr/lib/gamevault-companion/desktop_companion.py ]; then\n'
        '  exec python3 "$USER_COMP" "$@"\n'
        "fi\n"
        "exec python3 /usr/lib/gamevault-companion/desktop_companion.py \"$@\"\n"
    ).encode("utf-8")

    desktop_entry = (
        "[Desktop Entry]\n"
        "Type=Application\n"
        "Name=GameVault Companion\n"
        "Comment=Live Game Monitor & Cross-Device Telemetry\n"
        "Exec=/usr/bin/gamevault-companion --show-ui\n"
        "Icon=gamevault-companion\n"
        "Terminal=false\n"
        "Categories=Game;Utility;\n"
        "StartupWMClass=GameVault Desktop Companion\n"
    ).encode("utf-8")

    autostart_entry = (
        "[Desktop Entry]\n"
        "Type=Application\n"
        "Name=GameVault Live Monitor\n"
        "Exec=/usr/bin/gamevault-companion --background --no-gui\n"
        "Terminal=false\n"
        "NoDisplay=true\n"
        "X-GNOME-Autostart-enabled=true\n"
    ).encode("utf-8")

    data_buf = io.BytesIO()
    with tarfile.open(fileobj=data_buf, mode="w:gz") as tf:
        for d in (
            "./usr", "./usr/bin", "./usr/lib", "./usr/lib/gamevault-companion",
            "./usr/share", "./usr/share/applications", "./usr/share/icons",
            "./usr/share/icons/hicolor", "./usr/share/icons/hicolor/256x256",
            "./usr/share/icons/hicolor/256x256/apps",
            "./usr/share/icons/hicolor/scalable",
            "./usr/share/icons/hicolor/scalable/apps",
            "./etc", "./etc/xdg", "./etc/xdg/autostart",
        ):
            _tar_add_dir(tf, d, 0o755, now)
        _tar_add_bytes(tf, "./usr/lib/gamevault-companion/desktop_companion.py", comp_bytes, 0o755, comp_mtime)
        _tar_add_bytes(tf, "./usr/lib/gamevault-companion/preconfig.json", _preconfig_bytes(safe_url, agent_key, user_name), 0o644, now)
        _tar_add_bytes(tf, "./usr/bin/gamevault-companion", bin_wrapper, 0o755, now)
        _tar_add_bytes(tf, "./usr/share/applications/gamevault-companion.desktop", desktop_entry, 0o644, now)
        _tar_add_bytes(tf, "./etc/xdg/autostart/gamevault-companion-agent.desktop", autostart_entry, 0o644, now)
        if png_bytes:
            _tar_add_bytes(tf, "./usr/share/icons/hicolor/256x256/apps/gamevault-companion.png", png_bytes, 0o644, now)
        if svg_bytes:
            _tar_add_bytes(tf, "./usr/share/icons/hicolor/scalable/apps/gamevault-companion.svg", svg_bytes, 0o644, now)

    return (
        b"!<arch>\n"
        + _ar_member("debian-binary", b"2.0\n", now)
        + _ar_member("control.tar.gz", ctrl_buf.getvalue(), now)
        + _ar_member("data.tar.gz", data_buf.getvalue(), now)
    )


def build_linux_portable_tarball(server_url: str, agent_key: str = "", user_name: str = "Player") -> bytes:
    """Build portable Linux/SteamOS bundle containing static x86_64 launcher binary + desktop entry."""
    safe_url = (server_url or "https://gamevault-tyler-tejas.vercel.app").strip().rstrip("/")
    now = int(time.time())
    with open(COMPANION_PY_PATH, "rb") as f:
        comp_bytes = f.read()
    png_bytes = open(PNG_PATH, "rb").read() if os.path.isfile(PNG_PATH) else b""
    bin_bytes = open(LINUX_LAUNCHER_BIN, "rb").read() if os.path.isfile(LINUX_LAUNCHER_BIN) else b""

    desktop_entry = (
        "[Desktop Entry]\n"
        "Type=Application\n"
        "Name=GameVault Companion\n"
        "Comment=GameVault Live Monitor & Cross-Device Stats\n"
        'Exec=sh -c \'D="$(dirname "$1")"; exec "$D/GameVaultCompanion" --show-ui\' _ %k\n'
        "Icon=utilities-system-monitor\n"
        "Terminal=false\n"
        "Categories=Game;Utility;\n"
    ).encode("utf-8")

    buf = io.BytesIO()
    prefix = "GameVault-Companion"
    with tarfile.open(fileobj=buf, mode="w:gz") as tf:
        _tar_add_dir(tf, prefix, 0o755, now)
        if bin_bytes:
            _tar_add_bytes(tf, f"{prefix}/GameVaultCompanion", bin_bytes, 0o755, now)
        _tar_add_bytes(tf, f"{prefix}/desktop_companion.py", comp_bytes, 0o755, now)
        _tar_add_bytes(tf, f"{prefix}/preconfig.json", _preconfig_bytes(safe_url, agent_key, user_name), 0o644, now)
        _tar_add_bytes(tf, f"{prefix}/GameVault Companion.desktop", desktop_entry, 0o755, now)
        if png_bytes:
            _tar_add_bytes(tf, f"{prefix}/gamevault.png", png_bytes, 0o644, now)
    return buf.getvalue()
