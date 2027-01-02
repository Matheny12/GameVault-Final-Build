"""GameVault web GUI (CS2300 Phase 3, group Special Forces).

Flask + psycopg front end for the GameVault PostgreSQL database.
Each route maps to a Phase 2 function (F1-F7); see comments.
"""
import json
import os
import re
import time
import urllib.error
import urllib.parse
import urllib.request
from contextlib import contextmanager
from datetime import datetime

import hashlib
import hmac
import secrets
import smtplib
from email.message import EmailMessage
import psycopg
from psycopg.rows import dict_row
from datetime import datetime, timedelta, timezone
from flask import Flask, Response, abort, flash, g, has_app_context, jsonify, redirect, render_template, request, session, url_for
from werkzeug.middleware.proxy_fix import ProxyFix
from werkzeug.security import check_password_hash, generate_password_hash

import desktop_packager
import monitor_service

app = Flask(__name__)
app.wsgi_app = ProxyFix(app.wsgi_app, x_for=1, x_proto=1, x_host=1, x_port=1)
app.secret_key = os.environ.get("GV_SECRET") or monitor_service.get_or_create_flask_secret()
app.config["SESSION_COOKIE_SAMESITE"] = "Lax"
app.config["SESSION_COOKIE_HTTPONLY"] = True

DB_URL = (
    os.environ.get("DATABASE_URL")
    or os.environ.get("POSTGRES_URL")
    or os.environ.get("POSTGRES_URL_NON_POOLING")
    or ""
).strip()
DB = dict(
    host=os.environ.get("GV_DB_HOST", "localhost"),
    port=int(os.environ.get("GV_DB_PORT", "5432")),
    user=os.environ.get("GV_DB_USER", "gamevault_app"),
    password=os.environ.get("GV_DB_PASSWORD", "GameVault#2300"),
    dbname=os.environ.get("GV_DB_NAME", "gamevault"),
)
DBError = psycopg.Error

STATUSES = ["Backlog", "Playing", "Completed", "Dropped"]
PRESETS = ["Low", "Medium", "High", "Ultra", "Custom"]
RESOLUTIONS = ["720p", "1080p", "1440p", "4K"]
PLATFORM_TYPES = ["PC", "Console", "Handheld", "Mobile"]
FORMATS = ["Digital", "Physical"]


# ---------------------------------------------------------------- database helpers
def _db_connect():
    if DB_URL:
        kw = {"row_factory": dict_row, "autocommit": True, "prepare_threshold": None}
        if "sslmode=" not in DB_URL and "localhost" not in DB_URL and "127.0.0.1" not in DB_URL:
            kw["sslmode"] = "require"
        return psycopg.connect(DB_URL, **kw)
    return psycopg.connect(**DB, row_factory=dict_row, autocommit=True)


def db():
    if "db" not in g:
        g.db = _db_connect()
    return g.db


@app.teardown_appcontext
def close_db(_exc):
    conn = g.pop("db", None)
    if conn:
        conn.close()


def q(sql, args=None, one=False):
    with db().cursor() as cur:
        cur.execute(sql, args)
        rows = cur.fetchall()
    return (rows[0] if rows else None) if one else rows


def ex(sql, args=None):
    """Run a write. If the SQL ends in RETURNING <col>, return that value."""
    with db().cursor() as cur:
        cur.execute(sql, args)
        if cur.description:
            row = cur.fetchone()
            return next(iter(row.values())) if row else None


@contextmanager
def tx():
    """Run several statements as one transaction; roll back on any error."""
    conn = db()
    with conn.transaction():  # commits on success, rolls back if anything raises
        with conn.cursor() as cur:
            yield cur


monitor_service.configure_db(q, tx, has_app_context)


FRIENDLY = {  # PostgreSQL SQLSTATE codes
    "23505": "That already exists (duplicate value).",
    "23503": "Can't do that: it's still linked to other records (or links to one that doesn't exist).",
    "23514": "A value is out of the allowed range.",
    "23502": "A required field is missing.",
    "22003": "A number is too large.",
    "22P02": "A value has the wrong format.",
}


def db_error(e):
    code = getattr(e, "sqlstate", None)
    text = (e.diag.message_primary if getattr(e, "diag", None) else None) or str(e)
    if code == "P0001":  # RAISE EXCEPTION from a schema trigger: message is already readable ("C1: ...")
        msg = re.sub(r"^C[\d/]+:\s*", "", text)
        msg = msg[:1].upper() + msg[1:]
    elif code == "23503" and "delete" in str(e).lower():
        msg = "Can't delete this because other records still use it."
    else:
        msg = FRIENDLY.get(code, text)
    flash(msg, "error")


def none_if_blank(v):
    return v if v not in (None, "") else None


_AGENT_SCRIPT_PATHS = (
    "/api/agent/script",
    "/api/agent/install.ps1",
    "/api/agent/companion.py",
    "/api/agent/install.sh",
    "/api/agent/update/windows.exe",
)

COMPANION_VERSION = "2.2.0"
_FILE_HASH_CACHE = {}


def _file_sha256_and_size(path):
    """Return cached (sha256_hex, size) for a bundled companion binary/script."""
    if not path or not os.path.isfile(path):
        return "", 0
    st = os.stat(path)
    key = (path, st.st_mtime_ns, st.st_size)
    cached = _FILE_HASH_CACHE.get(key)
    if cached:
        return cached
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(65536)
            if not chunk:
                break
            h.update(chunk)
    res = (h.hexdigest(), int(st.st_size))
    _FILE_HASH_CACHE[key] = res
    return res


def _companion_update_info():
    srv = _preferred_server_url()
    win_sha, win_size = _file_sha256_and_size(desktop_packager.WIN_TEMPLATE_EXE)
    py_sha, py_size = _file_sha256_and_size(desktop_packager.COMPANION_PY_PATH)
    lin_sha, _ = _file_sha256_and_size(desktop_packager.LINUX_X64_BIN)
    arm_sha, _ = _file_sha256_and_size(desktop_packager.OSX_ARM64_BIN)
    x64_sha, _ = _file_sha256_and_size(desktop_packager.OSX_X64_BIN)
    mac_zip_path = os.path.join(desktop_packager.STATIC_DIR, "downloads", "GameVault-Companion-macOS.zip")
    mac_zip_sha, mac_zip_size = _file_sha256_and_size(mac_zip_path)
    apk_path = os.path.join(desktop_packager.STATIC_DIR, "downloads", "GameVault-Companion-Android.apk")
    apk_sha, apk_size = _file_sha256_and_size(apk_path)
    return {
        "version": COMPANION_VERSION,
        "windows_sha256": win_sha,
        "windows_size": win_size,
        "windows_url": f"{srv}/static/downloads/GameVaultCompanion.exe",
        "companion_py_sha256": py_sha,
        "companion_py_size": py_size,
        "companion_py_url": f"{srv}/api/agent/companion.py",
        "linux_sha256": lin_sha,
        "linux_url": f"{srv}/static/downloads/GameVaultCompanion-linux-x64",
        "android_sha256": apk_sha,
        "android_size": apk_size,
        "android_url": f"{srv}/static/downloads/GameVault-Companion-Android.apk",
        "macos_arm64_sha256": arm_sha,
        "macos_arm64_url": f"{srv}/static/downloads/GameVaultCompanion-osx-arm64",
        "macos_x64_sha256": x64_sha,
        "macos_x64_url": f"{srv}/static/downloads/GameVaultCompanion-osx-x64",
        "macos_zip_sha256": mac_zip_sha,
        "macos_zip_size": mac_zip_size,
        "macos_zip_url": f"{srv}/static/downloads/GameVault-Companion-macOS.zip",
    }


def _is_local_agent_request():
    """Authenticate agent requests via personal per-user token, global agent key, or web session."""
    provided = request.headers.get("X-GV-Agent-Key") or ""
    if not provided and request.path in _AGENT_SCRIPT_PATHS:
        provided = request.args.get("token") or ""
    mode, token_uid = monitor_service.resolve_agent_key(provided, g.users)
    if mode == "user" and token_uid:
        g.agent_auth_mode = "user"
        g.agent_user_id = token_uid
        return True
    if mode == "global":
        g.agent_auth_mode = "global"
        g.agent_user_id = None
        return True
    if request.path in _AGENT_SCRIPT_PATHS and g.user:
        g.agent_auth_mode = "session"
        g.agent_user_id = g.user["user_id"]
        return True
    if request.path.startswith("/api/game") and g.user:
        g.agent_auth_mode = "session"
        g.agent_user_id = g.user["user_id"]
        return True
    return False


_BAN_COL_READY = False


def _ensure_ban_column():
    global _BAN_COL_READY
    if _BAN_COL_READY:
        return
    try:
        ex("ALTER TABLE USERS ADD COLUMN IF NOT EXISTS is_banned BOOLEAN NOT NULL DEFAULT FALSE")
        _BAN_COL_READY = True
    except Exception:
        pass


# ---------------------------------------------------------------- auth & current user
@app.before_request
def load_user():
    try:
        g.users = q("SELECT user_id, first_name, last_name FROM USERS ORDER BY user_id")
    except psycopg.OperationalError as e:
        g.users, g.user, g.db_down = [], None, str(e)
        if request.path.startswith("/api/agent") or request.path.startswith("/api/game"):
            return None
        if request.endpoint == "static":
            return None
        return render_template("db_down.html", err=str(e)), 503
    _ensure_ban_column()
    g.db_down = None
    g.agent_auth_mode = None
    g.agent_user_id = None
    cur_uid = session.get("user_id")
    g.user = q(
        """SELECT user_id, first_name, last_name, email, registered_date, last_login,
                  is_admin, has_founder_pass, plan_tier, founder_granted_at,
                  COALESCE(is_banned, FALSE) AS is_banned
           FROM USERS WHERE user_id = %s""",
        (cur_uid,),
        one=True,
    ) if cur_uid else None
    if g.user and g.user.get("is_banned") and not _is_protected_owner(g.user):
        session.pop("user_id", None)
        session.pop("login_id", None)
        g.user = None
        if not request.path.startswith("/api/"):
            flash("This account has been banned by an owner.", "error")
    if not g.user and cur_uid is not None:
        session.pop("user_id", None)
        session.pop("login_id", None)

    if (request.path.startswith("/api/agent") and request.path not in ("/api/agent/status", "/api/agent/login", "/api/agent/version", "/api/agent/password-reset/request", "/api/agent/password-reset/confirm")) or request.path.startswith("/api/game"):
        if not _is_local_agent_request():
            return jsonify({"ok": False, "error": "Forbidden: agent key or session required."}), 403
        return None
    if request.endpoint in ("login", "register", "forgot_password", "reset_password", "welcome", "dashboard", "static", "manifest_webmanifest", "service_worker_js") or request.path in ("/api/agent/status", "/api/agent/login", "/api/agent/version", "/api/agent/password-reset/request", "/api/agent/password-reset/confirm", "/sw.js"):
        return None
    if not g.user:
        return redirect(url_for("login", next=request.full_path.rstrip("?")))


def _sync_rig_for_user(user_id):
    specs = monitor_service.read_state(user_id).get("pc_specs") or {}
    if user_id and specs:
        try:
            monitor_service.ensure_rig(tx, user_id, specs, RESOLUTIONS)
        except DBError:
            pass


def _infer_browser_device():
    ua = (request.headers.get("User-Agent") or "").lower()
    if "iphone" in ua or "ipad" in ua:
        return "iOS Safari / App"
    if "macintosh" in ua or "mac os x" in ua:
        return "macOS Browser"
    if "windows" in ua:
        return "Windows Browser"
    if "cros" in ua:
        return "Chromebook Browser"
    if "linux" in ua:
        return "Linux Browser"
    return "Web Browser"


def _record_login(user_id, rig_name=None):
    chosen_rig = (rig_name or "").strip()[:60] or None
    if not chosen_rig:
        state = monitor_service.read_state(user_id)
        rigs_live = state.get("rigs_live") or {}
        best_ts = ""
        best_name = None
        cutoff = (datetime.now().timestamp() - 86400)
        for rname, rv in rigs_live.items():
            ls = (rv or {}).get("last_seen") or ""
            try:
                ts = datetime.fromisoformat(ls).timestamp()
            except ValueError:
                ts = 0
            if ts >= cutoff and ls > best_ts:
                best_ts = ls
                best_name = (rname or "").strip()[:60] or None
        chosen_rig = best_name or _infer_browser_device()
    with tx() as cur:
        cur.execute(
            """UPDATE USER_LOGIN
               SET is_active = FALSE, logged_out_at = COALESCE(logged_out_at, CURRENT_TIMESTAMP)
               WHERE user_id = %s AND is_active = TRUE""",
            (user_id,),
        )
        cur.execute("UPDATE USERS SET last_login = CURRENT_TIMESTAMP WHERE user_id = %s", (user_id,))
        cur.execute(
            """INSERT INTO USER_LOGIN(user_id, rig_name, is_active)
               VALUES (%s, %s, TRUE) RETURNING login_id""",
            (user_id, chosen_rig),
        )
        login_id = cur.fetchone()["login_id"]
    session["user_id"] = user_id
    session["login_id"] = login_id
    monitor_service.set_active_user_id(user_id)
    monitor_service.get_or_create_user_agent_token(user_id)
    _sync_rig_for_user(user_id)
    installed = state.get("installed_games") or []
    if installed:
        try:
            monitor_service.sync_installed_games(tx, user_id, installed, FORMATS)
        except DBError:
            pass
    identities = state.get("player_identities") or []
    if identities:
        try:
            monitor_service.sync_player_identities(tx, user_id, identities)
        except DBError:
            pass


