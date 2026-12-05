"""Keep a free public HTTPS tunnel open to local GameVault and update monitor_state.json."""
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import time

import monitor_service


def find_cloudflared():
    candidates = [
        os.path.expanduser("~/.local/bin/cloudflared"),
        shutil.which("cloudflared") or "",
    ]
    for path in candidates:
        if path and os.path.isfile(path) and os.access(path, os.X_OK):
            return path
    return None


def try_cloudflared_quick(cf_bin, target_url, timeout_sec=12):
    proc = subprocess.Popen(
        [cf_bin, "tunnel", "--no-autoupdate", "--url", target_url],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        bufsize=1,
    )
    deadline = time.time() + timeout_sec
    url = None
    try:
        while time.time() < deadline:
            ln = proc.stdout.readline()
            if not ln:
                if proc.poll() is not None:
                    break
                time.sleep(0.2)
                continue
            m = re.search(r"https://[a-zA-Z0-9-]+\.trycloudflare\.com", ln)
            if m:
                url = m.group(0)
                return proc, url
            if "429" in ln or "503" in ln or "failed" in ln.lower():
                break
    except Exception:
        pass
    try:
        proc.kill()
        proc.wait(timeout=3)
    except Exception:
        pass
    return None, None


def run_localhost_run(target_host_port, current_url, active_proc):
    proc = subprocess.Popen(
        [
            "ssh",
            "-o", "StrictHostKeyChecking=no",
            "-o", "ExitOnForwardFailure=yes",
            "-o", "ServerAliveInterval=30",
            "-o", "ServerAliveCountMax=3",
            "-T", "-R", f"80:{target_host_port}",
            "nokey@localhost.run", "--", "--output", "json",
        ],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        bufsize=1,
    )
    active_proc[0] = proc
    for line in proc.stdout:
        line = line.strip()
        if not line or not line.startswith("{"):
            continue
        try:
            ev = json.loads(line)
        except json.JSONDecodeError:
            continue
        addr = (ev.get("data") or {}).get("address")
        if addr:
            url = f"https://{addr}"
            if url != current_url[0]:
                current_url[0] = url
                monitor_service.set_public_url(url)
                print(f"PUBLIC_URL={url}", flush=True)
    return proc.wait()


def main():
    port = int(os.environ.get("PORT", "5000"))
    target_url = f"http://127.0.0.1:{port}"
    target_hp = f"127.0.0.1:{port}"
    current_url = [None]
    active_proc = [None]

    def _cleanup(*_args):
        monitor_service.set_public_url(None)
        if active_proc[0] and active_proc[0].poll() is None:
            try:
                active_proc[0].kill()
            except Exception:
                pass
        sys.exit(0)

    signal.signal(signal.SIGINT, _cleanup)
    signal.signal(signal.SIGTERM, _cleanup)

    cf_token = (os.environ.get("CLOUDFLARE_TUNNEL_TOKEN") or "").strip()
    cf_bin = find_cloudflared()
    if cf_token and cf_bin:
        preset_url = (os.environ.get("CLOUDFLARE_PUBLIC_URL") or "").strip() or None
        if preset_url:
            monitor_service.set_public_url(preset_url)
            print(f"PUBLIC_URL={preset_url}", flush=True)
        while True:
            p = subprocess.Popen(
                [cf_bin, "tunnel", "--no-autoupdate", "run", "--token", cf_token],
                stdin=subprocess.DEVNULL,
            )
            active_proc[0] = p
            p.wait()
            time.sleep(3)

    while True:
        if cf_bin:
            proc, cf_url = try_cloudflared_quick(cf_bin, target_url, timeout_sec=12)
            if proc and cf_url:
                active_proc[0] = proc
                current_url[0] = cf_url
                monitor_service.set_public_url(cf_url)
                print(f"PUBLIC_URL={cf_url}", flush=True)
                for _ in proc.stdout:
                    pass
                rc = proc.wait()
                print(f"CLOUDFLARED_EXITED rc={rc}, retrying in 3s...", flush=True)
                time.sleep(3)
                continue

        rc = run_localhost_run(target_hp, current_url, active_proc)
        print(f"TUNNEL_EXITED rc={rc}, retrying in 3s...", flush=True)
        time.sleep(3)


if __name__ == "__main__":
    main()
