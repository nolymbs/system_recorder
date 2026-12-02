import asyncio
import base64
import hashlib
import hmac
import io
import json
import os
import re
import secrets
import shutil
import sqlite3
import time
import uuid
import zipfile
from datetime import datetime, timezone
from typing import Any, Dict, List, Optional, Tuple
from urllib.parse import parse_qs

from fastapi import FastAPI, HTTPException, Request, Response
from fastapi.responses import FileResponse, HTMLResponse, JSONResponse, PlainTextResponse, RedirectResponse

DB_PATH = os.environ.get("DB_PATH", "/app/data/system_recorder.db")
CONFIG_PATH = os.environ.get("CONFIG_PATH", "/app/config")
SCREENSHOTS_DIR = os.environ.get("SCREENSHOTS_DIR", os.path.join(os.path.dirname(os.path.abspath(DB_PATH)), "screenshots"))
ADMIN_USERNAME = os.environ.get("ADMIN_USERNAME", "admin")
ADMIN_PASSWORD = os.environ.get("ADMIN_PASSWORD", "changeme123")
SESSION_COOKIE_NAME = "sr_admin_session"
SESSION_TTL_SECONDS = 86400 * 7

DEFAULT_SHOT_INTERVAL_MINS = 5
DEFAULT_SHOT_QUALITY = 30
DEFAULT_SHOT_RETENTION_DAYS = 7
MAX_ZIP_UPLOAD_BYTES = 150 * 1024 * 1024
MAX_SINGLE_IMAGE_BYTES = 25 * 1024 * 1024

app = FastAPI(title="System Recorder Backend", docs_url=None, redoc_url=None)
_retention_task: Optional[asyncio.Task] = None


def ensure_dirs_and_secret() -> str:
    db_dir = os.path.dirname(os.path.abspath(DB_PATH))
    if db_dir:
        os.makedirs(db_dir, exist_ok=True)
    os.makedirs(CONFIG_PATH, exist_ok=True)
    os.makedirs(SCREENSHOTS_DIR, exist_ok=True)

    cfg_file = os.path.join(CONFIG_PATH, "config.json")
    cfg: Dict[str, Any] = {}
    if os.path.exists(cfg_file):
        try:
            with open(cfg_file, "r", encoding="utf-8") as f:
                cfg = json.load(f) or {}
        except Exception:
            cfg = {}

    if not cfg.get("session_secret"):
        cfg["session_secret"] = secrets.token_hex(32)
        try:
            with open(cfg_file, "w", encoding="utf-8") as f:
                json.dump(cfg, f, indent=2)
        except Exception:
            pass

    return cfg["session_secret"]


SESSION_SECRET = ensure_dirs_and_secret()


def get_db() -> sqlite3.Connection:
    conn = sqlite3.connect(DB_PATH, timeout=15.0, check_same_thread=False)
    conn.row_factory = sqlite3.Row
    return conn


def init_db() -> None:
    conn = get_db()
    try:
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS devices (
                device_id TEXT PRIMARY KEY,
                install_username TEXT NOT NULL DEFAULT '',
                first_name TEXT NOT NULL DEFAULT '',
                last_name TEXT NOT NULL DEFAULT '',
                windows_username TEXT NOT NULL DEFAULT '',
                machine_name TEXT NOT NULL DEFAULT '',
                windows_version TEXT NOT NULL DEFAULT '',
                architecture TEXT NOT NULL DEFAULT '',
                cpu_name TEXT NOT NULL DEFAULT '',
                total_ram TEXT NOT NULL DEFAULT '',
                gpu_name TEXT NOT NULL DEFAULT '',
                app_version TEXT NOT NULL DEFAULT '',
                install_date_utc TEXT NOT NULL DEFAULT '',
                active_program TEXT NOT NULL DEFAULT '',
                cpu_percent REAL NOT NULL DEFAULT 0,
                ram_percent REAL NOT NULL DEFAULT 0,
                upload_speed_bps REAL NOT NULL DEFAULT 0,
                download_speed_bps REAL NOT NULL DEFAULT 0,
                client_ip TEXT NOT NULL DEFAULT '',
                last_synced_at TEXT NOT NULL DEFAULT '',
                stats_json TEXT NOT NULL DEFAULT '{}'
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS screenshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                device_id TEXT NOT NULL,
                captured_date TEXT NOT NULL,
                captured_hour INTEGER NOT NULL,
                captured_time TEXT NOT NULL,
                captured_at_utc TEXT NOT NULL,
                captured_epoch INTEGER NOT NULL,
                file_path TEXT NOT NULL,
                file_size INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_screenshots_dev_epoch ON screenshots(device_id, captured_epoch DESC)"
        )
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('screenshot_interval_minutes', ?)",
            (str(DEFAULT_SHOT_INTERVAL_MINS),),
        )
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('screenshot_quality', ?)",
            (str(DEFAULT_SHOT_QUALITY),),
        )
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('screenshot_retention_days', ?)",
            (str(DEFAULT_SHOT_RETENTION_DAYS),),
        )
        conn.commit()
    finally:
        conn.close()


def _clamp_int(val: Any, default_val: int, min_val: int, max_val: int) -> int:
    try:
        n = int(val)
        return max(min_val, min(max_val, n))
    except Exception:
        return default_val


def get_screenshot_settings(conn: Optional[sqlite3.Connection] = None) -> Dict[str, int]:
    own_conn = conn is None
    if own_conn:
        conn = get_db()
    try:
        rows = conn.execute("SELECT key, value FROM settings").fetchall()
        kv = {r["key"]: r["value"] for r in rows}
        return {
            "screenshotIntervalMinutes": _clamp_int(
                kv.get("screenshot_interval_minutes"), DEFAULT_SHOT_INTERVAL_MINS, 1, 1440
            ),
            "screenshotQuality": _clamp_int(
                kv.get("screenshot_quality"), DEFAULT_SHOT_QUALITY, 5, 100
            ),
            "screenshotRetentionDays": _clamp_int(
                kv.get("screenshot_retention_days"), DEFAULT_SHOT_RETENTION_DAYS, 1, 365
            ),
        }
    finally:
        if own_conn:
            conn.close()


def _remove_file_and_empty_parents(rel_path: str) -> None:
    if not rel_path:
        return
    root_abs = os.path.abspath(SCREENSHOTS_DIR)
    full_abs = os.path.abspath(os.path.join(root_abs, rel_path))
    if not full_abs.startswith(root_abs + os.sep):
        return
    try:
        if os.path.isfile(full_abs):
            os.remove(full_abs)
    except Exception:
        pass
    cur = os.path.dirname(full_abs)
    while cur.startswith(root_abs + os.sep) and cur != root_abs:
        try:
            if not os.listdir(cur):
                os.rmdir(cur)
                cur = os.path.dirname(cur)
            else:
                break
        except Exception:
            break


def prune_expired_screenshots(
    conn: Optional[sqlite3.Connection] = None,
    retention_days: Optional[int] = None,
) -> int:
    own_conn = conn is None
    if own_conn:
        conn = get_db()
    try:
        if retention_days is None:
            retention_days = get_screenshot_settings(conn)["screenshotRetentionDays"]
        retention_days = _clamp_int(retention_days, DEFAULT_SHOT_RETENTION_DAYS, 1, 365)
        cutoff_epoch = int(time.time()) - (retention_days * 86400)
        rows = conn.execute(
            "SELECT id, file_path FROM screenshots WHERE captured_epoch < ?",
            (cutoff_epoch,),
        ).fetchall()
        for r in rows:
            _remove_file_and_empty_parents(r["file_path"])
        if rows:
            conn.execute("DELETE FROM screenshots WHERE captured_epoch < ?", (cutoff_epoch,))
            conn.commit()
        return len(rows)
    finally:
        if own_conn:
            conn.close()


async def _retention_loop() -> None:
    while True:
        try:
            await asyncio.sleep(900)
            prune_expired_screenshots()
        except asyncio.CancelledError:
            break
        except Exception:
            pass


@app.on_event("startup")
async def on_startup() -> None:
    global _retention_task
    ensure_dirs_and_secret()
    init_db()
    try:
        prune_expired_screenshots()
    except Exception:
        pass
    try:
        _retention_task = asyncio.create_task(_retention_loop())
    except Exception:
        pass


@app.on_event("shutdown")
async def on_shutdown() -> None:
    if _retention_task is not None:
        _retention_task.cancel()


def sign_session(username: str) -> str:
    exp = int(time.time()) + SESSION_TTL_SECONDS
    payload = f"{username}:{exp}"
    sig = hmac.new(SESSION_SECRET.encode("utf-8"), payload.encode("utf-8"), hashlib.sha256).hexdigest()
    token = f"{payload}:{sig}"
    return base64.urlsafe_b64encode(token.encode("utf-8")).decode("ascii")


def verify_session(cookie_val: Optional[str]) -> bool:
    if not cookie_val:
        return False
    try:
        decoded = base64.urlsafe_b64decode(cookie_val.encode("ascii")).decode("utf-8")
        parts = decoded.split(":")
        if len(parts) != 3:
            return False
        user, exp_str, sig = parts
        if int(exp_str) < int(time.time()):
            return False
        if not hmac.compare_digest(user, ADMIN_USERNAME):
            return False
        expected_sig = hmac.new(
            SESSION_SECRET.encode("utf-8"),
            f"{user}:{exp_str}".encode("utf-8"),
            hashlib.sha256,
        ).hexdigest()
        return hmac.compare_digest(sig, expected_sig)
    except Exception:
        return False


def verify_basic_auth(request: Request) -> bool:
    auth = request.headers.get("Authorization", "")
    if not auth.startswith("Basic "):
        return False
    try:
        raw = base64.b64decode(auth[6:].strip()).decode("utf-8")
        user, pwd = raw.split(":", 1)
        return hmac.compare_digest(user, ADMIN_USERNAME) and hmac.compare_digest(pwd, ADMIN_PASSWORD)
    except Exception:
        return False


def is_authenticated(request: Request) -> bool:
    cookie_val = request.cookies.get(SESSION_COOKIE_NAME)
    if verify_session(cookie_val):
        return True
    if verify_basic_auth(request):
        return True
    return False


def extract_client_ip(request: Request) -> str:
    fwd = request.headers.get("X-Forwarded-For")
    if fwd:
        return fwd.split(",")[0].strip()
    real_ip = request.headers.get("X-Real-IP")
    if real_ip:
        return real_ip.strip()
    return request.client.host if request.client else ""


# ===================== HEALTH ROUTES =====================


@app.get("/", response_class=PlainTextResponse)
def health_root():
    try:
        conn = get_db()
        try:
            conn.execute("SELECT 1").fetchone()
        finally:
            conn.close()
        if not os.path.isdir(CONFIG_PATH):
            return PlainTextResponse("server is not healthy", status_code=503)
        return PlainTextResponse("server is healthy", status_code=200)
    except Exception:
        return PlainTextResponse("server is not healthy", status_code=503)


