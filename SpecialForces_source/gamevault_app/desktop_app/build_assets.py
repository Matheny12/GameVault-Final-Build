#!/usr/bin/env python3
"""Generate crisp native PNG, Windows ICO, and macOS ICNS assets for GameVault Companion."""
import math
import os
import struct
import zlib

ROOT = os.path.dirname(os.path.abspath(__file__))
ASSETS_DIR = os.path.join(ROOT, "assets")
APP_ROOT = os.path.dirname(ROOT)
STATIC_DIR = os.path.join(APP_ROOT, "static")


def _png_chunk(tag: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(tag + data) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)


def _dist_seg(px: float, py: float, x1: float, y1: float, x2: float, y2: float) -> float:
    dx, dy = x2 - x1, y2 - y1
    l2 = dx * dx + dy * dy
    if l2 <= 0:
        return math.hypot(px - x1, py - y1)
    t = max(0.0, min(1.0, ((px - x1) * dx + (py - y1) * dy) / l2))
    return math.hypot(px - (x1 + t * dx), py - (y1 + t * dy))


def _dist_rounded_rect(px: float, py: float, cx: float, cy: float, hw: float, hh: float, r: float) -> float:
    qx = abs(px - cx) - (hw - r)
    qy = abs(py - cy) - (hh - r)
    ox = max(qx, 0.0)
    oy = max(qy, 0.0)
    return math.hypot(ox, oy) + min(max(qx, qy), 0.0) - r


def _blend(dst, src_r, src_g, src_b, alpha):
    if alpha <= 0.0:
        return dst
    a = min(1.0, max(0.0, alpha))
    dr, dg, db, da = dst
    r = dr * (1.0 - a) + src_r * a
    g = dg * (1.0 - a) + src_g * a
    b = db * (1.0 - a) + src_b * a
    na = max(da, a)
    return (r, g, b, na)


def render_icon_png(size: int) -> bytes:
    rows = []
    # Normalized coordinates [0, 24] matching the GameVault SVG logo
    scale = size / 24.0
    aa = max(0.75, 1.0 / scale)
    for y in range(size):
        row = bytearray([0])  # filter type 0
        ny = (y + 0.5) / scale
        for x in range(size):
            nx = (x + 0.5) / scale
            px = (0.0, 0.0, 0.0, 0.0)

            # Rounded-square gradient background (#7c5cff -> #22d3ee) matching site logo
            d_bg = _dist_rounded_rect(nx, ny, 12.0, 12.0, 11.2, 11.2, 5.4)
            if d_bg < aa:
                a_bg = max(0.0, min(1.0, 0.5 - d_bg / aa))
                t = max(0.0, min(1.0, (nx + ny) / 48.0))
                br = 124 * (1 - t) + 34 * t
                bg = 92 * (1 - t) + 211 * t
                bb = 255 * (1 - t) + 238 * t
                px = _blend(px, br, bg, bb, a_bg)

            # White rounded gamepad outline
            d_pad = abs(_dist_rounded_rect(nx, ny, 12.0, 12.0, 7.8, 4.4, 2.9)) - 0.82
            if d_pad < aa:
                px = _blend(px, 255, 255, 255, max(0.0, min(1.0, 0.5 - d_pad / aa)))

            # D-pad cross on left
            d_h = _dist_seg(nx, ny, 7.2, 12.0, 10.0, 12.0) - 0.65
            d_v = _dist_seg(nx, ny, 8.6, 10.6, 8.6, 13.4) - 0.65
            d_cross = min(d_h, d_v)
            if d_cross < aa:
                px = _blend(px, 255, 255, 255, max(0.0, min(1.0, 0.5 - d_cross / aa)))

            # Two action buttons on right
            d_b1 = math.hypot(nx - 15.0, ny - 11.1) - 0.82
            d_b2 = math.hypot(nx - 16.9, ny - 12.9) - 0.82
            d_btn = min(d_b1, d_b2)
            if d_btn < aa:
                px = _blend(px, 255, 255, 255, max(0.0, min(1.0, 0.5 - d_btn / aa)))

            row.extend((
                int(max(0, min(255, round(px[0])))),
                int(max(0, min(255, round(px[1])))),
                int(max(0, min(255, round(px[2])))),
                int(max(0, min(255, round(px[3] * 255.0)))),
            ))
        rows.append(bytes(row))

    raw = b"".join(rows)
    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    idat = zlib.compress(raw, level=9)
    return b"\x89PNG\r\n\x1a\n" + _png_chunk(b"IHDR", ihdr) + _png_chunk(b"IDAT", idat) + _png_chunk(b"IEND", b"")