def _send_reset_email(to_email, first_name, code):
    """Send 6-digit password reset code via Resend API or SMTP (e.g. Gmail)."""
    subject = "GameVault Password Reset Code"
    body_text = (
        f"Hi {first_name or 'Player'},\n\n"
        f"Your GameVault password reset verification code is: {code}\n\n"
        "This code expires in 15 minutes. If you did not request this, you can ignore this email."
    )
    resend_key = (os.environ.get("RESEND_API_KEY") or "").strip()
    if resend_key:
        sender = (os.environ.get("RESEND_FROM") or os.environ.get("SMTP_FROM") or "GameVault <onboarding@resend.dev>").strip()
        payload = json.dumps({
            "from": sender,
            "to": [to_email],
            "subject": subject,
            "text": body_text,
        }).encode("utf-8")
        req = urllib.request.Request(
            "https://api.resend.com/emails",
            data=payload,
            headers={"Authorization": f"Bearer {resend_key}", "Content-Type": "application/json"},
            method="POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=10) as resp:
                if 200 <= resp.status < 300:
                    return True, None
        except urllib.error.HTTPError as e:
            return False, f"Email service error ({e.code}): {e.read().decode('utf-8', 'ignore')[:160]}"
        except Exception as e:
            return False, f"Failed to send reset email: {e}"

    smtp_user = (os.environ.get("SMTP_USER") or "").strip()
    smtp_pass = (os.environ.get("SMTP_PASS") or "").strip()
    if smtp_user and smtp_pass:
        smtp_host = (os.environ.get("SMTP_HOST") or "smtp.gmail.com").strip()
        smtp_port = int(os.environ.get("SMTP_PORT") or "587")
        sender = (os.environ.get("SMTP_FROM") or smtp_user).strip()
        msg = EmailMessage()
        msg["Subject"] = subject
        msg["From"] = sender
        msg["To"] = to_email
        msg.set_content(body_text)
        try:
            if smtp_port == 465:
                with smtplib.SMTP_SSL(smtp_host, smtp_port, timeout=12) as srv:
                    srv.login(smtp_user, smtp_pass)
                    srv.send_message(msg)
            else:
                with smtplib.SMTP(smtp_host, smtp_port, timeout=12) as srv:
                    srv.starttls()
                    srv.login(smtp_user, smtp_pass)
                    srv.send_message(msg)
            return True, None
        except Exception as e:
            return False, f"SMTP error sending reset email: {e}"

    return False, "Email delivery is not configured on the server yet. Add SMTP_USER & SMTP_PASS (or RESEND_API_KEY) in Vercel Environment Variables."


def _issue_password_reset_code(email):
    user = q(
        "SELECT user_id, first_name, email, COALESCE(is_banned, FALSE) AS is_banned FROM USERS WHERE TRIM(LOWER(email)) = LOWER(%s)",
        (email.strip(),),
        one=True,
    )
    if not user:
        return False, "No account is attached to that email address.", 404
    if user.get("is_banned") and not _is_protected_owner(user):
        return False, "This account has been banned by an owner.", 403
    code = f"{secrets.randbelow(900000) + 100000}"
    ok_send, err_send = _send_reset_email(user["email"], user["first_name"], code)
    if not ok_send:
        return False, err_send, 503
    expires_at = datetime.now(timezone.utc) + timedelta(minutes=15)
    with tx() as cur:
        cur.execute("UPDATE PASSWORD_RESET_CODE SET used_at = CURRENT_TIMESTAMP WHERE user_id = %s AND used_at IS NULL", (user["user_id"],))
        cur.execute(
            "INSERT INTO PASSWORD_RESET_CODE(user_id, code_hash, expires_at) VALUES (%s, %s, %s)",
            (user["user_id"], generate_password_hash(code), expires_at),
        )
    return True, None, 200


def _confirm_password_reset(email, code, new_password):
    if len(new_password or "") < 6:
        return False, "New password must be at least 6 characters.", 400
    user = q("SELECT user_id FROM USERS WHERE LOWER(email) = LOWER(%s)", (email,), one=True)
    if not user:
        return False, "No account is attached to that email address.", 404
    rec = q(
        """SELECT code_id, code_hash, expires_at
           FROM PASSWORD_RESET_CODE
           WHERE user_id = %s AND used_at IS NULL
           ORDER BY created_at DESC LIMIT 1""",
        (user["user_id"],),
        one=True,
    )
    if not rec:
        return False, "No active reset code found. Request a new code.", 400
    exp = rec["expires_at"]
    if exp.tzinfo is None:
        exp = exp.replace(tzinfo=timezone.utc)
    if datetime.now(timezone.utc) > exp:
        return False, "That verification code has expired. Request a new code.", 400
    if not check_password_hash(rec["code_hash"], (code or "").strip()):
        return False, "Invalid verification code.", 400
    with tx() as cur:
        cur.execute("UPDATE PASSWORD_RESET_CODE SET used_at = CURRENT_TIMESTAMP WHERE code_id = %s", (rec["code_id"],))
        cur.execute("UPDATE USERS SET password_hash = %s WHERE user_id = %s", (generate_password_hash(new_password), user["user_id"]))
    return True, None, 200


@app.route("/forgot-password", methods=["GET", "POST"])
def forgot_password():
    if g.user:
        return redirect(url_for("dashboard"))
    email = ((request.form.get("email") if request.method == "POST" else request.args.get("email")) or "").strip()
    if request.method == "POST":
        ok_req, err_msg, _ = _issue_password_reset_code(email)
        if not ok_req:
            flash(err_msg, "error")
            return render_template("forgot_password.html", email=email)
        flash("Verification code sent to your email! Check your inbox (and spam folder).", "ok")
        return redirect(url_for("reset_password", email=email))
    return render_template("forgot_password.html", email=email)


@app.route("/reset-password", methods=["GET", "POST"])
def reset_password():
    if g.user:
        return redirect(url_for("dashboard"))
    email = ((request.form.get("email") if request.method == "POST" else request.args.get("email")) or "").strip()
    if request.method == "POST":
        code = (request.form.get("code") or "").strip()
        new_pw = request.form.get("new_password") or ""
        confirm_pw = request.form.get("confirm_password") or ""
        if new_pw != confirm_pw:
            flash("Passwords do not match.", "error")
            return render_template("reset_password.html", email=email)
        ok_res, err_msg, _ = _confirm_password_reset(email, code, new_pw)
        if not ok_res:
            flash(err_msg, "error")
            return render_template("reset_password.html", email=email)
        flash("Password reset! You can now log in with your new password.", "ok")
        return redirect(url_for("login", email=email))
    return render_template("reset_password.html", email=email)


@app.post("/api/agent/password-reset/request")
def api_agent_password_reset_request():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    d = request.get_json(silent=True) or {}
    email = (d.get("email") or "").strip()
    if not email:
        return jsonify({"ok": False, "error": "Email is required."}), 400
    ok_req, err_msg, code = _issue_password_reset_code(email)
    if not ok_req:
        return jsonify({"ok": False, "error": err_msg}), code
    return jsonify({"ok": True, "message": "Verification code sent to your email."})


@app.post("/api/agent/password-reset/confirm")
def api_agent_password_reset_confirm():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    d = request.get_json(silent=True) or {}
    email = (d.get("email") or "").strip()
    code = (d.get("code") or "").strip()
    new_pw = d.get("new_password") or ""
    ok_res, err_msg, status_code = _confirm_password_reset(email, code, new_pw)
    if not ok_res:
        return jsonify({"ok": False, "error": err_msg}), status_code
    return jsonify({"ok": True, "message": "Password reset successfully."})


@app.route("/login", methods=["GET", "POST"])
def login():
    if g.user:
        return redirect(url_for("dashboard"))
    if request.method == "POST":
        email = (request.form.get("email") or "").strip()
        password = request.form.get("password") or ""
        user = q(
            "SELECT user_id, first_name, last_name, password_hash, COALESCE(is_banned, FALSE) AS is_banned FROM USERS WHERE LOWER(email) = LOWER(%s)",
            (email,),
            one=True,
        )
        if not user or not check_password_hash(user["password_hash"], password):
            flash("Invalid email or password.", "error")
            return render_template("login.html", email=email)
        if user.get("is_banned") and not _is_protected_owner(user):
            flash("This account has been banned by an owner.", "error")
            return render_template("login.html", email=email)
        _record_login(user["user_id"])
        flash(f"Welcome back, {user['first_name']}.", "ok")
        nxt = request.form.get("next") or request.args.get("next") or ""
        if nxt.startswith("/") and not nxt.startswith("//"):
            return redirect(nxt)
        return redirect(url_for("dashboard"))
    return render_template("login.html", email="")


@app.route("/register", methods=["GET", "POST"])
def register():
    if g.user:
        return redirect(url_for("dashboard"))
    if request.method == "POST":
        fm = request.form
        first = (fm.get("first_name") or "").strip()
        last = (fm.get("last_name") or "").strip()
        email = (fm.get("email") or "").strip()
        password = fm.get("password") or ""
        confirm = fm.get("confirm_password") or ""
        if not first or not last or not email:
            flash("First name, last name, and email are required.", "error")
            return render_template("register.html", first_name=first, last_name=last, email=email)
        if len(password) < 6:
            flash("Password must be at least 6 characters.", "error")
            return render_template("register.html", first_name=first, last_name=last, email=email)
        if password != confirm:
            flash("Passwords do not match.", "error")
            return render_template("register.html", first_name=first, last_name=last, email=email)
        try:
            new_uid = ex(
                """INSERT INTO USERS(first_name, last_name, email, password_hash)
                   VALUES (%s, %s, %s, %s) RETURNING user_id""",
                (first, last, email, generate_password_hash(password)),
            )
            _record_login(new_uid)
            flash(f"Account created. Welcome, {first}!", "ok")
            return redirect(url_for("dashboard"))
        except psycopg.errors.UniqueViolation:
            flash("An account with that email already exists.", "error")
        except DBError as e:
            db_error(e)
        return render_template("register.html", first_name=first, last_name=last, email=email)
    return render_template("register.html", first_name="", last_name="", email="")


@app.post("/logout")
def logout():
    cur_uid = session.pop("user_id", None)
    login_id = session.pop("login_id", None)
    if cur_uid:
        if login_id:
            ex(
                "UPDATE USER_LOGIN SET is_active = FALSE, logged_out_at = CURRENT_TIMESTAMP WHERE login_id = %s",
                (login_id,),
            )
        else:
            ex(
                "UPDATE USER_LOGIN SET is_active = FALSE, logged_out_at = CURRENT_TIMESTAMP WHERE user_id = %s AND is_active = TRUE",
                (cur_uid,),
            )
    if cur_uid and monitor_service.get_active_user_id(g.users) == cur_uid:
        monitor_service.set_active_user_id(None)
    flash("Logged out.", "ok")
    return redirect(url_for("login"))


def uid():
    return g.user["user_id"] if g.user else None


def _is_mobile_browser_request():
    if (request.headers.get("Sec-CH-UA-Mobile") or "").strip() == "?1":
        return True
    ua = request.headers.get("User-Agent") or ""
    if re.search(r"Android|webOS|iPhone|iPad|iPod|BlackBerry|IEMobile|Opera Mini", ua, re.I):
        return True
    if re.search(r"\bMobile\b", ua, re.I) and not re.search(r"Windows NT|CrOS", ua, re.I):
        return True
    return False


@app.context_processor
def inject():
    return dict(STATUSES=STATUSES, PRESETS=PRESETS, RESOLUTIONS=RESOLUTIONS,
                PLATFORM_TYPES=PLATFORM_TYPES, FORMATS=FORMATS,
                is_mobile_browser=_is_mobile_browser_request())


@app.errorhandler(psycopg.OperationalError)
def db_down(e):
    return render_template("db_down.html", err=str(e)), 503


@app.get("/welcome")
def welcome():
    return render_template("welcome.html")


# ---------------------------------------------------------------- F7 dashboard
@app.get("/")
def dashboard():
    if not g.user:
        return render_template("welcome.html")
    totals = q("""
        SELECT COUNT(*) AS total_entries,
               COUNT(*) FILTER (WHERE e.status = 'Completed') AS completed,
               COALESCE(100.0 * COUNT(*) FILTER (WHERE e.status = 'Completed') / NULLIF(COUNT(*), 0), 0) AS completion_rate,
               AVG(e.rating) AS avg_rating,
               COALESCE(SUM(pr.hours_played), 0) AS total_hours,
               COALESCE(MAX(pr.hours_played), 0) AS longest_played,
               COUNT(*) FILTER (WHERE e.status = 'Backlog') AS backlog,
               COUNT(*) FILTER (WHERE e.status = 'Playing') AS playing,
               COUNT(*) FILTER (WHERE e.status = 'Dropped') AS dropped
        FROM USER_LIB_ENTRY e JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
        WHERE e.user_id = %s""", (uid(),), one=True)
    genres = q("""
        SELECT gen.name, COUNT(*) AS games, COALESCE(SUM(pr.hours_played), 0) AS hours
        FROM USER_LIB_ENTRY e JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
             JOIN GAME_GENRE gg ON gg.game_id = e.game_id AND gg.is_primary = TRUE
             JOIN GENRE gen ON gen.genre_id = gg.genre_id
        WHERE e.user_id = %s GROUP BY gen.genre_id, gen.name ORDER BY hours DESC, games DESC""", (uid(),))
    recent = q("""
        SELECT g.title, s.session_num, s.start_time, s.avg_fps, r.rig_name,
               (EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60)::int AS minutes
        FROM PLAY_SESSION s JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
             JOIN GAME g ON g.game_id = e.game_id JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
        WHERE e.user_id = %s ORDER BY s.start_time DESC LIMIT 6""", (uid(),))
    top = q("""
        SELECT g.title, pr.hours_played, pr.completion_pct, e.status
        FROM LIB_ENTRY_PROGRESS pr JOIN USER_LIB_ENTRY e ON e.entry_id = pr.entry_id
             JOIN GAME g ON g.game_id = e.game_id
        WHERE e.user_id = %s AND pr.hours_played > 0 ORDER BY pr.hours_played DESC LIMIT 5""", (uid(),))
    max_hours = max([float(x["hours"]) for x in genres] or [1]) or 1
    return render_template("dashboard.html", totals=totals, genres=genres, recent=recent,
                           top=top, max_hours=max_hours)


# ---------------------------------------------------------------- F3 + F5 library
@app.get("/library")
def library():
    f = {k: request.args.get(k, "") for k in ("genre", "platform", "max_hours", "status", "title")}
    sql = """
        SELECT e.entry_id, g.game_id, g.title, g.game_type, p.name AS platform, p.platform_type,
               e.storefront, e.ownership_fmt, gen.name AS genre, g.est_hours,
               pr.hours_played, pr.completion_pct, e.status, e.rating
        FROM USER_LIB_ENTRY e
             JOIN GAME g ON g.game_id = e.game_id
             JOIN PLATFORM p ON p.platform_id = e.platform_id
             LEFT JOIN GAME_GENRE gg ON gg.game_id = g.game_id AND gg.is_primary = TRUE
             LEFT JOIN GENRE gen ON gen.genre_id = gg.genre_id
             JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
        WHERE e.user_id = %s"""
    args = [uid()]
    if f["genre"]:  # any genre of the game, not just primary (F5)
        sql += """ AND EXISTS (SELECT 1 FROM GAME_GENRE x JOIN GENRE y ON y.genre_id = x.genre_id
                              WHERE x.game_id = g.game_id AND y.name = %s)"""
        args.append(f["genre"])
    if f["platform"]:
        sql += " AND p.name = %s"; args.append(f["platform"])
    if f["max_hours"]:
        sql += " AND g.est_hours <= %s"; args.append(f["max_hours"])
    if f["status"] == "Unfinished":
        sql += " AND e.status IN ('Backlog','Playing')"
    elif f["status"]:
        sql += " AND e.status = %s"; args.append(f["status"])
    if f["title"]:
        sql += " AND g.title ILIKE %s"; args.append(f"%{f['title']}%")
    sql += " ORDER BY array_position(ARRAY['Playing','Backlog','Completed','Dropped']::varchar[], e.status), g.est_hours"
    rows = q(sql, args) if g.user else []
    return render_template("library.html", rows=rows, f=f,
                           genres=q("SELECT name FROM GENRE ORDER BY name"),
                           platforms=q("SELECT platform_id, name, platform_type FROM PLATFORM ORDER BY name"),
                           games=q("SELECT game_id, title, game_type FROM GAME ORDER BY title"))


@app.post("/library/add")
def library_add():
    fm = request.form
    game_id = fm.get("game_id", type=int)
    platform_id = fm.get("platform_id", type=int)
    ownership_fmt = (fm.get("ownership_fmt") or "").strip()
    storefront = (fm.get("storefront") or "").strip()
    if not game_id or not platform_id or not ownership_fmt or not storefront:
        flash("Game, platform, ownership format, and storefront are required.", "error")
        return redirect(url_for("library"))
    try:
        ex("""INSERT INTO USER_LIB_ENTRY(user_id, game_id, platform_id, ownership_fmt, storefront, status)
              VALUES (%s, %s, %s, %s, %s, 'Backlog')""",
           (uid(), game_id, platform_id, ownership_fmt, storefront))
        flash("Added to your library.", "ok")
    except psycopg.errors.UniqueViolation:
        flash("You already own this game on that platform and storefront.", "error")
    except DBError as e:
        db_error(e)
    return redirect(url_for("library"))


@app.post("/library/<int:entry_id>/edit")
def library_edit(entry_id):
    try:
        ex("UPDATE USER_LIB_ENTRY SET status = %s, rating = %s WHERE entry_id = %s AND user_id = %s",
           (request.form["status"], none_if_blank(request.form.get("rating")), entry_id, uid()))
        flash("Entry updated.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(request.referrer or url_for("library"))


@app.post("/library/<int:entry_id>/delete")
def library_delete(entry_id):
    ex("DELETE FROM USER_LIB_ENTRY WHERE entry_id = %s AND user_id = %s", (entry_id, uid()))
    flash("Removed from library (its play sessions were deleted too).", "ok")
    return redirect(url_for("library"))


@app.get("/library/<int:entry_id>")
def entry_detail(entry_id):
    entry = q("""
        SELECT e.*, g.title, g.est_hours, g.release_year, p.name AS platform, p.platform_type,
               d.name AS developer, pr.hours_played, pr.completion_pct
        FROM USER_LIB_ENTRY e JOIN GAME g ON g.game_id = e.game_id
             JOIN PLATFORM p ON p.platform_id = e.platform_id
             JOIN DEVELOPER d ON d.dev_id = g.dev_id
             JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
        WHERE e.entry_id = %s AND e.user_id = %s""", (entry_id, uid()), one=True)
    if not entry:
        flash("Library entry not found.", "error")
        return redirect(url_for("library"))
    sessions = q("""
        SELECT s.*, r.rig_name, (EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60)::int AS minutes
        FROM PLAY_SESSION s JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
        WHERE s.entry_id = %s ORDER BY s.session_num DESC""", (entry_id,))
    in_stats = q("""
        SELECT gs.*, g.title AS game_title, e.storefront, p.name AS platform
        FROM GAME_STAT gs
        JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
        JOIN GAME g ON g.game_id = e.game_id
        JOIN PLATFORM p ON p.platform_id = e.platform_id
        WHERE gs.entry_id = %s AND gs.session_num IS NULL
        ORDER BY gs.category, gs.captured_at DESC, gs.stat_label""", (entry_id,))
    peers = q("""
        SELECT sp.*, u.first_name, u.last_name
        FROM SESSION_PEER sp
        LEFT JOIN USERS u ON u.user_id = sp.matched_user_id
        WHERE sp.entry_id = %s AND sp.session_num IS NULL
        ORDER BY sp.last_seen DESC""", (entry_id,))
    organized = monitor_service.organize_stats_by_game(in_stats, peers, [entry])
    watchers = q("""
        SELECT * FROM STAT_WATCHER
        WHERE user_id = %s AND (entry_id = %s OR LOWER(game_title) = LOWER(%s))
        ORDER BY created_at DESC""", (uid(), entry_id, entry["title"]))
    identities = q("SELECT * FROM PLAYER_IDENTITY WHERE user_id = %s ORDER BY platform_name, player_name", (uid(),))
    return render_template("entry.html", e=entry, sessions=sessions, in_stats=in_stats,
                           organized_game=organized[0] if organized else None,
                           peers=peers, watchers=watchers, identities=identities)


# ---------------------------------------------------------------- F4 session logging
def pc_entries():
    return q("""
        SELECT e.entry_id, g.title, p.name AS platform, e.storefront
        FROM USER_LIB_ENTRY e JOIN GAME g ON g.game_id = e.game_id
             JOIN PLATFORM p ON p.platform_id = e.platform_id
        WHERE e.user_id = %s AND p.platform_type = 'PC' ORDER BY g.title""", (uid(),))


@app.get("/sessions/new")
def session_new():
    rigs = q("SELECT rig_id, rig_name FROM RIG_PROFILE WHERE user_id = %s ORDER BY rig_name", (uid(),))
    last = q("""SELECT s.driver_version, s.game_version, s.graphics_preset, s.rig_id
                FROM PLAY_SESSION s JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
                WHERE e.user_id = %s ORDER BY s.start_time DESC LIMIT 1""", (uid(),), one=True)
    return render_template("session_new.html", entries=pc_entries(), rigs=rigs, last=last or {},
                           pre_entry=request.args.get("entry_id", type=int))


@app.post("/sessions/new")
def session_create():
    fm = request.form
    entry_id = fm.get("entry_id", type=int)
    rig_id = fm.get("rig_id", type=int)
    if not entry_id or not rig_id:
        flash("Pick a valid PC game entry and rig first.", "error")
        return redirect(url_for("session_new"))
    try:
        start = datetime.fromisoformat(fm.get("start_time") or "")
        end = datetime.fromisoformat(fm.get("end_time") or "")
    except ValueError:
        flash("Please enter valid start and end times.", "error")
        return redirect(url_for("session_new"))
    if end <= start:
        flash("End time must be after start time.", "error")
        return redirect(url_for("session_new", entry_id=entry_id))
    # C1 + C2: rig belongs to entry owner, entry is on a PC platform
    ok = q("""SELECT 1 FROM USER_LIB_ENTRY e JOIN PLATFORM p ON p.platform_id = e.platform_id
              JOIN RIG_PROFILE r ON r.user_id = e.user_id
              WHERE e.entry_id = %s AND r.rig_id = %s AND p.platform_type = 'PC' AND e.user_id = %s""",
           (entry_id, rig_id, uid()), one=True)
    if not ok:
        flash("Sessions can only be logged for your own PC games on your own rigs.", "error")
        return redirect(url_for("session_new"))
    try:
        with tx() as cur:
            # session_num is assigned by trigger trg_session_bi (C4), which also checks C1/C2
            cur.execute("""INSERT INTO PLAY_SESSION(entry_id, rig_id, start_time, end_time,
                               avg_fps, avg_cpu, avg_gpu, peak_vram, driver_version, game_version, graphics_preset)
                           VALUES (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s) RETURNING session_num""",
                        (entry_id, rig_id, start, end, fm["avg_fps"], fm["avg_cpu"],
                         fm["avg_gpu"], fm["peak_vram"], fm["driver_version"].strip(),
                         fm["game_version"].strip(), fm["graphics_preset"]))
            n = cur.fetchone()["session_num"]
        hrs = q("SELECT hours_played FROM LIB_ENTRY_PROGRESS WHERE entry_id = %s", (entry_id,), one=True)
        mins = int((end - start).total_seconds() // 60)
        flash(f"Session #{n} saved ({mins} min). Total played is now {float(hrs['hours_played']):.1f} h.", "ok")
        return redirect(url_for("entry_detail", entry_id=entry_id))
    except DBError as e:
        db_error(e)
        return redirect(url_for("session_new", entry_id=entry_id))


@app.post("/sessions/<int:entry_id>/<int:num>/delete")
def session_delete(entry_id, num):
    ex("""DELETE FROM PLAY_SESSION s USING USER_LIB_ENTRY e
          WHERE e.entry_id = s.entry_id AND s.entry_id = %s AND s.session_num = %s AND e.user_id = %s""",
       (entry_id, num, uid()))
    flash(f"Session #{num} deleted.", "ok")
    return redirect(url_for("entry_detail", entry_id=entry_id))


# ---------------------------------------------------------------- F6 performance
@app.get("/performance")
def performance():
    if not (g.user.get("has_founder_pass") or g.user.get("is_admin")):
        return render_template("performance.html", rigs=[], rig_id=None, rows=[], margin=10,
                               entries=[], entry_id=None, regression=[], version_col="driver_version",
                               max_fps=1.0, founder_locked=True)
    rigs = q("SELECT rig_id, rig_name, cpu_model, gpu_model FROM RIG_PROFILE WHERE user_id = %s ORDER BY rig_name", (uid(),))
    rig_id = request.args.get("rig_id", type=int) or (rigs[0]["rig_id"] if rigs else None)
    margin = request.args.get("margin", 10, type=float)
    version_col = "game_version" if request.args.get("by") == "game_version" else "driver_version"
    rows, entries, regression, entry_id = [], [], [], None
    if rig_id:
        rows = q("""
            SELECT g.title, COUNT(*) AS sessions, AVG(s.avg_cpu) AS cpu, AVG(s.avg_gpu) AS gpu,
                   AVG(s.avg_fps) AS fps, MAX(s.peak_vram) AS max_vram
            FROM PLAY_SESSION s JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
                 JOIN GAME g ON g.game_id = e.game_id
            WHERE e.user_id = %s AND s.rig_id = %s
            GROUP BY g.game_id, g.title ORDER BY gpu DESC""", (uid(), rig_id))
        for r in rows:
            cpu, gpu = float(r["cpu"]), float(r["gpu"])
            r["verdict"] = "GPU-bound" if gpu >= cpu + margin else "CPU-bound" if cpu >= gpu + margin else "Balanced"
        entries = q("""SELECT DISTINCT e.entry_id, g.title FROM PLAY_SESSION s
                       JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id JOIN GAME g ON g.game_id = e.game_id
                       WHERE e.user_id = %s AND s.rig_id = %s ORDER BY g.title""", (uid(), rig_id))
        entry_id = request.args.get("entry_id", type=int) or (entries[0]["entry_id"] if entries else None)
        if entry_id:
            # version_col is whitelisted above, never user text
            regression = q(f"""
                SELECT {version_col} AS version, COUNT(*) AS sessions, AVG(avg_fps) AS fps,
                       MIN(avg_fps) AS worst, MIN(start_time) AS first_seen
                FROM PLAY_SESSION WHERE entry_id = %s AND rig_id = %s
                GROUP BY {version_col} ORDER BY first_seen""", (entry_id, rig_id))
            prev = None
            for r in regression:
                fps_val = float(r["fps"] or 0)
                r["change"] = None if (prev is None or prev <= 0) else 100 * (fps_val - prev) / prev
                r["flag"] = r["change"] is not None and r["change"] <= -5
                prev = fps_val
    max_fps = max([float(r["fps"] or 0) for r in regression] + [1.0])
    return render_template("performance.html", rigs=rigs, rig_id=rig_id, rows=rows, margin=margin,
                           entries=entries, entry_id=entry_id, regression=regression,
                           version_col=version_col, max_fps=max_fps)


# ---------------------------------------------------------------- F1 catalog
def game_lookups():
    return dict(devs=q("SELECT dev_id, name FROM DEVELOPER ORDER BY name"),
                genres=q("SELECT genre_id, name FROM GENRE ORDER BY name"),
                bases=q("SELECT g.game_id, g.title FROM GAME g JOIN BASE_GAME b ON b.game_id = g.game_id ORDER BY g.title"))


@app.get("/catalog")
def catalog():
    tab = request.args.get("tab", "games")
    if tab not in ("games", "developers", "genres", "platforms"):
        tab = "games"
    search = request.args.get("q", "")
    data = {}
    if tab == "games":
        data["rows"] = q("""
            SELECT g.game_id, g.title, g.release_year, g.est_hours, g.game_type, d.name AS developer,
                   b.metacritic, x.expansion_type, bg.title AS base_title,
                   STRING_AGG(gen.name, ', ' ORDER BY gg.is_primary DESC, gen.name) AS genres,
                   (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.game_id = g.game_id) AS owners
            FROM GAME g JOIN DEVELOPER d ON d.dev_id = g.dev_id
                 LEFT JOIN BASE_GAME b ON b.game_id = g.game_id
                 LEFT JOIN DLC_EXPANSION x ON x.game_id = g.game_id
                 LEFT JOIN GAME bg ON bg.game_id = x.base_game_id
                 LEFT JOIN GAME_GENRE gg ON gg.game_id = g.game_id
                 LEFT JOIN GENRE gen ON gen.genre_id = gg.genre_id
            WHERE g.title ILIKE %s OR d.name ILIKE %s
            GROUP BY g.game_id, d.name, b.metacritic, x.expansion_type, bg.title ORDER BY g.title""", (f"%{search}%", f"%{search}%"))
        data.update(game_lookups())
    elif tab == "developers":
        data["rows"] = q("""SELECT d.*, COUNT(g.game_id) AS games FROM DEVELOPER d
                            LEFT JOIN GAME g ON g.dev_id = d.dev_id WHERE d.name ILIKE %s
                            GROUP BY d.dev_id ORDER BY d.name""", (f"%{search}%",))
    elif tab == "genres":
        data["rows"] = q("""SELECT gen.*, COUNT(gg.game_id) AS games FROM GENRE gen
                            LEFT JOIN GAME_GENRE gg ON gg.genre_id = gen.genre_id WHERE gen.name ILIKE %s
                            GROUP BY gen.genre_id ORDER BY gen.name""", (f"%{search}%",))
    elif tab == "platforms":
        data["rows"] = q("""SELECT p.*, COUNT(e.entry_id) AS entries FROM PLATFORM p
                            LEFT JOIN USER_LIB_ENTRY e ON e.platform_id = p.platform_id WHERE p.name ILIKE %s
                            GROUP BY p.platform_id ORDER BY p.name""", (f"%{search}%",))
    return render_template("catalog.html", tab=tab, search=search, **data)


def save_genres(cur, game_id, genre_ids, primary):
    """Sync GAME_GENRE with the form while respecting the C3 triggers:
    add new genres as non-primary, switch primary via set_primary_genre(),
    then drop genres that were unticked (never the primary)."""
    genre_ids = [int(x) for x in genre_ids]
    primary = int(primary)
    cur.execute("SELECT genre_id, is_primary FROM GAME_GENRE WHERE game_id = %s", (game_id,))
    current = {r["genre_id"]: r["is_primary"] for r in cur.fetchall()}
    if not current:  # new game: primary first, then the rest
        cur.execute("INSERT INTO GAME_GENRE(game_id, genre_id, is_primary) VALUES (%s, %s, TRUE)", (game_id, primary))
        current = {primary: 1}
    for gid in genre_ids:
        if gid not in current:
            cur.execute("INSERT INTO GAME_GENRE(game_id, genre_id, is_primary) VALUES (%s, %s, FALSE)", (game_id, gid))
    if not current.get(primary):
        # Same two steps as the schema's set_primary_genre() procedure, done inline because
        # that procedure opens its own transaction, which would commit ours early.
        cur.execute("UPDATE GAME_GENRE SET is_primary = FALSE WHERE game_id = %s AND is_primary", (game_id,))
        cur.execute("UPDATE GAME_GENRE SET is_primary = TRUE WHERE game_id = %s AND genre_id = %s", (game_id, primary))
    for gid in current:
        if gid not in genre_ids:
            cur.execute("DELETE FROM GAME_GENRE WHERE game_id = %s AND genre_id = %s", (game_id, gid))


@app.route("/catalog/game/new", methods=["GET", "POST"])
@app.route("/catalog/game/<int:game_id>", methods=["GET", "POST"])
def game_form(game_id=None):
    if request.method == "POST":
        fm = request.form
        genre_ids = fm.getlist("genre_ids")
        primary = fm.get("primary_genre")
        if not genre_ids or primary not in genre_ids:  # C3
            flash("Pick at least one genre and mark one of them as primary.", "error")
            return redirect(request.url)
        try:
            raw_title = monitor_service.clean_game_title(fm["title"])[:150]
            if not raw_title:
                flash("Title is required.", "error")
                return redirect(request.url)
            with tx() as cur:
                if game_id is None:  # add_game
                    kind = fm["game_type"]
                    cur.execute("""INSERT INTO GAME(title, release_year, est_hours, dev_id, game_type)
                                   VALUES (%s, %s, %s, %s, %s) RETURNING game_id""",
                                (raw_title, fm["release_year"], fm["est_hours"], fm["dev_id"], kind))
                    gid = cur.fetchone()["game_id"]
                    if kind == "BASE":
                        cur.execute("INSERT INTO BASE_GAME(game_id, metacritic) VALUES (%s, %s)",
                                    (gid, none_if_blank(fm.get("metacritic"))))
                    else:
                        cur.execute("""INSERT INTO DLC_EXPANSION(game_id, expansion_type, base_game_id)
                                       VALUES (%s, %s, %s)""",
                                    (gid, fm["expansion_type"].strip(), fm["base_game_id"]))
                else:  # update_game
                    gid = game_id
                    cur.execute("""UPDATE GAME SET title = %s, release_year = %s, est_hours = %s, dev_id = %s
                                   WHERE game_id = %s""",
                                (raw_title, fm["release_year"], fm["est_hours"], fm["dev_id"], gid))
                    cur.execute("UPDATE BASE_GAME SET metacritic = %s WHERE game_id = %s",
                                (none_if_blank(fm.get("metacritic")), gid))
                    if fm.get("expansion_type"):
                        cur.execute("UPDATE DLC_EXPANSION SET expansion_type = %s, base_game_id = %s WHERE game_id = %s",
                                    (fm["expansion_type"].strip(), fm["base_game_id"], gid))
                save_genres(cur, gid, genre_ids, primary)
            flash("Game saved.", "ok")
            return redirect(url_for("catalog", tab="games"))
        except DBError as e:
            db_error(e)
            return redirect(request.url)
    game, chosen, primary = None, [], None
    if game_id:
        game = q("""SELECT g.*, b.metacritic, x.expansion_type, x.base_game_id FROM GAME g
                    LEFT JOIN BASE_GAME b ON b.game_id = g.game_id
                    LEFT JOIN DLC_EXPANSION x ON x.game_id = g.game_id WHERE g.game_id = %s""", (game_id,), one=True)
        gg = q("SELECT genre_id, is_primary FROM GAME_GENRE WHERE game_id = %s", (game_id,))
        chosen = [r["genre_id"] for r in gg]
        primary = next((r["genre_id"] for r in gg if r["is_primary"]), None)
    return render_template("game_form.html", game=game, chosen=chosen, primary=primary, **game_lookups())


@app.post("/catalog/game/<int:game_id>/delete")
def game_delete(game_id):
    # C5: reject while any library entry references the game or one of its DLCs
    if q("""SELECT 1 FROM USER_LIB_ENTRY WHERE game_id = %s
            OR game_id IN (SELECT game_id FROM DLC_EXPANSION WHERE base_game_id = %s) LIMIT 1""",
         (game_id, game_id), one=True):
        flash("This game (or one of its DLCs) is in someone's library, so it can't be deleted.", "error")
    else:
        try:
            # cascades to BASE_GAME/DLC_EXPANSION and GAME_GENRE; schema triggers also remove the DLCs' GAME rows
            ex("DELETE FROM GAME WHERE game_id = %s", (game_id,))
            flash("Game deleted.", "ok")
        except DBError as e:
            db_error(e)
    return redirect(url_for("catalog", tab="games"))


# Developers, genres, platforms share one generic handler.
SIMPLE = {
    "developers": ("DEVELOPER", "dev_id", ["name", "country"]),
    "genres": ("GENRE", "genre_id", ["name"]),
    "platforms": ("PLATFORM", "platform_id", ["name", "platform_type"]),
}


@app.post("/catalog/<tab>/save")
def simple_save(tab):
    if tab not in SIMPLE:
        abort(404)
    table, pk, cols = SIMPLE[tab]
    vals = [none_if_blank(request.form.get(c, "").strip()) for c in cols]
    rid = request.form.get("id")
    try:
        if rid:
            ex(f"UPDATE {table} SET {', '.join(c + ' = %s' for c in cols)} WHERE {pk} = %s", vals + [rid])
        else:
            ex(f"INSERT INTO {table}({', '.join(cols)}) VALUES ({', '.join(['%s'] * len(cols))})", vals)
        flash("Saved.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("catalog", tab=tab))


@app.post("/catalog/<tab>/<int:rid>/delete")
def simple_delete(tab, rid):
    if tab not in SIMPLE:
        abort(404)
    table, pk, _ = SIMPLE[tab]
    try:
        ex(f"DELETE FROM {table} WHERE {pk} = %s", (rid,))
        flash("Deleted.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("catalog", tab=tab))


# ---------------------------------------------------------------- F2 account + rigs
@app.get("/accounts")
def accounts():
    stats = q(
        """SELECT COUNT(DISTINCT e.entry_id) AS entries, COUNT(DISTINCT r.rig_id) AS rigs
           FROM USERS u
                LEFT JOIN USER_LIB_ENTRY e ON e.user_id = u.user_id
                LEFT JOIN RIG_PROFILE r ON r.user_id = u.user_id
           WHERE u.user_id = %s""",
        (uid(),),
        one=True,
    )
    rigs = q(
        """SELECT r.*, STRING_AGG(s.resolution, ',' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res,
                  (SELECT COUNT(*) FROM PLAY_SESSION p WHERE p.rig_id = r.rig_id) AS sessions
           FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
           WHERE r.user_id = %s GROUP BY r.rig_id ORDER BY r.rig_name""",
        (uid(),),
    )
    logins = q(
        """SELECT login_id, logged_in_at, logged_out_at, is_active, rig_name
           FROM USER_LOGIN WHERE user_id = %s ORDER BY logged_in_at DESC LIMIT 10""",
        (uid(),),
    )
    identities = q(
        """SELECT identity_id, platform_name, player_name, external_id, source, updated_at
           FROM PLAYER_IDENTITY WHERE user_id = %s ORDER BY platform_name, player_name""",
        (uid(),),
    )
    storage_info = monitor_service.get_db_storage_info(q)
    storage_info["public_url"] = monitor_service.read_state().get("public_url")
    return render_template("accounts.html", stats=stats, rigs=rigs, logins=logins,
                           identities=identities, storage_info=storage_info)


@app.post("/accounts/identity/save")
def account_identity_save():
    fm = request.form
    plat = (fm.get("platform_name") or "").strip()[:50]
    pname = (fm.get("player_name") or "").strip()[:100]
    ext_id = (fm.get("external_id") or "").strip()[:100] or None
    if not plat or not pname:
        flash("Platform and player name are required.", "error")
        return redirect(request.referrer or url_for("accounts"))
    try:
        monitor_service.sync_player_identities(tx, uid(), [{
            "platform_name": plat,
            "player_name": pname,
            "external_id": ext_id,
            "source": "manual",
        }])
        flash(f"Saved player name '{pname}' for {plat}.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(request.referrer or url_for("accounts"))


@app.post("/accounts/identity/<int:identity_id>/delete")
def account_identity_delete(identity_id):
    with tx() as cur:
        cur.execute("DELETE FROM PLAYER_IDENTITY WHERE identity_id = %s AND user_id = %s", (identity_id, uid()))
    flash("Player name removed.", "ok")
    return redirect(request.referrer or url_for("accounts"))


@app.post("/accounts/user/save")
def user_save():
    fm = request.form
    first = (fm.get("first_name") or "").strip()
    last = (fm.get("last_name") or "").strip()
    email = (fm.get("email") or "").strip()
    if not first or not last or not email:
        flash("First name, last name, and email are required.", "error")
        return redirect(url_for("accounts"))
    try:
        ex(
            "UPDATE USERS SET first_name = %s, last_name = %s, email = %s WHERE user_id = %s",
            (first, last, email, uid()),
        )
        flash("Profile updated.", "ok")
    except psycopg.errors.UniqueViolation:
        flash("That email is already registered.", "error")
    except DBError as e:
        db_error(e)
    return redirect(url_for("accounts"))


@app.post("/accounts/password")
def user_password():
    fm = request.form
    cur_pw = fm.get("current_password") or ""
    new_pw = fm.get("new_password") or ""
    confirm = fm.get("confirm_password") or ""
    row = q("SELECT password_hash FROM USERS WHERE user_id = %s", (uid(),), one=True)
    if not row or not check_password_hash(row["password_hash"], cur_pw):
        flash("Current password is incorrect.", "error")
        return redirect(url_for("accounts"))
    if len(new_pw) < 6:
        flash("New password must be at least 6 characters.", "error")
        return redirect(url_for("accounts"))
    if new_pw != confirm:
        flash("New passwords do not match.", "error")
        return redirect(url_for("accounts"))
    ex("UPDATE USERS SET password_hash = %s WHERE user_id = %s", (generate_password_hash(new_pw), uid()))
    flash("Password updated.", "ok")
    return redirect(url_for("accounts"))


@app.post("/accounts/delete")
def user_delete():
    deleted_uid = uid()
    try:
        with tx() as cur:
            # sessions reference rigs with RESTRICT, so clear the user's library (and its sessions) first
            cur.execute("DELETE FROM USER_LIB_ENTRY WHERE user_id = %s", (deleted_uid,))
            cur.execute("DELETE FROM USERS WHERE user_id = %s", (deleted_uid,))
        session.pop("user_id", None)
        session.pop("login_id", None)
        monitor_service.delete_user_state(deleted_uid)
        if monitor_service.get_active_user_id(g.users) == deleted_uid:
            monitor_service.set_active_user_id(None)
        flash("Account and all of its data deleted.", "ok")
        return redirect(url_for("login"))
    except DBError as e:
        db_error(e)
        return redirect(url_for("accounts"))


@app.post("/accounts/rig/save")
def rig_save():
    fm = request.form
    if not fm.get("id") and not (g.user.get("has_founder_pass") or g.user.get("is_admin")):
        cnt = q("SELECT COUNT(*) AS c FROM RIG_PROFILE WHERE user_id = %s", (uid(),), one=True)["c"]
        if cnt >= 1:
            flash("Vault Basic (Free) supports 1 hardware rig. Unlock the Founder's Pass for unlimited PCs.", "error")
            return redirect(url_for("accounts"))
    res = [r for r in fm.getlist("resolutions") if r in RESOLUTIONS]
    try:
        with tx() as cur:
            if fm.get("id"):
                cur.execute("""UPDATE RIG_PROFILE SET rig_name = %s, cpu_model = %s, gpu_model = %s, ram_gb = %s
                               WHERE rig_id = %s AND user_id = %s""",
                            (fm["rig_name"].strip(), fm["cpu_model"].strip(), fm["gpu_model"].strip(),
                             fm["ram_gb"], fm["id"], uid()))
                rig_id = int(fm["id"])
                cur.execute("DELETE FROM RIG_SUPPORTED_RES WHERE rig_id = %s", (rig_id,))
            else:
                cur.execute("""INSERT INTO RIG_PROFILE(user_id, rig_name, cpu_model, gpu_model, ram_gb)
                               VALUES (%s, %s, %s, %s, %s) RETURNING rig_id""",
                            (uid(), fm["rig_name"].strip(), fm["cpu_model"].strip(), fm["gpu_model"].strip(), fm["ram_gb"]))
                rig_id = cur.fetchone()["rig_id"]
            for r in res:
                cur.execute("INSERT INTO RIG_SUPPORTED_RES(rig_id, resolution) VALUES (%s, %s)", (rig_id, r))
        flash("Rig saved.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("accounts"))


@app.post("/accounts/rig/<int:rig_id>/delete")
def rig_delete(rig_id):
    if q("SELECT 1 FROM PLAY_SESSION WHERE rig_id = %s LIMIT 1", (rig_id,), one=True):
        flash("This rig has logged sessions, so it can't be deleted.", "error")
    else:
        ex("DELETE FROM RIG_PROFILE WHERE rig_id = %s AND user_id = %s", (rig_id, uid()))
        flash("Rig deleted.", "ok")
    return redirect(url_for("accounts"))


# ---------------------------------------------------------------- Live Monitor & Agent API
def _agent_user_id():
    if getattr(g, "agent_user_id", None):
        return g.agent_user_id
    if g.user:
        return g.user["user_id"]
    uid_state = monitor_service.get_active_user_id(g.users)
    if uid_state:
        return uid_state
    row = q(
        "SELECT user_id FROM USER_LOGIN WHERE is_active = TRUE ORDER BY logged_in_at DESC LIMIT 1",
        one=True,
    )
    if row and any(u["user_id"] == row["user_id"] for u in g.users):
        monitor_service.set_active_user_id(row["user_id"])
        return row["user_id"]
    return None


def _preferred_server_url():
    host = (request.host or "").lower()
    root = request.url_root.rstrip("/")
    if host.startswith("127.0.0.1") or host.startswith("localhost"):
        return root
    pub = (monitor_service.read_state().get("public_url") or "").strip().rstrip("/")
    if pub:
        return pub
    if os.environ.get("VERCEL") and root.startswith("http://"):
        root = "https://" + root[len("http://"):]
    return root


def _build_windows_install_ps1(server_url, token, user_name):
    safe_url = server_url.replace("'", "''")
    safe_tok = token.replace("'", "''")
    safe_name = (user_name or "Player").replace("'", "''")
    return f"""# GameVault Self-Contained Windows Monitor & Desktop Companion Installer
$ErrorActionPreference = "Stop"
$ServerUrl = '{safe_url}'
$AgentKey  = '{safe_tok}'
$UserName  = '{safe_name}'
$InstallDir = Join-Path $env:LOCALAPPDATA "GameVault"
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

Write-Host "[GameVault] Stopping any older monitor instances..."
Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
    Where-Object {{ ($_.ProcessId -ne $PID) -and ($_.Name -match '^(powershell|pwsh)') -and $_.CommandLine -and ($_.CommandLine -match '-File\\s+.*windows_monitor\\.ps1') }} |
    ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}
Start-Sleep -Milliseconds 350

$scriptPath = Join-Path $InstallDir "windows_monitor.ps1"
Write-Host "[GameVault] Downloading live monitor & desktop companion from $ServerUrl..."
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Invoke-WebRequest -Uri "$ServerUrl/api/agent/script?token=$([uri]::EscapeDataString($AgentKey))" -OutFile $scriptPath -UseBasicParsing

$cfgObj = @{{
    server_url = $ServerUrl
    agent_key  = $AgentKey
    user_name  = $UserName
}}
$cfgPath = Join-Path $InstallDir "config.json"
$cfgObj | ConvertTo-Json | Set-Content -LiteralPath $cfgPath -Encoding UTF8

# Generate crisp indigo gamepad .ico locally via .NET GDI+
$icoPath = Join-Path $InstallDir "gamevault.ico"
try {{
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap(32, 32)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $bgBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 92, 124, 250))
    $g.FillEllipse($bgBrush, 1, 1, 30, 30)
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 2.2)
    $g.DrawRectangle($pen, 6, 10, 20, 12)
    $g.DrawLine($pen, 10, 16, 14, 16)
    $g.DrawLine($pen, 12, 14, 12, 18)
    $wBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillEllipse($wBrush, 18, 13, 3, 3)
    $g.FillEllipse($wBrush, 21, 16, 3, 3)
    $g.Dispose()
    $hIcon = $bmp.GetHicon()
    $ico = [System.Drawing.Icon]::FromHandle($hIcon)
    $fs = New-Object System.IO.FileStream($icoPath, [System.IO.FileMode]::Create)
    $ico.Save($fs)
    $fs.Close()
    $bmp.Dispose()
}} catch {{
    $icoPath = "$env:SystemRoot\\System32\\imageres.dll,109"
}}

$launchVbs = Join-Path $InstallDir "Launch-GameVault.vbs"
@"
Set ws = CreateObject("WScript.Shell")
ws.Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""$scriptPath"" -TrayOnly", 0, False
"@ | Set-Content -LiteralPath $launchVbs -Encoding ASCII

$openVbs = Join-Path $InstallDir "Open-GameVaultCompanion.vbs"
@"
Set ws = CreateObject("WScript.Shell")
ws.Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""$scriptPath"" -ShowUI", 0, False
"@ | Set-Content -LiteralPath $openVbs -Encoding ASCII

# Register automatic startup on Windows sign-in (works without admin!)
$taskName = "GameVaultLiveMonitor"
$taskRegistered = $false
try {{
    $action = New-ScheduledTaskAction -Execute "wscript.exe" -Argument ('//B "' + $launchVbs + '"')
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
    $taskRegistered = $true
}} catch {{}}

$runKey = "HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Run"
if ($taskRegistered) {{
    if (Test-Path $runKey) {{ Remove-ItemProperty -Path $runKey -Name $taskName -ErrorAction SilentlyContinue }}
}} else {{
    New-Item -Path $runKey -Force | Out-Null
    Set-ItemProperty -Path $runKey -Name $taskName -Value ('wscript.exe //B "' + $launchVbs + '"')
}}

# Create Desktop + Start Menu shortcuts to open Live Companion anytime without a browser
$wsh = New-Object -ComObject WScript.Shell
$shortcutTargets = @(
    (Join-Path ([Environment]::GetFolderPath("Desktop")) "GameVault Companion.lnk"),
    (Join-Path ([Environment]::GetFolderPath("Programs")) "GameVault Companion.lnk")
)
foreach ($lnkPath in $shortcutTargets) {{
    try {{
        $sc = $wsh.CreateShortcut($lnkPath)
        $sc.TargetPath = "wscript.exe"
        $sc.Arguments = '//B "' + $openVbs + '"'
        $sc.WorkingDirectory = $InstallDir
        $sc.Description = "GameVault Live Monitor & Desktop Companion ($UserName)"
        if (Test-Path $icoPath) {{ $sc.IconLocation = $icoPath }}
        $sc.Save()
    }} catch {{}}
}}

Write-Host "[GameVault] Starting background monitor & opening Desktop Companion..."
Start-Process "wscript.exe" -ArgumentList ('//B "' + $openVbs + '"')
Write-Host "[GameVault] Installed! Auto-starts silently at Windows sign-in and records even when the website is closed."
"""


def _detect_client_os():
    ua = request.headers.get("User-Agent") or ""
    if re.search(r"iPhone|iPad|iPod", ua, re.I) or (re.search(r"Macintosh", ua, re.I) and _is_mobile_browser_request()):
        return "ios"
    if re.search(r"Android", ua, re.I):
        return "android"
    if re.search(r"CrOS", ua, re.I):
        return "chromebook"
    if re.search(r"Macintosh|Mac OS X", ua, re.I) and not _is_mobile_browser_request():
        return "macos"
    if re.search(r"Windows", ua, re.I):
        return "windows"
    if re.search(r"Linux|X11", ua, re.I):
        return "linux"
    return "windows"


def _build_unix_install_sh(server_url, token, user_name, platform_hint="auto"):
    safe_url = server_url.replace("'", "")
    safe_tok = token.replace("'", "")
    safe_name = (user_name or "Player").replace("'", "")
    return f"""#!/usr/bin/env bash
set -e
SERVER_URL='{safe_url}'
AGENT_KEY='{safe_tok}'
USER_NAME='{safe_name}'
HINT='{platform_hint}'

UNAME_S="$(uname -s 2>/dev/null || echo Linux)"
if [ "$UNAME_S" = "Darwin" ]; then
  TARGET_OS="macos"
  INSTALL_DIR="$HOME/Library/Application Support/GameVault"
else
  if [ "$HINT" = "chromebook" ] || [ -f /dev/.cros_milestone ] || [ -n "${{SOMMELIER_VERSION:-}}" ]; then
    TARGET_OS="chromebook"
  else
    TARGET_OS="linux"
  fi
  INSTALL_DIR="${{XDG_DATA_HOME:-$HOME/.local/share}}/gamevault"
fi

echo "[GameVault] Detected platform: $TARGET_OS"
PY_BIN="$(command -v python3 || true)"
if [ -z "$PY_BIN" ]; then
  echo "[GameVault] Python 3 is required."
  if [ "$TARGET_OS" = "macos" ]; then
    echo "Run: xcode-select --install   (or: brew install python)"
  else
    echo "Run: sudo apt-get update && sudo apt-get install -y python3 python3-tk"
  fi
  exit 1
fi

mkdir -p "$INSTALL_DIR"
SCRIPT_PATH="$INSTALL_DIR/desktop_companion.py"
echo "[GameVault] Downloading cross-platform companion from $SERVER_URL..."
curl -fsSL "$SERVER_URL/api/agent/companion.py?token=$AGENT_KEY" -o "$SCRIPT_PATH"
chmod +x "$SCRIPT_PATH"

cat > "$INSTALL_DIR/config.json" << EOF
{{
  "server_url": "$SERVER_URL",
  "agent_key": "$AGENT_KEY",
  "user_name": "$USER_NAME"
}}
EOF

pkill -f "desktop_companion\\.py" >/dev/null 2>&1 || true
sleep 0.3

if [ "$TARGET_OS" = "macos" ]; then
  LA_DIR="$HOME/Library/LaunchAgents"
  mkdir -p "$LA_DIR"
  PLIST="$LA_DIR/com.gamevault.companion.plist"
  cat > "$PLIST" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>com.gamevault.companion</string>
  <key>ProgramArguments</key><array>
    <string>$PY_BIN</string><string>$SCRIPT_PATH</string><string>--background</string><string>--no-gui</string>
  </array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>StandardOutPath</key><string>$INSTALL_DIR/companion.log</string>
  <key>StandardErrorPath</key><string>$INSTALL_DIR/companion.err.log</string>
</dict></plist>
EOF
  launchctl unload "$PLIST" >/dev/null 2>&1 || true
  launchctl load -w "$PLIST" >/dev/null 2>&1 || true

  APP_BUNDLE="$HOME/Applications/GameVault Companion.app"
  mkdir -p "$APP_BUNDLE/Contents/MacOS"
  cat > "$APP_BUNDLE/Contents/Info.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>GameVault Companion</string>
  <key>CFBundleIdentifier</key><string>com.gamevault.companion.ui</string>
  <key>CFBundleExecutable</key><string>GameVaultCompanion</string>
  <key>CFBundleVersion</key><string>1.0</string>
</dict></plist>
EOF
  cat > "$APP_BUNDLE/Contents/MacOS/GameVaultCompanion" << EOF
#!/usr/bin/env bash
exec "$PY_BIN" "$SCRIPT_PATH" --show-ui
EOF
  chmod +x "$APP_BUNDLE/Contents/MacOS/GameVaultCompanion"
  nohup "$PY_BIN" "$SCRIPT_PATH" --background --no-gui >/dev/null 2>&1 &
  if "$PY_BIN" -c "import tkinter" >/dev/null 2>&1; then
    open "$APP_BUNDLE" >/dev/null 2>&1 || ("$PY_BIN" "$SCRIPT_PATH" --show-ui >/dev/null 2>&1 &)
  else
    echo "[GameVault] Tkinter GUI unavailable; background recorder is running! Open $SERVER_URL/companion anytime."
  fi
else
  BIN_DIR="$HOME/.local/bin"
  APP_DIR="$HOME/.local/share/applications"
  AUTO_DIR="$HOME/.config/autostart"
  mkdir -p "$BIN_DIR" "$APP_DIR" "$AUTO_DIR"

  cat > "$BIN_DIR/gamevault-companion" << EOF
#!/usr/bin/env bash
exec "$PY_BIN" "$SCRIPT_PATH" --show-ui "\\$@"
EOF
  chmod +x "$BIN_DIR/gamevault-companion"

  DESKTOP_FILE="$APP_DIR/gamevault-companion.desktop"
  cat > "$DESKTOP_FILE" << EOF
[Desktop Entry]
Type=Application
Name=GameVault Companion
Comment=Live Game Monitor & Cross-Device Stats
Exec=$BIN_DIR/gamevault-companion
Terminal=false
Categories=Game;Utility;
EOF
  chmod +x "$DESKTOP_FILE"
  if [ -d "$HOME/Desktop" ]; then
    cp "$DESKTOP_FILE" "$HOME/Desktop/GameVault Companion.desktop" && chmod +x "$HOME/Desktop/GameVault Companion.desktop"
  fi

  cat > "$AUTO_DIR/gamevault-companion.desktop" << EOF
[Desktop Entry]
Type=Application
Name=GameVault Live Monitor
Exec=$PY_BIN "$SCRIPT_PATH" --background --no-gui
Terminal=false
NoDisplay=true
EOF

  if command -v systemctl >/dev/null 2>&1; then
    SYS_DIR="$HOME/.config/systemd/user"
    mkdir -p "$SYS_DIR"
    cat > "$SYS_DIR/gamevault-companion.service" << EOF
[Unit]
Description=GameVault Cross-Platform Live Monitor
After=network-online.target

[Service]
ExecStart=$PY_BIN "$SCRIPT_PATH" --background --no-gui
Restart=always
RestartSec=5

[Install]
WantedBy=default.target
EOF
    systemctl --user daemon-reload >/dev/null 2>&1 || true
    systemctl --user enable --now gamevault-companion.service >/dev/null 2>&1 || true
  fi

  nohup "$PY_BIN" "$SCRIPT_PATH" --background --no-gui >/dev/null 2>&1 &
  if [ -n "${{DISPLAY:-}}${{WAYLAND_DISPLAY:-}}" ] && "$PY_BIN" -c "import tkinter" >/dev/null 2>&1; then
    nohup "$BIN_DIR/gamevault-companion" >/dev/null 2>&1 &
  else
    echo "[GameVault] Background monitor running! Open Desktop App via Launcher or visit $SERVER_URL/companion."
  fi
fi

"$PY_BIN" "$SCRIPT_PATH" --once >/dev/null 2>&1 || true
echo "[GameVault] Installed for $TARGET_OS ($USER_NAME)! Auto-starts at login and syncs to $SERVER_URL."
"""


@app.get("/manifest.webmanifest")
def manifest_webmanifest():
    manifest = {
        "name": "GameVault Companion",
        "short_name": "GameVault",
        "start_url": "/",
        "scope": "/",
        "display": "standalone",
        "orientation": "any",
        "background_color": "#0b1020",
        "theme_color": "#0b1020",
        "icons": [
            {"src": url_for("static", filename="icon-192.png"), "sizes": "192x192", "type": "image/png", "purpose": "any"},
            {"src": url_for("static", filename="icon-512.png"), "sizes": "512x512", "type": "image/png", "purpose": "any maskable"},
            {"src": url_for("static", filename="icon.svg"), "sizes": "any", "type": "image/svg+xml", "purpose": "any"},
        ],
    }
    return Response(json.dumps(manifest), mimetype="application/manifest+json")


@app.get("/sw.js")
def service_worker_js():
    sw = (
        "self.addEventListener('install',()=>self.skipWaiting());"
        "self.addEventListener('activate',e=>e.waitUntil(self.clients.claim()));"
        "self.addEventListener('fetch',()=>{});"
    )
    return Response(sw, mimetype="application/javascript; charset=utf-8", headers={"Service-Worker-Allowed": "/"})


@app.post("/api/agent/login")
def api_agent_login():
    """Authenticate an email/password directly from the standalone native Desktop App."""
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    data = request.get_json(silent=True) or {}
    email = (data.get("email") or "").strip()
    password = data.get("password") or ""
    if not email or not password:
        return jsonify({"ok": False, "error": "Email and password are required."}), 400
    user = q(
        "SELECT user_id, first_name, last_name, password_hash, is_admin, has_founder_pass, plan_tier, COALESCE(is_banned, FALSE) AS is_banned FROM USERS WHERE LOWER(email) = LOWER(%s)",
        (email,),
        one=True,
    )
    if not user or not check_password_hash(user["password_hash"], password):
        return jsonify({"ok": False, "error": "Invalid email or password."}), 401
    if user.get("is_banned") and not _is_protected_owner(user):
        return jsonify({"ok": False, "error": "This account has been banned by an owner."}), 403
    token = monitor_service.get_or_create_user_agent_token(user["user_id"])
    uname = f"{user['first_name']} {user['last_name']}".strip() or "Player"
    rig_nm = (data.get("rig_name") or "").strip()[:60] or None
    if rig_nm:
        try:
            with tx() as cur:
                cur.execute("UPDATE USERS SET last_login = CURRENT_TIMESTAMP WHERE user_id = %s", (user["user_id"],))
                cur.execute(
                    "INSERT INTO USER_LOGIN(user_id, rig_name, is_active) VALUES (%s, %s, TRUE)",
                    (user["user_id"], rig_nm),
                )
        except DBError:
            pass
    return jsonify({
        "ok": True,
        "user_id": user["user_id"],
        "user_name": uname,
        "is_admin": bool(user["is_admin"]),
        "has_founder_pass": bool(user["has_founder_pass"]),
        "plan_tier": user["plan_tier"] or "free",
        "agent_key": token,
        "server_url": _preferred_server_url(),
    })


@app.get("/authorize-companion")
def authorize_companion():
    port = request.args.get("port", type=int)
    state = (request.args.get("state") or "").strip()
    if not port or port < 1024 or port > 65535 or not state:
        flash("Invalid desktop companion authorization request.", "error")
        return redirect(url_for("monitor"))
    token = monitor_service.get_or_create_user_agent_token(uid())
    uname = f"{g.user['first_name']} {g.user['last_name']}".strip() or "Player"
    srv = _preferred_server_url()
    cb_url = (
        f"http://127.0.0.1:{port}/callback"
        f"?token={urllib.parse.quote(token)}"
        f"&user={urllib.parse.quote(uname)}"
        f"&server={urllib.parse.quote(srv)}"
        f"&state={urllib.parse.quote(state)}"
    )
    return render_template("authorize_companion.html", cb_url=cb_url)


@app.get("/companion")
def companion_view():
    target_uid = uid() or _agent_user_id()
    state = monitor_service.read_state(target_uid)
    rigs = q(
        """SELECT r.*, STRING_AGG(s.resolution, ', ' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res,
                  (SELECT COUNT(*) FROM PLAY_SESSION p WHERE p.rig_id = r.rig_id) AS sessions
           FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
           WHERE r.user_id = %s GROUP BY r.rig_id ORDER BY r.rig_name""",
        (target_uid,),
    ) if target_uid else []
    recent = q(
        """SELECT g.title, s.entry_id, s.session_num, s.avg_fps, r.rig_name, s.start_time,
                  GREATEST(1, ROUND(EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60))::int AS minutes
           FROM PLAY_SESSION s
                JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
                JOIN GAME g ON g.game_id = e.game_id
                JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
           WHERE e.user_id = %s ORDER BY s.end_time DESC LIMIT 12""",
        (target_uid,),
    ) if target_uid else []
    return render_template(
        "companion.html",
        state=state,
        known_rigs=monitor_service.build_known_rigs(state, rigs),
        selected_rig=state.get("selected_rig"),
        recent=recent,
    )


@app.get("/monitor")
def monitor():
    target_uid = uid() or _agent_user_id()
    state = monitor_service.read_state(target_uid)
    global_state = monitor_service.read_state()
    agent_token = monitor_service.get_or_create_user_agent_token(target_uid) if target_uid else ""
    server_url = _preferred_server_url()
    pc_games = q(
        """SELECT LOWER(g.title) AS title_low, e.entry_id, g.game_id, e.storefront, e.status,
                  pr.hours_played
           FROM USER_LIB_ENTRY e
                JOIN GAME g ON g.game_id = e.game_id
                JOIN PLATFORM p ON p.platform_id = e.platform_id
                JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
           WHERE e.user_id = %s AND p.platform_type = 'PC'""",
        (target_uid,),
    ) if target_uid else []
    catalog_titles = {r["title_low"] for r in q("SELECT LOWER(title) AS title_low FROM GAME")}
    lib_by_title = {r["title_low"]: r for r in pc_games}
    installed = []
    for item in state.get("installed_games") or []:
        tlow = (item.get("title") or "").strip().lower()
        lib = lib_by_title.get(tlow)
        installed.append({
            **item,
            "in_catalog": tlow in catalog_titles,
            "in_library": lib is not None,
            "entry_id": lib["entry_id"] if lib else None,
            "hours_played": float(lib["hours_played"]) if lib else 0.0,
            "status": lib["status"] if lib else None,
        })
    rigs = q(
        """SELECT r.*, STRING_AGG(s.resolution, ', ' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res,
                  (SELECT COUNT(*) FROM PLAY_SESSION p WHERE p.rig_id = r.rig_id) AS sessions
           FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
           WHERE r.user_id = %s GROUP BY r.rig_id ORDER BY r.rig_name""",
        (target_uid,),
    ) if target_uid else []
    known_rigs = monitor_service.build_known_rigs(state, rigs)
    active_devices = monitor_service.get_active_devices(state)
    install_cmd = f'powershell -ExecutionPolicy Bypass -Command "irm \'{server_url}/api/agent/install.ps1?token={agent_token}\' | iex"' if agent_token else ""
    mac_cmd = f'curl -fsSL "{server_url}/api/agent/install.sh?platform=macos&token={agent_token}" | bash' if agent_token else ""
    linux_cmd = f'curl -fsSL "{server_url}/api/agent/install.sh?platform=linux&token={agent_token}" | bash' if agent_token else ""
    cros_cmd = f'curl -fsSL "{server_url}/api/agent/install.sh?platform=chromebook&token={agent_token}" | bash' if agent_token else ""
    return render_template(
        "monitor.html",
        state={**state, "public_url": global_state.get("public_url")},
        online=monitor_service.is_agent_online(state),
        installed=installed,
        rigs=rigs,
        known_rigs=known_rigs,
        active_devices=active_devices,
        selected_rig=state.get("selected_rig"),
        agent_token=agent_token,
        server_url=server_url,
        client_os=_detect_client_os(),
        install_cmd=install_cmd,
        mac_cmd=mac_cmd,
        linux_cmd=linux_cmd,
        cros_cmd=cros_cmd,
        genres=q("SELECT name FROM GENRE ORDER BY name"),
    )


@app.post("/monitor/select-rig")
def monitor_select_rig():
    if not uid():
        return redirect(url_for("login"))
    rig_name = (request.form.get("rig_name") or "").strip()
    db_rig = None
    if rig_name and rig_name.lower() != "auto":
        db_rig = q(
            """SELECT r.*, STRING_AGG(s.resolution, ',' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res
               FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
               WHERE r.user_id = %s AND r.rig_name = %s GROUP BY r.rig_id""",
            (uid(), rig_name),
            one=True,
        )
    st = monitor_service.select_tracked_rig(uid(), rig_name, db_rig=db_rig)
    label = st.get("selected_rig") or "Auto (Active / Latest PC)"
    flash(f"Live Monitor switched to: {label}. All connected PCs continue recording in the background.", "ok")
    return redirect(url_for("monitor"))


@app.post("/monitor/rotate-token")
def monitor_rotate_token():
    if not uid():
        flash("Log in first.", "error")
        return redirect(url_for("login"))
    monitor_service.rotate_user_agent_token(uid())
    flash("Generated a new personal Windows Monitor key. Re-run the installer on any PC you want re-linked.", "ok")
    return redirect(url_for("monitor"))


@app.get("/monitor/download/windows.exe")
def monitor_download_windows_exe():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVaultCompanion.exe"))


@app.get("/monitor/download/macos.zip")
def monitor_download_macos_app():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVault-Companion-macOS.zip"))


@app.get("/monitor/download/linux")
def monitor_download_linux_bin():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVaultCompanion-linux-x64"))


@app.get("/monitor/download/linux.deb")
def monitor_download_linux_deb():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVault-Companion-Linux.deb"))


@app.get("/monitor/download/chromebook.deb")
def monitor_download_chromebook_deb():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVault-Companion-Linux.deb"))


@app.get("/monitor/download/linux-portable.tar.gz")
def monitor_download_linux_tarball():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVault-Companion-Linux.tar.gz"))


@app.get("/monitor/download/android.apk")
def monitor_download_android_apk():
    if not uid():
        return redirect(url_for("login"))
    return redirect(url_for("static", filename="downloads/GameVault-Companion-Android.apk"))


@app.get("/monitor/download/setup.bat")
def monitor_download_setup_bat():
    if not uid():
        return redirect(url_for("login"))
    token = monitor_service.get_or_create_user_agent_token(uid())
    server_url = _preferred_server_url()
    bat = (
        "@echo off\r\n"
        "title GameVault Live Monitor Installer\r\n"
        "echo Installing GameVault Windows Monitor ^& Desktop Companion...\r\n"
        f"powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"irm '{server_url}/api/agent/install.ps1?token={token}' | iex\"\r\n"
        "if errorlevel 1 (\r\n"
        "  echo.\r\n"
        "  echo Setup hit an error. Press any key to close...\r\n"
        "  pause >nul\r\n"
        ")\r\n"
    )
    return Response(
        bat,
        mimetype="application/x-bat",
        headers={"Content-Disposition": 'attachment; filename="Install-GameVaultMonitor.bat"'},
    )


def _serve_unix_download(platform_name, filename):
    if not uid():
        return redirect(url_for("login"))
    token = monitor_service.get_or_create_user_agent_token(uid())
    user = next((u for u in g.users if u["user_id"] == uid()), None)
    uname = f"{user['first_name']} {user['last_name']}".strip() if user else "Player"
    body = _build_unix_install_sh(_preferred_server_url(), token, uname, platform_hint=platform_name)
    return Response(
        body,
        mimetype="application/x-sh",
        headers={"Content-Disposition": f'attachment; filename="{filename}"'},
    )


@app.get("/monitor/download/setup-mac.command")
def monitor_download_mac():
    return _serve_unix_download("macos", "Install-GameVault-Mac.command")


@app.get("/monitor/download/setup-linux.sh")
def monitor_download_linux():
    return _serve_unix_download("linux", "install-gamevault-linux.sh")


@app.get("/monitor/download/setup-chromebook.sh")
def monitor_download_chromebook():
    return _serve_unix_download("chromebook", "install-gamevault-chromebook.sh")


@app.get("/monitor/download/companion.py")
def monitor_download_companion_py():
    if not uid():
        return redirect(url_for("login"))
    script_path = os.path.join(app.root_path, "desktop_companion.py")
    if not os.path.isfile(script_path):
        return jsonify({"ok": False, "error": "desktop_companion.py missing"}), 404
    token = monitor_service.get_or_create_user_agent_token(uid())
    server_url = _preferred_server_url()
    with open(script_path, "r", encoding="utf-8") as f:
        body = f.read()
    # Pre-bind user's token and server URL into the standalone Python download
    body = body.replace(
        'DEFAULT_SERVER_URL = "https://gamevault-tyler-tejas.vercel.app"',
        f'DEFAULT_SERVER_URL = "{server_url}"',
        1,
    ).replace(
        'token = (args.token or os.environ.get("GV_AGENT_KEY") or cfg.get("agent_key") or "").strip()',
        f'token = (args.token or os.environ.get("GV_AGENT_KEY") or cfg.get("agent_key") or "{token}").strip()',
        1,
    )
    return Response(
        body,
        mimetype="text/x-python; charset=utf-8",
        headers={"Content-Disposition": 'attachment; filename="gamevault_companion.py"'},
    )


@app.get("/monitor/download/windows_monitor.ps1")
def monitor_download_windows_ps1():
    if not uid():
        return redirect(url_for("login"))
    script_path = os.path.join(app.root_path, "windows_monitor.ps1")
    if not os.path.isfile(script_path):
        return jsonify({"ok": False, "error": "windows_monitor.ps1 missing"}), 404
    token = monitor_service.get_or_create_user_agent_token(uid())
    server_url = _preferred_server_url()
    with open(script_path, "r", encoding="utf-8") as f:
        body = f.read()
    body = body.replace('[string]$ServerUrl = "",', f'[string]$ServerUrl = "{server_url}",', 1).replace(
        '[string]$AgentKey = "",', f'[string]$AgentKey = "{token}",', 1
    )
    return Response(
        body,
        mimetype="text/plain; charset=utf-8",
        headers={"Content-Disposition": 'attachment; filename="GameVaultMonitor.ps1"'},
    )


@app.get("/api/agent/script")
def api_agent_script():
    script_path = os.path.join(app.root_path, "windows_monitor.ps1")
    if not os.path.isfile(script_path):
        return jsonify({"ok": False, "error": "windows_monitor.ps1 not bundled on server"}), 404
    with open(script_path, "r", encoding="utf-8") as f:
        body = f.read()
    return Response(body, mimetype="text/plain; charset=utf-8")


@app.get("/api/agent/companion.py")
def api_agent_companion_py():
    script_path = os.path.join(app.root_path, "desktop_companion.py")
    if not os.path.isfile(script_path):
        return jsonify({"ok": False, "error": "desktop_companion.py not bundled on server"}), 404
    with open(script_path, "r", encoding="utf-8") as f:
        body = f.read()
    return Response(body, mimetype="text/x-python; charset=utf-8")


@app.get("/api/agent/version")
def api_agent_version():
    return jsonify({"ok": True, **_companion_update_info()})


@app.get("/api/agent/update/windows.exe")
def api_agent_update_windows_exe():
    if not os.path.isfile(desktop_packager.WIN_TEMPLATE_EXE):
        return jsonify({"ok": False, "error": "GameVaultCompanion.exe not bundled on server"}), 404
    return redirect(url_for("static", filename="downloads/GameVaultCompanion.exe"))


@app.get("/api/agent/install.sh")
def api_agent_install_sh():
    user_id = _agent_user_id()
    if not user_id:
        return Response("echo 'No user account associated with this token.'; exit 1", status=400, mimetype="text/plain")
    token = monitor_service.get_or_create_user_agent_token(user_id)
    user = next((u for u in g.users if u["user_id"] == user_id), None)
    uname = f"{user['first_name']} {user['last_name']}".strip() if user else "Player"
    plat = (request.args.get("platform") or "auto").strip().lower()
    if plat not in ("auto", "macos", "linux", "chromebook"):
        plat = "auto"
    return Response(
        _build_unix_install_sh(_preferred_server_url(), token, uname, platform_hint=plat),
        mimetype="application/x-sh; charset=utf-8",
    )


@app.get("/api/agent/install.ps1")
def api_agent_install_ps1():
    user_id = _agent_user_id()
    if not user_id:
        return Response("Write-Error 'No user account associated with this token.'", status=400, mimetype="text/plain")
    token = monitor_service.get_or_create_user_agent_token(user_id)
    user = next((u for u in g.users if u["user_id"] == user_id), None)
    uname = f"{user['first_name']} {user['last_name']}".strip() if user else "Player"
    return Response(
        _build_windows_install_ps1(_preferred_server_url(), token, uname),
        mimetype="text/plain; charset=utf-8",
    )


@app.post("/monitor/sync-rig")
def monitor_sync_rig():
    state = monitor_service.read_state(uid())
    specs = state.get("pc_specs") or {}
    if not specs or not uid():
        flash("No PC hardware specs reported by your Windows monitor yet.", "error")
        return redirect(url_for("monitor"))
    try:
        monitor_service.ensure_rig(tx, uid(), specs, RESOLUTIONS)
        flash("Synced this computer's specs to your Rig Profile.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("monitor"))


@app.post("/monitor/sync-game")
def monitor_sync_game():
    if not uid():
        flash("Create or select a user first.", "error")
        return redirect(url_for("monitor"))
    fm = request.form
    try:
        info = {
            "title": fm.get("title", "").strip(),
            "storefront": fm.get("storefront", "Direct").strip(),
            "developer": fm.get("developer", "").strip(),
            "genre": fm.get("genre", "").strip(),
            "release_year": fm.get("release_year") or None,
            "est_hours": fm.get("est_hours") or None,
        }
        res = monitor_service.ensure_game_and_entry(tx, uid(), info, FORMATS, mark_playing=False)
        flash(f"Synced '{res['title']}' to Catalog & your PC Library.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("monitor"))


@app.post("/monitor/sync-all")
def monitor_sync_all():
    if not uid():
        flash("Log in first.", "error")
        return redirect(url_for("login"))
    state = monitor_service.read_state(uid())
    items = state.get("installed_games") or []
    try:
        total, added = monitor_service.sync_installed_games(tx, uid(), items, FORMATS)
        flash(f"Synced {total} detected PC game(s) ({added} new) into Catalog & Library.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("monitor"))


@app.post("/monitor/scan-launchers")
def monitor_scan_launchers():
    target_uid = uid()
    state = monitor_service.read_state(target_uid)
    target = request.referrer or url_for("library")
    if not monitor_service.is_agent_online(state):
        flash("Windows monitor is offline — install or start GameVault Monitor on your Windows PC to scan launchers.", "error")
        return redirect(target)

    req_id = monitor_service.update_state(
        lambda s: (s.__setitem__("scan_requested_id", int(s.get("scan_requested_id") or 0) + 1), s["scan_requested_id"])[1],
        user_id=target_uid,
    )
    deadline = time.time() + 5.0
    while time.time() < deadline:
        st = monitor_service.read_state(target_uid)
        if int(st.get("scan_completed_id") or 0) >= req_id:
            break
        time.sleep(0.25)

    st = monitor_service.read_state(target_uid)
    items = st.get("installed_games") or []
    try:
        total, added = monitor_service.sync_installed_games(tx, target_uid, items, FORMATS)
        monitor_service.sync_itch_butler_stats(tx, target_uid, FORMATS)
        if int(st.get("scan_completed_id") or 0) >= req_id:
            flash(f"Scanned all launchers: {total} game(s) found, {added} newly added to your library.", "ok")
        else:
            flash(f"Scan requested — {total} game(s) currently synced ({added} new). Refresh in a moment if a large drive is still finishing.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(target)


@app.post("/monitor/rules/save")
def monitor_rule_save():
    fm = request.form
    exe = (fm.get("exe") or "").strip()
    title = (fm.get("title") or "").strip()
    if not exe or not title:
        flash("Both executable/window match and game title are required.", "error")
        return redirect(url_for("monitor"))
    rule = {
        "id": fm.get("id") or f"r_{int(datetime.now().timestamp() * 1000)}",
        "exe": exe,
        "window_match": (fm.get("window_match") or "").strip(),
        "title": title,
        "developer": (fm.get("developer") or "").strip(),
        "genre": (fm.get("genre") or "Action").strip(),
        "storefront": (fm.get("storefront") or "Direct").strip(),
        "graphics_preset": fm.get("graphics_preset") if fm.get("graphics_preset") in PRESETS else "Custom",
    }

    def _save(s):
        rules = [r for r in (s.get("custom_rules") or []) if r.get("id") != rule["id"]]
        rules.append(rule)
        s["custom_rules"] = rules

    monitor_service.update_state(_save, user_id=uid())
    flash(f"Tracking rule saved for '{title}'.", "ok")
    return redirect(url_for("monitor"))


@app.post("/monitor/rules/<rule_id>/delete")
def monitor_rule_delete(rule_id):
    monitor_service.update_state(
        lambda s: s.__setitem__(
            "custom_rules", [r for r in (s.get("custom_rules") or []) if r.get("id") != rule_id]
        ),
        user_id=uid(),
    )
    flash("Tracking rule removed.", "ok")
    return redirect(url_for("monitor"))


@app.get("/stats")
def stats_hub():
    f = {k: (request.args.get(k) or "").strip() for k in ("player", "entry_id", "category", "q", "lookup_name", "lookup_service", "view")}
    view_mode = "table" if f["view"] == "table" else "games"
    sql = """
        SELECT gs.*, g.title AS game_title, e.storefront, p.name AS platform
        FROM GAME_STAT gs
        JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
        JOIN GAME g ON g.game_id = e.game_id
        JOIN PLATFORM p ON p.platform_id = e.platform_id
        WHERE e.user_id = %s AND gs.session_num IS NULL"""
    args = [uid()]
    if f["player"]:
        sql += " AND LOWER(gs.player_name) = LOWER(%s)"
        args.append(f["player"])
    if f["entry_id"].isdigit():
        sql += " AND gs.entry_id = %s"
        args.append(int(f["entry_id"]))
    if f["category"]:
        sql += " AND LOWER(gs.category) = LOWER(%s)"
        args.append(f["category"])
    if f["q"]:
        sql += " AND (gs.stat_label ILIKE %s OR gs.stat_key ILIKE %s OR gs.stat_value ILIKE %s OR gs.player_name ILIKE %s OR g.title ILIKE %s)"
        pat = f"%{f['q']}%"
        args.extend([pat, pat, pat, pat, pat])
    sql += " ORDER BY g.title, gs.category, gs.stat_label LIMIT 400"
    rows = q(sql, args)

    identities = q("SELECT * FROM PLAYER_IDENTITY WHERE user_id = %s ORDER BY platform_name, player_name", (uid(),))
    entries = q("""
        SELECT e.entry_id, g.title, e.storefront, e.status, p.name AS platform, pr.hours_played
        FROM USER_LIB_ENTRY e
        JOIN GAME g ON g.game_id = e.game_id
        JOIN PLATFORM p ON p.platform_id = e.platform_id
        JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
        WHERE e.user_id = %s ORDER BY g.title""", (uid(),))
    peer_rows = q("""
        SELECT sp.*, u.first_name, u.last_name
        FROM SESSION_PEER sp
        JOIN USER_LIB_ENTRY e ON e.entry_id = sp.entry_id
        LEFT JOIN USERS u ON u.user_id = sp.matched_user_id
        WHERE e.user_id = %s AND sp.session_num IS NULL
        ORDER BY sp.last_seen DESC""", (uid(),))
    organized_games = monitor_service.organize_stats_by_game(rows, peer_rows, entries)
    categories = [r["category"] for r in q("""
        SELECT DISTINCT gs.category FROM GAME_STAT gs
        JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
        WHERE e.user_id = %s ORDER BY gs.category""", (uid(),))]
    players = [r["player_name"] for r in q("""
        SELECT DISTINCT gs.player_name FROM GAME_STAT gs
        JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
        WHERE e.user_id = %s AND gs.player_name <> ''
        ORDER BY gs.player_name""", (uid(),))]
    watchers = q("""
        SELECT w.*, g.title AS linked_title
        FROM STAT_WATCHER w
        LEFT JOIN USER_LIB_ENTRY e ON e.entry_id = w.entry_id
        LEFT JOIN GAME g ON g.game_id = e.game_id
        WHERE w.user_id = %s ORDER BY w.created_at DESC""", (uid(),))
    summary = q("""
        SELECT COUNT(*) FILTER (WHERE gs.session_num IS NULL) AS total_stats,
               COUNT(DISTINCT gs.entry_id) AS games_with_stats,
               COUNT(DISTINCT NULLIF(LOWER(gs.player_name), '')) AS players_count
        FROM GAME_STAT gs JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
        WHERE e.user_id = %s""", (uid(),), one=True)

    lookup_results = []
    lookup_error = None
    if f["lookup_name"]:
        lookup_results = monitor_service.lookup_player_stats_by_name(
            f["lookup_name"], f["lookup_service"] or "auto"
        )
        if not lookup_results:
            lookup_error = f"No public online profile returned stats for '{f['lookup_name']}'. You can still filter local stats, log custom stats, or add a file/API watcher for any game below."

    return render_template(
        "stats.html",
        rows=rows, organized_games=organized_games, view_mode=view_mode,
        f=f, identities=identities, entries=entries, peer_rows=peer_rows,
        categories=categories, players=players, watchers=watchers,
        summary=summary, lookup_results=lookup_results, lookup_error=lookup_error,
        state=monitor_service.read_state(uid()),
    )


@app.post("/stats/add")
def stats_add():
    fm = request.form
    entry_id = fm.get("entry_id", type=int)
    label = (fm.get("stat_label") or "").strip()[:120]
    val = (fm.get("stat_value") or "").strip()[:255]
    pname = (fm.get("player_name") or "").strip()[:100]
    unit = (fm.get("stat_unit") or "").strip()[:30]
    cat = (fm.get("category") or "Gameplay").strip()[:40]
    src = (fm.get("source") or "Manual Entry").strip()[:80]
    snum = fm.get("session_num", type=int)
    if not entry_id or not label or not val:
        flash("Game, stat name, and value are required.", "error")
        return redirect(request.referrer or url_for("stats_hub"))
    owned = q("SELECT entry_id FROM USER_LIB_ENTRY WHERE entry_id = %s AND user_id = %s", (entry_id, uid()), one=True)
    if not owned:
        flash("Library entry not found.", "error")
        return redirect(url_for("stats_hub"))
    try:
        monitor_service.save_game_stats(tx, entry_id, snum, pname, [{
            "stat_label": label,
            "stat_value": val,
            "stat_unit": unit,
            "category": cat,
            "source": src,
            "player_name": pname,
        }])
        flash(f"Saved stat '{label}: {val}'.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(request.referrer or url_for("stats_hub"))


@app.post("/stats/<int:stat_id>/delete")
def stats_delete(stat_id):
    with tx() as cur:
        cur.execute("""
            DELETE FROM GAME_STAT gs USING USER_LIB_ENTRY e
            WHERE gs.entry_id = e.entry_id AND gs.stat_id = %s AND e.user_id = %s""", (stat_id, uid()))
    flash("Stat removed.", "ok")
    return redirect(request.referrer or url_for("stats_hub"))


@app.post("/stats/lookup-save")
def stats_lookup_save():
    fm = request.form
    pname = (fm.get("player_name") or "").strip()[:100]
    plat = (fm.get("platform") or "Online").strip()[:50]
    ext_id = (fm.get("external_id") or "").strip()[:100] or None
    entry_id = fm.get("entry_id", type=int)
    stats_json = fm.get("stats_json") or "[]"
    try:
        parsed = json.loads(stats_json)
    except ValueError:
        parsed = []
    if not pname:
        flash("Player name is required.", "error")
        return redirect(url_for("stats_hub"))
    try:
        monitor_service.sync_player_identities(tx, uid(), [{
            "platform_name": plat, "player_name": pname, "external_id": ext_id, "source": "manual"
        }])
        if not entry_id:
            ent = monitor_service.ensure_game_and_entry(tx, uid(), {
                "title": plat, "storefront": plat, "developer": plat, "genre": "Action"
            }, FORMATS, mark_playing=False)
            entry_id = ent["entry_id"]
        saved = monitor_service.save_game_stats(tx, entry_id, None, pname, parsed)
        flash(f"Saved {saved} stats for player '{pname}' ({plat}).", "ok")
    except DBError as e:
        db_error(e)
    return redirect(url_for("stats_hub", player=pname))


@app.post("/stats/watcher/save")
def stats_watcher_save():
    fm = request.form
    if not (g.user.get("has_founder_pass") or g.user.get("is_admin")):
        wcnt = q("SELECT COUNT(*) AS c FROM STAT_WATCHER WHERE user_id = %s", (uid(),), one=True)["c"]
        if wcnt >= 1:
            flash("Vault Basic (Free) includes 1 Stat Watcher. Unlock the Founder's Pass for unlimited watchers.", "error")
            return redirect(request.referrer or url_for("stats_hub"))
    entry_id = fm.get("entry_id", type=int) or None
    gtitle = (fm.get("game_title") or "*").strip()[:150] or "*"
    if entry_id and gtitle == "*":
        er = q("SELECT g.title FROM USER_LIB_ENTRY e JOIN GAME g ON g.game_id = e.game_id WHERE e.entry_id = %s AND e.user_id = %s", (entry_id, uid()), one=True)
        if er:
            gtitle = er["title"]
    pname = (fm.get("player_name") or "").strip()[:100] or None
    label = (fm.get("stat_label") or "").strip()[:120]
    skey = (fm.get("stat_key") or label).strip().lower().replace(" ", "_")[:100]
    unit = (fm.get("stat_unit") or "").strip()[:30] or None
    cat = (fm.get("category") or "Custom").strip()[:40] or "Custom"
    stype = (fm.get("source_type") or "").strip()
    starget = (fm.get("source_target") or "").strip()[:500]
    ext = (fm.get("extractor") or "").strip()[:255]
    if not label or not starget or not ext or stype not in ("file_regex", "json_path", "ini_key", "registry", "http_json"):
        flash("Stat label, source type, target path/URL, and extractor pattern/key are required.", "error")
        return redirect(request.referrer or url_for("stats_hub"))
    try:
        with tx() as cur:
            cur.execute(
                """INSERT INTO STAT_WATCHER(user_id, entry_id, game_title, player_name, stat_key, stat_label,
                       stat_unit, category, source_type, source_target, extractor)
                   VALUES (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s)""",
                (uid(), entry_id, gtitle, pname, skey, label, unit, cat, stype, starget, ext),
            )
        flash(f"Auto-watcher '{label}' saved — Windows monitor will extract it automatically.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(request.referrer or url_for("stats_hub"))


@app.post("/stats/watcher/<int:watcher_id>/delete")
def stats_watcher_delete(watcher_id):
    with tx() as cur:
        cur.execute("DELETE FROM STAT_WATCHER WHERE watcher_id = %s AND user_id = %s", (watcher_id, uid()))
    flash("Watcher deleted.", "ok")
    return redirect(request.referrer or url_for("stats_hub"))


@app.get("/api/agent/config")
def api_agent_config():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    user_id = _agent_user_id()
    user = next((u for u in g.users if u["user_id"] == user_id), None)
    state = monitor_service.read_state(user_id)
    global_state = monitor_service.read_state()
    games = q("SELECT game_id, title, game_type FROM GAME ORDER BY title")
    identities = q(
        "SELECT platform_name, player_name, external_id, source FROM PLAYER_IDENTITY WHERE user_id = %s",
        (user_id,),
    ) if user_id else []
    watchers = q(
        """SELECT w.watcher_id, w.game_title, w.player_name, w.stat_key, w.stat_label, w.stat_unit,
                  w.category, w.source_type, w.source_target, w.extractor
           FROM STAT_WATCHER w
           WHERE w.user_id = %s AND w.enabled = TRUE""",
        (user_id,),
    ) if user_id else []
    return jsonify({
        "ok": True,
        "active_user_id": user_id,
        "active_user": dict(user) if user else None,
        "public_url": global_state.get("public_url"),
        "known_games": [dict(r) for r in games],
        "player_identities": [dict(r) for r in identities],
        "stat_watchers": [dict(r) for r in watchers],
        "custom_rules": state.get("custom_rules") or [],
        "companion_update": _companion_update_info(),
    })


@app.get("/api/agent/overview")
def api_agent_overview():
    """Full per-user snapshot for the Windows Desktop Companion app without opening a browser."""
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    user_id = _agent_user_id()
    if not user_id:
        return jsonify({"ok": False, "error": "No user associated with this monitor key."}), 400
    user_row = q(
        """SELECT user_id, first_name, last_name, email, is_admin, has_founder_pass, plan_tier
           FROM USERS WHERE user_id = %s""",
        (user_id,),
        one=True,
    )
    if not user_row:
        return jsonify({"ok": False, "error": "User not found."}), 404
    state = monitor_service.read_state(user_id)
    global_state = monitor_service.read_state()

    library_rows = q(
        """SELECT e.entry_id, e.game_id, e.platform_id, e.ownership_fmt, g.title, g.release_year,
                  g.est_hours, g.game_type, d.name AS developer, gen.name AS genre,
                  e.storefront, p.name AS platform, p.platform_type, e.status, e.rating,
                  pr.hours_played, pr.completion_pct
           FROM USER_LIB_ENTRY e
                JOIN GAME g ON g.game_id = e.game_id
                JOIN DEVELOPER d ON d.dev_id = g.dev_id
                JOIN PLATFORM p ON p.platform_id = e.platform_id
                LEFT JOIN GAME_GENRE gg ON gg.game_id = g.game_id AND gg.is_primary = TRUE
                LEFT JOIN GENRE gen ON gen.genre_id = gg.genre_id
                JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
           WHERE e.user_id = %s
           ORDER BY (e.status = 'Playing') DESC, pr.hours_played DESC, g.title""",
        (user_id,),
    )
    session_rows = q(
        """SELECT g.title, s.entry_id, s.session_num, s.player_name, s.avg_fps, s.avg_cpu, s.avg_gpu,
                  s.peak_vram, s.graphics_preset, r.rig_name, s.start_time,
                  GREATEST(1, ROUND(EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60))::int AS minutes
           FROM PLAY_SESSION s
                JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
                JOIN GAME g ON g.game_id = e.game_id
                JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
           WHERE e.user_id = %s
           ORDER BY s.end_time DESC LIMIT 30""",
        (user_id,),
    )
    rig_rows = q(
        """SELECT r.rig_id, r.rig_name, r.cpu_model, r.gpu_model, r.ram_gb,
                  STRING_AGG(s.resolution, ', ' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res,
                  (SELECT COUNT(*) FROM PLAY_SESSION p WHERE p.rig_id = r.rig_id) AS sessions
           FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
           WHERE r.user_id = %s GROUP BY r.rig_id ORDER BY r.rig_name""",
        (user_id,),
    )
    identities = q(
        "SELECT identity_id, platform_name, player_name, external_id, source FROM PLAYER_IDENTITY WHERE user_id = %s ORDER BY platform_name, player_name",
        (user_id,),
    )
    stat_rows = q(
        """SELECT gs.stat_id, gs.entry_id, g.title AS game_title, gs.player_name, gs.category, gs.stat_label,
                  gs.stat_value, gs.stat_unit, gs.source, gs.captured_at
           FROM GAME_STAT gs
                JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
                JOIN GAME g ON g.game_id = e.game_id
           WHERE e.user_id = %s AND gs.session_num IS NULL
           ORDER BY gs.captured_at DESC LIMIT 100""",
        (user_id,),
    )
    friend_rows = q(
        """SELECT u.user_id, u.first_name, u.last_name, u.email, f.status, f.nickname,
                  'outgoing' AS direction,
                  (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS entries_count,
                  (SELECT COALESCE(ROUND(SUM(hours_played)::numeric, 1), 0) FROM LIB_ENTRY_PROGRESS pr WHERE pr.user_id = u.user_id) AS hours_total,
                  (SELECT STRING_AGG(DISTINCT pid.player_name, ', ') FROM PLAYER_IDENTITY pid WHERE pid.user_id = u.user_id) AS handles
           FROM FRIENDSHIP f
                JOIN USERS u ON u.user_id = f.friend_user_id
           WHERE f.user_id = %s
           UNION ALL
           SELECT u.user_id, u.first_name, u.last_name, u.email, 'Incoming' AS status, f.nickname,
                  'incoming' AS direction,
                  (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS entries_count,
                  (SELECT COALESCE(ROUND(SUM(hours_played)::numeric, 1), 0) FROM LIB_ENTRY_PROGRESS pr WHERE pr.user_id = u.user_id) AS hours_total,
                  (SELECT STRING_AGG(DISTINCT pid.player_name, ', ') FROM PLAYER_IDENTITY pid WHERE pid.user_id = u.user_id) AS handles
           FROM FRIENDSHIP f
                JOIN USERS u ON u.user_id = f.user_id
           WHERE f.friend_user_id = %s
             AND NOT EXISTS (SELECT 1 FROM FRIENDSHIP f2 WHERE f2.user_id = %s AND f2.friend_user_id = f.user_id)
           ORDER BY status, first_name, last_name""",
        (user_id, user_id, user_id),
    )

    dash_totals = q(
        """SELECT COUNT(*) AS total_entries,
                  COUNT(*) FILTER (WHERE e.status = 'Completed') AS completed,
                  COALESCE(100.0 * COUNT(*) FILTER (WHERE e.status = 'Completed') / NULLIF(COUNT(*), 0), 0) AS completion_rate,
                  AVG(e.rating) AS avg_rating,
                  COALESCE(SUM(pr.hours_played), 0) AS total_hours,
                  COALESCE(MAX(pr.hours_played), 0) AS longest_played,
                  COUNT(*) FILTER (WHERE e.status = 'Backlog') AS backlog,
                  COUNT(*) FILTER (WHERE e.status = 'Playing') AS playing,
                  COUNT(*) FILTER (WHERE e.status = 'Dropped') AS dropped
           FROM USER_LIB_ENTRY e JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
           WHERE e.user_id = %s""",
        (user_id,),
        one=True,
    ) or {}
    dash_genres = q(
        """SELECT gen.name, COUNT(*) AS games, COALESCE(SUM(pr.hours_played), 0) AS hours
           FROM USER_LIB_ENTRY e JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
                JOIN GAME_GENRE gg ON gg.game_id = e.game_id AND gg.is_primary = TRUE
                JOIN GENRE gen ON gen.genre_id = gg.genre_id
           WHERE e.user_id = %s GROUP BY gen.genre_id, gen.name ORDER BY hours DESC, games DESC""",
        (user_id,),
    )
    dash_top = q(
        """SELECT g.title, pr.hours_played, pr.completion_pct, e.status
           FROM LIB_ENTRY_PROGRESS pr JOIN USER_LIB_ENTRY e ON e.entry_id = pr.entry_id
                JOIN GAME g ON g.game_id = e.game_id
           WHERE e.user_id = %s AND pr.hours_played > 0 ORDER BY pr.hours_played DESC LIMIT 8""",
        (user_id,),
    )
    perf_rows = q(
        """SELECT r.rig_name, g.title, COUNT(*) AS sessions,
                  ROUND(AVG(s.avg_cpu)::numeric, 1) AS cpu,
                  ROUND(AVG(s.avg_gpu)::numeric, 1) AS gpu,
                  ROUND(AVG(s.avg_fps)::numeric, 1) AS fps,
                  MAX(s.peak_vram) AS max_vram
           FROM PLAY_SESSION s
                JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
                JOIN GAME g ON g.game_id = e.game_id
                JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
           WHERE e.user_id = %s
           GROUP BY r.rig_name, g.game_id, g.title
           ORDER BY r.rig_name, gpu DESC""",
        (user_id,),
    )
    for pr in perf_rows:
        cval, gval = float(pr["cpu"] or 0), float(pr["gpu"] or 0)
        pr["verdict"] = "GPU-bound" if gval >= cval + 10 else ("CPU-bound" if cval >= gval + 10 else "Balanced")

    cat_games = q(
        """SELECT g.game_id, g.title, g.release_year, g.est_hours, g.game_type, d.name AS developer, d.dev_id,
                  b.metacritic, x.expansion_type, x.base_game_id, bg.title AS base_title,
                  STRING_AGG(gen.name, ', ' ORDER BY gg.is_primary DESC, gen.name) AS genres,
                  (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.game_id = g.game_id) AS owners
           FROM GAME g JOIN DEVELOPER d ON d.dev_id = g.dev_id
                LEFT JOIN BASE_GAME b ON b.game_id = g.game_id
                LEFT JOIN DLC_EXPANSION x ON x.game_id = g.game_id
                LEFT JOIN GAME bg ON bg.game_id = x.base_game_id
                LEFT JOIN GAME_GENRE gg ON gg.game_id = g.game_id
                LEFT JOIN GENRE gen ON gen.genre_id = gg.genre_id
           GROUP BY g.game_id, d.name, d.dev_id, b.metacritic, x.expansion_type, x.base_game_id, bg.title
           ORDER BY g.title"""
    )
    cat_devs = q(
        """SELECT d.dev_id, d.name, d.country, COUNT(g.game_id) AS games
           FROM DEVELOPER d LEFT JOIN GAME g ON g.dev_id = d.dev_id
           GROUP BY d.dev_id ORDER BY d.name"""
    )
    cat_genres = q(
        """SELECT gen.genre_id, gen.name, COUNT(gg.game_id) AS games
           FROM GENRE gen LEFT JOIN GAME_GENRE gg ON gg.genre_id = gen.genre_id
           GROUP BY gen.genre_id ORDER BY gen.name"""
    )
    cat_platforms = q(
        """SELECT p.platform_id, p.name, p.platform_type, COUNT(e.entry_id) AS entries
           FROM PLATFORM p LEFT JOIN USER_LIB_ENTRY e ON e.platform_id = p.platform_id
           GROUP BY p.platform_id ORDER BY p.name"""
    )
    watchers = q(
        """SELECT w.watcher_id, w.entry_id, w.game_title, w.player_name, w.stat_key, w.stat_label,
                  w.stat_unit, w.category, w.source_type, w.source_target, w.extractor, w.enabled,
                  g.title AS linked_title
           FROM STAT_WATCHER w
           LEFT JOIN USER_LIB_ENTRY e ON e.entry_id = w.entry_id
           LEFT JOIN GAME g ON g.game_id = e.game_id
           WHERE w.user_id = %s ORDER BY w.created_at DESC""",
        (user_id,),
    )
    peers = q(
        """SELECT sp.peer_id, sp.entry_id, sp.peer_name, sp.peer_source, sp.matched_user_id,
                  g.title AS game_title, e.storefront,
                  u.first_name AS matched_first, u.last_name AS matched_last
           FROM SESSION_PEER sp
           JOIN USER_LIB_ENTRY e ON e.entry_id = sp.entry_id
           JOIN GAME g ON g.game_id = e.game_id
           LEFT JOIN USERS u ON u.user_id = sp.matched_user_id
           WHERE e.user_id = %s AND sp.session_num IS NULL
           ORDER BY sp.last_seen DESC LIMIT 60""",
        (user_id,),
    )
    logins = q(
        """SELECT login_id, logged_in_at, is_active, rig_name
           FROM USER_LOGIN WHERE user_id = %s ORDER BY logged_in_at DESC LIMIT 10""",
        (user_id,),
    )

    known_rigs = monitor_service.build_known_rigs(state, rig_rows)
    active_devices = monitor_service.get_active_devices(state)
    return jsonify({
        "ok": True,
        "user": dict(user_row),
        "monitor": {
            "agent_online": monitor_service.is_agent_online(state),
            "last_seen": state.get("last_seen"),
            "public_url": global_state.get("public_url") or _preferred_server_url(),
            "selected_rig": state.get("selected_rig"),
            "known_rigs": known_rigs,
            "active_devices": active_devices,
            "pc_specs": state.get("pc_specs") or {},
            "readiness": state.get("readiness") or {},
            "active_session": state.get("active_session"),
            "last_saved_session": state.get("last_saved_session"),
            "installed_games": state.get("installed_games") or [],
            "custom_rules": state.get("custom_rules") or [],
            "rigs_live": state.get("rigs_live") or {},
        },
        "rigs": [dict(r) for r in rig_rows],
        "library": [
            {
                "entry_id": r["entry_id"],
                "game_id": r["game_id"],
                "platform_id": r["platform_id"],
                "ownership_fmt": r["ownership_fmt"],
                "title": r["title"],
                "release_year": int(r["release_year"] or 0),
                "est_hours": float(r["est_hours"] or 0),
                "game_type": r["game_type"],
                "developer": r["developer"],
                "genre": r["genre"] or "",
                "storefront": r["storefront"],
                "platform": r["platform"],
                "platform_type": r["platform_type"],
                "status": r["status"],
                "rating": r["rating"],
                "hours_played": float(r["hours_played"] or 0),
                "completion_pct": float(r["completion_pct"] or 0),
            }
            for r in library_rows
        ],
        "recent_sessions": [
            {
                "title": r["title"],
                "entry_id": r["entry_id"],
                "session_num": r["session_num"],
                "player_name": r["player_name"] or "",
                "avg_fps": float(r["avg_fps"]),
                "avg_cpu": float(r["avg_cpu"]),
                "avg_gpu": float(r["avg_gpu"]),
                "peak_vram": int(r["peak_vram"]),
                "graphics_preset": r["graphics_preset"],
                "rig_name": r["rig_name"],
                "minutes": int(r["minutes"]),
                "start_time": r["start_time"].strftime("%b %d %H:%M"),
            }
            for r in session_rows
        ],
        "identities": [dict(r) for r in identities],
        "game_stats": [
            {
                "stat_id": r["stat_id"],
                "entry_id": r["entry_id"],
                "game_title": r["game_title"],
                "player_name": r["player_name"] or "",
                "category": r["category"],
                "stat_label": r["stat_label"],
                "stat_value": r["stat_value"],
                "stat_unit": r["stat_unit"] or "",
                "source": r["source"],
            }
            for r in stat_rows
        ],
        "friends": [
            {
                "user_id": r["user_id"],
                "first_name": r["first_name"],
                "last_name": r["last_name"],
                "email": r["email"] or "",
                "nickname": r["nickname"] or "",
                "handles": r["handles"] or "",
                "status": r["status"],
                "direction": r["direction"],
                "entries_count": int(r["entries_count"] or 0),
                "hours_total": float(r["hours_total"] or 0),
            }
            for r in friend_rows
        ],
        "dashboard": {
            "total_entries": int(dash_totals.get("total_entries") or 0),
            "completed": int(dash_totals.get("completed") or 0),
            "completion_rate": round(float(dash_totals.get("completion_rate") or 0), 1),
            "avg_rating": round(float(dash_totals["avg_rating"]), 1) if dash_totals.get("avg_rating") is not None else None,
            "total_hours": round(float(dash_totals.get("total_hours") or 0), 1),
            "longest_played": round(float(dash_totals.get("longest_played") or 0), 1),
            "backlog": int(dash_totals.get("backlog") or 0),
            "playing": int(dash_totals.get("playing") or 0),
            "dropped": int(dash_totals.get("dropped") or 0),
            "genres": [
                {"name": g_row["name"], "games": int(g_row["games"]), "hours": round(float(g_row["hours"] or 0), 1)}
                for g_row in dash_genres
            ],
            "top_games": [
                {
                    "title": t_row["title"],
                    "hours_played": round(float(t_row["hours_played"] or 0), 1),
                    "completion_pct": round(float(t_row["completion_pct"] or 0), 1),
                    "status": t_row["status"],
                }
                for t_row in dash_top
            ],
        },
        "performance": [
            {
                "rig_name": p_row["rig_name"],
                "title": p_row["title"],
                "sessions": int(p_row["sessions"]),
                "cpu": float(p_row["cpu"] or 0),
                "gpu": float(p_row["gpu"] or 0),
                "fps": float(p_row["fps"] or 0),
                "max_vram": int(p_row["max_vram"] or 0),
                "verdict": p_row["verdict"],
            }
            for p_row in perf_rows
        ],
        "catalog": {
            "games": [
                {
                    "game_id": g_row["game_id"],
                    "title": g_row["title"],
                    "release_year": int(g_row["release_year"]),
                    "est_hours": float(g_row["est_hours"]),
                    "game_type": g_row["game_type"],
                    "developer": g_row["developer"],
                    "dev_id": g_row["dev_id"],
                    "metacritic": g_row["metacritic"],
                    "expansion_type": g_row["expansion_type"] or "",
                    "base_title": g_row["base_title"] or "",
                    "genres": g_row["genres"] or "",
                    "owners": int(g_row["owners"] or 0),
                }
                for g_row in cat_games
            ],
            "developers": [dict(d) for d in cat_devs],
            "genres": [dict(gn) for gn in cat_genres],
            "platforms": [dict(pl) for pl in cat_platforms],
        },
        "watchers": [
            {
                "watcher_id": w["watcher_id"],
                "entry_id": w["entry_id"],
                "game_title": w["linked_title"] or w["game_title"],
                "player_name": w["player_name"] or "",
                "stat_label": w["stat_label"],
                "stat_unit": w["stat_unit"] or "",
                "category": w["category"],
                "source_type": w["source_type"],
                "source_target": w["source_target"],
                "extractor": w["extractor"],
                "enabled": bool(w["enabled"]),
            }
            for w in watchers
        ],
        "peers": [
            {
                "peer_id": p["peer_id"],
                "entry_id": p["entry_id"],
                "peer_name": p["peer_name"],
                "peer_source": p["peer_source"],
                "game_title": p["game_title"],
                "storefront": p["storefront"],
                "matched_name": (f"{p['matched_first']} {p['matched_last']}".strip() if p["matched_first"] else ""),
            }
            for p in peers
        ],
        "logins": [
            {
                "login_id": lg["login_id"],
                "logged_in_at": lg["logged_in_at"].strftime("%b %d, %Y %H:%M"),
                "is_active": bool(lg["is_active"]),
                "rig_name": lg["rig_name"] or "",
            }
            for lg in logins
        ],
        "admin_users": [
            {
                "user_id": au["user_id"],
                "first_name": au["first_name"],
                "last_name": au["last_name"],
                "name": f"{au['first_name']} {au['last_name']}".strip(),
                "email": au["email"],
                "is_admin": bool(au["is_admin"]),
                "has_founder_pass": bool(au["has_founder_pass"]),
                "is_banned": bool(au.get("is_banned")),
                "plan_tier": au["plan_tier"] or "free",
                "rigs": int(au["rigs"] or 0),
                "entries": int(au["entries"] or 0),
                "games": int(au["entries"] or 0),
            }
            for au in q(
                """SELECT u.user_id, u.first_name, u.last_name, u.email,
                          u.is_admin, u.has_founder_pass, COALESCE(u.is_banned, FALSE) AS is_banned, u.plan_tier,
                          (SELECT COUNT(*) FROM RIG_PROFILE r WHERE r.user_id = u.user_id) AS rigs,
                          (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS entries
                   FROM USERS u ORDER BY u.user_id"""
            )
        ] if user_row.get("is_admin") else [],
        "admin_billing": _agent_admin_billing_snapshot(user_id) if user_row.get("is_admin") else {},
    })


@app.post("/api/agent/register-rig")
def api_agent_register_rig():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    data = request.get_json(silent=True) or {}
    specs = data.get("specs") or {}
    readiness = data.get("readiness") or {}
    identities = data.get("player_identities") or []
    user_id = _agent_user_id()
    rig_id = None
    if user_id and specs:
        try:
            rig_id = monitor_service.ensure_rig(tx, user_id, specs, RESOLUTIONS)
        except DBError as e:
            return jsonify({"ok": False, "error": str(e)}), 400
    if user_id and identities:
        try:
            monitor_service.sync_player_identities(tx, user_id, identities)
        except DBError:
            pass

    def _upd(s):
        rig_name = specs.get("rig_name") or data.get("rig_name")
        monitor_service.merge_rig_telemetry(s, rig_name, specs=specs, readiness=readiness)
        if identities:
            s["player_identities"] = identities

    monitor_service.update_state(_upd, user_id=user_id)
    return jsonify({"ok": True, "user_id": user_id, "rig_id": rig_id})


@app.post("/api/agent/installed-games")
def api_agent_installed_games():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    data = request.get_json(silent=True) or {}
    games = monitor_service.clean_game_list(data.get("games") or [])
    identities = data.get("player_identities") or []
    pre_stats = data.get("discovered_stats") or []
    scan_id = data.get("scan_id")
    rig_name = data.get("rig_name")
    user_id = _agent_user_id()

    def _upd(s):
        monitor_service.merge_rig_telemetry(s, rig_name, installed_games=games)
        if identities:
            s["player_identities"] = identities
        if scan_id is not None:
            try:
                s["scan_completed_id"] = max(int(s.get("scan_completed_id") or 0), int(scan_id))
            except (TypeError, ValueError):
                pass

    monitor_service.update_state(_upd, user_id=user_id)
    added = 0
    if user_id and games:
        try:
            _, added = monitor_service.sync_installed_games(tx, user_id, games, FORMATS)
            if identities:
                monitor_service.sync_player_identities(tx, user_id, identities)
            monitor_service.sync_itch_butler_stats(tx, user_id, FORMATS)
            for grp in pre_stats:
                title = monitor_service.clean_game_title(grp.get("game_title"))
                stats_items = grp.get("stats") or []
                if title and stats_items:
                    ent = monitor_service.ensure_game_and_entry(
                        tx, user_id, {"title": title, "storefront": grp.get("storefront") or "PC"},
                        FORMATS, mark_playing=False,
                    )
                    monitor_service.save_game_stats(
                        tx, ent["entry_id"], None, grp.get("player_name") or "", stats_items
                    )
                    if grp.get("peers"):
                        monitor_service.sync_session_peers(tx, ent["entry_id"], None, grp["peers"])
        except DBError as e:
            return jsonify({"ok": False, "error": str(e)}), 400
    return jsonify({"ok": True, "count": len(games), "added": added})


@app.get("/friends")
def friends_hub():
    qtxt = (request.args.get("q") or "").strip()
    friends = q(
        """SELECT u.user_id, u.first_name, u.last_name, u.email, u.last_login,
                  f.friendship_id, f.nickname, f.created_at AS friend_since,
                  (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS game_count,
                  (SELECT COALESCE(ROUND(SUM(pr.hours_played), 1), 0)
                   FROM LIB_ENTRY_PROGRESS pr
                   WHERE pr.entry_id IN (SELECT entry_id FROM USER_LIB_ENTRY WHERE user_id = u.user_id)) AS total_hours,
                  (SELECT COUNT(*) FROM RIG_PROFILE r WHERE r.user_id = u.user_id) AS rig_count,
                  STRING_AGG(DISTINCT pid.player_name, ', ') AS handles
           FROM FRIENDSHIP f
           JOIN USERS u ON u.user_id = f.friend_user_id
           LEFT JOIN PLAYER_IDENTITY pid ON pid.user_id = u.user_id
           WHERE f.user_id = %s
           GROUP BY u.user_id, f.friendship_id
           ORDER BY u.first_name, u.last_name""",
        (uid(),),
    )
    incoming = q(
        """SELECT u.user_id, u.first_name, u.last_name, u.email, u.last_login, f.created_at,
                  STRING_AGG(DISTINCT pid.player_name, ', ') AS handles
           FROM FRIENDSHIP f
           JOIN USERS u ON u.user_id = f.user_id
           LEFT JOIN PLAYER_IDENTITY pid ON pid.user_id = u.user_id
           WHERE f.friend_user_id = %s
             AND NOT EXISTS (
                 SELECT 1 FROM FRIENDSHIP f2
                 WHERE f2.user_id = %s AND f2.friend_user_id = f.user_id
             )
           GROUP BY u.user_id, f.created_at
           ORDER BY f.created_at DESC""",
        (uid(), uid()),
    )
    disc_sql = """
        SELECT u.user_id, u.first_name, u.last_name, u.email, u.last_login,
               STRING_AGG(DISTINCT pid.player_name, ', ') AS handles,
               (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS game_count
        FROM USERS u
        LEFT JOIN PLAYER_IDENTITY pid ON pid.user_id = u.user_id
        WHERE u.user_id <> %s
          AND NOT EXISTS (SELECT 1 FROM FRIENDSHIP f WHERE f.user_id = %s AND f.friend_user_id = u.user_id)"""
    disc_args = [uid(), uid()]
    if qtxt:
        pat = f"%{qtxt}%"
        disc_sql += " AND (u.first_name ILIKE %s OR u.last_name ILIKE %s OR u.email ILIKE %s OR pid.player_name ILIKE %s)"
        disc_args.extend([pat, pat, pat, pat])
    disc_sql += " GROUP BY u.user_id ORDER BY u.first_name, u.last_name LIMIT 30"
    discover = q(disc_sql, disc_args)

    recent_peers = q(
        """SELECT sp.*, g.title AS game_title, e.storefront,
                  u.first_name AS matched_first, u.last_name AS matched_last, u.email AS matched_email,
                  EXISTS (SELECT 1 FROM FRIENDSHIP f WHERE f.user_id = %s AND f.friend_user_id = sp.matched_user_id) AS is_friend
           FROM SESSION_PEER sp
           JOIN USER_LIB_ENTRY e ON e.entry_id = sp.entry_id
           JOIN GAME g ON g.game_id = e.game_id
           LEFT JOIN USERS u ON u.user_id = sp.matched_user_id
           WHERE e.user_id = %s AND sp.session_num IS NULL
           ORDER BY sp.last_seen DESC LIMIT 60""",
        (uid(), uid()),
    )
    entries = q("""
        SELECT e.entry_id, g.title, e.storefront
        FROM USER_LIB_ENTRY e JOIN GAME g ON g.game_id = e.game_id
        WHERE e.user_id = %s ORDER BY g.title""", (uid(),))
    return render_template(
        "friends.html",
        friends=friends, incoming=incoming, discover=discover,
        recent_peers=recent_peers, entries=entries, qtxt=qtxt,
    )


@app.post("/friends/add")
def friends_add():
    fm = request.form
    target_uid = fm.get("friend_user_id", type=int)
    ident_query = (fm.get("email_or_handle") or "").strip()
    nickname = (fm.get("nickname") or "").strip()[:80] or None

    if not target_uid and ident_query:
        row = q(
            """SELECT DISTINCT u.user_id FROM USERS u
               LEFT JOIN PLAYER_IDENTITY pid ON pid.user_id = u.user_id
               WHERE LOWER(u.email) = LOWER(%s)
                  OR LOWER(pid.player_name) = LOWER(%s)
                  OR LOWER(u.first_name || ' ' || u.last_name) = LOWER(%s)
               LIMIT 1""",
            (ident_query, ident_query, ident_query),
            one=True,
        )
        if row:
            target_uid = row["user_id"]

    if not target_uid:
        flash("No registered GameVault user matched that email, name, or player handle.", "error")
        return redirect(request.referrer or url_for("friends_hub"))
    if target_uid == uid():
        flash("You cannot add yourself as a friend.", "error")
        return redirect(request.referrer or url_for("friends_hub"))
    if not (g.user.get("has_founder_pass") or g.user.get("is_admin")):
        fcnt = q("SELECT COUNT(*) AS c FROM FRIENDSHIP WHERE user_id = %s", (uid(),), one=True)["c"]
        if fcnt >= 5:
            flash("Vault Basic (Free) supports up to 5 friends. Unlock the Founder's Pass for unlimited friends.", "error")
            return redirect(request.referrer or url_for("friends_hub"))

    target = q("SELECT user_id, first_name, last_name FROM USERS WHERE user_id = %s", (target_uid,), one=True)
    if not target:
        flash("User account not found.", "error")
        return redirect(request.referrer or url_for("friends_hub"))
    try:
        with tx() as cur:
            cur.execute(
                """INSERT INTO FRIENDSHIP(user_id, friend_user_id, status, nickname)
                   VALUES (%s, %s, 'Accepted', %s)
                   ON CONFLICT (user_id, friend_user_id)
                   DO UPDATE SET status = 'Accepted',
                                 nickname = COALESCE(EXCLUDED.nickname, FRIENDSHIP.nickname)""",
                (uid(), target_uid, nickname),
            )
        flash(f"Added {target['first_name']} {target['last_name']} to your friends list!", "ok")
    except DBError as e:
        db_error(e)
    return redirect(request.referrer or url_for("friends_hub"))


@app.post("/friends/remove/<int:friend_id>")
def friends_remove(friend_id):
    with tx() as cur:
        cur.execute("DELETE FROM FRIENDSHIP WHERE user_id = %s AND friend_user_id = %s", (uid(), friend_id))
    flash("Removed friend from your friends list.", "ok")
    return redirect(url_for("friends_hub"))


@app.post("/friends/peer/add")
def friends_peer_add():
    fm = request.form
    entry_id = fm.get("entry_id", type=int)
    pname = (fm.get("peer_name") or "").strip()[:100]
    psrc = (fm.get("peer_source") or "Manual").strip()[:60]
    if not entry_id or not pname:
        flash("Game and teammate username are required.", "error")
        return redirect(request.referrer or url_for("friends_hub"))
    owned = q("SELECT entry_id FROM USER_LIB_ENTRY WHERE entry_id = %s AND user_id = %s", (entry_id, uid()), one=True)
    if not owned:
        flash("Library entry not found.", "error")
        return redirect(url_for("friends_hub"))
    try:
        monitor_service.sync_session_peers(tx, entry_id, None, [{"peer_name": pname, "peer_source": psrc}])
        flash(f"Tagged teammate '{pname}' for this game.", "ok")
    except DBError as e:
        db_error(e)
    return redirect(request.referrer or url_for("friends_hub"))


@app.post("/friends/peer/<int:peer_id>/delete")
def friends_peer_delete(peer_id):
    with tx() as cur:
        cur.execute("""
            DELETE FROM SESSION_PEER sp USING USER_LIB_ENTRY e
            WHERE sp.entry_id = e.entry_id AND sp.peer_id = %s AND e.user_id = %s""", (peer_id, uid()))
    flash("Removed teammate entry.", "ok")
    return redirect(request.referrer or url_for("friends_hub"))


@app.get("/friends/<int:friend_id>")
def friend_detail(friend_id):
    if friend_id == uid():
        return redirect(url_for("accounts"))
    rel = q(
        "SELECT * FROM FRIENDSHIP WHERE user_id = %s AND friend_user_id = %s",
        (uid(), friend_id),
        one=True,
    )
    if not rel:
        flash("Add this player as a friend first to view their profile page.", "error")
        return redirect(url_for("friends_hub"))
    friend = q("SELECT user_id, first_name, last_name, email, registered_date, last_login FROM USERS WHERE user_id = %s", (friend_id,), one=True)
    if not friend:
        flash("Friend account not found.", "error")
        return redirect(url_for("friends_hub"))
    rigs = q(
        """SELECT r.*, STRING_AGG(s.resolution, ', ' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res
           FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
           WHERE r.user_id = %s GROUP BY r.rig_id ORDER BY r.rig_name""",
        (friend_id,),
    )
    identities = q("SELECT * FROM PLAYER_IDENTITY WHERE user_id = %s ORDER BY platform_name, player_name", (friend_id,))
    entries = q(
        """SELECT e.entry_id, g.title, e.storefront, e.status, p.name AS platform, pr.hours_played, pr.completion_pct
           FROM USER_LIB_ENTRY e
           JOIN GAME g ON g.game_id = e.game_id
           JOIN PLATFORM p ON p.platform_id = e.platform_id
           JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
           WHERE e.user_id = %s ORDER BY pr.hours_played DESC, g.title""",
        (friend_id,),
    )
    sessions = q(
        """SELECT g.title, s.session_num, s.player_name, s.start_time, s.avg_fps, r.rig_name,
                  GREATEST(1, ROUND(EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60))::int AS minutes
           FROM PLAY_SESSION s
           JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
           JOIN GAME g ON g.game_id = e.game_id
           JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
           WHERE e.user_id = %s ORDER BY s.start_time DESC LIMIT 12""",
        (friend_id,),
    )
    stat_rows = q(
        """SELECT gs.*, g.title AS game_title, e.storefront, p.name AS platform
           FROM GAME_STAT gs
           JOIN USER_LIB_ENTRY e ON e.entry_id = gs.entry_id
           JOIN GAME g ON g.game_id = e.game_id
           JOIN PLATFORM p ON p.platform_id = e.platform_id
           WHERE e.user_id = %s AND gs.session_num IS NULL
           ORDER BY g.title, gs.category, gs.stat_label""",
        (friend_id,),
    )
    peer_rows = q(
        """SELECT sp.* FROM SESSION_PEER sp
           JOIN USER_LIB_ENTRY e ON e.entry_id = sp.entry_id
           WHERE e.user_id = %s AND sp.session_num IS NULL
           ORDER BY sp.last_seen DESC""",
        (friend_id,),
    )
    organized_games = monitor_service.organize_stats_by_game(stat_rows, peer_rows, entries)
    return render_template(
        "friend_detail.html",
        friend=friend, rel=rel, rigs=rigs, identities=identities,
        entries=entries, sessions=sessions, organized_games=organized_games,
    )


@app.post("/api/game/telemetry")
def api_game_telemetry():
    """Optional webhook allowing any indie game / mod to push stats + teammate names directly."""
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    data = request.get_json(silent=True) or {}
    user_id = _agent_user_id()
    if not user_id:
        return jsonify({"ok": False, "error": "No logged-in or active user"}), 400
    title = monitor_service.clean_game_title(data.get("title") or data.get("game"))[:150]
    if not title:
        return jsonify({"ok": False, "error": "title is required"}), 400
    player_name = monitor_service.fix_mojibake((data.get("player_name") or "").strip())[:100]
    storefront = monitor_service.fix_mojibake((data.get("storefront") or "itch.io").strip())[:50]
    try:
        ent = monitor_service.ensure_game_and_entry(
            tx, user_id,
            {"title": title, "storefront": storefront, "developer": data.get("developer") or storefront, "genre": data.get("genre") or "Indie"},
            FORMATS, mark_playing=bool(data.get("playing", True)),
        )
        raw_stats = data.get("stats")
        stats_list = []
        if isinstance(raw_stats, dict):
            for k, v in raw_stats.items():
                stats_list.append({"stat_key": str(k), "stat_label": str(k).replace("_", " ").title(), "stat_value": v, "category": "Gameplay", "source": data.get("source") or f"{title} Telemetry"})
        elif isinstance(raw_stats, list):
            stats_list = raw_stats
        n_stats = monitor_service.save_game_stats(tx, ent["entry_id"], None, player_name, stats_list)
        n_peers = monitor_service.sync_session_peers(tx, ent["entry_id"], None, data.get("peers") or [])
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400
    return jsonify({"ok": True, "entry_id": ent["entry_id"], "stats_saved": n_stats, "peers_saved": n_peers})


@app.post("/api/agent/heartbeat")
def api_agent_heartbeat():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    data = request.get_json(silent=True) or {}
    specs = data.get("specs") or {}
    readiness = data.get("readiness") or {}
    active = monitor_service.clean_active_session(data.get("active_session"))
    user_id = _agent_user_id()
    state = monitor_service.read_state(user_id)

    checkpoint_result = None
    if active and user_id:
        game_title_low = ((active.get("game") or {}).get("title") or "").strip().lower()
        if "endless decay" in game_title_low:
            ed_stats, ed_peers = monitor_service.fetch_endless_decay_lobby_peers(active.get("player_name") or "")
            if ed_stats:
                active["in_game_stats"] = (active.get("in_game_stats") or []) + ed_stats
            if ed_peers:
                active["session_peers"] = (active.get("session_peers") or []) + ed_peers

        rig_key = (specs.get("rig_name") or data.get("rig_name") or "").strip()
        rig_entry = (state.get("rigs_live") or {}).get(rig_key) if rig_key else None
        prev = (rig_entry or {}).get("active_session") or {}
        last_cp = prev.get("last_checkpoint_ts")
        should_cp = False
        if active.get("open_now") or not active.get("session_num") or not last_cp:
            should_cp = True
        else:
            try:
                should_cp = (datetime.now() - datetime.fromisoformat(last_cp)).total_seconds() >= 4
            except ValueError:
                should_cp = True
        if should_cp:
            try:
                checkpoint_result = monitor_service.save_agent_session(
                    tx, q, user_id, {
                        "rig": specs,
                        "game": active.get("game") or {},
                        "start_time": active.get("start_time"),
                        "end_time": active.get("end_time") or datetime.now().isoformat(timespec="seconds"),
                        "avg_fps": active.get("avg_fps", 0),
                        "avg_cpu": active.get("avg_cpu", 0),
                        "avg_gpu": active.get("avg_gpu", 0),
                        "peak_vram": active.get("peak_vram", 0),
                        "driver_version": active.get("driver_version") or specs.get("driver_version"),
                        "game_version": active.get("game_version"),
                        "graphics_preset": active.get("graphics_preset", "Custom"),
                        "player_name": active.get("player_name"),
                        "in_game_stats": active.get("in_game_stats") or [],
                        "session_peers": active.get("session_peers") or [],
                        "session_num": active.get("session_num"),
                    },
                    RESOLUTIONS, FORMATS, PRESETS,
                )
                active["entry_id"] = checkpoint_result["entry_id"]
                active["session_num"] = checkpoint_result["session_num"]
                active["game_id"] = checkpoint_result["game_id"]
                active["rig_id"] = checkpoint_result["rig_id"]
                active["hours_played"] = checkpoint_result["hours_played"]
                active["completion_pct"] = checkpoint_result["completion_pct"]
                active["last_checkpoint_ts"] = datetime.now().isoformat(timespec="seconds")
            except DBError as e:
                active["db_error"] = str(e)
        elif prev.get("last_checkpoint_ts") and active.get("session_num") == prev.get("session_num"):
            active["last_checkpoint_ts"] = prev.get("last_checkpoint_ts")

    def _upd(s):
        rig_name = specs.get("rig_name") or data.get("rig_name")
        monitor_service.merge_rig_telemetry(s, rig_name, specs=specs, readiness=readiness, active_session=active)

    monitor_service.update_state(_upd, user_id=user_id)
    return jsonify({
        "ok": True,
        "user_id": user_id,
        "checkpoint": checkpoint_result,
        "session_num": active.get("session_num") if active else None,
        "entry_id": active.get("entry_id") if active else None,
        "scan_requested_id": int(state.get("scan_requested_id") or 0),
    })


@app.post("/api/agent/session")
def api_agent_session():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    data = request.get_json(silent=True) or {}
    user_id = _agent_user_id()
    if not user_id:
        return jsonify({"ok": False, "error": "No user exists in USERS"}), 400
    if isinstance(data.get("game"), dict):
        data["game"] = monitor_service.clean_game_item(data["game"]) or data["game"]
    if data.get("player_name"):
        data["player_name"] = monitor_service.fix_mojibake(data["player_name"]).strip()[:100]
    game_title_low = ((data.get("game") or {}).get("title") or "").strip().lower()
    if "endless decay" in game_title_low:
        ed_stats, ed_peers = monitor_service.fetch_endless_decay_lobby_peers(data.get("player_name") or "")
        if ed_stats:
            data["in_game_stats"] = (data.get("in_game_stats") or []) + ed_stats
        if ed_peers:
            data["session_peers"] = (data.get("session_peers") or []) + ed_peers
    try:
        saved = monitor_service.save_agent_session(
            tx, q, user_id, data, RESOLUTIONS, FORMATS, PRESETS
        )
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400

    def _finish(s):
        rig_name = (data.get("rig") or {}).get("rig_name") or data.get("rig_name")
        monitor_service.merge_rig_telemetry(s, rig_name, specs=data.get("rig") or None, active_session=None)
        s["last_saved_session"] = {
            **saved,
            "saved_at": datetime.now().isoformat(timespec="seconds"),
        }

    monitor_service.update_state(_finish, user_id=user_id)
    return jsonify({"ok": True, "saved": saved})


@app.post("/api/agent/select-rig")
def api_agent_select_rig():
    if g.db_down:
        return jsonify({"ok": False, "error": g.db_down}), 503
    user_id = _agent_user_id()
    if not user_id:
        return jsonify({"ok": False, "error": "No user associated with this monitor key."}), 400
    data = request.get_json(silent=True) or {}
    rig_name = (data.get("rig_name") or "").strip()
    db_rig = None
    if rig_name and rig_name.lower() != "auto":
        db_rig = q(
            """SELECT r.*, STRING_AGG(s.resolution, ',' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res
               FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
               WHERE r.user_id = %s AND r.rig_name = %s GROUP BY r.rig_id""",
            (user_id, rig_name),
            one=True,
        )
    st = monitor_service.select_tracked_rig(user_id, rig_name, db_rig=db_rig)
    return jsonify({"ok": True, "selected_rig": st.get("selected_rig")})


@app.get("/api/agent/status")
def api_agent_status():
    global_state = monitor_service.read_state()
    if not g.user:
        return jsonify({
            "ok": True,
            "authenticated": False,
            "public_url": global_state.get("public_url"),
        })
    user_id = uid()
    state = monitor_service.read_state(user_id)
    rigs_db = q(
        """SELECT r.*, STRING_AGG(s.resolution, ', ' ORDER BY array_position(ARRAY['720p','1080p','1440p','4K']::varchar[], s.resolution)) AS res,
                  (SELECT COUNT(*) FROM PLAY_SESSION p WHERE p.rig_id = r.rig_id) AS sessions
           FROM RIG_PROFILE r LEFT JOIN RIG_SUPPORTED_RES s ON s.rig_id = r.rig_id
           WHERE r.user_id = %s GROUP BY r.rig_id ORDER BY r.rig_name""",
        (user_id,),
    )
    known_rigs = monitor_service.build_known_rigs(state, rigs_db)
    recent = [
        {
            "title": r["title"],
            "session_num": r["session_num"],
            "entry_id": r["entry_id"],
            "player_name": r["player_name"],
            "avg_fps": float(r["avg_fps"]),
            "avg_cpu": float(r["avg_cpu"]),
            "avg_gpu": float(r["avg_gpu"]),
            "peak_vram": r["peak_vram"],
            "minutes": r["minutes"],
            "start_time": r["start_time"].strftime("%b %d, %Y %H:%M"),
        }
        for r in q(
            """SELECT g.title, s.entry_id, s.session_num, s.player_name, s.avg_fps, s.avg_cpu, s.avg_gpu,
                      s.peak_vram, s.start_time,
                      GREATEST(1, ROUND(EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60))::int AS minutes
               FROM PLAY_SESSION s
                    JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id
                    JOIN GAME g ON g.game_id = e.game_id
               WHERE e.user_id = %s
               ORDER BY s.end_time DESC LIMIT 5""",
            (user_id,),
        )
    ]
    return jsonify({
        "ok": True,
        "authenticated": True,
        "agent_online": monitor_service.is_agent_online(state),
        "last_seen": state.get("last_seen"),
        "active_user": {"user_id": g.user["user_id"], "first_name": g.user["first_name"], "last_name": g.user["last_name"]},
        "pc_specs": state.get("pc_specs") or {},
        "readiness": state.get("readiness") or {},
        "active_session": state.get("active_session"),
        "last_saved_session": state.get("last_saved_session"),
        "rigs_live": state.get("rigs_live") or {},
        "selected_rig": state.get("selected_rig"),
        "known_rigs": known_rigs,
        "active_devices": monitor_service.get_active_devices(state),
        "public_url": global_state.get("public_url"),
        "recent_sessions": recent,
    })


def _require_agent_user():
    if g.db_down:
        return None, (jsonify({"ok": False, "error": g.db_down}), 503)
    user_id = _agent_user_id()
    if not user_id:
        return None, (jsonify({"ok": False, "error": "No user associated with this monitor key."}), 401)
    return user_id, None


@app.post("/api/agent/library/add")
def api_agent_library_add():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    game_id = d.get("game_id")
    platform_id = d.get("platform_id")
    ownership_fmt = (d.get("ownership_fmt") or "Digital").strip()
    storefront = (d.get("storefront") or "").strip()
    status = (d.get("status") or "Backlog").strip()
    if not game_id or not platform_id or not storefront:
        return jsonify({"ok": False, "error": "Game, platform, and storefront are required."}), 400
    try:
        ex(
            """INSERT INTO USER_LIB_ENTRY(user_id, game_id, platform_id, ownership_fmt, storefront, status)
               VALUES (%s, %s, %s, %s, %s, %s)""",
            (user_id, int(game_id), int(platform_id), ownership_fmt, storefront, status),
        )
        return jsonify({"ok": True})
    except psycopg.errors.UniqueViolation:
        return jsonify({"ok": False, "error": "You already own this game on that platform and storefront."}), 400
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/library/<int:entry_id>/edit")
def api_agent_library_edit(entry_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    status = (d.get("status") or "").strip()
    rating = d.get("rating")
    rating_val = None if (rating is None or str(rating).strip() == "") else int(rating)
    try:
        ex(
            "UPDATE USER_LIB_ENTRY SET status = %s, rating = %s WHERE entry_id = %s AND user_id = %s",
            (status, rating_val, entry_id, user_id),
        )
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/library/<int:entry_id>/delete")
def api_agent_library_delete(entry_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    ex("DELETE FROM USER_LIB_ENTRY WHERE entry_id = %s AND user_id = %s", (entry_id, user_id))
    return jsonify({"ok": True})


@app.get("/api/agent/library/<int:entry_id>")
def api_agent_library_detail(entry_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    entry = q(
        """SELECT e.entry_id, g.title, g.est_hours, g.release_year, p.name AS platform, d.name AS developer,
                  e.storefront, e.ownership_fmt, e.status, e.rating, pr.hours_played, pr.completion_pct
           FROM USER_LIB_ENTRY e JOIN GAME g ON g.game_id = e.game_id
                JOIN PLATFORM p ON p.platform_id = e.platform_id
                JOIN DEVELOPER d ON d.dev_id = g.dev_id
                JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
           WHERE e.entry_id = %s AND e.user_id = %s""",
        (entry_id, user_id),
        one=True,
    )
    if not entry:
        return jsonify({"ok": False, "error": "Library entry not found."}), 404
    sessions = q(
        """SELECT s.session_num, s.start_time, s.end_time, s.avg_fps, s.avg_cpu, s.avg_gpu,
                  s.peak_vram, s.driver_version, s.game_version, s.graphics_preset, s.player_name, r.rig_name,
                  GREATEST(1, ROUND(EXTRACT(EPOCH FROM (s.end_time - s.start_time)) / 60))::int AS minutes
           FROM PLAY_SESSION s JOIN RIG_PROFILE r ON r.rig_id = s.rig_id
           WHERE s.entry_id = %s ORDER BY s.session_num DESC LIMIT 50""",
        (entry_id,),
    )
    stats = q(
        """SELECT stat_id, player_name, stat_label, stat_value, stat_unit, category, source
           FROM GAME_STAT WHERE entry_id = %s AND session_num IS NULL
           ORDER BY category, stat_label""",
        (entry_id,),
    )
    return jsonify({
        "ok": True,
        "entry": {
            "entry_id": entry["entry_id"],
            "title": entry["title"],
            "developer": entry["developer"],
            "release_year": int(entry["release_year"]),
            "est_hours": float(entry["est_hours"]),
            "platform": entry["platform"],
            "storefront": entry["storefront"],
            "ownership_fmt": entry["ownership_fmt"],
            "status": entry["status"],
            "rating": entry["rating"],
            "hours_played": float(entry["hours_played"] or 0),
            "completion_pct": float(entry["completion_pct"] or 0),
        },
        "sessions": [
            {
                "session_num": s["session_num"],
                "rig_name": s["rig_name"],
                "start_time": s["start_time"].strftime("%b %d %H:%M"),
                "minutes": int(s["minutes"]),
                "avg_fps": float(s["avg_fps"]),
                "avg_cpu": float(s["avg_cpu"]),
                "avg_gpu": float(s["avg_gpu"]),
                "peak_vram": int(s["peak_vram"]),
                "graphics_preset": s["graphics_preset"],
                "driver_version": s["driver_version"],
                "game_version": s["game_version"],
                "player_name": s["player_name"] or "",
            }
            for s in sessions
        ],
        "stats": [dict(st) for st in stats],
    })


@app.post("/api/agent/sessions/new")
def api_agent_session_create():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    entry_id = d.get("entry_id")
    rig_id = d.get("rig_id")
    if not entry_id or not rig_id:
        return jsonify({"ok": False, "error": "PC game entry and rig are required."}), 400
    try:
        start = datetime.fromisoformat((d.get("start_time") or "").strip())
        end = datetime.fromisoformat((d.get("end_time") or "").strip())
    except ValueError:
        return jsonify({"ok": False, "error": "Invalid start or end time (use YYYY-MM-DDTHH:MM)."}), 400
    if end <= start:
        return jsonify({"ok": False, "error": "End time must be after start time."}), 400
    try:
        with tx() as cur:
            cur.execute(
                """INSERT INTO PLAY_SESSION(entry_id, rig_id, start_time, end_time,
                       avg_fps, avg_cpu, avg_gpu, peak_vram, driver_version, game_version, graphics_preset)
                   VALUES (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s) RETURNING session_num""",
                (
                    int(entry_id), int(rig_id), start, end,
                    float(d.get("avg_fps") or 60), float(d.get("avg_cpu") or 25),
                    float(d.get("avg_gpu") or 50), int(d.get("peak_vram") or 2048),
                    (d.get("driver_version") or "Unknown").strip(),
                    (d.get("game_version") or "1.0").strip(),
                    (d.get("graphics_preset") or "High").strip(),
                ),
            )
            snum = cur.fetchone()["session_num"]
        return jsonify({"ok": True, "session_num": snum})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/sessions/<int:entry_id>/<int:num>/delete")
def api_agent_session_delete(entry_id, num):
    user_id, err = _require_agent_user()
    if err:
        return err
    ex(
        """DELETE FROM PLAY_SESSION s USING USER_LIB_ENTRY e
           WHERE e.entry_id = s.entry_id AND s.entry_id = %s AND s.session_num = %s AND e.user_id = %s""",
        (entry_id, num, user_id),
    )
    return jsonify({"ok": True})


@app.post("/api/agent/catalog/game/save")
def api_agent_catalog_game_save():
    _, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    title = monitor_service.clean_game_title(d.get("title") or "")[:150]
    if not title:
        return jsonify({"ok": False, "error": "Title is required."}), 400
    kind = (d.get("game_type") or "BASE").strip().upper()
    genre_id = d.get("primary_genre")
    if not genre_id:
        return jsonify({"ok": False, "error": "Primary genre is required."}), 400
    try:
        with tx() as cur:
            cur.execute(
                """INSERT INTO GAME(title, release_year, est_hours, dev_id, game_type)
                   VALUES (%s, %s, %s, %s, %s) RETURNING game_id""",
                (title, int(d.get("release_year") or 2024), float(d.get("est_hours") or 10), int(d.get("dev_id")), kind),
            )
            gid = cur.fetchone()["game_id"]
            if kind == "BASE":
                mc = d.get("metacritic")
                cur.execute(
                    "INSERT INTO BASE_GAME(game_id, metacritic) VALUES (%s, %s)",
                    (gid, None if (mc is None or str(mc).strip() == "") else int(mc)),
                )
            else:
                cur.execute(
                    "INSERT INTO DLC_EXPANSION(game_id, expansion_type, base_game_id) VALUES (%s, %s, %s)",
                    (gid, (d.get("expansion_type") or "Expansion").strip(), int(d.get("base_game_id"))),
                )
            save_genres(cur, gid, [int(genre_id)], int(genre_id))
        return jsonify({"ok": True, "game_id": gid})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/catalog/game/<int:game_id>/delete")
def api_agent_catalog_game_delete(game_id):
    _, err = _require_agent_user()
    if err:
        return err
    if q(
        """SELECT 1 FROM USER_LIB_ENTRY WHERE game_id = %s
           OR game_id IN (SELECT game_id FROM DLC_EXPANSION WHERE base_game_id = %s) LIMIT 1""",
        (game_id, game_id),
        one=True,
    ):
        return jsonify({"ok": False, "error": "This game (or one of its DLCs) is in a library and cannot be deleted."}), 400
    try:
        ex("DELETE FROM GAME WHERE game_id = %s", (game_id,))
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/catalog/<tab>/save")
def api_agent_catalog_simple_save(tab):
    _, err = _require_agent_user()
    if err:
        return err
    if tab not in SIMPLE:
        return jsonify({"ok": False, "error": "Invalid catalog tab."}), 404
    table, pk, cols = SIMPLE[tab]
    d = request.get_json(silent=True) or {}
    vals = [none_if_blank(str(d.get(c) or "").strip()) for c in cols]
    rid = d.get("id")
    try:
        if rid:
            ex(f"UPDATE {table} SET {', '.join(c + ' = %s' for c in cols)} WHERE {pk} = %s", vals + [int(rid)])
        else:
            ex(f"INSERT INTO {table}({', '.join(cols)}) VALUES ({', '.join(['%s'] * len(cols))})", vals)
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/catalog/<tab>/<int:rid>/delete")
def api_agent_catalog_simple_delete(tab, rid):
    _, err = _require_agent_user()
    if err:
        return err
    if tab not in SIMPLE:
        return jsonify({"ok": False, "error": "Invalid catalog tab."}), 404
    table, pk, _ = SIMPLE[tab]
    try:
        ex(f"DELETE FROM {table} WHERE {pk} = %s", (rid,))
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/stats/add")
def api_agent_stats_add():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    entry_id = d.get("entry_id")
    label = (d.get("stat_label") or "").strip()[:120]
    val = (d.get("stat_value") or "").strip()[:255]
    if not entry_id or not label or not val:
        return jsonify({"ok": False, "error": "Game, stat label, and value are required."}), 400
    owned = q("SELECT entry_id FROM USER_LIB_ENTRY WHERE entry_id = %s AND user_id = %s", (int(entry_id), user_id), one=True)
    if not owned:
        return jsonify({"ok": False, "error": "Library entry not found."}), 404
    pname = (d.get("player_name") or "").strip()[:100]
    try:
        monitor_service.save_game_stats(tx, int(entry_id), None, pname, [{
            "stat_label": label,
            "stat_value": val,
            "stat_unit": (d.get("stat_unit") or "").strip()[:30],
            "category": (d.get("category") or "Gameplay").strip()[:40],
            "source": (d.get("source") or "Desktop Companion").strip()[:80],
            "player_name": pname,
        }])
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/stats/<int:stat_id>/delete")
def api_agent_stats_delete(stat_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    with tx() as cur:
        cur.execute(
            "DELETE FROM GAME_STAT gs USING USER_LIB_ENTRY e WHERE gs.entry_id = e.entry_id AND gs.stat_id = %s AND e.user_id = %s",
            (stat_id, user_id),
        )
    return jsonify({"ok": True})


@app.post("/api/agent/stats/lookup")
def api_agent_stats_lookup():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    name = (d.get("player_name") or "").strip()
    service = (d.get("service") or "auto").strip()
    save = bool(d.get("save"))
    if not name:
        return jsonify({"ok": False, "error": "Player name is required."}), 400
    results = monitor_service.lookup_player_stats_by_name(name, service)
    if save and results:
        saved_count = 0
        for res in results:
            plat = res.get("platform") or "Online"
            pname = res.get("player_name") or name
            ext_id = res.get("external_id")
            stats_list = res.get("stats") or []
            monitor_service.sync_player_identities(tx, user_id, [{
                "platform_name": plat, "player_name": pname, "external_id": ext_id, "source": "manual"
            }])
            ent = monitor_service.ensure_game_and_entry(tx, user_id, {
                "title": plat, "storefront": plat, "developer": plat, "genre": "Action"
            }, FORMATS, mark_playing=False)
            saved_count += monitor_service.save_game_stats(tx, ent["entry_id"], None, pname, stats_list)
        return jsonify({"ok": True, "results": results, "saved": saved_count})
    return jsonify({"ok": True, "results": results, "saved": 0})


@app.post("/api/agent/stats/watcher/save")
def api_agent_watcher_save():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    entry_id = d.get("entry_id") or None
    gtitle = (d.get("game_title") or "*").strip()[:150] or "*"
    label = (d.get("stat_label") or "").strip()[:120]
    stype = (d.get("source_type") or "").strip()
    starget = (d.get("source_target") or "").strip()[:500]
    ext = (d.get("extractor") or "").strip()[:255]
    if not label or not starget or not ext or stype not in ("file_regex", "json_path", "ini_key", "registry", "http_json"):
        return jsonify({"ok": False, "error": "Label, valid source_type, target, and extractor are required."}), 400
    skey = label.lower().replace(" ", "_")[:100]
    try:
        with tx() as cur:
            cur.execute(
                """INSERT INTO STAT_WATCHER(user_id, entry_id, game_title, player_name, stat_key, stat_label,
                       stat_unit, category, source_type, source_target, extractor)
                   VALUES (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s)""",
                (user_id, int(entry_id) if entry_id else None, gtitle,
                 (d.get("player_name") or "").strip()[:100] or None, skey, label,
                 (d.get("stat_unit") or "").strip()[:30] or None,
                 (d.get("category") or "Custom").strip()[:40] or "Custom", stype, starget, ext),
            )
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/stats/watcher/<int:watcher_id>/delete")
def api_agent_watcher_delete(watcher_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    with tx() as cur:
        cur.execute("DELETE FROM STAT_WATCHER WHERE watcher_id = %s AND user_id = %s", (watcher_id, user_id))
    return jsonify({"ok": True})


@app.post("/api/agent/friends/add")
def api_agent_friends_add():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    target_uid = d.get("friend_user_id")
    ident_query = (d.get("email_or_handle") or "").strip()
    nickname = (d.get("nickname") or "").strip()[:80] or None
    if not target_uid and ident_query:
        row = q(
            """SELECT DISTINCT u.user_id FROM USERS u
               LEFT JOIN PLAYER_IDENTITY pid ON pid.user_id = u.user_id
               WHERE LOWER(u.email) = LOWER(%s)
                  OR LOWER(pid.player_name) = LOWER(%s)
                  OR LOWER(u.first_name || ' ' || u.last_name) = LOWER(%s)
               LIMIT 1""",
            (ident_query, ident_query, ident_query),
            one=True,
        )
        if row:
            target_uid = row["user_id"]
    if not target_uid:
        return jsonify({"ok": False, "error": "No GameVault user matched that email, name, or handle."}), 404
    if int(target_uid) == user_id:
        return jsonify({"ok": False, "error": "You cannot add yourself as a friend."}), 400
    try:
        with tx() as cur:
            cur.execute(
                """INSERT INTO FRIENDSHIP(user_id, friend_user_id, status, nickname)
                   VALUES (%s, %s, 'Accepted', %s)
                   ON CONFLICT (user_id, friend_user_id)
                   DO UPDATE SET status = 'Accepted',
                                 nickname = COALESCE(EXCLUDED.nickname, FRIENDSHIP.nickname)""",
                (user_id, int(target_uid), nickname),
            )
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/friends/remove/<int:friend_id>")
def api_agent_friends_remove(friend_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    with tx() as cur:
        cur.execute("DELETE FROM FRIENDSHIP WHERE user_id = %s AND friend_user_id = %s", (user_id, friend_id))
    return jsonify({"ok": True})


@app.get("/api/agent/friends/<int:friend_id>")
def api_agent_friend_detail(friend_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    rel = q("SELECT 1 FROM FRIENDSHIP WHERE user_id = %s AND friend_user_id = %s", (user_id, friend_id), one=True)
    if not rel:
        return jsonify({"ok": False, "error": "Add this player as a friend first."}), 403
    friend = q("SELECT user_id, first_name, last_name, email FROM USERS WHERE user_id = %s", (friend_id,), one=True)
    if not friend:
        return jsonify({"ok": False, "error": "Friend not found."}), 404
    entries = q(
        """SELECT g.title, e.storefront, e.status, p.name AS platform, pr.hours_played, pr.completion_pct
           FROM USER_LIB_ENTRY e JOIN GAME g ON g.game_id = e.game_id
                JOIN PLATFORM p ON p.platform_id = e.platform_id
                JOIN LIB_ENTRY_PROGRESS pr ON pr.entry_id = e.entry_id
           WHERE e.user_id = %s ORDER BY pr.hours_played DESC, g.title""",
        (friend_id,),
    )
    rigs = q("SELECT rig_name, cpu_model, gpu_model, ram_gb FROM RIG_PROFILE WHERE user_id = %s ORDER BY rig_name", (friend_id,))
    return jsonify({
        "ok": True,
        "friend": dict(friend),
        "rigs": [dict(r) for r in rigs],
        "library": [
            {
                "title": r["title"],
                "storefront": r["storefront"],
                "platform": r["platform"],
                "status": r["status"],
                "hours_played": float(r["hours_played"] or 0),
                "completion_pct": float(r["completion_pct"] or 0),
            }
            for r in entries
        ],
    })


@app.post("/api/agent/friends/peer/add")
def api_agent_peer_add():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    entry_id = d.get("entry_id")
    pname = (d.get("peer_name") or "").strip()[:100]
    psrc = (d.get("peer_source") or "Manual").strip()[:60]
    if not entry_id or not pname:
        return jsonify({"ok": False, "error": "Game and teammate username are required."}), 400
    owned = q("SELECT entry_id FROM USER_LIB_ENTRY WHERE entry_id = %s AND user_id = %s", (int(entry_id), user_id), one=True)
    if not owned:
        return jsonify({"ok": False, "error": "Library entry not found."}), 404
    monitor_service.sync_session_peers(tx, int(entry_id), None, [{"peer_name": pname, "peer_source": psrc}])
    return jsonify({"ok": True})


@app.post("/api/agent/friends/peer/<int:peer_id>/delete")
def api_agent_peer_delete(peer_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    with tx() as cur:
        cur.execute(
            "DELETE FROM SESSION_PEER sp USING USER_LIB_ENTRY e WHERE sp.entry_id = e.entry_id AND sp.peer_id = %s AND e.user_id = %s",
            (peer_id, user_id),
        )
    return jsonify({"ok": True})


@app.post("/api/agent/account/profile")
def api_agent_account_profile():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    first = (d.get("first_name") or "").strip()
    last = (d.get("last_name") or "").strip()
    email = (d.get("email") or "").strip()
    if not first or not last or not email:
        return jsonify({"ok": False, "error": "First name, last name, and email are required."}), 400
    try:
        ex("UPDATE USERS SET first_name = %s, last_name = %s, email = %s WHERE user_id = %s", (first, last, email, user_id))
        return jsonify({"ok": True})
    except psycopg.errors.UniqueViolation:
        return jsonify({"ok": False, "error": "That email is already registered."}), 400
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/account/password")
def api_agent_account_password():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    cur_pw = d.get("current_password") or ""
    new_pw = d.get("new_password") or ""
    row = q("SELECT password_hash FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not row or not check_password_hash(row["password_hash"], cur_pw):
        return jsonify({"ok": False, "error": "Current password is incorrect."}), 400
    if len(new_pw) < 6:
        return jsonify({"ok": False, "error": "New password must be at least 6 characters."}), 400
    ex("UPDATE USERS SET password_hash = %s WHERE user_id = %s", (generate_password_hash(new_pw), user_id))
    return jsonify({"ok": True})


@app.post("/api/agent/account/rig/save")
def api_agent_rig_save():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    rname = (d.get("rig_name") or "").strip()
    cpu = (d.get("cpu_model") or "").strip()
    gpu = (d.get("gpu_model") or "").strip()
    ram = int(d.get("ram_gb") or 16)
    res_list = [r for r in (d.get("resolutions") or []) if r in RESOLUTIONS]
    if not rname or not cpu or not gpu:
        return jsonify({"ok": False, "error": "Rig name, CPU, and GPU are required."}), 400
    try:
        with tx() as cur:
            if d.get("rig_id"):
                rig_id = int(d["rig_id"])
                cur.execute(
                    "UPDATE RIG_PROFILE SET rig_name = %s, cpu_model = %s, gpu_model = %s, ram_gb = %s WHERE rig_id = %s AND user_id = %s",
                    (rname, cpu, gpu, ram, rig_id, user_id),
                )
                cur.execute("DELETE FROM RIG_SUPPORTED_RES WHERE rig_id = %s", (rig_id,))
            else:
                cur.execute(
                    "INSERT INTO RIG_PROFILE(user_id, rig_name, cpu_model, gpu_model, ram_gb) VALUES (%s,%s,%s,%s,%s) RETURNING rig_id",
                    (user_id, rname, cpu, gpu, ram),
                )
                rig_id = cur.fetchone()["rig_id"]
            for r in res_list:
                cur.execute("INSERT INTO RIG_SUPPORTED_RES(rig_id, resolution) VALUES (%s, %s)", (rig_id, r))
        return jsonify({"ok": True, "rig_id": rig_id})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/account/rig/<int:rig_id>/delete")
def api_agent_rig_delete(rig_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    if q("SELECT 1 FROM PLAY_SESSION WHERE rig_id = %s LIMIT 1", (rig_id,), one=True):
        return jsonify({"ok": False, "error": "This rig has logged sessions, so it cannot be deleted."}), 400
    ex("DELETE FROM RIG_PROFILE WHERE rig_id = %s AND user_id = %s", (rig_id, user_id))
    return jsonify({"ok": True})


@app.post("/api/agent/account/identity/save")
def api_agent_identity_save():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    plat = (d.get("platform_name") or "").strip()[:50]
    pname = (d.get("player_name") or "").strip()[:100]
    ext_id = (d.get("external_id") or "").strip()[:100] or None
    if not plat or not pname:
        return jsonify({"ok": False, "error": "Platform and player name are required."}), 400
    try:
        monitor_service.sync_player_identities(tx, user_id, [{
            "platform_name": plat, "player_name": pname, "external_id": ext_id, "source": "manual"
        }])
        return jsonify({"ok": True})
    except DBError as e:
        return jsonify({"ok": False, "error": str(e)}), 400


@app.post("/api/agent/account/identity/<int:identity_id>/delete")
def api_agent_identity_delete(identity_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    with tx() as cur:
        cur.execute("DELETE FROM PLAYER_IDENTITY WHERE identity_id = %s AND user_id = %s", (identity_id, user_id))
    return jsonify({"ok": True})


@app.post("/api/agent/rules/save")
def api_agent_rules_save():
    user_id, err = _require_agent_user()
    if err:
        return err
    d = request.get_json(silent=True) or {}
    exe = (d.get("exe") or "").strip()
    title = (d.get("title") or "").strip()
    if not exe or not title:
        return jsonify({"ok": False, "error": "Executable and game title are required."}), 400
    rule = {
        "id": d.get("id") or f"r_{int(datetime.now().timestamp() * 1000)}",
        "exe": exe,
        "window_match": (d.get("window_match") or "").strip(),
        "title": title,
        "developer": (d.get("developer") or "").strip(),
        "genre": (d.get("genre") or "Action").strip(),
        "storefront": (d.get("storefront") or "Direct").strip(),
        "graphics_preset": d.get("graphics_preset") if d.get("graphics_preset") in PRESETS else "Custom",
    }
    def _save(s):
        rules = [r for r in (s.get("custom_rules") or []) if r.get("id") != rule["id"]]
        rules.append(rule)
        s["custom_rules"] = rules
    monitor_service.update_state(_save, user_id=user_id)
    return jsonify({"ok": True, "rule": rule})


@app.post("/api/agent/rules/<rule_id>/delete")
def api_agent_rules_delete(rule_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    monitor_service.update_state(
        lambda s: s.__setitem__(
            "custom_rules", [r for r in (s.get("custom_rules") or []) if r.get("id") != rule_id]
        ),
        user_id=user_id,
    )
    return jsonify({"ok": True})


def _is_agent_founder(user_id):
    row = q("SELECT is_admin, has_founder_pass FROM USERS WHERE user_id = %s", (user_id,), one=True)
    return bool(row and (row["is_admin"] or row["has_founder_pass"]))


FOUNDER_REVENUE_OWNER_IDS = (1, 2)  # #1 Tyler Matheny, #2 Tejas Jillella (50/50 split)


def _founder_price_cents():
    try:
        return max(100, int(os.environ.get("FOUNDER_PASS_PRICE_CENTS", "4900")))
    except ValueError:
        return 4900


def _is_revenue_owner(user_id):
    return int(user_id or 0) in FOUNDER_REVENUE_OWNER_IDS


def _owner_split_summary():
    rev = q(
        """SELECT COALESCE(SUM(amount_cents), 0) AS gross,
                  COALESCE(SUM(tyler_share_cents), 0) AS tyler_earned,
                  COALESCE(SUM(tejas_share_cents), 0) AS tejas_earned,
                  COUNT(*) AS cnt
           FROM FOUNDER_PURCHASE WHERE status = 'paid'""",
        one=True,
    ) or {}
    pulled_rows = q(
        "SELECT admin_user_id, COALESCE(SUM(amount_cents), 0) AS pulled FROM ADMIN_PAYOUT GROUP BY admin_user_id"
    )
    pulled_map = {int(r["admin_user_id"]): int(r["pulled"] or 0) for r in pulled_rows}
    tyler_earned = int(rev.get("tyler_earned") or 0)
    tejas_earned = int(rev.get("tejas_earned") or 0)
    tyler_pulled = pulled_map.get(1, 0)
    tejas_pulled = pulled_map.get(2, 0)
    return {
        "price_cents": _founder_price_cents(),
        "price_dollars": _founder_price_cents() / 100.0,
        "sales_count": int(rev.get("cnt") or 0),
        "gross_dollars": int(rev.get("gross") or 0) / 100.0,
        "tyler_earned_dollars": tyler_earned / 100.0,
        "tyler_pulled_dollars": tyler_pulled / 100.0,
        "tyler_avail_cents": max(0, tyler_earned - tyler_pulled),
        "tyler_avail_dollars": max(0, tyler_earned - tyler_pulled) / 100.0,
        "tejas_earned_dollars": tejas_earned / 100.0,
        "tejas_pulled_dollars": tejas_pulled / 100.0,
        "tejas_avail_cents": max(0, tejas_earned - tejas_pulled),
        "tejas_avail_dollars": max(0, tejas_earned - tejas_pulled) / 100.0,
    }


@app.get("/billing/checkout")
@app.post("/billing/checkout")
def billing_checkout():
    if g.user.get("has_founder_pass"):
        flash("You already own the Founder's Pass!", "ok")
        return redirect(url_for("accounts"))
    return render_template("checkout.html", price_dollars=_founder_price_cents() / 100.0)


@app.post("/billing/checkout/submit")
def billing_checkout_submit():
    if g.user.get("has_founder_pass"):
        flash("You already own the Founder's Pass!", "ok")
        return redirect(url_for("accounts"))
    fm = request.form
    method = (fm.get("payment_method") or "debit_card").strip()
    if method not in ("debit_card", "bank_account"):
        method = "debit_card"
    holder = (fm.get("holder_name") or "").strip()
    if not holder:
        flash("Account or card holder name is required.", "error")
        return redirect(url_for("billing_checkout"))
    if method == "debit_card":
        digits = re.sub(r"\D", "", fm.get("card_number") or "")
        if len(digits) < 12:
            flash("Please enter a valid debit card number.", "error")
            return redirect(url_for("billing_checkout"))
    else:
        routing = re.sub(r"\D", "", fm.get("routing_number") or "")
        acct = re.sub(r"\D", "", fm.get("account_number") or "")
        if len(routing) != 9 or len(acct) < 4:
            flash("Please enter a 9-digit routing number and checking account number.", "error")
            return redirect(url_for("billing_checkout"))

    price_cents = _founder_price_cents()
    tyler_cents = price_cents // 2
    tejas_cents = price_cents - tyler_cents
    pay_ref = f"gv_{method}_{uid()}_{int(time.time() * 1000)}"
    with tx() as cur:
        cur.execute(
            """INSERT INTO FOUNDER_PURCHASE(user_id, amount_cents, currency, payment_method, payment_ref, tyler_share_cents, tejas_share_cents, status)
               VALUES (%s, %s, 'usd', %s, %s, %s, %s, 'paid')""",
            (uid(), price_cents, method, pay_ref, tyler_cents, tejas_cents),
        )
        cur.execute(
            """UPDATE USERS
               SET has_founder_pass = TRUE,
                   plan_tier = 'founder',
                   founder_granted_at = COALESCE(founder_granted_at, CURRENT_TIMESTAMP)
               WHERE user_id = %s""",
            (uid(),),
        )
        cur.execute(
            "INSERT INTO USER_ACCESS_AUDIT(target_user_id, granted_by_user_id, action) VALUES (%s, %s, 'PURCHASE_FOUNDER_PASS')",
            (uid(), uid()),
        )
    flash("Founder's Pass unlocked! Revenue split 50/50 between Tyler Matheny & Tejas Jillella.", "ok")
    return redirect(url_for("accounts"))


@app.post("/api/agent/billing/checkout")
def api_agent_billing_checkout():
    user_id, err = _require_agent_user()
    if err:
        return err
    usr = q("SELECT user_id, has_founder_pass FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not usr:
        return jsonify({"ok": False, "error": "User not found."}), 404
    if usr["has_founder_pass"]:
        return jsonify({"ok": False, "error": "You already own the Founder's Pass!"}), 400
    base_url = _preferred_server_url().rstrip("/")
    return jsonify({"ok": True, "checkout_url": f"{base_url}/billing/checkout", "price_cents": _founder_price_cents()})


@app.get("/admin")
def admin_panel():
    if not g.user or not g.user.get("is_admin"):
        flash("Admin access required.", "error")
        return redirect(url_for("dashboard"))
    qtxt = (request.args.get("q") or "").strip()
    sql = """SELECT u.user_id, u.first_name, u.last_name, u.email, u.registered_date, u.last_login,
                    u.is_admin, u.has_founder_pass, COALESCE(u.is_banned, FALSE) AS is_banned, u.plan_tier, u.founder_granted_at,
                    (SELECT COUNT(*) FROM RIG_PROFILE r WHERE r.user_id = u.user_id) AS rig_count,
                    (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS lib_count,
                    (SELECT COUNT(*) FROM PLAY_SESSION s JOIN USER_LIB_ENTRY e ON e.entry_id = s.entry_id WHERE e.user_id = u.user_id) AS sess_count
             FROM USERS u"""
    args = []
    if qtxt:
        pat = f"%{qtxt}%"
        sql += " WHERE u.first_name ILIKE %s OR u.last_name ILIKE %s OR u.email ILIKE %s OR CAST(u.user_id AS TEXT) = %s"
        args.extend([pat, pat, pat, qtxt.lstrip("#")])
    sql += " ORDER BY u.is_admin DESC, u.has_founder_pass DESC, u.user_id"
    users = q(sql, args)
    audits = q(
        """SELECT a.audit_id, a.action, a.created_at,
                  t.first_name || ' ' || t.last_name AS target_name, t.email AS target_email,
                  COALESCE(g.first_name || ' ' || g.last_name, 'System') AS actor_name
           FROM USER_ACCESS_AUDIT a
           JOIN USERS t ON t.user_id = a.target_user_id
           LEFT JOIN USERS g ON g.user_id = a.granted_by_user_id
           ORDER BY a.created_at DESC LIMIT 40"""
    )
    summary = {
        "total_users": len(users),
        "admins": sum(1 for u in users if u["is_admin"]),
        "founders": sum(1 for u in users if u["has_founder_pass"]),
        "rigs": sum(int(u["rig_count"] or 0) for u in users),
        "sessions": sum(int(u["sess_count"] or 0) for u in users),
    }
    purchases = q(
        """SELECT p.purchase_id, p.amount_cents, p.currency, p.payment_method, p.payment_ref,
                  p.tyler_share_cents, p.tejas_share_cents, p.status, p.created_at,
                  u.first_name || ' ' || u.last_name AS buyer_name, u.email AS buyer_email
           FROM FOUNDER_PURCHASE p
           JOIN USERS u ON u.user_id = p.user_id
           ORDER BY p.created_at DESC LIMIT 30"""
    )
    payouts = q(
        """SELECT ap.payout_id, ap.amount_cents, ap.currency, ap.method_type, ap.last4, ap.payout_ref, ap.status, ap.created_at,
                  u.first_name || ' ' || u.last_name AS admin_name
           FROM ADMIN_PAYOUT ap
           JOIN USERS u ON u.user_id = ap.admin_user_id
           ORDER BY ap.created_at DESC LIMIT 20"""
    )
    owner_methods = q(
        """SELECT method_id, owner_user_id, method_type, account_holder, institution_name, last4, detail_hint, created_at
           FROM OWNER_PAYOUT_METHOD WHERE is_default = TRUE ORDER BY owner_user_id"""
    )
    my_method = next((m for m in owner_methods if int(m["owner_user_id"]) == uid()), None)
    billing = _owner_split_summary()
    billing["is_revenue_owner"] = _is_revenue_owner(uid())
    billing["my_avail_cents"] = billing["tyler_avail_cents"] if uid() == 1 else (billing["tejas_avail_cents"] if uid() == 2 else 0)
    billing["my_avail_dollars"] = billing["my_avail_cents"] / 100.0
    return render_template("admin.html", users=users, audits=audits, summary=summary, qtxt=qtxt,
                           purchases=purchases, payouts=payouts, billing=billing,
                           my_method=my_method, owner_methods=owner_methods)


@app.post("/admin/bank/connect")
def admin_bank_connect():
    if not g.user or not g.user.get("is_admin"):
        abort(403)
    if not _is_revenue_owner(uid()):
        flash("Only Tyler Matheny and Tejas Jillella can connect a payout method or receive revenue splits.", "error")
        return redirect(url_for("admin_panel"))
    fm = request.form
    mtype = (fm.get("method_type") or "bank_account").strip()
    if mtype not in ("bank_account", "debit_card"):
        mtype = "bank_account"
    holder = (fm.get("account_holder") or "").strip()[:100]
    inst = (fm.get("institution_name") or ("US Checking Bank" if mtype == "bank_account" else "Debit Card")).strip()[:100]
    raw_num = re.sub(r"\D", "", fm.get("account_or_card_number") or "")
    detail = (fm.get("detail_hint") or "").strip()[:40]
    cvv = re.sub(r"\D", "", fm.get("security_code") or "")
    if mtype == "debit_card" and len(cvv) < 3:
        flash("Please enter a valid 3 or 4 digit security code (CVV) for your debit card.", "error")
        return redirect(url_for("admin_panel"))
    if mtype == "bank_account" and len(re.sub(r"\D", "", detail)) != 9:
        flash("Please enter a valid 9-digit bank routing number.", "error")
        return redirect(url_for("admin_panel"))
    if not holder or len(raw_num) < 4:
        flash("Account holder name and account/card number are required.", "error")
        return redirect(url_for("admin_panel"))
    last4 = raw_num[-4:]
    with tx() as cur:
        cur.execute("UPDATE OWNER_PAYOUT_METHOD SET is_default = FALSE WHERE owner_user_id = %s AND is_default = TRUE", (uid(),))
        cur.execute(
            """INSERT INTO OWNER_PAYOUT_METHOD(owner_user_id, method_type, account_holder, institution_name, last4, detail_hint, is_default)
               VALUES (%s, %s, %s, %s, %s, %s, TRUE)""",
            (uid(), mtype, holder, inst, last4, detail[-4:] if mtype == "bank_account" else detail),
        )
    flash(f"Connected {inst} ({'Bank' if mtype == 'bank_account' else 'Debit Card'} •••• {last4}) for your 50% share!", "ok")
    return redirect(url_for("admin_panel"))


@app.post("/admin/bank/remove")
def admin_bank_remove():
    if not g.user or not g.user.get("is_admin") or not _is_revenue_owner(uid()):
        abort(403)
    ex("UPDATE OWNER_PAYOUT_METHOD SET is_default = FALSE WHERE owner_user_id = %s AND is_default = TRUE", (uid(),))
    flash("Disconnected your payout method.", "ok")
    return redirect(url_for("admin_panel"))


@app.post("/admin/payout")
def admin_payout():
    if not g.user or not g.user.get("is_admin"):
        abort(403)
    if not _is_revenue_owner(uid()):
        flash("Only Tyler Matheny and Tejas Jillella can pull the 50/50 split funds.", "error")
        return redirect(url_for("admin_panel"))
    method = q(
        "SELECT method_type, institution_name, last4 FROM OWNER_PAYOUT_METHOD WHERE owner_user_id = %s AND is_default = TRUE LIMIT 1",
        (uid(),),
        one=True,
    )
    if not method:
        flash("Connect your Bank Account or Debit Card first.", "error")
        return redirect(url_for("admin_panel"))
    summary = _owner_split_summary()
    avail_cents = summary["tyler_avail_cents"] if uid() == 1 else summary["tejas_avail_cents"]
    if avail_cents <= 0:
        flash("No available balance in your 50% share to pull right now.", "error")
        return redirect(url_for("admin_panel"))
    pref = f"gv_payout_{uid()}_{int(time.time() * 1000)}"
    with tx() as cur:
        cur.execute(
            """INSERT INTO ADMIN_PAYOUT(admin_user_id, amount_cents, currency, method_type, last4, payout_ref, status)
               VALUES (%s, %s, 'usd', %s, %s, %s, 'submitted')""",
            (uid(), avail_cents, method["method_type"], method["last4"], pref),
        )
    flash(f"Pulled ${avail_cents / 100.0:.2f} (your 50% share) to {method['institution_name']} •••• {method['last4']}!", "ok")
    return redirect(url_for("admin_panel"))


def _is_protected_owner(row):
    if not row:
        return False
    full = f"{row.get('first_name') or ''} {row.get('last_name') or ''}".strip().lower()
    return row.get("user_id") in (1, 2) or full in ("tyler matheny", "tejas jillella")


@app.post("/admin/user/<int:target_id>/toggle-admin")
def admin_toggle_admin(target_id):
    if not g.user or not g.user.get("is_admin"):
        abort(403)
    row = q("SELECT user_id, first_name, last_name, is_admin FROM USERS WHERE user_id = %s", (target_id,), one=True)
    if not row:
        flash("User not found.", "error")
        return redirect(url_for("admin_panel"))
    new_val = not bool(row["is_admin"])
    if _is_protected_owner(row) and not new_val:
        flash(f"{row['first_name']} {row['last_name']} is a protected owner account—Admin access cannot be removed.", "error")
        return redirect(url_for("admin_panel"))
    if target_id == uid() and not new_val:
        flash("You cannot revoke your own admin access.", "error")
        return redirect(url_for("admin_panel"))
    with tx() as cur:
        cur.execute("UPDATE USERS SET is_admin = %s WHERE user_id = %s", (new_val, target_id))
        cur.execute(
            "INSERT INTO USER_ACCESS_AUDIT(target_user_id, granted_by_user_id, action) VALUES (%s, %s, %s)",
            (target_id, uid(), "GRANT_ADMIN" if new_val else "REVOKE_ADMIN"),
        )
    flash(f"{'Granted' if new_val else 'Revoked'} Admin access for {row['first_name']} {row['last_name']}.", "ok")
    return redirect(url_for("admin_panel"))


@app.post("/admin/user/<int:target_id>/toggle-founder")
def admin_toggle_founder(target_id):
    if not g.user or not g.user.get("is_admin"):
        abort(403)
    row = q("SELECT user_id, first_name, last_name, has_founder_pass FROM USERS WHERE user_id = %s", (target_id,), one=True)
    if not row:
        flash("User not found.", "error")
        return redirect(url_for("admin_panel"))
    new_val = not bool(row["has_founder_pass"])
    if _is_protected_owner(row) and not new_val:
        flash(f"{row['first_name']} {row['last_name']} is a protected owner account—Founder's Pass cannot be removed.", "error")
        return redirect(url_for("admin_panel"))
    with tx() as cur:
        cur.execute(
            """UPDATE USERS
               SET has_founder_pass = %s,
                   plan_tier = %s,
                   founder_granted_at = CASE WHEN %s THEN COALESCE(founder_granted_at, CURRENT_TIMESTAMP) ELSE NULL END
               WHERE user_id = %s""",
            (new_val, "founder" if new_val else "free", new_val, target_id),
        )
        cur.execute(
            "INSERT INTO USER_ACCESS_AUDIT(target_user_id, granted_by_user_id, action) VALUES (%s, %s, %s)",
            (target_id, uid(), "GRANT_FOUNDER_PASS" if new_val else "REVOKE_FOUNDER_PASS"),
        )
    flash(f"{'Granted' if new_val else 'Revoked'} Founder's Pass for {row['first_name']} {row['last_name']}.", "ok")
    return redirect(url_for("admin_panel"))


@app.get("/api/agent/users/search")
def api_agent_users_search():
    user_id, err = _require_agent_user()
    if err:
        return err
    qtxt = (request.args.get("q") or "").strip()
    sql = """SELECT u.user_id, u.first_name, u.last_name, u.email, u.is_admin, u.has_founder_pass,
                    STRING_AGG(DISTINCT pid.player_name, ', ') AS handles,
                    (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS game_count
             FROM USERS u
             LEFT JOIN PLAYER_IDENTITY pid ON pid.user_id = u.user_id
             WHERE 1=1"""
    args = []
    if qtxt:
        pat = f"%{qtxt}%"
        sql += " AND (u.first_name ILIKE %s OR u.last_name ILIKE %s OR u.email ILIKE %s OR pid.player_name ILIKE %s OR CAST(u.user_id AS TEXT) = %s)"
        args.extend([pat, pat, pat, pat, qtxt.lstrip("#")])
    sql += " GROUP BY u.user_id ORDER BY u.first_name, u.last_name LIMIT 50"
    rows = q(sql, args)
    return jsonify({
        "ok": True,
        "users": [
            {
                "user_id": r["user_id"],
                "first_name": r["first_name"],
                "last_name": r["last_name"],
                "email": r["email"],
                "is_admin": bool(r["is_admin"]),
                "has_founder_pass": bool(r["has_founder_pass"]),
                "handles": r["handles"] or "",
                "game_count": int(r["game_count"] or 0),
            }
            for r in rows
        ],
    })


def _agent_admin_billing_snapshot(viewer_user_id):
    s = _owner_split_summary()
    my_m = q(
        "SELECT method_type, account_holder, institution_name, last4 FROM OWNER_PAYOUT_METHOD WHERE owner_user_id = %s AND is_default = TRUE LIMIT 1",
        (viewer_user_id,),
        one=True,
    )
    my_avail = s["tyler_avail_dollars"] if viewer_user_id == 1 else (s["tejas_avail_dollars"] if viewer_user_id == 2 else 0.0)
    return {
        "price_dollars": s["price_dollars"],
        "sales_count": s["sales_count"],
        "gross_dollars": s["gross_dollars"],
        "tyler_avail_dollars": s["tyler_avail_dollars"],
        "tejas_avail_dollars": s["tejas_avail_dollars"],
        "my_avail_dollars": my_avail,
        "is_revenue_owner": _is_revenue_owner(viewer_user_id),
        "my_method": dict(my_m) if my_m else None,
    }


@app.post("/api/agent/admin/bank/connect")
def api_agent_admin_bank_connect():
    user_id, err = _require_agent_user()
    if err:
        return err
    me = q("SELECT is_admin FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not me or not me["is_admin"]:
        return jsonify({"ok": False, "error": "Admin access required."}), 403
    if not _is_revenue_owner(user_id):
        return jsonify({"ok": False, "error": "Only Tyler Matheny and Tejas Jillella can connect a payout method."}), 403
    d = request.get_json(silent=True) or {}
    mtype = (d.get("method_type") or "bank_account").strip()
    if mtype not in ("bank_account", "debit_card"):
        mtype = "bank_account"
    holder = (d.get("account_holder") or "").strip()[:100]
    inst = (d.get("institution_name") or ("US Checking Bank" if mtype == "bank_account" else "Debit Card")).strip()[:100]
    raw_num = re.sub(r"\D", "", d.get("account_or_card_number") or d.get("account_number") or "")
    detail = (d.get("detail_hint") or "").strip()[:40]
    cvv = re.sub(r"\D", "", d.get("security_code") or "")
    if mtype == "debit_card" and len(cvv) < 3:
        return jsonify({"ok": False, "error": "Please enter a valid 3 or 4 digit security code (CVV)."}), 400
    if mtype == "bank_account" and len(re.sub(r"\D", "", detail)) != 9:
        return jsonify({"ok": False, "error": "Please enter a valid 9-digit routing number."}), 400
    if not holder or len(raw_num) < 4:
        return jsonify({"ok": False, "error": "Account holder name and account/card number are required."}), 400
    last4 = raw_num[-4:]
    with tx() as cur:
        cur.execute("UPDATE OWNER_PAYOUT_METHOD SET is_default = FALSE WHERE owner_user_id = %s AND is_default = TRUE", (user_id,))
        cur.execute(
            """INSERT INTO OWNER_PAYOUT_METHOD(owner_user_id, method_type, account_holder, institution_name, last4, detail_hint, is_default)
               VALUES (%s, %s, %s, %s, %s, %s, TRUE)""",
            (user_id, mtype, holder, inst, last4, detail[-4:] if mtype == "bank_account" else detail),
        )
    return jsonify({"ok": True, "last4": last4})


@app.post("/api/agent/admin/bank/remove")
def api_agent_admin_bank_remove():
    user_id, err = _require_agent_user()
    if err:
        return err
    if not _is_revenue_owner(user_id):
        return jsonify({"ok": False, "error": "Only Tyler Matheny and Tejas Jillella can manage payout methods."}), 403
    ex("UPDATE OWNER_PAYOUT_METHOD SET is_default = FALSE WHERE owner_user_id = %s AND is_default = TRUE", (user_id,))
    return jsonify({"ok": True})


@app.post("/api/agent/admin/payout")
def api_agent_admin_payout():
    user_id, err = _require_agent_user()
    if err:
        return err
    me = q("SELECT is_admin FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not me or not me["is_admin"]:
        return jsonify({"ok": False, "error": "Admin access required."}), 403
    if not _is_revenue_owner(user_id):
        return jsonify({"ok": False, "error": "Only Tyler Matheny and Tejas Jillella receive the 50/50 revenue split."}), 403
    method = q(
        "SELECT method_type, institution_name, last4 FROM OWNER_PAYOUT_METHOD WHERE owner_user_id = %s AND is_default = TRUE LIMIT 1",
        (user_id,),
        one=True,
    )
    if not method:
        return jsonify({"ok": False, "error": "Connect your Bank Account or Debit Card first."}), 400
    s = _owner_split_summary()
    avail_cents = s["tyler_avail_cents"] if user_id == 1 else s["tejas_avail_cents"]
    if avail_cents <= 0:
        return jsonify({"ok": False, "error": "No available balance in your 50% share to pull right now."}), 400
    pref = f"gv_payout_{user_id}_{int(time.time() * 1000)}"
    with tx() as cur:
        cur.execute(
            "INSERT INTO ADMIN_PAYOUT(admin_user_id, amount_cents, currency, method_type, last4, payout_ref, status) VALUES (%s, %s, 'usd', %s, %s, %s, 'submitted')",
            (user_id, avail_cents, method["method_type"], method["last4"], pref),
        )
    return jsonify({"ok": True, "amount_dollars": avail_cents / 100.0, "payout_ref": pref})


@app.get("/api/agent/admin/users")
def api_agent_admin_users():
    user_id, err = _require_agent_user()
    if err:
        return err
    me = q("SELECT is_admin FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not me or not me["is_admin"]:
        return jsonify({"ok": False, "error": "Admin access required."}), 403
    users = q(
        """SELECT u.user_id, u.first_name, u.last_name, u.email, u.is_admin, u.has_founder_pass,
                  COALESCE(u.is_banned, FALSE) AS is_banned, u.plan_tier,
                  (SELECT COUNT(*) FROM RIG_PROFILE r WHERE r.user_id = u.user_id) AS rigs,
                  (SELECT COUNT(*) FROM USER_LIB_ENTRY e WHERE e.user_id = u.user_id) AS entries
           FROM USERS u ORDER BY u.user_id"""
    )
    return jsonify({"ok": True, "users": [dict(u) for u in users]})


@app.post("/api/agent/admin/user/<int:target_id>/entitlement")
def api_agent_admin_entitlement(target_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    me = q("SELECT is_admin FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not me or not me["is_admin"]:
        return jsonify({"ok": False, "error": "Admin access required."}), 403
    d = request.get_json(silent=True) or {}
    field = (d.get("field") or "").strip()
    if field not in ("is_admin", "has_founder_pass"):
        return jsonify({"ok": False, "error": "Invalid entitlement field."}), 400
    if field == "is_admin" and target_id == user_id:
        return jsonify({"ok": False, "error": "You cannot revoke your own admin access."}), 400
    row = q("SELECT user_id, first_name, last_name, is_admin, has_founder_pass FROM USERS WHERE user_id = %s", (target_id,), one=True)
    if not row:
        return jsonify({"ok": False, "error": "User not found."}), 404
    new_val = not bool(row[field]) if "value" not in d else bool(d["value"])
    if _is_protected_owner(row) and not new_val:
        return jsonify({"ok": False, "error": f"{row['first_name']} {row['last_name']} is a protected owner account—Admin and Founder's Pass cannot be removed."}), 403
    with tx() as cur:
        if field == "is_admin":
            cur.execute("UPDATE USERS SET is_admin = %s WHERE user_id = %s", (new_val, target_id))
            action = "GRANT_ADMIN" if new_val else "REVOKE_ADMIN"
        else:
            cur.execute(
                """UPDATE USERS
                   SET has_founder_pass = %s,
                       plan_tier = %s,
                       founder_granted_at = CASE WHEN %s THEN COALESCE(founder_granted_at, CURRENT_TIMESTAMP) ELSE NULL END
                   WHERE user_id = %s""",
                (new_val, "founder" if new_val else "free", new_val, target_id),
            )
            action = "GRANT_FOUNDER_PASS" if new_val else "REVOKE_FOUNDER_PASS"
        cur.execute(
            "INSERT INTO USER_ACCESS_AUDIT(target_user_id, granted_by_user_id, action) VALUES (%s, %s, %s)",
            (target_id, user_id, action),
        )
    return jsonify({"ok": True, "field": field, "value": new_val})


def _ban_or_unban_user(target_id, actor_id):
    row = q(
        "SELECT user_id, first_name, last_name, COALESCE(is_banned, FALSE) AS is_banned FROM USERS WHERE user_id = %s",
        (target_id,),
        one=True,
    )
    if not row:
        return None, "User not found.", 404
    if _is_protected_owner(row):
        return None, f"{row['first_name']} {row['last_name']} is a protected owner account and cannot be banned.", 403
    new_ban = not bool(row["is_banned"])
    with tx() as cur:
        cur.execute("UPDATE USERS SET is_banned = %s WHERE user_id = %s", (new_ban, target_id))
        if new_ban:
            cur.execute(
                """UPDATE USER_LOGIN SET is_active = FALSE, logged_out_at = COALESCE(logged_out_at, CURRENT_TIMESTAMP)
                   WHERE user_id = %s AND is_active = TRUE""",
                (target_id,),
            )
        cur.execute(
            "INSERT INTO USER_ACCESS_AUDIT(target_user_id, granted_by_user_id, action) VALUES (%s, %s, %s)",
            (target_id, actor_id, "BAN_USER" if new_ban else "UNBAN_USER"),
        )
    return {"row": row, "is_banned": new_ban}, None, 200


def _remove_user_account(target_id):
    row = q("SELECT user_id, first_name, last_name FROM USERS WHERE user_id = %s", (target_id,), one=True)
    if not row:
        return None, "User not found.", 404
    if _is_protected_owner(row):
        return None, f"{row['first_name']} {row['last_name']} is a protected owner account and cannot be removed.", 403
    with tx() as cur:
        cur.execute("DELETE FROM USER_ACCESS_AUDIT WHERE target_user_id = %s OR granted_by_user_id = %s", (target_id, target_id))
        cur.execute("DELETE FROM FOUNDER_PURCHASE WHERE user_id = %s", (target_id,))
        cur.execute("DELETE FROM USERS WHERE user_id = %s", (target_id,))
    return row, None, 200


@app.post("/admin/user/<int:target_id>/toggle-ban")
def admin_toggle_ban(target_id):
    if not g.user or not g.user.get("is_admin") or not _is_revenue_owner(uid()):
        abort(403)
    res, err, _ = _ban_or_unban_user(target_id, uid())
    if err:
        flash(err, "error")
    else:
        r = res["row"]
        flash(f"{'Banned' if res['is_banned'] else 'Unbanned'} {r['first_name']} {r['last_name']}.", "ok")
    return redirect(url_for("admin_panel"))


@app.post("/admin/user/<int:target_id>/delete")
def admin_delete_user(target_id):
    if not g.user or not g.user.get("is_admin") or not _is_revenue_owner(uid()):
        abort(403)
    row, err, _ = _remove_user_account(target_id)
    if err:
        flash(err, "error")
    else:
        flash(f"Removed account #{row['user_id']} ({row['first_name']} {row['last_name']}).", "ok")
    return redirect(url_for("admin_panel"))


@app.post("/api/agent/admin/user/<int:target_id>/ban")
def api_agent_admin_ban(target_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    me = q("SELECT is_admin FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not me or not me["is_admin"] or not _is_revenue_owner(user_id):
        return jsonify({"ok": False, "error": "Only Tyler Matheny and Tejas Jillella can ban or unban accounts."}), 403
    res, berr, code = _ban_or_unban_user(target_id, user_id)
    if berr:
        return jsonify({"ok": False, "error": berr}), code
    return jsonify({"ok": True, "is_banned": res["is_banned"]})


@app.post("/api/agent/admin/user/<int:target_id>/delete")
def api_agent_admin_delete(target_id):
    user_id, err = _require_agent_user()
    if err:
        return err
    me = q("SELECT is_admin FROM USERS WHERE user_id = %s", (user_id,), one=True)
    if not me or not me["is_admin"] or not _is_revenue_owner(user_id):
        return jsonify({"ok": False, "error": "Only Tyler Matheny and Tejas Jillella can remove accounts."}), 403
    row, derr, code = _remove_user_account(target_id)
    if derr:
        return jsonify({"ok": False, "error": derr}), code
    return jsonify({"ok": True, "deleted_user_id": row["user_id"]})


if __name__ == "__main__":
    app.run(host="0.0.0.0", port=int(os.environ.get("PORT", "5000")), debug=os.environ.get("GV_DEBUG") == "1")