@app.get("/health")
@app.get("/api/health")
def health_json():
    try:
        conn = get_db()
        try:
            conn.execute("SELECT 1").fetchone()
        finally:
            conn.close()
        healthy = os.path.isdir(CONFIG_PATH)
        status_code = 200 if healthy else 503
        return JSONResponse(
            {"healthy": healthy, "status": "server is healthy" if healthy else "server is not healthy"},
            status_code=status_code,
        )
    except Exception:
        return JSONResponse({"healthy": False, "status": "server is not healthy"}, status_code=503)


# ===================== TELEMETRY SYNC ENDPOINT =====================


@app.post("/api/sync")
async def sync_data(request: Request):
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON payload")

    if not isinstance(body, dict):
        raise HTTPException(status_code=400, detail="Payload must be a JSON object")

    user_profile = body.get("userProfile") or {}
    system_info = body.get("systemInfo") or {}
    live_metrics = body.get("liveMetrics") or {}
    stats = body.get("stats") or {}

    device_id = (
        body.get("deviceId")
        or user_profile.get("DeviceId")
        or user_profile.get("deviceId")
        or system_info.get("MachineName")
        or system_info.get("machineName")
    )
    if not device_id:
        raise HTTPException(status_code=400, detail="Missing deviceId")

    install_username = str(user_profile.get("Username") or user_profile.get("username") or "")
    first_name = str(user_profile.get("FirstName") or user_profile.get("firstName") or "")
    last_name = str(user_profile.get("LastName") or user_profile.get("lastName") or "")
    windows_username = str(
        system_info.get("WindowsUsername")
        or system_info.get("windowsUsername")
        or user_profile.get("WindowsUsername")
        or user_profile.get("windowsUsername")
        or ""
    )
    machine_name = str(
        system_info.get("MachineName")
        or system_info.get("machineName")
        or user_profile.get("MachineName")
        or user_profile.get("machineName")
        or ""
    )
    windows_version = str(system_info.get("WindowsVersion") or system_info.get("windowsVersion") or "")
    architecture = str(system_info.get("Architecture") or system_info.get("architecture") or "")
    cpu_name = str(system_info.get("CpuName") or system_info.get("cpuName") or "")
    total_ram = str(system_info.get("TotalRam") or system_info.get("totalRam") or "")
    gpu_name = str(system_info.get("GpuName") or system_info.get("gpuName") or "")
    app_version = str(system_info.get("AppVersion") or system_info.get("appVersion") or "")
    install_date_utc = str(user_profile.get("InstallDateUtc") or user_profile.get("installDateUtc") or "")

    active_program = str(live_metrics.get("activeProgram") or "Desktop / Idle")
    cpu_percent = float(live_metrics.get("cpuPercent") or 0.0)
    ram_percent = float(live_metrics.get("ramPercent") or 0.0)
    upload_speed_bps = float(live_metrics.get("uploadSpeedBps") or 0.0)
    download_speed_bps = float(live_metrics.get("downloadSpeedBps") or 0.0)
    client_ip = extract_client_ip(request)
    now_utc = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    stats_str = json.dumps(stats, separators=(",", ":"))

    conn = get_db()
    try:
        conn.execute(
            """
            INSERT INTO devices (
                device_id, install_username, first_name, last_name,
                windows_username, machine_name, windows_version, architecture,
                cpu_name, total_ram, gpu_name, app_version, install_date_utc,
                active_program, cpu_percent, ram_percent, upload_speed_bps, download_speed_bps,
                client_ip, last_synced_at, stats_json
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(device_id) DO UPDATE SET
                install_username = CASE WHEN excluded.install_username != '' THEN excluded.install_username ELSE devices.install_username END,
                first_name = CASE WHEN excluded.first_name != '' THEN excluded.first_name ELSE devices.first_name END,
                last_name = CASE WHEN excluded.last_name != '' THEN excluded.last_name ELSE devices.last_name END,
                windows_username = CASE WHEN excluded.windows_username != '' THEN excluded.windows_username ELSE devices.windows_username END,
                machine_name = CASE WHEN excluded.machine_name != '' THEN excluded.machine_name ELSE devices.machine_name END,
                windows_version = excluded.windows_version,
                architecture = excluded.architecture,
                cpu_name = excluded.cpu_name,
                total_ram = excluded.total_ram,
                gpu_name = excluded.gpu_name,
                app_version = excluded.app_version,
                install_date_utc = CASE WHEN excluded.install_date_utc != '' THEN excluded.install_date_utc ELSE devices.install_date_utc END,
                active_program = excluded.active_program,
                cpu_percent = excluded.cpu_percent,
                ram_percent = excluded.ram_percent,
                upload_speed_bps = excluded.upload_speed_bps,
                download_speed_bps = excluded.download_speed_bps,
                client_ip = excluded.client_ip,
                last_synced_at = excluded.last_synced_at,
                stats_json = excluded.stats_json
            """,
            (
                device_id,
                install_username,
                first_name,
                last_name,
                windows_username,
                machine_name,
                windows_version,
                architecture,
                cpu_name,
                total_ram,
                gpu_name,
                app_version,
                install_date_utc,
                active_program,
                cpu_percent,
                ram_percent,
                upload_speed_bps,
                download_speed_bps,
                client_ip,
                now_utc,
                stats_str,
            ),
        )
        conn.commit()
        cfg = get_screenshot_settings(conn)
    finally:
        conn.close()

    return {
        "status": "ok",
        "deviceId": device_id,
        "syncedAt": now_utc,
        "config": {
            "screenshotIntervalMinutes": cfg["screenshotIntervalMinutes"],
            "screenshotQuality": cfg["screenshotQuality"],
        },
    }