def build_ico(png_map: dict) -> bytes:
    # Standard Windows PNG-backed multi-resolution ICO container
    sizes = sorted(png_map.keys())
    header = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    entries = []
    blobs = []
    for sz in sizes:
        blob = png_map[sz]
        w_b = 0 if sz >= 256 else sz
        h_b = 0 if sz >= 256 else sz
        entries.append(struct.pack("<BBBBHHII", w_b, h_b, 0, 0, 1, 32, len(blob), offset))
        blobs.append(blob)
        offset += len(blob)
    return header + b"".join(entries) + b"".join(blobs)


def build_icns(png_map: dict) -> bytes:
    # Modern macOS ICNS wrapping PNG payloads: icp5 (32), icp6 (64), ic07 (128), ic08 (256), ic09 (512)
    chunks = []
    type_map = {32: b"icp5", 64: b"icp6", 128: b"ic07", 256: b"ic08", 512: b"ic09"}
    for sz, tag in type_map.items():
        if sz in png_map:
            data = png_map[sz]
            chunks.append(tag + struct.pack(">I", len(data) + 8) + data)
    body = b"".join(chunks)
    return b"icns" + struct.pack(">I", len(body) + 8) + body


def main():
    os.makedirs(ASSETS_DIR, exist_ok=True)
    os.makedirs(STATIC_DIR, exist_ok=True)
    sizes = [16, 32, 48, 64, 128, 192, 256, 512, 1024]
    pngs = {s: render_icon_png(s) for s in sizes}
    ico_bytes = build_ico({16: pngs[16], 32: pngs[32], 48: pngs[48], 256: pngs[256]})
    icns_bytes = build_icns({32: pngs[32], 64: pngs[64], 128: pngs[128], 256: pngs[256], 512: pngs[512]})

    with open(os.path.join(STATIC_DIR, "icon-192.png"), "wb") as f:
        f.write(pngs[192])
    with open(os.path.join(STATIC_DIR, "icon-512.png"), "wb") as f:
        f.write(pngs[512])
    with open(os.path.join(ASSETS_DIR, "gamevault.png"), "wb") as f:
        f.write(pngs[256])
    with open(os.path.join(ASSETS_DIR, "gamevault.ico"), "wb") as f:
        f.write(ico_bytes)
    with open(os.path.join(ASSETS_DIR, "AppIcon.icns"), "wb") as f:
        f.write(icns_bytes)

    native_dir = os.path.join(ROOT, "native")
    if os.path.isdir(native_dir):
        with open(os.path.join(native_dir, "gamevault.png"), "wb") as f:
            f.write(pngs[256])
        with open(os.path.join(native_dir, "gamevault.ico"), "wb") as f:
            f.write(ico_bytes)

    mac_icon = os.path.join(ROOT, "macos_xcode", "GameVaultCompanion", "Assets.xcassets", "AppIcon.appiconset", "icon_512x512.png")
    if os.path.isdir(os.path.dirname(mac_icon)):
        with open(mac_icon, "wb") as f:
            f.write(pngs[512])

    ios_icon = os.path.join(ROOT, "ios_xcode", "GameVaultCompanionIOS", "Assets.xcassets", "AppIcon.appiconset", "AppIcon-1024.png")
    if os.path.isdir(os.path.dirname(ios_icon)):
        with open(ios_icon, "wb") as f:
            f.write(pngs[1024])
    print("Generated icons:", sorted(os.listdir(ASSETS_DIR)), "and static PNGs.")


if __name__ == "__main__":
    main()