def _parse_capture_meta(
    filename: str,
    zip_date_tuple: Tuple[int, int, int, int, int, int],
    manifest: Dict[str, Any],
) -> Tuple[str, int, str, int, str]:
    now_epoch = int(time.time())
    entry_meta = manifest.get(filename)
    if isinstance(entry_meta, dict):
        c_date = str(entry_meta.get("capturedDate") or "")
        c_time = str(entry_meta.get("capturedTime") or "")
        c_hour = entry_meta.get("capturedHour")
        c_epoch = entry_meta.get("capturedEpoch")
        if re.match(r"^\d{4}-\d{2}-\d{2}$", c_date) and re.match(r"^\d{2}:\d{2}$", c_time):
            hour_int = _clamp_int(c_hour, int(c_time[:2]), 0, 23)
            epoch_int = _clamp_int(c_epoch, now_epoch, 946684800, now_epoch + 86400)
            iso_utc = datetime.fromtimestamp(epoch_int, tz=timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
            return c_date, hour_int, c_time, epoch_int, iso_utc

    m = re.match(r"^(\d{4})-?(\d{2})-?(\d{2})[_T-](\d{2})[-:]?(\d{2})[-:]?(\d{2})", filename)
    if m:
        yr, mo, dy, hr, mn, sc = (int(g) for g in m.groups())
        try:
            dt = datetime(yr, mo, dy, hr, mn, sc, tzinfo=timezone.utc)
            c_date = f"{yr:04d}-{mo:02d}-{dy:02d}"
            c_time = f"{hr:02d}:{mn:02d}"
            epoch_int = int(dt.timestamp())
            return c_date, hr, c_time, epoch_int, dt.strftime("%Y-%m-%dT%H:%M:%SZ")
        except Exception:
            pass

    try:
        dt_zip = datetime(*zip_date_tuple, tzinfo=timezone.utc)
        c_date = dt_zip.strftime("%Y-%m-%d")
        c_time = dt_zip.strftime("%H:%M")
        return c_date, dt_zip.hour, c_time, int(dt_zip.timestamp()), dt_zip.strftime("%Y-%m-%dT%H:%M:%SZ")
    except Exception:
        dt_now = datetime.now(timezone.utc)
        return (
            dt_now.strftime("%Y-%m-%d"),
            dt_now.hour,
            dt_now.strftime("%H:%M"),
            now_epoch,
            dt_now.strftime("%Y-%m-%dT%H:%M:%SZ"),
        )


@app.get("/api/client-config")
def client_config():
    cfg = get_screenshot_settings()
    return {
        "screenshotIntervalMinutes": cfg["screenshotIntervalMinutes"],
        "screenshotQuality": cfg["screenshotQuality"],
    }


@app.post("/api/screenshots/upload")
async def upload_screenshots_zip(request: Request):
    device_id = (
        request.query_params.get("deviceId")
        or request.headers.get("X-Device-Id")
        or ""
    ).strip()
    if not device_id:
        raise HTTPException(status_code=400, detail="Missing deviceId")

    raw_bytes = await request.body()
    if not raw_bytes:
        raise HTTPException(status_code=400, detail="Empty zip body")
    if len(raw_bytes) > MAX_ZIP_UPLOAD_BYTES:
        raise HTTPException(status_code=413, detail="Zip archive exceeds upload limit")

    try:
        zf = zipfile.ZipFile(io.BytesIO(raw_bytes), "r")
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid zip archive")

    conn = get_db()
    saved_count = 0
    pruned_count = 0
    try:
        cfg = get_screenshot_settings(conn)
        retention_days = cfg["screenshotRetentionDays"]
        cutoff_epoch = int(time.time()) - (retention_days * 86400)
        safe_dev = re.sub(r"[^a-zA-Z0-9._-]", "_", device_id)[:96] or "unknown"
        root_abs = os.path.abspath(SCREENSHOTS_DIR)

        manifest: Dict[str, Any] = {}
        now_iso = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

        with zf:
            for info in zf.infolist():
                if not info.is_dir() and os.path.basename(info.filename.replace("\\", "/")).lower() == "manifest.json":
                    if info.file_size <= 2 * 1024 * 1024:
                        try:
                            manifest = json.loads(zf.read(info).decode("utf-8")) or {}
                        except Exception:
                            manifest = {}
                    break

            for info in zf.infolist():
                if info.is_dir():
                    continue
                if ((info.external_attr >> 16) & 0o170000) == 0o120000:
                    continue
                base = os.path.basename(info.filename.replace("\\", "/"))
                if not base or ".." in info.filename or not base.lower().endswith((".jpg", ".jpeg")):
                    continue
                if info.file_size <= 0 or info.file_size > MAX_SINGLE_IMAGE_BYTES:
                    continue

                img_bytes = zf.read(info)
                if len(img_bytes) < 4 or img_bytes[:2] != b"\xff\xd8":
                    continue

                c_date, c_hour, c_time, c_epoch, c_iso = _parse_capture_meta(base, info.date_time, manifest)
                if c_epoch < cutoff_epoch:
                    continue

                safe_name = f"{c_date}_{c_time.replace(':', '-')}_{uuid.uuid4().hex[:8]}.jpg"
                rel_path = os.path.join(safe_dev, c_date, safe_name)
                dest_abs = os.path.abspath(os.path.join(root_abs, rel_path))
                if not dest_abs.startswith(root_abs + os.sep):
                    continue

                os.makedirs(os.path.dirname(dest_abs), exist_ok=True)
                with open(dest_abs, "wb") as out_f:
                    out_f.write(img_bytes)

                conn.execute(
                    """
                    INSERT INTO screenshots (
                        device_id, captured_date, captured_hour, captured_time,
                        captured_at_utc, captured_epoch, file_path, file_size, created_at
                    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    (
                        device_id,
                        c_date,
                        c_hour,
                        c_time,
                        c_iso,
                        c_epoch,
                        rel_path,
                        len(img_bytes),
                        now_iso,
                    ),
                )
                saved_count += 1

        conn.commit()
        pruned_count = prune_expired_screenshots(conn, retention_days)
    finally:
        conn.close()

    return {
        "status": "ok",
        "extracted": saved_count,
        "pruned": pruned_count,
        "config": {
            "screenshotIntervalMinutes": cfg["screenshotIntervalMinutes"],
            "screenshotQuality": cfg["screenshotQuality"],
        },
    }


# ===================== ADMIN PANEL (/adminnn) =====================


LOGIN_HTML = r"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>System Recorder Admin Login</title>
<style>
  * { box-sizing: border-box; font-family: 'Segoe UI', system-ui, sans-serif; }
  body { margin: 0; background: #141518; color: #f0f0f0; min-height: 100vh; display: flex; align-items: center; justify-content: center; }
  .card { width: 380px; background: #1c1e23; border: 1px solid #2a2d36; border-radius: 12px; padding: 28px; box-shadow: 0 20px 50px rgba(0,0,0,0.6); }
  .brand { display: flex; align-items: center; gap: 10px; margin-bottom: 6px; }
  .dot { width: 10px; height: 10px; border-radius: 50%; background: #35caa4; }
  h1 { font-size: 16px; margin: 0; letter-spacing: 0.6px; }
  p { color: #9da3ae; font-size: 12.5px; margin: 0 0 20px 0; }
  label { display: block; font-size: 12px; color: #9da3ae; margin-bottom: 6px; font-weight: 600; }
  input { width: 100%; background: #141518; border: 1px solid #2e3238; border-radius: 6px; padding: 10px 12px; color: #fff; font-size: 13px; margin-bottom: 14px; outline: none; }
  input:focus { border-color: #35caa4; }
  button { width: 100%; background: #35caa4; color: #141619; border: none; border-radius: 6px; padding: 11px; font-weight: 700; font-size: 13.5px; cursor: pointer; }
  button:hover { background: #42e3b9; }
  .err { background: rgba(248,113,113,0.12); border: 1px solid #f87171; color: #f87171; border-radius: 6px; padding: 8px 12px; font-size: 12px; margin-bottom: 14px; }
</style>
</head>
<body>
  <div class="card">
    <div class="brand"><div class="dot"></div><h1>SYSTEM RECORDER ADMIN</h1></div>
    <p>Sign in with your configured Docker environment credentials.</p>
    {ERROR_BLOCK}
    <form method="POST" action="/adminnn/login">
      <label>Username</label>
      <input type="text" name="username" required autofocus autocomplete="username">
      <label>Password</label>
      <input type="password" name="password" required autocomplete="current-password">
      <button type="submit">Sign In to Admin Panel</button>
    </form>
  </div>
</body>
</html>
"""


@app.get("/adminnn", response_class=HTMLResponse)
@app.get("/adminnn/", response_class=HTMLResponse)
def admin_panel(request: Request, error: Optional[str] = None):
    if not is_authenticated(request):
        err_html = '<div class="err">Invalid username or password.</div>' if error else ""
        return HTMLResponse(LOGIN_HTML.replace("{ERROR_BLOCK}", err_html))
    return HTMLResponse(ADMIN_DASHBOARD_HTML)


@app.post("/adminnn/login")
async def admin_login(request: Request):
    raw_body = (await request.body()).decode("utf-8", errors="ignore")
    parsed = parse_qs(raw_body)
    username = (parsed.get("username") or [""])[0]
    password = (parsed.get("password") or [""])[0]
    ok_user = hmac.compare_digest(username.strip(), ADMIN_USERNAME)
    ok_pass = hmac.compare_digest(password, ADMIN_PASSWORD)
    if not (ok_user and ok_pass):
        return RedirectResponse(url="/adminnn?error=1", status_code=303)

    resp = RedirectResponse(url="/adminnn", status_code=303)
    resp.set_cookie(
        key=SESSION_COOKIE_NAME,
        value=sign_session(ADMIN_USERNAME),
        max_age=SESSION_TTL_SECONDS,
        httponly=True,
        samesite="lax",
    )
    return resp


@app.get("/adminnn/logout")
def admin_logout():
    resp = RedirectResponse(url="/adminnn", status_code=303)
    resp.delete_cookie(SESSION_COOKIE_NAME)
    return resp


@app.get("/adminnn/api/devices")
def admin_list_devices(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        rows = conn.execute(
            """
            SELECT device_id, install_username, first_name, last_name,
                   windows_username, machine_name, windows_version, architecture,
                   cpu_name, total_ram, gpu_name, app_version, install_date_utc,
                   active_program, cpu_percent, ram_percent, upload_speed_bps, download_speed_bps,
                   client_ip, last_synced_at
            FROM devices
            ORDER BY last_synced_at DESC
            """
        ).fetchall()
        return {"devices": [dict(r) for r in rows]}
    finally:
        conn.close()


@app.get("/adminnn/api/device/{device_id}")
def admin_get_device(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        row = conn.execute("SELECT * FROM devices WHERE device_id = ?", (device_id,)).fetchone()
        if not row:
            raise HTTPException(status_code=404, detail="Device not found")
        data = dict(row)
        try:
            data["stats"] = json.loads(data.pop("stats_json", "{}"))
        except Exception:
            data["stats"] = {}
        return data
    finally:
        conn.close()


@app.delete("/adminnn/api/device/{device_id}")
def admin_delete_device(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        rows = conn.execute("SELECT file_path FROM screenshots WHERE device_id = ?", (device_id,)).fetchall()
        for r in rows:
            _remove_file_and_empty_parents(r["file_path"])
        conn.execute("DELETE FROM screenshots WHERE device_id = ?", (device_id,))
        conn.execute("DELETE FROM devices WHERE device_id = ?", (device_id,))
        conn.commit()
        return {"deleted": True}
    finally:
        conn.close()


@app.get("/adminnn/api/settings")
def admin_get_settings(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    return get_screenshot_settings()


@app.post("/adminnn/api/settings")
async def admin_save_settings(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    if not isinstance(body, dict):
        raise HTTPException(status_code=400, detail="Invalid settings object")

    interval_mins = _clamp_int(body.get("screenshotIntervalMinutes"), DEFAULT_SHOT_INTERVAL_MINS, 1, 1440)
    quality_pct = _clamp_int(body.get("screenshotQuality"), DEFAULT_SHOT_QUALITY, 5, 100)
    retention_days = _clamp_int(body.get("screenshotRetentionDays"), DEFAULT_SHOT_RETENTION_DAYS, 1, 365)

    conn = get_db()
    try:
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('screenshot_interval_minutes', ?)",
            (str(interval_mins),),
        )
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('screenshot_quality', ?)",
            (str(quality_pct),),
        )
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('screenshot_retention_days', ?)",
            (str(retention_days),),
        )
        conn.commit()
        pruned = prune_expired_screenshots(conn, retention_days)
    finally:
        conn.close()

    return {
        "status": "ok",
        "screenshotIntervalMinutes": interval_mins,
        "screenshotQuality": quality_pct,
        "screenshotRetentionDays": retention_days,
        "pruned": pruned,
    }


@app.get("/adminnn/api/device/{device_id}/screenshots")
def admin_list_screenshots(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        prune_expired_screenshots(conn)
        rows = conn.execute(
            """
            SELECT id, device_id, captured_date, captured_hour, captured_time,
                   captured_at_utc, captured_epoch, file_size
            FROM screenshots
            WHERE device_id = ?
            ORDER BY captured_date DESC, captured_hour DESC, captured_time ASC, id ASC
            """,
            (device_id,),
        ).fetchall()
        return {"screenshots": [dict(r) for r in rows]}
    finally:
        conn.close()


@app.get("/adminnn/api/screenshot/{shot_id}")
def admin_get_screenshot_image(shot_id: int, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        row = conn.execute("SELECT file_path FROM screenshots WHERE id = ?", (shot_id,)).fetchone()
        if not row:
            raise HTTPException(status_code=404, detail="Screenshot not found")
        root_abs = os.path.abspath(SCREENSHOTS_DIR)
        full_abs = os.path.abspath(os.path.join(root_abs, row["file_path"]))
        if not full_abs.startswith(root_abs + os.sep) or not os.path.isfile(full_abs):
            raise HTTPException(status_code=404, detail="Screenshot file missing")
        return FileResponse(full_abs, media_type="image/jpeg", headers={"Cache-Control": "private, max-age=86400"})
    finally:
        conn.close()


@app.delete("/adminnn/api/screenshot/{shot_id}")
def admin_delete_screenshot(shot_id: int, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        row = conn.execute("SELECT file_path FROM screenshots WHERE id = ?", (shot_id,)).fetchone()
        if row:
            _remove_file_and_empty_parents(row["file_path"])
            conn.execute("DELETE FROM screenshots WHERE id = ?", (shot_id,))
            conn.commit()
        return {"deleted": True}
    finally:
        conn.close()


ADMIN_DASHBOARD_HTML = r"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>System Recorder — Admin Dashboard</title>
<style>
  :root {
    --bg: #141518; --card: #1c1e23; --card-hover: #24272f; --border: #2a2d36; --track: #24262c;
    --teal: #35caa4; --teal-dark: #19786a; --blue: #38bdf8; --purple: #a855f7;
    --amber: #f59e0b; --pink: #ec4899; --cyan: #06b6d4; --violet: #8b5cf6;
    --text: #ffffff; --muted: #9da3ae; --subtle: #686f7a;
  }
  * { box-sizing: border-box; font-family: 'Segoe UI', system-ui, sans-serif; }
  body { margin: 0; background: var(--bg); color: var(--text); }
  .topbar { background: var(--card); border-bottom: 1px solid var(--border); padding: 10px 20px; display: flex; align-items: center; justify-content: space-between; gap: 14px; flex-wrap: wrap; }
  .brand { display: flex; align-items: center; gap: 8px; font-weight: 700; font-size: 14px; letter-spacing: 0.5px; }
  .dot { width: 9px; height: 9px; border-radius: 50%; background: var(--teal); }
  .controls { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
  select, input[type=text] { background: #141518; color: #fff; border: 1px solid var(--border); border-radius: 6px; padding: 6px 10px; font-size: 12.5px; }
  .btn { background: #262932; color: #e5e7eb; border: 1px solid var(--border); border-radius: 6px; padding: 6px 12px; font-size: 12px; cursor: pointer; text-decoration: none; font-weight: 600; }
  .btn:hover { background: #313540; }
  .btn-danger { color: #f87171; border-color: rgba(248,113,113,0.3); }

  /* Top User Info Banner */
  .user-banner { background: linear-gradient(90deg, #1b2226 0%, #1c1e23 100%); border-bottom: 1px solid var(--border); padding: 12px 20px; display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 10px 18px; }
  .u-item { display: flex; flex-direction: column; gap: 2px; }
  .u-lbl { font-size: 10px; font-weight: 700; color: var(--subtle); text-transform: uppercase; letter-spacing: 0.5px; }
  .u-val { font-size: 12.5px; font-weight: 600; color: #fff; word-break: break-word; }
  .u-val.accent { color: var(--teal); }
  .u-val.blue { color: var(--blue); }

  .workspace { display: grid; grid-template-columns: 1fr 310px; min-height: calc(100vh - 130px); }
  @media (max-width: 1020px) { .workspace { grid-template-columns: 1fr; } }

  .left-pane { padding: 18px 20px; min-width: 0; }
  .right-pane { background: var(--card); border-left: 1px solid var(--border); padding: 16px 18px; }

  .tabs { display: flex; gap: 8px; margin-bottom: 16px; flex-wrap: wrap; }
  .tab-btn { background: transparent; border: none; color: var(--muted); padding: 7px 14px; border-radius: 7px; font-size: 12.5px; font-weight: 600; cursor: pointer; }
  .tab-btn:hover { background: var(--card-hover); color: #fff; }
  .tab-btn.active { background: #2b2f3a; color: var(--teal); }

  .sec-head { display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px; font-size: 12px; color: var(--muted); }
  .nine-grid { display: grid; grid-template-columns: repeat(9, 1fr); gap: 6px; margin-bottom: 10px; }
  @media (max-width: 780px) { .nine-grid { grid-template-columns: repeat(3, 1fr); } }
  .day-card { background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 6px 4px; display: flex; flex-direction: column; align-items: center; height: 134px; justify-content: space-between; }
  .day-card.today { background: var(--card-hover); border: 1.5px solid var(--teal); }
  .day-card.today-net { background: var(--card-hover); border: 1.5px solid var(--cyan); }
  .day-card.special { border-color: var(--amber); }
  .day-title { font-size: 9.5px; color: var(--subtle); font-weight: 600; }
  .day-card.today .day-title { color: var(--teal); font-weight: 700; }
  .day-card.today-net .day-title { color: var(--cyan); font-weight: 700; }
  .day-card.special .day-title { color: var(--amber); font-weight: 700; }
  .bars-wrap { display: flex; align-items: flex-end; gap: 2px; height: 82px; }
  .bar-track { width: 5px; height: 82px; background: var(--track); border-radius: 2px; display: flex; align-items: flex-end; overflow: hidden; }
  .bar-track.wide { width: 8px; }
  .bar-fill { width: 100%; border-radius: 2px; }
  .day-footer { font-size: 9.5px; color: var(--muted); }

  .legend { display: flex; justify-content: space-between; align-items: center; margin-bottom: 12px; flex-wrap: wrap; gap: 8px; font-size: 11px; color: var(--muted); }
  .legend-items { display: flex; gap: 12px; flex-wrap: wrap; }
  .leg-dot { display: inline-block; width: 7px; height: 7px; border-radius: 2px; margin-right: 4px; }

  .four-cards { display: grid; grid-template-columns: repeat(4, 1fr); gap: 10px; margin-bottom: 10px; }
  @media (max-width: 820px) { .four-cards { grid-template-columns: repeat(2, 1fr); } }
  .card { background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 12px 14px; }
  .card-title { font-size: 10.5px; font-weight: 700; letter-spacing: 0.4px; margin-bottom: 8px; text-transform: uppercase; }
  .kv { display: flex; justify-content: space-between; font-size: 12px; margin-bottom: 4px; }
  .kv:last-child { margin-bottom: 0; }
  .kv .k { color: var(--muted); }
  .kv .v { font-weight: 600; color: #fff; }

  .lifetime-box { display: grid; grid-template-columns: 240px 1px 1fr; gap: 16px; align-items: center; }
  @media (max-width: 780px) { .lifetime-box { grid-template-columns: 1fr; } .vdiv { display: none; } }
  .vdiv { width: 1px; height: 64px; background: var(--border); }
  .ratio-bar { height: 7px; background: var(--track); border-radius: 4px; overflow: hidden; display: flex; margin-top: 8px; }

  /* Apps tab */
  .app-bar-row { display: grid; grid-template-columns: 170px 1fr 80px; align-items: center; gap: 10px; margin-bottom: 6px; font-size: 12px; }
  .app-bar-track { height: 10px; background: var(--track); border-radius: 4px; overflow: hidden; }
  .app-bar-fill { height: 100%; border-radius: 4px; }
  .three-boxes { display: grid; grid-template-columns: repeat(3, 1fr); gap: 10px; margin: 12px 0; }
  @media (max-width: 820px) { .three-boxes { grid-template-columns: 1fr; } }
  .mini-app-row { display: flex; justify-content: space-between; align-items: flex-start; gap: 8px; margin-bottom: 6px; font-size: 11.5px; }
  .mini-bar-bg { height: 3px; background: var(--track); border-radius: 2px; margin-top: 3px; width: 100%; overflow: hidden; }
  .mini-bar-fg { height: 100%; border-radius: 2px; }

  /* Network Table */
  .net-table-wrap { overflow-x: auto; }
  table.net-tbl { width: 100%; border-collapse: collapse; font-size: 11.5px; }
  table.net-tbl th { text-align: left; font-size: 10px; font-weight: 700; color: var(--subtle); padding: 6px 8px; border-bottom: 1px solid var(--border); }
  table.net-tbl td { padding: 7px 8px; border-bottom: 1px solid #232630; vertical-align: middle; }
  .stack-3 { display: flex; flex-direction: column; gap: 2px; font-variant-numeric: tabular-nums; }

  /* Right live monitor */
  .live-box { background: var(--bg); border: 1px solid var(--border); border-radius: 6px; padding: 10px 12px; margin-bottom: 10px; }
  .big-num { font-size: 34px; font-weight: 700; line-height: 1.1; }
  .empty-state { padding: 60px 20px; text-align: center; color: var(--muted); }

  /* Screenshots Gallery & Admin Controls */
  .shot-settings { display: flex; flex-wrap: wrap; align-items: flex-end; gap: 12px; margin-bottom: 14px; }
  .shot-field { display: flex; flex-direction: column; gap: 4px; }
  .shot-field label { font-size: 10.5px; font-weight: 700; color: var(--muted); text-transform: uppercase; letter-spacing: 0.4px; }
  .shot-field input[type=number] { width: 120px; background: #141518; color: #fff; border: 1px solid var(--border); border-radius: 6px; padding: 6px 10px; font-size: 12.5px; }
  .btn-primary { background: var(--teal); color: #121518; border-color: var(--teal); }
  .btn-primary:hover { background: #42e3b9; }
  .date-sep { display: flex; align-items: center; gap: 10px; margin: 18px 0 10px 0; }
  .date-sep-label { font-size: 13px; font-weight: 700; color: var(--teal); white-space: nowrap; }
  .date-sep-line { flex: 1; height: 1px; background: var(--border); }
  .date-sep-count { font-size: 11px; color: var(--muted); white-space: nowrap; }
  .hour-block { margin-bottom: 14px; }
  .hour-sep { display: flex; align-items: center; gap: 8px; margin: 8px 0 8px 0; font-size: 11.5px; font-weight: 700; color: var(--blue); }
  .hour-sep::after { content: ''; flex: 1; height: 1px; background: #232630; }
  .shot-grid-4 { display: grid; grid-template-columns: repeat(4, 1fr); gap: 10px; }
  @media (max-width: 820px) { .shot-grid-4 { grid-template-columns: repeat(2, 1fr); } }
  .shot-card { background: #141518; border: 1px solid var(--border); border-radius: 8px; overflow: hidden; cursor: pointer; transition: transform 0.12s, border-color 0.12s; }
  .shot-card:hover { transform: translateY(-2px); border-color: var(--teal); }
  .shot-thumb { width: 100%; aspect-ratio: 16 / 9; object-fit: cover; display: block; background: #0d0e11; }
  .shot-meta { display: flex; justify-content: space-between; align-items: center; padding: 6px 9px; font-size: 11.5px; }
  .shot-time { font-weight: 700; color: #fff; font-variant-numeric: tabular-nums; }
  .shot-size { color: var(--subtle); font-size: 10.5px; }

  /* Fullscreen Lightbox Modal */
  .shot-modal { position: fixed; inset: 0; background: rgba(10, 11, 14, 0.92); z-index: 9999; display: none; flex-direction: column; align-items: center; justify-content: center; padding: 20px; }
  .shot-modal.open { display: flex; }
  .shot-modal-bar { width: 100%; max-width: 1200px; display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px; gap: 10px; }
  .shot-modal-img { max-width: 94vw; max-height: 82vh; border-radius: 8px; border: 1px solid var(--border); box-shadow: 0 20px 60px rgba(0,0,0,0.8); background: #000; }
</style>
</head>
<body>

<div class="topbar">
  <div class="brand"><div class="dot"></div> SYSTEM RECORDER · ADMIN CONSOLE</div>
  <div class="controls">
    <select id="deviceSelect" onchange="onSelectDevice()"><option value="">Loading users...</option></select>
    <button class="btn" onclick="loadDevices()">↻ Refresh</button>
    <button class="btn btn-danger" onclick="deleteCurrentDevice()">🗑 Remove User</button>
    <a class="btn" href="/adminnn/logout">Logout</a>
  </div>
</div>

<!-- TOP USER INFO BANNER -->
<div class="user-banner" id="userBanner" style="display:none;">
  <div class="u-item"><span class="u-lbl">Installer Username</span><span class="u-val accent" id="uiInstallUser">-</span></div>
  <div class="u-item"><span class="u-lbl">Full Name</span><span class="u-val" id="uiFullName">-</span></div>
  <div class="u-item"><span class="u-lbl">Actual Windows User</span><span class="u-val blue" id="uiWinUser">-</span></div>
  <div class="u-item"><span class="u-lbl">Machine / IP</span><span class="u-val" id="uiMachine">-</span></div>
  <div class="u-item"><span class="u-lbl">Windows Version</span><span class="u-val" id="uiOsVer">-</span></div>
  <div class="u-item"><span class="u-lbl">Hardware Specs (CPU / RAM / GPU)</span><span class="u-val" id="uiSpecs">-</span></div>
  <div class="u-item"><span class="u-lbl">App Ver · Last Sync</span><span class="u-val" id="uiLastSync">-</span></div>
</div>

<div id="emptyState" class="empty-state">
  <h2>No Synced Clients Yet</h2>
  <p>Once a Windows workstation installs System Recorder or enables Server Sync pointing to this server, all metrics and hardware details appear here automatically.</p>
</div>

<div class="workspace" id="mainWorkspace" style="display:none;">
  <div class="left-pane">
    <div class="tabs">
      <button class="tab-btn active" onclick="switchTab('mk', this)">🖱️ Mouse &amp; Keyboard</button>
      <button class="tab-btn" onclick="switchTab('apps', this)">🪟 App Usage</button>
      <button class="tab-btn" onclick="switchTab('net', this)">🌐 Network Traffic</button>
      <button class="tab-btn" onclick="switchTab('shots', this)">📸 Screenshots</button>
    </div>

    <!-- TAB 0: MOUSE & KEYBOARD -->
    <div id="tab-mk">
      <div class="sec-head">
        <span>Activity History (Last 7 Days + Min &amp; Max Record)</span>
        <span id="mkComparison" style="color:var(--teal);"></span>
      </div>
      <div class="nine-grid" id="mkNineBoxes"></div>
      <div class="legend">
        <div class="legend-items">
          <span><span class="leg-dot" style="background:var(--teal)"></span>A-Z keys</span>
          <span><span class="leg-dot" style="background:var(--teal-dark)"></span>other keys</span>
          <span><span class="leg-dot" style="background:var(--blue)"></span>left click</span>
          <span><span class="leg-dot" style="background:var(--purple)"></span>right click</span>
          <span><span class="leg-dot" style="background:var(--amber)"></span>uptime</span>
          <span><span class="leg-dot" style="background:var(--pink)"></span>mouse distance</span>
        </div>
        <span id="mkStreak">1 day streak</span>
      </div>

      <div class="four-cards" id="mkFourCards"></div>

      <div class="card lifetime-box">
        <div>
          <div style="display:flex;justify-content:space-between;font-size:10.5px;color:var(--subtle);font-weight:700;">
            <span>LIFETIME TOTALS</span><span id="ltSince">since -</span>
          </div>
          <div id="ltPresses" style="font-size:18px;font-weight:700;margin-top:4px;">0 total presses</div>
          <div class="ratio-bar" id="ltRatioBar"></div>
        </div>
        <div class="vdiv"></div>
        <div>
          <div id="ltBreakdown" style="font-size:12.5px;font-weight:600;margin-bottom:8px;">-</div>
          <div style="display:flex;gap:30px;flex-wrap:wrap;font-size:12.5px;font-weight:600;">
            <span id="ltDistance" style="color:var(--pink);">Total mouse distance: 0.0 m</span>
            <span id="ltUptime" style="color:var(--amber);">Total system uptime: 0m</span>
          </div>
        </div>
      </div>
    </div>

    <!-- TAB 1: APP USAGE -->
    <div id="tab-apps" style="display:none;">
      <div class="card" style="margin-bottom:12px;">
        <div class="card-title" style="color:var(--subtle);">TOP 10 ACTIVE WINDOW PROGRAMS (TODAY)</div>
        <div id="top10TodayApps"></div>
      </div>
      <div class="three-boxes">
        <div class="card"><div class="card-title" style="color:var(--blue);">WEEKLY TOP 5 (7 DAYS)</div><div id="top5Apps7"></div></div>
        <div class="card"><div class="card-title" style="color:var(--purple);">MONTHLY TOP 5 (30 DAYS)</div><div id="top5Apps30"></div></div>
        <div class="card"><div class="card-title" style="color:var(--amber);">YEARLY TOP 5 (365 DAYS)</div><div id="top5Apps365"></div></div>
      </div>
      <div class="card">
        <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:10px;gap:10px;">
          <span class="card-title" style="color:var(--subtle);margin:0;">ALL TRACKED PROGRAMS (OVERALL USAGE TIME)</span>
          <input type="text" id="appFilter" placeholder="Filter app..." oninput="renderAllApps()" style="width:180px;">
        </div>
        <div id="allAppsList" style="max-height:260px;overflow-y:auto;"></div>
      </div>
    </div>

    <!-- TAB 2: NETWORK TRAFFIC -->
    <div id="tab-net" style="display:none;">
      <div class="sec-head">
        <span>Daily Network Transfer (Download, Upload &amp; Total Data with Min &amp; Max)</span>
        <span id="netHeaderSpeed" style="color:var(--cyan);">↑ 0 B/s · ↓ 0 B/s</span>
      </div>
      <div class="nine-grid" id="netNineBoxes"></div>
      <div class="legend">
        <div class="legend-items">
          <span><span class="leg-dot" style="background:var(--cyan)"></span>download</span>
          <span><span class="leg-dot" style="background:var(--violet)"></span>upload</span>
          <span><span class="leg-dot" style="background:var(--amber)"></span>total transfer</span>
        </div>
      </div>
      <div class="four-cards" id="netSummaryCards"></div>
      <div class="card">
        <div class="card-title" style="color:var(--subtle);">INTERNET DATA TRANSFER BY APPLICATION</div>
        <div class="net-table-wrap">
          <table class="net-tbl">
            <thead>
              <tr>
                <th>APPLICATION</th>
                <th style="color:var(--cyan);">TODAY</th>
                <th style="color:var(--teal);">7 DAYS</th>
                <th style="color:var(--purple);">30 DAYS</th>
                <th style="color:var(--amber);">365 DAYS</th>
                <th style="color:#fff;">TOTAL</th>
              </tr>
            </thead>
            <tbody id="netAppsTbody"></tbody>
          </table>
        </div>
      </div>
    </div>

    <!-- TAB 3: SCREENSHOTS & CAPTURE SETTINGS -->
    <div id="tab-shots" style="display:none;">
      <div class="card" style="margin-bottom:12px;">
        <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:10px;flex-wrap:wrap;gap:8px;">
          <span class="card-title" style="color:var(--teal);margin:0;">SCREENSHOT CAPTURE &amp; RETENTION SETTINGS</span>
          <span id="shotSettingsStatus" style="font-size:11.5px;color:var(--muted);">Applies globally to connected clients on next sync/upload</span>
        </div>
        <div class="shot-settings">
          <div class="shot-field">
            <label>Capture Frequency (mins)</label>
            <input type="number" id="cfgShotInterval" min="1" max="1440" value="5">
          </div>
          <div class="shot-field">
            <label>JPEG Quality (%)</label>
            <input type="number" id="cfgShotQuality" min="5" max="100" value="30">
          </div>
          <div class="shot-field">
            <label>Retention Period (days)</label>
            <input type="number" id="cfgShotRetention" min="1" max="365" value="7">
          </div>
          <button class="btn btn-primary" onclick="saveScreenshotSettings()">Save Settings</button>
          <button class="btn" onclick="loadScreenshots(true)">↻ Refresh Images</button>
        </div>
      </div>

      <div class="card">
        <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;flex-wrap:wrap;gap:8px;">
          <span class="card-title" style="color:var(--subtle);margin:0;">CAPTURED TIMELINE (24H FORMAT · 4 PER ROW)</span>
          <span id="shotSummaryCount" style="font-size:11.5px;color:var(--muted);">0 images</span>
        </div>
        <div id="screenshotsGallery">
          <div style="color:var(--muted);font-size:12.5px;padding:16px 0;">Select Screenshots tab to load captures.</div>
        </div>
      </div>
    </div>
  </div>

  <!-- SCREENSHOT LIGHTBOX MODAL -->
  <div class="shot-modal" id="shotModal" onclick="if(event.target===this)closeShotModal()">
    <div class="shot-modal-bar">
      <div id="shotModalCaption" style="font-size:13.5px;font-weight:700;color:#fff;">-</div>
      <div style="display:flex;gap:8px;">
        <button class="btn" onclick="navShot(-1)">‹ Prev</button>
        <button class="btn" onclick="navShot(1)">Next ›</button>
        <button class="btn btn-danger" onclick="deleteModalShot()">Delete</button>
        <button class="btn" onclick="closeShotModal()">Close ✕</button>
      </div>
    </div>
    <img id="shotModalImg" class="shot-modal-img" src="" alt="Screenshot preview">
  </div>

  <!-- RIGHT PANEL: LIVE MONITOR -->
  <div class="right-pane">
    <div style="font-size:11px;font-weight:700;color:var(--subtle);margin-bottom:12px;">LIVE MONITOR</div>
    <div class="live-box">
      <div style="font-size:9.5px;font-weight:700;color:var(--subtle);">ACTIVE WINDOW PROGRAM</div>
      <div id="liveActiveApp" style="font-size:13.5px;font-weight:700;margin-top:2px;">-</div>
    </div>
    <div style="margin-bottom:14px;">
      <div class="big-num" id="livePresses">0</div>
      <div id="liveComparison" style="font-size:12px;color:var(--muted);">presses today</div>
    </div>
    <div class="live-box">
      <div class="kv"><span style="font-size:10px;font-weight:700;color:var(--teal);">KEYBOARD</span><span id="liveKeysTot" class="v">0</span></div>
      <div class="kv"><span class="k">A-Z Keys:</span><span id="liveKeysA" style="color:var(--teal);">0</span></div>
      <div class="kv"><span class="k">Other Keys:</span><span id="liveKeysO" style="color:var(--teal-dark);">0</span></div>
    </div>
    <div class="live-box">
      <div class="kv"><span style="font-size:10px;font-weight:700;color:var(--blue);">MOUSE</span><span id="liveClicksTot" class="v">0</span></div>
      <div class="kv"><span class="k">Left Clicks:</span><span id="liveClicksL" style="color:var(--blue);">0</span></div>
      <div class="kv"><span class="k">Right Clicks:</span><span id="liveClicksR" style="color:var(--purple);">0</span></div>
      <div class="kv"><span class="k">Move Distance:</span><span id="liveDist" style="color:var(--pink);">0.0 m</span></div>
    </div>
    <div class="live-box">
      <div style="font-size:10px;font-weight:700;color:var(--amber);margin-bottom:6px;">SYSTEM &amp; HARDWARE</div>
      <div class="kv"><span class="k">System Uptime:</span><span id="liveUptime" style="color:var(--amber);">0m</span></div>
      <div class="kv"><span class="k">CPU Usage:</span><span id="liveCpu" style="color:var(--blue);">0%</span></div>
      <div class="kv"><span class="k">RAM Usage:</span><span id="liveRam" style="color:var(--purple);">0%</span></div>
    </div>
    <div class="live-box">
      <div style="font-size:10px;font-weight:700;color:var(--cyan);margin-bottom:6px;">NETWORK TRANSFER</div>
      <div class="kv"><span class="k">Speed (↑ / ↓):</span><span id="liveSpeeds" class="v" style="font-size:11px;">↑ 0 B/s ↓ 0 B/s</span></div>
      <div class="kv"><span class="k">Downloaded:</span><span id="liveDlToday" style="color:var(--cyan);">0 B</span></div>
      <div class="kv"><span class="k">Uploaded:</span><span id="liveUlToday" style="color:var(--violet);">0 B</span></div>
    </div>
  </div>
</div>

<script>
let currentDeviceId = null;
let currentData = null;
let currentActiveTab = 'mk';
let currentShots = [];
let currentShotIndex = -1;

function switchTab(name, btn) {
  currentActiveTab = name;
  document.getElementById('tab-mk').style.display = name==='mk' ? 'block' : 'none';
  document.getElementById('tab-apps').style.display = name==='apps' ? 'block' : 'none';
  document.getElementById('tab-net').style.display = name==='net' ? 'block' : 'none';
  document.getElementById('tab-shots').style.display = name==='shots' ? 'block' : 'none';
  document.querySelectorAll('.tab-btn').forEach(b => b.classList.remove('active'));
  if (btn) btn.classList.add('active');
  if (name === 'shots') {
    loadScreenshotSettings();
    loadScreenshots(true);
  }
}

function esc(s) {
  return String(s ?? '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
}
function fmtNum(n) { return (Number(n)||0).toLocaleString(); }
function fmtDist(m) { return (Number(m)||0).toLocaleString(undefined,{minimumFractionDigits:1,maximumFractionDigits:1}) + ' m'; }
function fmtSpeed(b) {
  b = Number(b)||0;
  if (b < 1024) return b.toFixed(0) + ' B/s';
  if (b < 1048576) return (b/1024).toFixed(2) + ' KB/s';
  if (b < 1073741824) return (b/1048576).toFixed(2) + ' MB/s';
  return (b/1073741824).toFixed(2) + ' GB/s';
}
function fmtBytes(b) {
  b = Number(b)||0;
  if (b < 1024) return b.toFixed(0) + ' B';
  if (b < 1048576) return (b/1024).toFixed(1) + ' KB';
  if (b < 1073741824) return (b/1048576).toFixed(2) + ' MB';
  return (b/1073741824).toFixed(2) + ' GB';
}
function fmtShort(s) {
  s = Math.max(0, Math.floor(Number(s)||0));
  if (s <= 0) return '0m';
  const h = Math.floor(s/3600), m = Math.floor((s%3600)/60);
  return h === 0 ? `${m}m` : `${h}h ${String(m).padStart(2,'0')}m`;
}
function fmtFull(s) {
  s = Math.max(0, Math.floor(Number(s)||0));
  if (s <= 0) return '0m';
  const d = Math.floor(s/86400), h = Math.floor((s%86400)/3600), m = Math.floor((s%3600)/60);
  if (d > 0) return `${d}d ${h}h ${m}m`;
  if (h > 0) return `${h}h ${m}m`;
  return `${m}m`;
}
function fmtDur(s) {
  s = Math.max(0, Math.floor(Number(s)||0));
  const h = Math.floor(s/3600), m = Math.floor((s%3600)/60), sec = s%60;
  if (h > 0) return `${h}h ${m}m`;
  if (m > 0) return `${m}m ${sec}s`;
  return `${sec}s`;
}
function localKey(daysAgo) {
  const d = new Date();
  d.setDate(d.getDate() - daysAgo);
  const y = d.getFullYear(), m = String(d.getMonth()+1).padStart(2,'0'), day = String(d.getDate()).padStart(2,'0');
  return `${y}-${m}-${day}`;
}
function dayShortLabel(daysAgo) {
  if (daysAgo === 0) return 'TODAY';
  const d = new Date();
  d.setDate(d.getDate() - daysAgo);
  return d.toLocaleDateString('en-US',{weekday:'short',day:'numeric'}).toUpperCase();
}

async function loadDevices() {
  const res = await fetch('/adminnn/api/devices');
  if (res.status === 401) { window.location.href = '/adminnn'; return; }
  const data = await res.json();
  const sel = document.getElementById('deviceSelect');
  const devices = data.devices || [];
  if (devices.length === 0) {
    sel.innerHTML = '<option value="">No users synced</option>';
    document.getElementById('userBanner').style.display = 'none';
    document.getElementById('mainWorkspace').style.display = 'none';
    document.getElementById('emptyState').style.display = 'block';
    return;
  }
  const prev = currentDeviceId;
  sel.innerHTML = devices.map(d => {
    const label = `${d.install_username || '(unnamed)'} — Win: ${d.windows_username || '?'} @ ${d.machine_name || '?'}`;
    return `<option value="${esc(d.device_id)}">${esc(label)}</option>`;
  }).join('');
  currentDeviceId = (prev && devices.some(d => d.device_id === prev)) ? prev : devices[0].device_id;
  sel.value = currentDeviceId;
  document.getElementById('userBanner').style.display = 'grid';
  document.getElementById('mainWorkspace').style.display = 'grid';
  document.getElementById('emptyState').style.display = 'none';
  await loadDeviceDetail(currentDeviceId);
}

async function onSelectDevice() {
  const sel = document.getElementById('deviceSelect');
  currentDeviceId = sel.value;
  if (currentDeviceId) {
    await loadDeviceDetail(currentDeviceId);
    if (currentActiveTab === 'shots') await loadScreenshots(true);
  }
}

async function deleteCurrentDevice() {
  if (!currentDeviceId || !confirm('Remove this user record from the admin panel?')) return;
  await fetch('/adminnn/api/device/' + encodeURIComponent(currentDeviceId), { method: 'DELETE' });
  currentDeviceId = null;
  await loadDevices();
}

async function loadDeviceDetail(id) {
  const res = await fetch('/adminnn/api/device/' + encodeURIComponent(id));
  if (!res.ok) return;
  currentData = await res.json();
  renderAll();
}

function getDayObj(hist, key) {
  return (hist && hist[key]) || { KeysAlpha:0, KeysOther:0, ClicksLeft:0, ClicksRight:0, UptimeSeconds:0, MouseDistanceMeters:0, DownloadBytes:0, UploadBytes:0, AppDurations:{}, AppDownloads:{}, AppUploads:{} };
}

function aggregatePeriod(hist, days) {
  const res = { ka:0, ko:0, cl:0, cr:0, dist:0, up:0, dl:0, ul:0, apps:{}, appDl:{}, appUl:{} };
  for (let i = 0; i < days; i++) {
    const d = getDayObj(hist, localKey(i));
    res.ka += Number(d.KeysAlpha||0);
    res.ko += Number(d.KeysOther||0);
    res.cl += Number(d.ClicksLeft||0);
    res.cr += Number(d.ClicksRight||0);
    res.dist += Number(d.MouseDistanceMeters||0);
    res.up += Number(d.UptimeSeconds||0);
    res.dl += Number(d.DownloadBytes||0);
    res.ul += Number(d.UploadBytes||0);
    for (const [k,v] of Object.entries(d.AppDurations||{})) res.apps[k] = (res.apps[k]||0) + Number(v||0);
    for (const [k,v] of Object.entries(d.AppDownloads||{})) res.appDl[k] = (res.appDl[k]||0) + Number(v||0);
    for (const [k,v] of Object.entries(d.AppUploads||{})) res.appUl[k] = (res.appUl[k]||0) + Number(v||0);
  }
  return res;
}

function renderAll() {
  const dev = currentData;
  if (!dev) return;
  const stats = dev.stats || {};
  const hist = stats.DailyHistory || {};
  const todayKey = localKey(0);
  const today = getDayObj(hist, todayKey);

  // Top User Banner
  document.getElementById('uiInstallUser').textContent = dev.install_username || '(not set)';
  const fullName = [dev.first_name, dev.last_name].filter(Boolean).join(' ') || '-';
  document.getElementById('uiFullName').textContent = fullName;
  document.getElementById('uiWinUser').textContent = dev.windows_username || '-';
  document.getElementById('uiMachine').textContent = `${dev.machine_name || '-'} (${dev.client_ip || '-'})`;
  document.getElementById('uiOsVer').textContent = `${dev.windows_version || '-'} · ${dev.architecture || ''}`;
  document.getElementById('uiSpecs').textContent = `${dev.cpu_name || '-'} | ${dev.total_ram || '-'} RAM | ${dev.gpu_name || '-'}`;
  document.getElementById('uiLastSync').textContent = `v${dev.app_version || '?'} · ${dev.last_synced_at ? new Date(dev.last_synced_at).toLocaleString() : '-'}`;

  // Right Live Panel
  const todayKeys = Number(today.KeysAlpha||0) + Number(today.KeysOther||0);
  const todayClicks = Number(today.ClicksLeft||0) + Number(today.ClicksRight||0);
  document.getElementById('liveActiveApp').textContent = dev.active_program || 'Desktop / Idle';
  document.getElementById('livePresses').textContent = fmtNum(todayKeys + todayClicks);
  document.getElementById('liveKeysTot').textContent = fmtNum(todayKeys);
  document.getElementById('liveKeysA').textContent = fmtNum(today.KeysAlpha);
  document.getElementById('liveKeysO').textContent = fmtNum(today.KeysOther);
  document.getElementById('liveClicksTot').textContent = fmtNum(todayClicks);
  document.getElementById('liveClicksL').textContent = fmtNum(today.ClicksLeft);
  document.getElementById('liveClicksR').textContent = fmtNum(today.ClicksRight);
  document.getElementById('liveDist').textContent = fmtDist(today.MouseDistanceMeters);
  document.getElementById('liveUptime').textContent = fmtShort(today.UptimeSeconds);
  document.getElementById('liveCpu').textContent = `${Math.round(dev.cpu_percent||0)}%`;
  document.getElementById('liveRam').textContent = `${Math.round(dev.ram_percent||0)}%`;
  document.getElementById('liveSpeeds').textContent = `↑ ${fmtSpeed(dev.upload_speed_bps)} ↓ ${fmtSpeed(dev.download_speed_bps)}`;
  document.getElementById('liveDlToday').textContent = fmtBytes(today.DownloadBytes);
  document.getElementById('liveUlToday').textContent = fmtBytes(today.UploadBytes);

  // Compute Min & Max days & 9 boxes for M&K
  const allDays = Object.values(hist);
  const totP = d => Number(d.KeysAlpha||0)+Number(d.KeysOther||0)+Number(d.ClicksLeft||0)+Number(d.ClicksRight||0);
  const maxMk = allDays.reduce((m,d)=> (!m || totP(d)>totP(m)) ? d : m, today) || today;
  const posDays = allDays.filter(d=> totP(d)>0);
  const minMk = posDays.reduce((m,d)=> (!m || totP(d)<totP(m)) ? d : m, today) || today;
  const mkDays = [];
  for (let i=6; i>=0; i--) mkDays.push({ lbl: dayShortLabel(i), isToday: i===0, isSpec:false, d: getDayObj(hist, localKey(i)) });
  mkDays.push({ lbl:'MIN', isToday:false, isSpec:true, d: minMk });
  mkDays.push({ lbl:'MAX', isToday:false, isSpec:true, d: maxMk });

  const maxK = Math.max(1, ...mkDays.map(x=>Math.max(x.d.KeysAlpha||0, x.d.KeysOther||0)));
  const maxC = Math.max(1, ...mkDays.map(x=>Math.max(x.d.ClicksLeft||0, x.d.ClicksRight||0)));
  const maxD = Math.max(1, ...mkDays.map(x=>x.d.MouseDistanceMeters||0));
  document.getElementById('mkNineBoxes').innerHTML = mkDays.map(x => {
    const d = x.d;
    const h = (val, ceiling) => val > 0 ? Math.max(3, (val/ceiling)*80) : 0;
    const cls = x.isToday ? 'day-card today' : x.isSpec ? 'day-card special' : 'day-card';
    return `<div class="${cls}" title="${esc(x.lbl)}: ${fmtNum(totP(d))} presses | Uptime: ${fmtShort(d.UptimeSeconds)} | Dist: ${fmtDist(d.MouseDistanceMeters)}">
      <div class="day-title">${esc(x.lbl)}</div>
      <div class="bars-wrap">
        <div class="bar-track"><div class="bar-fill" style="height:${h(d.KeysAlpha,maxK)}px;background:var(--teal)"></div></div>
        <div class="bar-track"><div class="bar-fill" style="height:${h(d.KeysOther,maxK)}px;background:var(--teal-dark)"></div></div>
        <div class="bar-track"><div class="bar-fill" style="height:${h(d.ClicksLeft,maxC)}px;background:var(--blue)"></div></div>
        <div class="bar-track"><div class="bar-fill" style="height:${h(d.ClicksRight,maxC)}px;background:var(--purple)"></div></div>
        <div class="bar-track"><div class="bar-fill" style="height:${h(d.UptimeSeconds,86400)}px;background:var(--amber)"></div></div>
        <div class="bar-track"><div class="bar-fill" style="height:${h(d.MouseDistanceMeters,maxD)}px;background:var(--pink)"></div></div>
      </div>
      <div class="day-footer">${totP(d)>0 ? fmtNum(totP(d)) : '-'}</div>
    </div>`;
  }).join('');

  // 4 Period Breakdown Cards + Lifetime
  const p1 = aggregatePeriod(hist, 1), p7 = aggregatePeriod(hist, 7), p30 = aggregatePeriod(hist, 30), p365 = aggregatePeriod(hist, 365);
  const periods = [
    { title:"TODAY'S BREAKDOWN", color:'var(--teal)', p:p1, isToday:true },
    { title:'WEEKLY (7 DAYS)', color:'var(--blue)', p:p7, isToday:false },
    { title:'MONTHLY (30 DAYS)', color:'var(--purple)', p:p30, isToday:false },
    { title:'YEARLY (365 DAYS)', color:'var(--amber)', p:p365, isToday:false },
  ];
  document.getElementById('mkFourCards').innerHTML = periods.map(c => `
    <div class="card">
      <div class="card-title" style="color:${c.color};">${c.title}</div>
      <div class="kv"><span class="k">A-Z Keys</span><span class="v">${fmtNum(c.p.ka)}</span></div>
      <div class="kv"><span class="k">Other Keys</span><span class="v">${fmtNum(c.p.ko)}</span></div>
      <div class="kv"><span class="k">Left Clicks</span><span class="v">${fmtNum(c.p.cl)}</span></div>
      <div class="kv"><span class="k">Right Clicks</span><span class="v">${fmtNum(c.p.cr)}</span></div>
      <div class="kv"><span class="k">Distance</span><span class="v" style="color:var(--pink);">${fmtDist(c.p.dist)}</span></div>
      <div class="kv"><span class="k">Uptime</span><span class="v" style="color:var(--amber);">${c.isToday ? fmtShort(c.p.up) : fmtFull(c.p.up)}</span></div>
    </div>`).join('');

  const allKa = Number(stats.AllTimeKeysAlpha||0), allKo = Number(stats.AllTimeKeysOther||0);
  const allCl = Number(stats.AllTimeClicksLeft||0), allCr = Number(stats.AllTimeClicksRight||0);
  const ltTot = allKa + allKo + allCl + allCr;
  const sumUp = allDays.reduce((s,d)=> s + Number(d.UptimeSeconds||0), 0);
  const allUp = Math.max(Number(stats.AllTimeUptimeSeconds||0), sumUp);
  document.getElementById('ltPresses').textContent = `${fmtNum(ltTot)} total presses`;
  document.getElementById('ltBreakdown').textContent = `${fmtNum(allKa)} A-Z · ${fmtNum(allKo)} other · ${fmtNum(allCl)} left · ${fmtNum(allCr)} right`;
  document.getElementById('ltDistance').textContent = `Total mouse distance: ${fmtDist(stats.AllTimeMouseDistanceMeters)}`;
  document.getElementById('ltUptime').textContent = `Total system uptime: ${fmtFull(allUp)}`;

  let sinceStr = '-';
  if (stats.FirstRecordedDate) {
    const msMatch = /\/Date\((\d+)/.exec(String(stats.FirstRecordedDate));
    const dt = msMatch ? new Date(Number(msMatch[1])) : new Date(stats.FirstRecordedDate);
    if (!isNaN(dt.getTime())) sinceStr = dt.toLocaleDateString('en-GB', { day:'numeric', month:'long', year:'numeric' });
  }
  document.getElementById('ltSince').textContent = `since ${sinceStr}`;

  // Compute Streak & Comparison vs Usual
  let pastSum = 0, pastCnt = 0;
  for (let i = 1; i <= 7; i++) {
    const dp = totP(getDayObj(hist, localKey(i)));
    if (dp > 0) { pastSum += dp; pastCnt++; }
  }
  let cmpTxt = 'presses today';
  if (pastCnt > 0 && pastSum > 0) {
    const avg = pastSum / pastCnt;
    const diff = (((todayKeys + todayClicks) - avg) / avg) * 100;
    const pct = Math.round(Math.abs(diff));
    cmpTxt = pct === 0 ? 'presses today · on par with usual' : `presses today · ${pct}% ${diff > 0 ? 'above' : 'below'} usual`;
  }
  document.getElementById('liveComparison').textContent = cmpTxt;
  document.getElementById('mkComparison').textContent = cmpTxt;

  let streak = 0;
  let offset = (todayKeys + todayClicks > 0) ? 0 : 1;
  while (offset < 3650 && totP(getDayObj(hist, localKey(offset))) > 0) { streak++; offset++; }
  document.getElementById('mkStreak').textContent = `${Math.max(1, streak)} day streak`;
  document.getElementById('ltRatioBar').innerHTML = ltTot > 0 ? `
    <div style="width:${(allKa/ltTot)*100}%;background:var(--teal)"></div>
    <div style="width:${(allKo/ltTot)*100}%;background:var(--teal-dark)"></div>
    <div style="width:${(allCl/ltTot)*100}%;background:var(--blue)"></div>
    <div style="width:${(allCr/ltTot)*100}%;background:var(--purple)"></div>` : '';

  // App Usage Tab
  const colors10 = ['#35caa4','#38bdf8','#a855f7','#f59e0b','#ec4899','#10b981','#6366f1','#f97316','#06b6d4','#e11d48'];
  const sortedTodayApps = Object.entries(today.AppDurations||{}).sort((a,b)=>b[1]-a[1]).slice(0,10);
  const maxAppToday = sortedTodayApps.length ? Math.max(1, sortedTodayApps[0][1]) : 1;
  document.getElementById('top10TodayApps').innerHTML = sortedTodayApps.length === 0
    ? '<div style="color:var(--muted);font-size:12px;">No program activity today.</div>'
    : sortedTodayApps.map(([name,sec], idx) => `
      <div class="app-bar-row">
        <span style="font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">${idx+1}. ${esc(name)}</span>
        <div class="app-bar-track"><div class="app-bar-fill" style="width:${Math.max(2,(sec/maxAppToday)*100)}%;background:${colors10[idx%10]};"></div></div>
        <span style="text-align:right;color:var(--muted);">${fmtDur(sec)}</span>
      </div>`).join('');

  const renderTop5 = (elId, mapObj, color) => {
    const top5 = Object.entries(mapObj||{}).sort((a,b)=>b[1]-a[1]).slice(0,5);
    const maxV = top5.length ? Math.max(1, top5[0][1]) : 1;
    document.getElementById(elId).innerHTML = top5.length === 0
      ? '<div style="color:var(--muted);font-size:11.5px;">No activity yet.</div>'
      : top5.map(([n,s], i) => `
        <div class="mini-app-row">
          <div style="flex:1;min-width:0;">
            <div style="font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">${i+1}. ${esc(n)}</div>
            <div class="mini-bar-bg"><div class="mini-bar-fg" style="width:${Math.max(4,(s/maxV)*100)}%;background:${color};"></div></div>
          </div>
          <span style="color:var(--muted);white-space:nowrap;">${fmtDur(s)}</span>
        </div>`).join('');
  };
  renderTop5('top5Apps7', p7.apps, 'var(--blue)');
  renderTop5('top5Apps30', p30.apps, 'var(--purple)');
  renderTop5('top5Apps365', p365.apps, 'var(--amber)');
  renderAllApps();

  // Network Tab
  document.getElementById('netHeaderSpeed').textContent = `↑ ${fmtSpeed(dev.upload_speed_bps)} · ↓ ${fmtSpeed(dev.download_speed_bps)}`;
  const netTot = d => Number(d.DownloadBytes||0) + Number(d.UploadBytes||0);
  const maxNet = allDays.reduce((m,d)=> (!m || netTot(d)>netTot(m)) ? d : m, today) || today;
  const posNet = allDays.filter(d=> netTot(d)>0);
  const minNet = posNet.reduce((m,d)=> (!m || netTot(d)<netTot(m)) ? d : m, today) || today;
  const netDays = [];
  for (let i=6; i>=0; i--) netDays.push({ lbl: dayShortLabel(i), isToday: i===0, isSpec:false, d: getDayObj(hist, localKey(i)) });
  netDays.push({ lbl:'MIN', isToday:false, isSpec:true, d: minNet });
  netDays.push({ lbl:'MAX', isToday:false, isSpec:true, d: maxNet });
  const maxB = Math.max(1, ...netDays.map(x=>netTot(x.d)));
  document.getElementById('netNineBoxes').innerHTML = netDays.map(x => {
    const d = x.d;
    const h = v => v>0 ? Math.max(3, (v/maxB)*80) : 0;
    const cls = x.isToday ? 'day-card today-net' : x.isSpec ? 'day-card special' : 'day-card';
    return `<div class="${cls}">
      <div class="day-title">${esc(x.lbl)}</div>
      <div class="bars-wrap">
        <div class="bar-track wide"><div class="bar-fill" style="height:${h(d.DownloadBytes)}px;background:var(--cyan)"></div></div>
        <div class="bar-track wide"><div class="bar-fill" style="height:${h(d.UploadBytes)}px;background:var(--violet)"></div></div>
        <div class="bar-track wide"><div class="bar-fill" style="height:${h(netTot(d))}px;background:var(--amber)"></div></div>
      </div>
      <div class="day-footer">${netTot(d)>0 ? fmtBytes(netTot(d)) : '-'}</div>
    </div>`;
  }).join('');

  const curYear = new Date().getFullYear().toString();
  const curMonth = curYear + '-' + String(new Date().getMonth()+1).padStart(2,'0');
  let mDl=0,mUl=0,yDl=0,yUl=0;
  for (const [dtStr, d] of Object.entries(hist)) {
    if (dtStr.startsWith(curYear)) { yDl+=Number(d.DownloadBytes||0); yUl+=Number(d.UploadBytes||0); }
    if (dtStr.startsWith(curMonth)) { mDl+=Number(d.DownloadBytes||0); mUl+=Number(d.UploadBytes||0); }
  }
  const allDl = Number(stats.AllTimeDownloadBytes||0), allUl = Number(stats.AllTimeUploadBytes||0);
  const sumCards = [
    { t:'TODAY', c:'var(--cyan)', dl:today.DownloadBytes||0, ul:today.UploadBytes||0 },
    { t:'THIS MONTH', c:'var(--teal)', dl:mDl, ul:mUl },
    { t:'THIS YEAR', c:'var(--amber)', dl:yDl, ul:yUl },
    { t:'TOTAL', c:'var(--violet)', dl:allDl, ul:allUl },
  ];
  document.getElementById('netSummaryCards').innerHTML = sumCards.map(s => `
    <div class="card">
      <div class="card-title" style="color:${s.c};">${s.t}</div>
      <div style="font-size:16px;font-weight:700;margin-bottom:4px;">${fmtBytes(s.dl+s.ul)}</div>
      <div style="font-size:11px;color:var(--cyan);">↓ ${fmtBytes(s.dl)}</div>
      <div style="font-size:11px;color:var(--violet);">↑ ${fmtBytes(s.ul)}</div>
    </div>`).join('');

  // Network Table (6 Columns, 3 rows per app)
  const appSet = new Set([
    ...Object.keys(today.AppDownloads||{}), ...Object.keys(today.AppUploads||{}),
    ...Object.keys(p365.appDl), ...Object.keys(p365.appUl),
    ...Object.keys(stats.AllTimeAppDownloads||{}), ...Object.keys(stats.AllTimeAppUploads||{})
  ]);
  const appsSorted = Array.from(appSet).sort((a,b) => {
    const tdA = (today.AppDownloads?.[a]||0)+(today.AppUploads?.[a]||0);
    const tdB = (today.AppDownloads?.[b]||0)+(today.AppUploads?.[b]||0);
    if (tdB !== tdA) return tdB - tdA;
    const alA = (stats.AllTimeAppDownloads?.[a]||0)+(stats.AllTimeAppUploads?.[a]||0);
    const alB = (stats.AllTimeAppDownloads?.[b]||0)+(stats.AllTimeAppUploads?.[b]||0);
    return alB - alA;
  });
  const cell = (ul, dl) => `<div class="stack-3">
    <span style="color:var(--violet);">↑ ${fmtBytes(ul)}</span>
    <span style="color:var(--cyan);">↓ ${fmtBytes(dl)}</span>
    <span style="color:var(--amber);font-weight:600;">↕ ${fmtBytes(ul+dl)}</span>
  </div>`;
  document.getElementById('netAppsTbody').innerHTML = appsSorted.length === 0
    ? '<tr><td colspan="6" style="color:var(--muted);">No per-application network traffic recorded yet.</td></tr>'
    : appsSorted.map(app => {
      const tDl = today.AppDownloads?.[app]||0, tUl = today.AppUploads?.[app]||0;
      const wDl = p7.appDl[app]||0, wUl = p7.appUl[app]||0;
      const mDl = p30.appDl[app]||0, mUl = p30.appUl[app]||0;
      const yDl = p365.appDl[app]||0, yUl = p365.appUl[app]||0;
      const aDl = Math.max(stats.AllTimeAppDownloads?.[app]||0, yDl);
      const aUl = Math.max(stats.AllTimeAppUploads?.[app]||0, yUl);
      if (tDl+tUl+aDl+aUl <= 0) return '';
      return `<tr>
        <td style="font-weight:600;color:#fff;">${esc(app)}</td>
        <td>${cell(tUl, tDl)}</td>
        <td>${cell(wUl, wDl)}</td>
        <td>${cell(mUl, mDl)}</td>
        <td>${cell(yUl, yDl)}</td>
        <td>${cell(aUl, aDl)}</td>
      </tr>`;
    }).join('');
}

function renderAllApps() {
  if (!currentData || !currentData.stats) return;
  const stats = currentData.stats;
  const today = getDayObj(stats.DailyHistory||{}, localKey(0));
  const filter = (document.getElementById('appFilter').value||'').trim().toLowerCase();
  const rows = Object.entries(stats.AllTimeAppDurations||{})
    .filter(([k]) => !filter || k.toLowerCase().includes(filter))
    .sort((a,b) => b[1] - a[1]);
  document.getElementById('allAppsList').innerHTML = rows.map(([name, total]) => `
    <div style="display:grid;grid-template-columns:1fr 140px 140px;padding:4px 0;font-size:12px;">
      <span style="color:#fff;">${esc(name)}</span>
      <span style="color:var(--teal);">Today: ${fmtDur(today.AppDurations?.[name]||0)}</span>
      <span style="color:var(--muted);">Total: ${fmtDur(total)}</span>
    </div>`).join('');
}

async function loadScreenshotSettings() {
  try {
    const res = await fetch('/adminnn/api/settings');
    if (!res.ok) return;
    const cfg = await res.json();
    document.getElementById('cfgShotInterval').value = cfg.screenshotIntervalMinutes ?? 5;
    document.getElementById('cfgShotQuality').value = cfg.screenshotQuality ?? 30;
    document.getElementById('cfgShotRetention').value = cfg.screenshotRetentionDays ?? 7;
  } catch (e) {}
}

async function saveScreenshotSettings() {
  const interval = Math.max(1, Math.min(1440, parseInt(document.getElementById('cfgShotInterval').value, 10) || 5));
  const quality = Math.max(5, Math.min(100, parseInt(document.getElementById('cfgShotQuality').value, 10) || 30));
  const retention = Math.max(1, Math.min(365, parseInt(document.getElementById('cfgShotRetention').value, 10) || 7));
  const statusEl = document.getElementById('shotSettingsStatus');
  statusEl.textContent = 'Saving...';
  try {
    const res = await fetch('/adminnn/api/settings', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        screenshotIntervalMinutes: interval,
        screenshotQuality: quality,
        screenshotRetentionDays: retention
      })
    });
    if (!res.ok) {
      statusEl.textContent = 'Save failed (HTTP ' + res.status + ')';
      statusEl.style.color = '#f87171';
      return;
    }
    const saved = await res.json();
    document.getElementById('cfgShotInterval').value = saved.screenshotIntervalMinutes;
    document.getElementById('cfgShotQuality').value = saved.screenshotQuality;
    document.getElementById('cfgShotRetention').value = saved.screenshotRetentionDays;
    statusEl.style.color = 'var(--teal)';
    statusEl.textContent = `✓ Saved (Every ${saved.screenshotIntervalMinutes}m · ${saved.screenshotQuality}% JPG · Retain ${saved.screenshotRetentionDays}d${saved.pruned ? ' · Pruned ' + saved.pruned : ''})`;
    if (currentActiveTab === 'shots') await loadScreenshots(false);
  } catch (e) {
    statusEl.style.color = '#f87171';
    statusEl.textContent = 'Error saving settings';
  }
}

async function loadScreenshots(showLoading) {
  if (!currentDeviceId) return;
  const gal = document.getElementById('screenshotsGallery');
  if (showLoading) gal.innerHTML = '<div style="color:var(--muted);font-size:12.5px;padding:16px 0;">Loading screenshots...</div>';
  try {
    const res = await fetch('/adminnn/api/device/' + encodeURIComponent(currentDeviceId) + '/screenshots');
    if (res.status === 401) { window.location.href = '/adminnn'; return; }
    if (!res.ok) return;
    const data = await res.json();
    currentShots = data.screenshots || [];
    document.getElementById('shotSummaryCount').textContent = `${currentShots.length} image${currentShots.length === 1 ? '' : 's'} stored`;

    if (currentShots.length === 0) {
      gal.innerHTML = '<div style="color:var(--muted);font-size:12.5px;padding:18px 0;">No screenshots uploaded for this device yet. Clients capture every configured interval and upload compressed batches hourly.</div>';
      return;
    }

    // Group by captured_date (already sorted DESC), then captured_hour (sorted DESC)
    const dateGroups = new Map();
    currentShots.forEach((s, idx) => {
      s._idx = idx;
      if (!dateGroups.has(s.captured_date)) dateGroups.set(s.captured_date, new Map());
      const hrMap = dateGroups.get(s.captured_date);
      const hrKey = String(s.captured_hour).padStart(2, '0');
      if (!hrMap.has(hrKey)) hrMap.set(hrKey, []);
      hrMap.get(hrKey).push(s);
    });

    let html = '';
    for (const [dateStr, hrMap] of dateGroups.entries()) {
      let totalOnDate = 0;
      for (const arr of hrMap.values()) totalOnDate += arr.length;
      html += `<div class="date-sep">
        <span class="date-sep-label">📅 ${esc(dateStr)}</span>
        <span class="date-sep-line"></span>
        <span class="date-sep-count">${totalOnDate} screenshot${totalOnDate === 1 ? '' : 's'}</span>
      </div>`;

      for (const [hrStr, items] of hrMap.entries()) {
        html += `<div class="hour-block">
          <div class="hour-sep">🕒 ${esc(hrStr)}:00 – ${esc(hrStr)}:59 (${items.length})</div>
          <div class="shot-grid-4">`;
        for (const s of items) {
          html += `<div class="shot-card" onclick="openShotModal(${s._idx})" title="${esc(s.captured_date)} ${esc(s.captured_time)}">
            <img class="shot-thumb" src="/adminnn/api/screenshot/${s.id}" loading="lazy" alt="${esc(s.captured_date)} ${esc(s.captured_time)}">
            <div class="shot-meta">
              <span class="shot-time">${esc(s.captured_time)}</span>
              <span class="shot-size">${fmtBytes(s.file_size)}</span>
            </div>
          </div>`;
        }
        html += `</div></div>`;
      }
    }
    gal.innerHTML = html;
  } catch (e) {
    gal.innerHTML = '<div style="color:#f87171;font-size:12.5px;padding:16px 0;">Failed to load screenshots.</div>';
  }
}

function openShotModal(idx) {
  if (idx < 0 || idx >= currentShots.length) return;
  currentShotIndex = idx;
  const s = currentShots[idx];
  document.getElementById('shotModalImg').src = '/adminnn/api/screenshot/' + s.id;
  document.getElementById('shotModalCaption').textContent = `${s.captured_date} · ${s.captured_time} (24h) · ${fmtBytes(s.file_size)} · #${idx + 1} of ${currentShots.length}`;
  document.getElementById('shotModal').classList.add('open');
}

function closeShotModal() {
  document.getElementById('shotModal').classList.remove('open');
  document.getElementById('shotModalImg').src = '';
  currentShotIndex = -1;
}

function navShot(delta) {
  if (currentShots.length === 0 || currentShotIndex < 0) return;
  const next = (currentShotIndex + delta + currentShots.length) % currentShots.length;
  openShotModal(next);
}

async function deleteModalShot() {
  if (currentShotIndex < 0 || currentShotIndex >= currentShots.length) return;
  const s = currentShots[currentShotIndex];
  if (!confirm(`Delete screenshot from ${s.captured_date} ${s.captured_time}?`)) return;
  await fetch('/adminnn/api/screenshot/' + s.id, { method: 'DELETE' });
  closeShotModal();
  await loadScreenshots(false);
}

document.addEventListener('keydown', e => {
  const modal = document.getElementById('shotModal');
  if (!modal || !modal.classList.contains('open')) return;
  if (e.key === 'Escape') closeShotModal();
  else if (e.key === 'ArrowLeft') navShot(-1);
  else if (e.key === 'ArrowRight') navShot(1);
});

loadDevices();
loadScreenshotSettings();
setInterval(() => {
  if (currentDeviceId) {
    loadDeviceDetail(currentDeviceId);
    if (currentActiveTab === 'shots' && currentShotIndex < 0) loadScreenshots(false);
  }
}, 15000);
</script>
</body>
</html>
"""
