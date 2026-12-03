import asyncio
import base64
import hashlib
import hmac
import html as html_lib
import io
import json
import os
import re
import secrets
import shutil
import sqlite3
import threading
import time
import uuid
import zipfile
from datetime import datetime, timedelta, timezone
from typing import Any, Dict, List, Optional, Tuple
from urllib.parse import parse_qs

from fastapi import FastAPI, HTTPException, Request, Response
from fastapi.responses import FileResponse, HTMLResponse, JSONResponse, PlainTextResponse, RedirectResponse
from cryptography.hazmat.primitives import padding as sym_padding
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
try:
    from PIL import Image, ImageOps
except Exception:
    Image = None  # type: ignore
    ImageOps = None  # type: ignore

DB_PATH = os.environ.get("DB_PATH", "/app/data/system_recorder.db")
DATA_DIR = os.path.dirname(os.path.abspath(DB_PATH)) or "/app/data"
CONFIG_PATH = os.environ.get("CONFIG_PATH", "/app/config")
SCREENSHOTS_DIR = os.environ.get("SCREENSHOTS_DIR", os.path.join(DATA_DIR, "screenshots"))
DEVICES_DATA_DIR = os.environ.get("DEVICES_DATA_DIR", os.path.join(DATA_DIR, "devices"))
ASSETS_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "assets")
BRANDING_DIR = os.path.join(CONFIG_PATH, "branding")

ADMIN_USERNAME = os.environ.get("ADMIN_USERNAME", "admin")
ADMIN_PASSWORD = os.environ.get("ADMIN_PASSWORD", "changeme123")
UPLOAD_ENCRYPTION_PASSWORD = os.environ.get("UPLOAD_ENCRYPTION_PASSWORD", "SystemRecorderTransitKey2026")
DEFAULT_ACCEPT_DATA = os.environ.get("DEFAULT_ACCEPT_DATA", "true").strip().lower() not in ("0", "false", "no", "off")
REQUIRE_TRANSIT_ENCRYPTION = os.environ.get("REQUIRE_TRANSIT_ENCRYPTION", "false").strip().lower() in ("1", "true", "yes", "on")
SESSION_COOKIE_NAME = "sr_admin_session"
SESSION_TTL_SECONDS = 86400 * 7

DEFAULT_COMPANY_NAME = "nolymbs"
LOGO_MAX_WIDTH = 256
LOGO_MAX_HEIGHT = 64
MAX_BRANDING_UPLOAD_BYTES = 2 * 1024 * 1024

DEFAULT_SHOT_INTERVAL_MINS = 5
DEFAULT_SHOT_QUALITY = 30
DEFAULT_SHOT_RETENTION_DAYS = 7
DEFAULT_STATS_RETENTION_DAYS = 365
THUMB_MAX_WIDTH = 420
THUMB_MAX_HEIGHT = 260
THUMB_JPEG_QUALITY = 72
MAX_ZIP_UPLOAD_BYTES = 150 * 1024 * 1024
MAX_SINGLE_IMAGE_BYTES = 25 * 1024 * 1024

app = FastAPI(title="System Recorder Backend", docs_url=None, redoc_url=None)
_retention_task: Optional[asyncio.Task] = None
_config_lock = threading.Lock()


def _config_file_path() -> str:
    return os.path.join(CONFIG_PATH, "config.json")


def _load_runtime_config() -> Dict[str, Any]:
    cfg_file = _config_file_path()
    with _config_lock:
        if os.path.exists(cfg_file):
            try:
                with open(cfg_file, "r", encoding="utf-8") as f:
                    data = json.load(f)
                    if isinstance(data, dict):
                        return data
            except Exception:
                pass
    return {}


def _save_runtime_config(cfg: Dict[str, Any]) -> None:
    os.makedirs(CONFIG_PATH, exist_ok=True)
    cfg_file = _config_file_path()
    tmp_file = cfg_file + ".tmp"
    with _config_lock:
        with open(tmp_file, "w", encoding="utf-8") as f:
            json.dump(cfg, f, indent=2)
        os.replace(tmp_file, cfg_file)


def _hash_admin_password(password: str, salt_hex: Optional[str] = None) -> Tuple[str, str]:
    salt = bytes.fromhex(salt_hex) if salt_hex else secrets.token_bytes(16)
    dk = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, 200_000)
    return salt.hex(), dk.hex()


def verify_admin_credentials(username: str, password: str) -> bool:
    if not hmac.compare_digest((username or "").strip(), ADMIN_USERNAME):
        return False
    cfg = _load_runtime_config()
    salt_hex = cfg.get("admin_password_salt")
    hash_hex = cfg.get("admin_password_hash")
    if isinstance(salt_hex, str) and isinstance(hash_hex, str) and salt_hex and hash_hex:
        try:
            _, cand_hex = _hash_admin_password(password or "", salt_hex)
            return hmac.compare_digest(cand_hex, hash_hex)
        except Exception:
            return False
    return hmac.compare_digest(password or "", ADMIN_PASSWORD)


def ensure_dirs_and_secret() -> str:
    if DATA_DIR:
        os.makedirs(DATA_DIR, exist_ok=True)
    os.makedirs(CONFIG_PATH, exist_ok=True)
    os.makedirs(BRANDING_DIR, exist_ok=True)
    os.makedirs(SCREENSHOTS_DIR, exist_ok=True)
    os.makedirs(DEVICES_DATA_DIR, exist_ok=True)

    cfg = _load_runtime_config()
    changed = False
    if not cfg.get("session_secret"):
        cfg["session_secret"] = secrets.token_hex(32)
        changed = True
    if not cfg.get("company_name"):
        cfg["company_name"] = DEFAULT_COMPANY_NAME
        changed = True
    if not cfg.get("branding_version"):
        cfg["branding_version"] = str(int(time.time()))
        changed = True
    if changed:
        try:
            _save_runtime_config(cfg)
        except Exception:
            pass

    return str(cfg["session_secret"])


SESSION_SECRET = ensure_dirs_and_secret()


def get_db() -> sqlite3.Connection:
    conn = sqlite3.connect(DB_PATH, timeout=15.0, check_same_thread=False)
    conn.row_factory = sqlite3.Row
    return conn


def _safe_dev_folder(device_id: str) -> str:
    return re.sub(r"[^a-zA-Z0-9._-]", "_", device_id or "unknown")[:96] or "unknown"


def _device_folder_abs(device_id: str) -> str:
    root_abs = os.path.abspath(DEVICES_DATA_DIR)
    dev_abs = os.path.abspath(os.path.join(root_abs, _safe_dev_folder(device_id)))
    if not dev_abs.startswith(root_abs + os.sep):
        raise ValueError("Invalid device path")
    return dev_abs


def _device_stats_path(device_id: str) -> str:
    return os.path.join(_device_folder_abs(device_id), "stats.json")


def _read_device_stats(device_id: str, legacy_json: Optional[str] = None) -> Dict[str, Any]:
    try:
        stats_file = _device_stats_path(device_id)
        if os.path.isfile(stats_file):
            with open(stats_file, "r", encoding="utf-8") as f:
                loaded = json.load(f)
                if isinstance(loaded, dict):
                    return loaded
    except Exception:
        pass
    if legacy_json and legacy_json.strip() not in ("", "{}"):
        try:
            loaded = json.loads(legacy_json)
            if isinstance(loaded, dict):
                return loaded
        except Exception:
            pass
    return {}


def _write_device_stats(device_id: str, stats_obj: Optional[Dict[str, Any]]) -> int:
    stats_file = _device_stats_path(device_id)
    dev_dir = os.path.dirname(stats_file)
    if not isinstance(stats_obj, dict) or len(stats_obj) == 0:
        try:
            if os.path.isfile(stats_file):
                os.remove(stats_file)
            if os.path.isdir(dev_dir) and not os.listdir(dev_dir):
                os.rmdir(dev_dir)
        except Exception:
            pass
        return 0

    os.makedirs(dev_dir, exist_ok=True)
    tmp_file = stats_file + ".tmp"
    payload = json.dumps(stats_obj, separators=(",", ":"))
    with open(tmp_file, "w", encoding="utf-8") as f:
        f.write(payload)
    os.replace(tmp_file, stats_file)
    try:
        return os.path.getsize(stats_file)
    except Exception:
        return len(payload.encode("utf-8"))


def init_db() -> None:
    os.makedirs(DEVICES_DATA_DIR, exist_ok=True)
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
                stats_json TEXT NOT NULL DEFAULT '{}',
                policy_mode TEXT NOT NULL DEFAULT 'inherit',
                accept_data INTEGER NOT NULL DEFAULT 1,
                accept_tracking INTEGER NOT NULL DEFAULT 1,
                accept_screenshots INTEGER NOT NULL DEFAULT 1,
                stats_retention_days INTEGER DEFAULT NULL,
                screenshot_retention_days INTEGER DEFAULT NULL
            )
            """
        )
        existing_cols = {r["name"] for r in conn.execute("PRAGMA table_info(devices)").fetchall()}
        for col_name, col_def in (
            ("policy_mode", "TEXT NOT NULL DEFAULT 'inherit'"),
            ("accept_data", "INTEGER NOT NULL DEFAULT 1"),
            ("accept_tracking", "INTEGER NOT NULL DEFAULT 1"),
            ("accept_screenshots", "INTEGER NOT NULL DEFAULT 1"),
            ("stats_retention_days", "INTEGER DEFAULT NULL"),
            ("screenshot_retention_days", "INTEGER DEFAULT NULL"),
        ):
            if col_name not in existing_cols:
                conn.execute(f"ALTER TABLE devices ADD COLUMN {col_name} {col_def}")

        # Migrate any legacy stats_json blobs out of SQLite into per-device folders on disk
        legacy_rows = conn.execute(
            "SELECT device_id, stats_json FROM devices WHERE stats_json IS NOT NULL AND stats_json != '' AND stats_json != '{}'"
        ).fetchall()
        for lr in legacy_rows:
            try:
                parsed = json.loads(lr["stats_json"])
                if isinstance(parsed, dict) and parsed:
                    _write_device_stats(lr["device_id"], parsed)
                conn.execute("UPDATE devices SET stats_json = '{}' WHERE device_id = ?", (lr["device_id"],))
            except Exception:
                pass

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
                thumb_path TEXT NOT NULL DEFAULT '',
                file_size INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            )
            """
        )
        shot_cols = {r["name"] for r in conn.execute("PRAGMA table_info(screenshots)").fetchall()}
        if "thumb_path" not in shot_cols:
            conn.execute("ALTER TABLE screenshots ADD COLUMN thumb_path TEXT NOT NULL DEFAULT ''")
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
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('stats_retention_days', ?)",
            (str(DEFAULT_STATS_RETENTION_DAYS),),
        )
        default_accept_val = "1" if DEFAULT_ACCEPT_DATA else "0"
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('accept_data', ?)",
            (default_accept_val,),
        )
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('accept_tracking', ?)",
            ("1",),
        )
        conn.execute(
            "INSERT OR IGNORE INTO settings (key, value) VALUES ('accept_screenshots', ?)",
            ("1",),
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


def _parse_bool(val: Any, default_val: bool = True) -> bool:
    if val is None:
        return default_val
    if isinstance(val, bool):
        return val
    if isinstance(val, (int, float)):
        return bool(int(val))
    s = str(val).strip().lower()
    if s in ("1", "true", "yes", "on"):
        return True
    if s in ("0", "false", "no", "off"):
        return False
    return default_val


def _transit_keys(password: str) -> Tuple[bytes, bytes]:
    pw = password or ""
    aes_key = hashlib.sha256(("SR_TRANSIT_AES_V1::" + pw).encode("utf-8")).digest()
    hmac_key = hashlib.sha256(("SR_TRANSIT_HMAC_V1::" + pw).encode("utf-8")).digest()
    return aes_key, hmac_key


def decrypt_srt1_if_needed(raw_bytes: bytes) -> bytes:
    if not raw_bytes:
        return raw_bytes
    if raw_bytes.startswith(b"SRT1"):
        if len(raw_bytes) < 4 + 16 + 16 + 32:
            raise HTTPException(status_code=400, detail="Malformed encrypted payload")
        iv = raw_bytes[4:20]
        ciphertext = raw_bytes[20:-32]
        tag = raw_bytes[-32:]
        aes_key, hmac_key = _transit_keys(UPLOAD_ENCRYPTION_PASSWORD)
        expected = hmac.new(hmac_key, raw_bytes[:-32], hashlib.sha256).digest()
        if not hmac.compare_digest(tag, expected):
            raise HTTPException(status_code=403, detail="Encrypted payload authentication failed")
        try:
            cipher = Cipher(algorithms.AES(aes_key), modes.CBC(iv))
            dec = cipher.decryptor()
            padded = dec.update(ciphertext) + dec.finalize()
            unpadder = sym_padding.PKCS7(128).unpadder()
            return unpadder.update(padded) + unpadder.finalize()
        except Exception:
            raise HTTPException(status_code=403, detail="Failed to decrypt payload")
    if REQUIRE_TRANSIT_ENCRYPTION:
        raise HTTPException(status_code=403, detail="Encrypted SRT1 payload required")
    return raw_bytes


def get_screenshot_settings(conn: Optional[sqlite3.Connection] = None) -> Dict[str, Any]:
    own_conn = conn is None
    if own_conn:
        conn = get_db()
    try:
        rows = conn.execute("SELECT key, value FROM settings").fetchall()
        kv = {r["key"]: r["value"] for r in rows}
        accept_data = _parse_bool(kv.get("accept_data"), DEFAULT_ACCEPT_DATA)
        accept_tracking = _parse_bool(kv.get("accept_tracking"), True)
        accept_screenshots = _parse_bool(kv.get("accept_screenshots"), True)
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
            "statsRetentionDays": _clamp_int(
                kv.get("stats_retention_days"), DEFAULT_STATS_RETENTION_DAYS, 1, 3650
            ),
            "acceptData": accept_data,
            "acceptTracking": accept_tracking,
            "acceptScreenshots": accept_screenshots,
        }
    finally:
        if own_conn:
            conn.close()


def resolve_device_retention(
    conn: sqlite3.Connection,
    device_id: Optional[str],
    global_cfg: Optional[Dict[str, Any]] = None,
) -> Dict[str, Any]:
    if global_cfg is None:
        global_cfg = get_screenshot_settings(conn)
    raw_stats: Optional[int] = None
    raw_shots: Optional[int] = None
    if device_id:
        row = conn.execute(
            "SELECT stats_retention_days, screenshot_retention_days FROM devices WHERE device_id = ?",
            (device_id,),
        ).fetchone()
        if row:
            if row["stats_retention_days"] is not None and int(row["stats_retention_days"]) > 0:
                raw_stats = _clamp_int(row["stats_retention_days"], global_cfg["statsRetentionDays"], 1, 3650)
            if row["screenshot_retention_days"] is not None and int(row["screenshot_retention_days"]) > 0:
                raw_shots = _clamp_int(row["screenshot_retention_days"], global_cfg["screenshotRetentionDays"], 1, 365)
    return {
        "statsRetentionDays": raw_stats if raw_stats is not None else global_cfg["statsRetentionDays"],
        "screenshotRetentionDays": raw_shots if raw_shots is not None else global_cfg["screenshotRetentionDays"],
        "rawStatsRetentionDays": raw_stats,
        "rawScreenshotRetentionDays": raw_shots,
    }


def prune_stats_dict(stats_obj: Dict[str, Any], retention_days: int) -> Tuple[Dict[str, Any], int]:
    """Remove DailyHistory entries older than retention_days."""
    if not isinstance(stats_obj, dict):
        return {}, 0
    hist = stats_obj.get("DailyHistory")
    if not isinstance(hist, dict) or not hist:
        return stats_obj, 0
    retention_days = _clamp_int(retention_days, DEFAULT_STATS_RETENTION_DAYS, 1, 3650)
    cutoff_str = (datetime.now(timezone.utc) - timedelta(days=retention_days)).strftime("%Y-%m-%d")
    stale_keys = [k for k in list(hist.keys()) if isinstance(k, str) and re.match(r"^\d{4}-\d{2}-\d{2}$", k) and k < cutoff_str]
    for k in stale_keys:
        hist.pop(k, None)
    return stats_obj, len(stale_keys)


def prune_device_stats(device_id: str, retention_days: int) -> int:
    stats_obj = _read_device_stats(device_id)
    if not stats_obj:
        return 0
    pruned_obj, removed = prune_stats_dict(stats_obj, retention_days)
    if removed > 0:
        _write_device_stats(device_id, pruned_obj)
    return removed


def compute_device_storage(device_id: str) -> Dict[str, int]:
    safe_dev = _safe_dev_folder(device_id)
    shot_dir = os.path.abspath(os.path.join(SCREENSHOTS_DIR, safe_dev))
    shot_root = os.path.abspath(SCREENSHOTS_DIR)
    shots_bytes = 0
    thumbs_bytes = 0
    shots_count = 0
    if shot_dir.startswith(shot_root + os.sep) and os.path.isdir(shot_dir):
        for dirpath, _dirnames, filenames in os.walk(shot_dir):
            in_thumb = os.path.basename(dirpath) == "_thumbs"
            for fn in filenames:
                fp = os.path.join(dirpath, fn)
                try:
                    sz = os.path.getsize(fp)
                except Exception:
                    sz = 0
                if in_thumb:
                    thumbs_bytes += sz
                else:
                    shots_bytes += sz
                    shots_count += 1

    stats_bytes = 0
    try:
        sf = _device_stats_path(device_id)
        if os.path.isfile(sf):
            stats_bytes = os.path.getsize(sf)
    except Exception:
        stats_bytes = 0

    return {
        "screenshotsCount": shots_count,
        "screenshotsBytes": shots_bytes,
        "thumbsBytes": thumbs_bytes,
        "statsBytes": stats_bytes,
        "totalBytes": shots_bytes + thumbs_bytes + stats_bytes,
    }


def _safe_branding_path(rel_name: Optional[str]) -> Optional[str]:
    if not rel_name:
        return None
    root_abs = os.path.abspath(BRANDING_DIR)
    target = os.path.abspath(os.path.join(root_abs, os.path.basename(rel_name)))
    if not target.startswith(root_abs + os.sep):
        return None
    return target


def get_branding_config() -> Dict[str, Any]:
    cfg = _load_runtime_config()
    name = str(cfg.get("company_name") or DEFAULT_COMPANY_NAME).strip() or DEFAULT_COMPANY_NAME
    ver = str(cfg.get("branding_version") or "1")
    fav_path = _safe_branding_path(cfg.get("custom_favicon_file"))
    logo_path = _safe_branding_path(cfg.get("custom_logo_file"))
    has_fav = bool(fav_path and os.path.isfile(fav_path))
    has_logo = bool(logo_path and os.path.isfile(logo_path))
    return {
        "companyName": name,
        "brandingVersion": ver,
        "hasCustomFavicon": has_fav,
        "hasCustomLogo": has_logo,
        "faviconUrl": f"/favicon.ico?v={ver}",
        "logoUrl": f"/adminnn/api/branding/logo?v={ver}",
    }


def _resolve_branding_file(kind: str) -> Tuple[str, str]:
    cfg = _load_runtime_config()
    if kind == "favicon":
        custom = _safe_branding_path(cfg.get("custom_favicon_file"))
        if custom and os.path.isfile(custom):
            ext = os.path.splitext(custom)[1].lower()
            mt = "image/x-icon" if ext == ".ico" else "image/png"
            return custom, mt
        return os.path.join(ASSETS_DIR, "favicon.ico"), "image/x-icon"
    custom = _safe_branding_path(cfg.get("custom_logo_file"))
    if custom and os.path.isfile(custom):
        return custom, "image/png"
    return os.path.join(ASSETS_DIR, "default-logo.png"), "image/png"


def _decode_data_url_bytes(raw_val: str, max_bytes: int = MAX_BRANDING_UPLOAD_BYTES) -> bytes:
    if not raw_val or not isinstance(raw_val, str):
        raise HTTPException(status_code=400, detail="Missing image payload")
    b64_part = raw_val.split(",", 1)[1] if "," in raw_val else raw_val
    try:
        data = base64.b64decode(b64_part.strip(), validate=True)
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid Base64 image data")
    if not data or len(data) > max_bytes:
        raise HTTPException(status_code=400, detail="Uploaded image exceeds 2 MB limit")
    return data


def _save_custom_logo(raw_bytes: bytes) -> Tuple[str, int, int]:
    os.makedirs(BRANDING_DIR, exist_ok=True)
    if Image is not None:
        try:
            with Image.open(io.BytesIO(raw_bytes)) as im_raw:
                im = ImageOps.exif_transpose(im_raw) if ImageOps is not None else im_raw
                if im.mode not in ("RGBA", "RGB"):
                    im = im.convert("RGBA")
                if im.width > LOGO_MAX_WIDTH or im.height > LOGO_MAX_HEIGHT:
                    resampling = getattr(getattr(Image, "Resampling", Image), "LANCZOS", Image.BICUBIC)
                    im.thumbnail((LOGO_MAX_WIDTH, LOGO_MAX_HEIGHT), resampling)
                w, h = im.size
                out_buf = io.BytesIO()
                im.save(out_buf, format="PNG", optimize=True)
                out_bytes = out_buf.getvalue()
        except Exception:
            raise HTTPException(status_code=400, detail="Unsupported or corrupt logo image")
    else:
        if not (raw_bytes.startswith(b"\x89PNG") or raw_bytes.startswith(b"\xff\xd8")):
            raise HTTPException(status_code=400, detail="Unsupported logo format")
        out_bytes = raw_bytes
        w, h = LOGO_MAX_WIDTH, LOGO_MAX_HEIGHT

    fname = f"logo_{int(time.time() * 1000)}.png"
    target = _safe_branding_path(fname)
    if not target:
        raise HTTPException(status_code=500, detail="Invalid branding path")
    with open(target, "wb") as f:
        f.write(out_bytes)
    return fname, w, h


def _save_custom_favicon(raw_bytes: bytes) -> str:
    os.makedirs(BRANDING_DIR, exist_ok=True)
    is_ico = len(raw_bytes) >= 4 and raw_bytes[:4] in (b"\x00\x00\x01\x00", b"\x00\x00\x02\x00")
    if is_ico:
        fname = f"favicon_{int(time.time() * 1000)}.ico"
        out_bytes = raw_bytes
    elif Image is not None:
        try:
            with Image.open(io.BytesIO(raw_bytes)) as im_raw:
                im = im_raw.convert("RGBA")
                if im.width > 128 or im.height > 128:
                    resampling = getattr(getattr(Image, "Resampling", Image), "LANCZOS", Image.BICUBIC)
                    im.thumbnail((128, 128), resampling)
                out_buf = io.BytesIO()
                im.save(out_buf, format="PNG", optimize=True)
                out_bytes = out_buf.getvalue()
                fname = f"favicon_{int(time.time() * 1000)}.png"
        except Exception:
            raise HTTPException(status_code=400, detail="Unsupported or corrupt favicon file")
    elif raw_bytes.startswith(b"\x89PNG"):
        fname = f"favicon_{int(time.time() * 1000)}.png"
        out_bytes = raw_bytes
    else:
        raise HTTPException(status_code=400, detail="Please upload a valid .ico or .png favicon")

    target = _safe_branding_path(fname)
    if not target:
        raise HTTPException(status_code=500, detail="Invalid branding path")
    with open(target, "wb") as f:
        f.write(out_bytes)
    return fname


def resolve_device_policy(
    conn: sqlite3.Connection,
    device_id: Optional[str],
    global_cfg: Optional[Dict[str, Any]] = None,
) -> Dict[str, Any]:
    if global_cfg is None:
        global_cfg = get_screenshot_settings(conn)

    mode = "inherit"
    raw_data = bool(global_cfg["acceptData"])
    raw_track = bool(global_cfg["acceptTracking"])
    raw_shots = bool(global_cfg["acceptScreenshots"])

    if device_id:
        row = conn.execute(
            "SELECT policy_mode, accept_data, accept_tracking, accept_screenshots FROM devices WHERE device_id = ?",
            (device_id,),
        ).fetchone()
        if row and (row["policy_mode"] or "inherit").lower() == "custom":
            mode = "custom"
            raw_data = bool(row["accept_data"])
            raw_track = bool(row["accept_tracking"])
            raw_shots = bool(row["accept_screenshots"])

    eff_data = raw_data
    eff_track = eff_data and raw_track
    eff_shots = eff_data and raw_shots
    return {
        "policyMode": mode,
        "acceptData": eff_data,
        "acceptTracking": eff_track,
        "acceptScreenshots": eff_shots,
        "rawAcceptData": raw_data,
        "rawAcceptTracking": raw_track,
        "rawAcceptScreenshots": raw_shots,
    }


def build_client_config_payload(
    cfg: Dict[str, Any],
    policy: Dict[str, Any],
) -> Dict[str, Any]:
    return {
        "acceptData": policy["acceptData"],
        "acceptTracking": policy["acceptTracking"],
        "acceptScreenshots": policy["acceptScreenshots"],
        "screenshotIntervalMinutes": cfg["screenshotIntervalMinutes"],
        "screenshotQuality": cfg["screenshotQuality"],
    }


def _safe_screenshot_abs(rel_path: Optional[str]) -> Optional[str]:
    """Resolve a screenshot or thumbnail relative path strictly inside SCREENSHOTS_DIR."""
    if not rel_path:
        return None
    root_abs = os.path.abspath(SCREENSHOTS_DIR)
    full_abs = os.path.abspath(os.path.join(root_abs, rel_path))
    if not full_abs.startswith(root_abs + os.sep):
        return None
    return full_abs


def _build_thumb_rel_path(file_rel_path: str) -> str:
    """Map <dev>/<date>/<name>.jpg -> <dev>/<date>/_thumbs/<name>_thumb.jpg."""
    parent_rel = os.path.dirname(file_rel_path)
    stem, _ = os.path.splitext(os.path.basename(file_rel_path))
    return os.path.join(parent_rel, "_thumbs", f"{stem}_thumb.jpg")


def _create_thumbnail_bytes(img_bytes: bytes) -> Optional[bytes]:
    """Create a downscaled JPEG thumbnail from a real screenshot image."""
    if Image is None or not img_bytes:
        return None
    try:
        with Image.open(io.BytesIO(img_bytes)) as raw_im:
            im = ImageOps.exif_transpose(raw_im) if ImageOps is not None else raw_im
            if im.mode != "RGB":
                im = im.convert("RGB")
            resampling = getattr(getattr(Image, "Resampling", Image), "LANCZOS", Image.BICUBIC)
            im.thumbnail((THUMB_MAX_WIDTH, THUMB_MAX_HEIGHT), resampling)
            out_buf = io.BytesIO()
            im.save(out_buf, format="JPEG", quality=THUMB_JPEG_QUALITY, optimize=True)
            return out_buf.getvalue()
    except Exception:
        return None


def _write_thumbnail_for_image(file_rel_path: str, img_bytes: bytes) -> str:
    """Generate and persist a thumbnail next to the screenshot; returns relative path or empty string."""
    thumb_bytes = _create_thumbnail_bytes(img_bytes)
    if not thumb_bytes:
        return ""
    thumb_rel = _build_thumb_rel_path(file_rel_path)
    thumb_abs = _safe_screenshot_abs(thumb_rel)
    if not thumb_abs:
        return ""
    try:
        os.makedirs(os.path.dirname(thumb_abs), exist_ok=True)
        with open(thumb_abs, "wb") as tf:
            tf.write(thumb_bytes)
        return thumb_rel
    except Exception:
        return ""


def _remove_file_and_empty_parents(rel_path: Optional[str]) -> None:
    full_abs = _safe_screenshot_abs(rel_path)
    if not full_abs:
        return
    root_abs = os.path.abspath(SCREENSHOTS_DIR)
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


def _delete_screenshot_row_files(file_path: Optional[str], thumb_path: Optional[str]) -> None:
    """Remove both the real screenshot file and its thumbnail (plus empty directories)."""
    _remove_file_and_empty_parents(thumb_path)
    if file_path:
        inferred_thumb = _build_thumb_rel_path(file_path)
        if not thumb_path or os.path.normpath(inferred_thumb) != os.path.normpath(thumb_path):
            _remove_file_and_empty_parents(inferred_thumb)
        _remove_file_and_empty_parents(file_path)


def _sweep_orphaned_screenshot_files(conn: sqlite3.Connection, cutoff_epoch: int) -> None:
    """Clean orphaned thumbnails and expired unindexed images so disk garbage cannot accumulate."""
    root_abs = os.path.abspath(SCREENSHOTS_DIR)
    if not os.path.isdir(root_abs):
        return
    try:
        active_rows = conn.execute("SELECT file_path, thumb_path FROM screenshots").fetchall()
        active_norms = set()
        for r in active_rows:
            if r["file_path"]:
                active_norms.add(os.path.normpath(r["file_path"]))
            if r["thumb_path"]:
                active_norms.add(os.path.normpath(r["thumb_path"]))
        for dirpath, _dirnames, filenames in os.walk(root_abs, topdown=False):
            in_thumb_dir = os.path.basename(dirpath) == "_thumbs"
            for fn in filenames:
                abs_file = os.path.join(dirpath, fn)
                rel_norm = os.path.normpath(os.path.relpath(abs_file, root_abs))
                if rel_norm in active_norms:
                    continue
                if in_thumb_dir:
                    _remove_file_and_empty_parents(rel_norm)
                else:
                    try:
                        if int(os.path.getmtime(abs_file)) < cutoff_epoch:
                            _remove_file_and_empty_parents(rel_norm)
                    except Exception:
                        pass
            if dirpath != root_abs:
                try:
                    if not os.listdir(dirpath):
                        os.rmdir(dirpath)
                except Exception:
                    pass
    except Exception:
        pass


def prune_expired_screenshots(
    conn: Optional[sqlite3.Connection] = None,
    retention_days: Optional[int] = None,
    sweep_orphans: bool = True,
) -> int:
    own_conn = conn is None
    if own_conn:
        conn = get_db()
    try:
        global_days = _clamp_int(
            retention_days if retention_days is not None else get_screenshot_settings(conn)["screenshotRetentionDays"],
            DEFAULT_SHOT_RETENTION_DAYS,
            1,
            365,
        )
        now_epoch = int(time.time())
        global_cutoff = now_epoch - (global_days * 86400)

        custom_cutoffs: Dict[str, int] = {}
        min_cutoff = global_cutoff
        for dr in conn.execute(
            "SELECT device_id, screenshot_retention_days FROM devices WHERE screenshot_retention_days IS NOT NULL AND screenshot_retention_days > 0"
        ).fetchall():
            d_days = _clamp_int(dr["screenshot_retention_days"], global_days, 1, 365)
            d_cut = now_epoch - (d_days * 86400)
            custom_cutoffs[dr["device_id"]] = d_cut
            if d_cut < min_cutoff:
                min_cutoff = d_cut

        if not custom_cutoffs:
            rows = conn.execute(
                "SELECT id, file_path, thumb_path FROM screenshots WHERE captured_epoch < ?",
                (global_cutoff,),
            ).fetchall()
        else:
            candidates = conn.execute(
                "SELECT id, device_id, captured_epoch, file_path, thumb_path FROM screenshots WHERE captured_epoch < ?",
                (max(global_cutoff, max(custom_cutoffs.values())),),
            ).fetchall()
            rows = [
                r for r in candidates
                if int(r["captured_epoch"]) < custom_cutoffs.get(r["device_id"], global_cutoff)
            ]

        for r in rows:
            _delete_screenshot_row_files(r["file_path"], r["thumb_path"])
        if rows:
            if not custom_cutoffs:
                conn.execute("DELETE FROM screenshots WHERE captured_epoch < ?", (global_cutoff,))
            else:
                del_ids = [(r["id"],) for r in rows]
                conn.executemany("DELETE FROM screenshots WHERE id = ?", del_ids)
            conn.commit()
        if sweep_orphans or rows:
            _sweep_orphaned_screenshot_files(conn, min_cutoff)
        return len(rows)
    finally:
        if own_conn:
            conn.close()


def prune_all_devices_retention(conn: Optional[sqlite3.Connection] = None) -> Tuple[int, int]:
    """Prune both expired screenshots/thumbnails and expired DailyHistory stats across all devices."""
    own_conn = conn is None
    if own_conn:
        conn = get_db()
    try:
        shots_pruned = prune_expired_screenshots(conn, None, sweep_orphans=True)
        cfg = get_screenshot_settings(conn)
        default_stats_days = cfg["statsRetentionDays"]
        stats_days_pruned = 0
        for row in conn.execute("SELECT device_id, stats_retention_days FROM devices").fetchall():
            d_days = (
                _clamp_int(row["stats_retention_days"], default_stats_days, 1, 3650)
                if (row["stats_retention_days"] is not None and int(row["stats_retention_days"]) > 0)
                else default_stats_days
            )
            stats_days_pruned += prune_device_stats(row["device_id"], d_days)
        return shots_pruned, stats_days_pruned
    finally:
        if own_conn:
            conn.close()


async def _retention_loop() -> None:
    while True:
        try:
            await asyncio.sleep(900)
            prune_all_devices_retention()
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
        prune_all_devices_retention()
    except Exception:
        pass
    try:
        _retention_task = asyncio.create_task(_retention_loop())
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
        return verify_admin_credentials(user, pwd)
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
    raw_body = await request.body()
    plain_bytes = decrypt_srt1_if_needed(raw_body)
    try:
        body = json.loads(plain_bytes.decode("utf-8"))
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

    conn = get_db()
    try:
        cfg = get_screenshot_settings(conn)
        policy = resolve_device_policy(conn, device_id, cfg)
        if not policy["acceptTracking"]:
            # Register device identity minimally without storing tracking stats when paused
            conn.execute(
                """
                INSERT OR IGNORE INTO devices (
                    device_id, install_username, first_name, last_name,
                    windows_username, machine_name, windows_version, architecture,
                    cpu_name, total_ram, gpu_name, app_version, install_date_utc,
                    client_ip, last_synced_at
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    device_id, install_username, first_name, last_name,
                    windows_username, machine_name, windows_version, architecture,
                    cpu_name, total_ram, gpu_name, app_version, install_date_utc,
                    client_ip, now_utc,
                ),
            )
            conn.execute(
                "UPDATE devices SET client_ip = ?, last_synced_at = ? WHERE device_id = ?",
                (client_ip, now_utc, device_id),
            )
            conn.commit()
            return {
                "status": "paused",
                "skipped": True,
                "deviceId": device_id,
                "syncedAt": now_utc,
                "config": build_client_config_payload(cfg, policy),
            }

        ret = resolve_device_retention(conn, device_id, cfg)
        stats_clean, _ = prune_stats_dict(stats if isinstance(stats, dict) else {}, ret["statsRetentionDays"])
        _write_device_stats(device_id, stats_clean)

        conn.execute(
            "INSERT OR IGNORE INTO devices (device_id, client_ip, last_synced_at) VALUES (?, ?, ?)",
            (device_id, client_ip, now_utc),
        )
        conn.execute(
            """
            UPDATE devices SET
                install_username = CASE WHEN ? != '' THEN ? ELSE install_username END,
                first_name = CASE WHEN ? != '' THEN ? ELSE first_name END,
                last_name = CASE WHEN ? != '' THEN ? ELSE last_name END,
                windows_username = CASE WHEN ? != '' THEN ? ELSE windows_username END,
                machine_name = CASE WHEN ? != '' THEN ? ELSE machine_name END,
                windows_version = ?,
                architecture = ?,
                cpu_name = ?,
                total_ram = ?,
                gpu_name = ?,
                app_version = ?,
                install_date_utc = CASE WHEN ? != '' THEN ? ELSE install_date_utc END,
                active_program = ?,
                cpu_percent = ?,
                ram_percent = ?,
                upload_speed_bps = ?,
                download_speed_bps = ?,
                client_ip = ?,
                last_synced_at = ?,
                stats_json = '{}'
            WHERE device_id = ?
            """,
            (
                install_username, install_username,
                first_name, first_name,
                last_name, last_name,
                windows_username, windows_username,
                machine_name, machine_name,
                windows_version,
                architecture,
                cpu_name,
                total_ram,
                gpu_name,
                app_version,
                install_date_utc, install_date_utc,
                active_program,
                cpu_percent,
                ram_percent,
                upload_speed_bps,
                download_speed_bps,
                client_ip,
                now_utc,
                device_id,
            ),
        )
        conn.commit()
    finally:
        conn.close()

    return {
        "status": "ok",
        "deviceId": device_id,
        "syncedAt": now_utc,
        "config": build_client_config_payload(cfg, policy),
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
def client_config(request: Request):
    device_id = (request.query_params.get("deviceId") or request.headers.get("X-Device-Id") or "").strip()
    install_username = (request.query_params.get("installUsername") or "").strip()
    win_user = (request.query_params.get("winUser") or "").strip()
    machine_name = (request.query_params.get("machineName") or "").strip()
    client_ip = extract_client_ip(request)
    now_utc = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    conn = get_db()
    try:
        if device_id:
            conn.execute(
                """
                INSERT OR IGNORE INTO devices (
                    device_id, install_username, windows_username, machine_name,
                    client_ip, last_synced_at
                ) VALUES (?, ?, ?, ?, ?, ?)
                """,
                (device_id, install_username, win_user, machine_name, client_ip, now_utc),
            )
            conn.execute(
                """
                UPDATE devices
                SET install_username = CASE WHEN ? != '' AND install_username = '' THEN ? ELSE install_username END,
                    windows_username = CASE WHEN ? != '' AND windows_username = '' THEN ? ELSE windows_username END,
                    machine_name = CASE WHEN ? != '' AND machine_name = '' THEN ? ELSE machine_name END,
                    client_ip = CASE WHEN ? != '' THEN ? ELSE client_ip END,
                    last_synced_at = ?
                WHERE device_id = ?
                """,
                (install_username, install_username, win_user, win_user, machine_name, machine_name, client_ip, client_ip, now_utc, device_id),
            )
            conn.commit()
        cfg = get_screenshot_settings(conn)
        policy = resolve_device_policy(conn, device_id or None, cfg)
        return build_client_config_payload(cfg, policy)
    finally:
        conn.close()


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
        raise HTTPException(status_code=400, detail="Empty upload body")
    if len(raw_bytes) > MAX_ZIP_UPLOAD_BYTES:
        raise HTTPException(status_code=413, detail="Upload archive exceeds limit")

    conn = get_db()
    try:
        cfg = get_screenshot_settings(conn)
        policy = resolve_device_policy(conn, device_id, cfg)
        if not policy["acceptScreenshots"]:
            return {
                "status": "paused",
                "skipped": True,
                "extracted": 0,
                "pruned": 0,
                "config": build_client_config_payload(cfg, policy),
            }
    finally:
        conn.close()

    zip_bytes = decrypt_srt1_if_needed(raw_bytes)
    try:
        zf = zipfile.ZipFile(io.BytesIO(zip_bytes), "r")
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid zip archive")

    conn = get_db()
    saved_count = 0
    pruned_count = 0
    try:
        cfg = get_screenshot_settings(conn)
        policy = resolve_device_policy(conn, device_id, cfg)
        ret = resolve_device_retention(conn, device_id, cfg)
        retention_days = ret["screenshotRetentionDays"]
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

                thumb_rel = _write_thumbnail_for_image(rel_path, img_bytes)

                conn.execute(
                    """
                    INSERT INTO screenshots (
                        device_id, captured_date, captured_hour, captured_time,
                        captured_at_utc, captured_epoch, file_path, thumb_path, file_size, created_at
                    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    (
                        device_id,
                        c_date,
                        c_hour,
                        c_time,
                        c_iso,
                        c_epoch,
                        rel_path,
                        thumb_rel,
                        len(img_bytes),
                        now_iso,
                    ),
                )
                saved_count += 1

        if saved_count > 0:
            conn.execute(
                "INSERT OR IGNORE INTO devices (device_id, client_ip, last_synced_at) VALUES (?, ?, ?)",
                (device_id, extract_client_ip(request), now_iso),
            )
        conn.commit()
        pruned_count = prune_expired_screenshots(conn)
    finally:
        conn.close()

    return {
        "status": "ok",
        "extracted": saved_count,
        "pruned": pruned_count,
        "config": build_client_config_payload(cfg, policy),
    }


# ===================== ADMIN PANEL (/adminnn) =====================


def _render_branded_html(template: str, error_block: str = "") -> str:
    b = get_branding_config()
    safe_name = html_lib.escape(b["companyName"], quote=True)
    safe_fav = html_lib.escape(b["faviconUrl"], quote=True)
    safe_logo = html_lib.escape(b["logoUrl"], quote=True)
    return (
        template.replace("__COMPANY_NAME__", safe_name)
        .replace("__FAVICON_URL__", safe_fav)
        .replace("__LOGO_URL__", safe_logo)
        .replace("{ERROR_BLOCK}", error_block)
    )


def _clear_device_storage(
    conn: sqlite3.Connection,
    device_id: str,
    clear_stats: bool,
    clear_screenshots: bool,
) -> int:
    before = compute_device_storage(device_id)
    freed = 0
    if clear_stats:
        freed += before["statsBytes"]
        dev_dir = _device_folder_abs(device_id)
        try:
            if os.path.isdir(dev_dir):
                shutil.rmtree(dev_dir, ignore_errors=True)
        except Exception:
            pass
        conn.execute("UPDATE devices SET stats_json = '{}' WHERE device_id = ?", (device_id,))

    if clear_screenshots:
        freed += before["screenshotsBytes"] + before["thumbsBytes"]
        rows = conn.execute("SELECT file_path, thumb_path FROM screenshots WHERE device_id = ?", (device_id,)).fetchall()
        for r in rows:
            _delete_screenshot_row_files(r["file_path"], r["thumb_path"])
        safe_shot_dir = os.path.abspath(os.path.join(SCREENSHOTS_DIR, _safe_dev_folder(device_id)))
        shot_root = os.path.abspath(SCREENSHOTS_DIR)
        if safe_shot_dir.startswith(shot_root + os.sep) and os.path.isdir(safe_shot_dir):
            try:
                shutil.rmtree(safe_shot_dir, ignore_errors=True)
            except Exception:
                pass
        conn.execute("DELETE FROM screenshots WHERE device_id = ?", (device_id,))
    return freed


LOGIN_HTML = r"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>__COMPANY_NAME__ — Admin Login</title>
<link id="siteFavicon" rel="icon" href="__FAVICON_URL__">
<style>
  * { box-sizing: border-box; font-family: 'Segoe UI', system-ui, sans-serif; }
  body { margin: 0; background: #141518; color: #f0f0f0; min-height: 100vh; display: flex; align-items: center; justify-content: center; }
  .card { width: 390px; background: #1c1e23; border: 1px solid #2a2d36; border-radius: 12px; padding: 28px; box-shadow: 0 20px 50px rgba(0,0,0,0.6); }
  .logo-wrap { display: flex; flex-direction: column; align-items: flex-start; gap: 10px; margin-bottom: 10px; }
  .logo-img { max-width: 256px; max-height: 64px; object-fit: contain; display: block; }
  .brand { display: flex; align-items: center; gap: 10px; }
  .dot { width: 10px; height: 10px; border-radius: 50%; background: #35caa4; }
  h1 { font-size: 16px; margin: 0; letter-spacing: 0.6px; }
  p { color: #9da3ae; font-size: 12.5px; margin: 0 0 18px 0; }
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
    <div class="logo-wrap">
      <img class="logo-img" src="__LOGO_URL__" alt="__COMPANY_NAME__">
      <div class="brand"><div class="dot"></div><h1>__COMPANY_NAME__ · ADMIN LOGIN</h1></div>
    </div>
    <p>Sign in with your administrator credentials.</p>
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


@app.get("/favicon.ico")
@app.get("/adminnn/api/branding/favicon")
def get_site_favicon():
    path, media_type = _resolve_branding_file("favicon")
    if not os.path.isfile(path):
        raise HTTPException(status_code=404, detail="Favicon not found")
    return FileResponse(path, media_type=media_type, headers={"Cache-Control": "no-cache"})


@app.get("/adminnn/api/branding/logo")
def get_site_logo():
    path, media_type = _resolve_branding_file("logo")
    if not os.path.isfile(path):
        raise HTTPException(status_code=404, detail="Logo not found")
    return FileResponse(path, media_type=media_type, headers={"Cache-Control": "no-cache"})


@app.get("/adminnn/api/settings/branding")
def admin_get_branding(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    return get_branding_config()


@app.post("/adminnn/api/settings/branding")
async def admin_save_branding(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    if not isinstance(body, dict):
        raise HTTPException(status_code=400, detail="Invalid branding payload")

    cfg = _load_runtime_config()
    if "companyName" in body:
        cname = str(body.get("companyName") or "").strip()[:80]
        cfg["company_name"] = cname if cname else DEFAULT_COMPANY_NAME

    if body.get("resetLogo"):
        old_logo = _safe_branding_path(cfg.pop("custom_logo_file", None))
        if old_logo and os.path.isfile(old_logo):
            try:
                os.remove(old_logo)
            except Exception:
                pass
    elif body.get("logoDataUrl"):
        raw_logo = _decode_data_url_bytes(str(body.get("logoDataUrl")))
        new_logo, w, h = _save_custom_logo(raw_logo)
        old_logo = _safe_branding_path(cfg.get("custom_logo_file"))
        cfg["custom_logo_file"] = new_logo
        if old_logo and old_logo != _safe_branding_path(new_logo) and os.path.isfile(old_logo):
            try:
                os.remove(old_logo)
            except Exception:
                pass

    if body.get("resetFavicon"):
        old_fav = _safe_branding_path(cfg.pop("custom_favicon_file", None))
        if old_fav and os.path.isfile(old_fav):
            try:
                os.remove(old_fav)
            except Exception:
                pass
    elif body.get("faviconDataUrl"):
        raw_fav = _decode_data_url_bytes(str(body.get("faviconDataUrl")))
        new_fav = _save_custom_favicon(raw_fav)
        old_fav = _safe_branding_path(cfg.get("custom_favicon_file"))
        cfg["custom_favicon_file"] = new_fav
        if old_fav and old_fav != _safe_branding_path(new_fav) and os.path.isfile(old_fav):
            try:
                os.remove(old_fav)
            except Exception:
                pass

    cfg["branding_version"] = str(int(time.time() * 1000))
    _save_runtime_config(cfg)
    out = get_branding_config()
    out["status"] = "ok"
    return out


@app.post("/adminnn/api/settings/password")
async def admin_change_password(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    if not isinstance(body, dict):
        raise HTTPException(status_code=400, detail="Invalid payload")

    cur_pw = str(body.get("currentPassword") or "")
    new_pw = str(body.get("newPassword") or "")
    confirm_pw = str(body.get("confirmPassword") or "")

    if not verify_admin_credentials(ADMIN_USERNAME, cur_pw):
        raise HTTPException(status_code=403, detail="Current password is incorrect")
    if len(new_pw) < 4:
        raise HTTPException(status_code=400, detail="New password must be at least 4 characters")
    if new_pw != confirm_pw:
        raise HTTPException(status_code=400, detail="New password and confirmation do not match")

    salt_hex, hash_hex = _hash_admin_password(new_pw)
    cfg = _load_runtime_config()
    cfg["admin_password_salt"] = salt_hex
    cfg["admin_password_hash"] = hash_hex
    _save_runtime_config(cfg)
    return {"status": "ok"}


@app.get("/adminnn", response_class=HTMLResponse)
@app.get("/adminnn/", response_class=HTMLResponse)
@app.get("/adminnn/devices", response_class=HTMLResponse)
@app.get("/adminnn/devices/", response_class=HTMLResponse)
@app.get("/adminnn/settings", response_class=HTMLResponse)
@app.get("/adminnn/settings/", response_class=HTMLResponse)
def admin_panel(request: Request, error: Optional[str] = None):
    no_cache = {"Cache-Control": "no-store, no-cache, must-revalidate"}
    if not is_authenticated(request):
        err_html = '<div class="err">Invalid username or password.</div>' if error else ""
        return HTMLResponse(_render_branded_html(LOGIN_HTML, err_html), headers=no_cache)
    return HTMLResponse(_render_branded_html(ADMIN_DASHBOARD_HTML), headers=no_cache)


@app.post("/adminnn/login")
async def admin_login(request: Request):
    raw_body = (await request.body()).decode("utf-8", errors="ignore")
    parsed = parse_qs(raw_body)
    username = (parsed.get("username") or [""])[0]
    password = (parsed.get("password") or [""])[0]
    if not verify_admin_credentials(username, password):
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
        cfg = get_screenshot_settings(conn)
        rows = conn.execute(
            """
            SELECT d.device_id, d.install_username, d.first_name, d.last_name,
                   d.windows_username, d.machine_name, d.windows_version, d.architecture,
                   d.cpu_name, d.total_ram, d.gpu_name, d.app_version, d.install_date_utc,
                   d.active_program, d.cpu_percent, d.ram_percent, d.upload_speed_bps, d.download_speed_bps,
                   d.client_ip, d.last_synced_at,
                   d.policy_mode, d.accept_data, d.accept_tracking, d.accept_screenshots,
                   d.stats_retention_days, d.screenshot_retention_days,
                   (SELECT COUNT(*) FROM screenshots s WHERE s.device_id = d.device_id) AS screenshot_count
            FROM devices d
            ORDER BY d.last_synced_at DESC
            """
        ).fetchall()
        out = []
        tot_shots_b = 0
        tot_thumbs_b = 0
        tot_stats_b = 0
        for r in rows:
            item = dict(r)
            pol = resolve_device_policy(conn, item["device_id"], cfg)
            ret = resolve_device_retention(conn, item["device_id"], cfg)
            storage = compute_device_storage(item["device_id"])
            tot_shots_b += storage["screenshotsBytes"]
            tot_thumbs_b += storage["thumbsBytes"]
            tot_stats_b += storage["statsBytes"]

            item["policy_mode"] = pol["policyMode"]
            item["accept_data"] = bool(pol["rawAcceptData"])
            item["accept_tracking"] = bool(pol["rawAcceptTracking"])
            item["accept_screenshots"] = bool(pol["rawAcceptScreenshots"])
            item["effective_accept_data"] = bool(pol["acceptData"])
            item["effective_accept_tracking"] = bool(pol["acceptTracking"])
            item["effective_accept_screenshots"] = bool(pol["acceptScreenshots"])
            item["stats_retention_days"] = ret["rawStatsRetentionDays"]
            item["screenshot_retention_days"] = ret["rawScreenshotRetentionDays"]
            item["effective_stats_retention_days"] = ret["statsRetentionDays"]
            item["effective_screenshot_retention_days"] = ret["screenshotRetentionDays"]
            item["storage"] = storage
            out.append(item)
        return {
            "devices": out,
            "globalPolicy": {
                "acceptData": cfg["acceptData"],
                "acceptTracking": cfg["acceptTracking"],
                "acceptScreenshots": cfg["acceptScreenshots"],
            },
            "retentionDefaults": {
                "statsRetentionDays": cfg["statsRetentionDays"],
                "screenshotRetentionDays": cfg["screenshotRetentionDays"],
            },
            "storageTotals": {
                "screenshotsBytes": tot_shots_b,
                "thumbsBytes": tot_thumbs_b,
                "statsBytes": tot_stats_b,
                "totalBytes": tot_shots_b + tot_thumbs_b + tot_stats_b,
            },
        }
    finally:
        conn.close()


@app.post("/adminnn/api/device/{device_id}/policy")
async def admin_set_device_policy(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    if not isinstance(body, dict):
        raise HTTPException(status_code=400, detail="Invalid payload")

    mode = str(body.get("policyMode") or "inherit").strip().lower()
    if mode not in ("inherit", "custom"):
        mode = "inherit"

    acc_data = 1 if _parse_bool(body.get("acceptData"), True) else 0
    acc_track = 1 if _parse_bool(body.get("acceptTracking"), True) else 0
    acc_shots = 1 if _parse_bool(body.get("acceptScreenshots"), True) else 0

    conn = get_db()
    try:
        cur = conn.execute(
            """
            UPDATE devices
            SET policy_mode = ?, accept_data = ?, accept_tracking = ?, accept_screenshots = ?
            WHERE device_id = ?
            """,
            (mode, acc_data, acc_track, acc_shots, device_id),
        )
        if cur.rowcount == 0:
            raise HTTPException(status_code=404, detail="Device not found")
        conn.commit()
        cfg = get_screenshot_settings(conn)
        pol = resolve_device_policy(conn, device_id, cfg)
        return {"status": "ok", "deviceId": device_id, "policy": pol}
    finally:
        conn.close()


@app.post("/adminnn/api/device/{device_id}/retention")
async def admin_set_device_retention(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    if not isinstance(body, dict):
        raise HTTPException(status_code=400, detail="Invalid payload")

    raw_stats_val = body.get("statsRetentionDays")
    raw_shots_val = body.get("screenshotRetentionDays")
    stats_days: Optional[int] = None
    shots_days: Optional[int] = None
    if raw_stats_val not in (None, "", 0, "0"):
        stats_days = _clamp_int(raw_stats_val, DEFAULT_STATS_RETENTION_DAYS, 1, 3650)
    if raw_shots_val not in (None, "", 0, "0"):
        shots_days = _clamp_int(raw_shots_val, DEFAULT_SHOT_RETENTION_DAYS, 1, 365)

    conn = get_db()
    try:
        cur = conn.execute(
            """
            UPDATE devices
            SET stats_retention_days = ?, screenshot_retention_days = ?
            WHERE device_id = ?
            """,
            (stats_days, shots_days, device_id),
        )
        if cur.rowcount == 0:
            raise HTTPException(status_code=404, detail="Device not found")
        conn.commit()
        cfg = get_screenshot_settings(conn)
        ret = resolve_device_retention(conn, device_id, cfg)
        shots_pruned = prune_expired_screenshots(conn)
        stats_pruned = prune_device_stats(device_id, ret["statsRetentionDays"])
        return {
            "status": "ok",
            "deviceId": device_id,
            "retention": ret,
            "prunedScreenshots": shots_pruned,
            "prunedStatsDays": stats_pruned,
        }
    finally:
        conn.close()


@app.post("/adminnn/api/device/{device_id}/clear")
async def admin_clear_device_data(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    target = str((body or {}).get("target") or "").strip().lower()
    if target not in ("stats", "screenshots", "all"):
        raise HTTPException(status_code=400, detail="target must be 'stats', 'screenshots', or 'all'")

    conn = get_db()
    try:
        freed = _clear_device_storage(
            conn,
            device_id,
            clear_stats=target in ("stats", "all"),
            clear_screenshots=target in ("screenshots", "all"),
        )
        conn.commit()
        return {"status": "ok", "deviceId": device_id, "target": target, "freedBytes": freed}
    finally:
        conn.close()


@app.post("/adminnn/api/devices/clear")
async def admin_clear_all_devices_data(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    try:
        body = await request.json()
    except Exception:
        raise HTTPException(status_code=400, detail="Invalid JSON")
    target = str((body or {}).get("target") or "").strip().lower()
    if target not in ("stats", "screenshots", "all"):
        raise HTTPException(status_code=400, detail="target must be 'stats', 'screenshots', or 'all'")

    clear_stats = target in ("stats", "all")
    clear_shots = target in ("screenshots", "all")
    conn = get_db()
    try:
        dev_ids = {r["device_id"] for r in conn.execute("SELECT device_id FROM devices").fetchall()}
        dev_ids.update(r["device_id"] for r in conn.execute("SELECT DISTINCT device_id FROM screenshots").fetchall())
        total_freed = 0
        for did in dev_ids:
            total_freed += _clear_device_storage(conn, did, clear_stats=clear_stats, clear_screenshots=clear_shots)
        if clear_stats and os.path.isdir(DEVICES_DATA_DIR):
            for entry in os.listdir(DEVICES_DATA_DIR):
                p = os.path.join(DEVICES_DATA_DIR, entry)
                try:
                    if os.path.isdir(p):
                        shutil.rmtree(p, ignore_errors=True)
                except Exception:
                    pass
        if clear_shots and os.path.isdir(SCREENSHOTS_DIR):
            for entry in os.listdir(SCREENSHOTS_DIR):
                p = os.path.join(SCREENSHOTS_DIR, entry)
                try:
                    if os.path.isdir(p):
                        shutil.rmtree(p, ignore_errors=True)
                except Exception:
                    pass
        conn.commit()
        return {"status": "ok", "target": target, "freedBytes": total_freed}
    finally:
        conn.close()


@app.post("/adminnn/api/devices/reset-policy")
def admin_reset_all_device_policies(request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")
    conn = get_db()
    try:
        conn.execute("UPDATE devices SET policy_mode = 'inherit', accept_data = 1, accept_tracking = 1, accept_screenshots = 1")
        conn.commit()
        return {"status": "ok"}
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
        legacy_json = data.pop("stats_json", "{}")
        data["stats"] = _read_device_stats(device_id, legacy_json)
        data["storage"] = compute_device_storage(device_id)
        return data
    finally:
        conn.close()


@app.delete("/adminnn/api/device/{device_id}")
def admin_delete_device(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        _clear_device_storage(conn, device_id, clear_stats=True, clear_screenshots=True)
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

    conn = get_db()
    try:
        cur_cfg = get_screenshot_settings(conn)
        interval_mins = _clamp_int(body.get("screenshotIntervalMinutes", cur_cfg["screenshotIntervalMinutes"]), DEFAULT_SHOT_INTERVAL_MINS, 1, 1440)
        quality_pct = _clamp_int(body.get("screenshotQuality", cur_cfg["screenshotQuality"]), DEFAULT_SHOT_QUALITY, 5, 100)
        retention_days = _clamp_int(body.get("screenshotRetentionDays", cur_cfg["screenshotRetentionDays"]), DEFAULT_SHOT_RETENTION_DAYS, 1, 365)
        stats_retention_days = _clamp_int(body.get("statsRetentionDays", cur_cfg["statsRetentionDays"]), DEFAULT_STATS_RETENTION_DAYS, 1, 3650)
        accept_data = _parse_bool(body.get("acceptData", cur_cfg["acceptData"]), cur_cfg["acceptData"])
        accept_tracking = _parse_bool(body.get("acceptTracking", cur_cfg["acceptTracking"]), cur_cfg["acceptTracking"])
        accept_screenshots = _parse_bool(body.get("acceptScreenshots", cur_cfg["acceptScreenshots"]), cur_cfg["acceptScreenshots"])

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
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('stats_retention_days', ?)",
            (str(stats_retention_days),),
        )
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('accept_data', ?)",
            ("1" if accept_data else "0",),
        )
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('accept_tracking', ?)",
            ("1" if accept_tracking else "0",),
        )
        conn.execute(
            "INSERT OR REPLACE INTO settings (key, value) VALUES ('accept_screenshots', ?)",
            ("1" if accept_screenshots else "0",),
        )
        conn.commit()
        pruned_shots, pruned_stats_days = prune_all_devices_retention(conn)
    finally:
        conn.close()

    return {
        "status": "ok",
        "screenshotIntervalMinutes": interval_mins,
        "screenshotQuality": quality_pct,
        "screenshotRetentionDays": retention_days,
        "statsRetentionDays": stats_retention_days,
        "acceptData": accept_data,
        "acceptTracking": accept_tracking,
        "acceptScreenshots": accept_screenshots,
        "pruned": pruned_shots,
        "prunedStatsDays": pruned_stats_days,
    }


@app.get("/adminnn/api/device/{device_id}/screenshots")
def admin_list_screenshots(device_id: str, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        prune_expired_screenshots(conn, sweep_orphans=False)
        rows = conn.execute(
            """
            SELECT id, device_id, captured_date, captured_hour, captured_time,
                   captured_at_utc, captured_epoch, file_size
            FROM screenshots
            WHERE device_id = ?
            ORDER BY captured_date DESC, captured_hour DESC, captured_epoch DESC, captured_time DESC, id DESC
            """,
            (device_id,),
        ).fetchall()
        return {"screenshots": [dict(r) for r in rows]}
    finally:
        conn.close()


@app.get("/adminnn/api/screenshot/{shot_id}/thumb")
def admin_get_screenshot_thumb(shot_id: int, request: Request):
    if not is_authenticated(request):
        raise HTTPException(status_code=401, detail="Unauthorized")

    conn = get_db()
    try:
        row = conn.execute("SELECT id, file_path, thumb_path FROM screenshots WHERE id = ?", (shot_id,)).fetchone()
        if not row:
            raise HTTPException(status_code=404, detail="Screenshot not found")

        thumb_abs = _safe_screenshot_abs(row["thumb_path"])
        if thumb_abs and os.path.isfile(thumb_abs):
            return FileResponse(thumb_abs, media_type="image/jpeg", headers={"Cache-Control": "private, max-age=86400"})

        full_abs = _safe_screenshot_abs(row["file_path"])
        if not full_abs or not os.path.isfile(full_abs):
            raise HTTPException(status_code=404, detail="Screenshot file missing")

        # Backfill real thumbnail lazily for legacy pre-thumbnail screenshots
        with open(full_abs, "rb") as f:
            full_bytes = f.read()
        thumb_rel = _write_thumbnail_for_image(row["file_path"], full_bytes)
        if thumb_rel:
            conn.execute("UPDATE screenshots SET thumb_path = ? WHERE id = ?", (thumb_rel, shot_id))
            conn.commit()
            gen_abs = _safe_screenshot_abs(thumb_rel)
            if gen_abs and os.path.isfile(gen_abs):
                return FileResponse(gen_abs, media_type="image/jpeg", headers={"Cache-Control": "private, max-age=86400"})

        return FileResponse(full_abs, media_type="image/jpeg", headers={"Cache-Control": "private, max-age=86400"})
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
        full_abs = _safe_screenshot_abs(row["file_path"])
        if not full_abs or not os.path.isfile(full_abs):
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
        row = conn.execute("SELECT file_path, thumb_path FROM screenshots WHERE id = ?", (shot_id,)).fetchone()
        if row:
            _delete_screenshot_row_files(row["file_path"], row["thumb_path"])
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
<title>__COMPANY_NAME__ — Admin Dashboard</title>
<link id="siteFavicon" rel="icon" href="__FAVICON_URL__">
<style>
  :root {
    --bg: #141518; --card: #1c1e23; --card-hover: #24272f; --border: #2a2d36; --track: #24262c;
    --teal: #35caa4; --teal-dark: #19786a; --blue: #38bdf8; --purple: #a855f7;
    --amber: #f59e0b; --pink: #ec4899; --cyan: #06b6d4; --violet: #8b5cf6;
    --text: #ffffff; --muted: #9da3ae; --subtle: #686f7a;
  }
  * { box-sizing: border-box; font-family: 'Segoe UI', system-ui, sans-serif; }
  body { margin: 0; background: var(--bg); color: var(--text); }
  .company-topbar { background: #101215; border-bottom: 1px solid var(--border); padding: 10px 20px; display: flex; align-items: center; justify-content: space-between; gap: 14px; flex-wrap: wrap; }
  .company-brand { display: flex; align-items: center; gap: 12px; cursor: pointer; min-width: 0; }
  .company-logo { max-width: 256px; max-height: 64px; object-fit: contain; display: block; }
  .company-title { font-size: 18px; font-weight: 800; color: #fff; letter-spacing: 0.4px; margin: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .topbar { background: var(--card); border-bottom: 1px solid var(--border); padding: 10px 20px; display: flex; align-items: center; justify-content: space-between; gap: 14px; flex-wrap: wrap; }
  .brand { display: flex; align-items: center; gap: 8px; font-weight: 700; font-size: 14px; letter-spacing: 0.5px; }
  .dot { width: 9px; height: 9px; border-radius: 50%; background: var(--teal); }
  .controls { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
  select, input[type=text], input[type=password], input[type=number] { background: #141518; color: #fff; border: 1px solid var(--border); border-radius: 6px; padding: 6px 10px; font-size: 12.5px; }
  input[type=file] { background: #141518; color: var(--muted); border: 1px dashed var(--border); border-radius: 6px; padding: 6px 10px; font-size: 12px; width: 100%; }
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
  .shot-modal { position: fixed; inset: 0; background: rgba(10, 11, 14, 0.94); z-index: 99999; display: none; flex-direction: column; align-items: center; justify-content: center; padding: 20px; }
  .shot-modal.open { display: flex; }
  .shot-modal-bar { width: 100%; max-width: 1200px; display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px; gap: 10px; flex-wrap: wrap; }
  .shot-modal-stage { width: 94vw; height: 82vh; overflow: hidden; display: flex; align-items: center; justify-content: center; position: relative; border-radius: 8px; touch-action: none; user-select: none; }
  .shot-modal-img { max-width: 100%; max-height: 100%; border-radius: 8px; border: 1px solid var(--border); box-shadow: 0 20px 60px rgba(0,0,0,0.8); background: #000; transform-origin: center center; user-select: none; -webkit-user-drag: none; cursor: zoom-in; }
  .shot-modal-img.zoomed { cursor: grab; }
  .shot-modal-img.zoomed.dragging { cursor: grabbing; }

  /* Dedicated Devices Page & Toggle Switches */
  .nav-group { display: flex; gap: 6px; margin-left: 12px; }
  .nav-pill { background: #141518; border: 1px solid var(--border); color: var(--muted); border-radius: 6px; padding: 5px 12px; font-size: 12px; font-weight: 600; cursor: pointer; }
  .nav-pill.active { background: #223532; border-color: var(--teal); color: var(--teal); }
  .devices-page { padding: 20px; max-width: 1400px; margin: 0 auto; display: none; }
  .policy-card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 16px 18px; margin-bottom: 16px; }
  .policy-master-row { display: flex; align-items: center; justify-content: space-between; gap: 16px; flex-wrap: wrap; }
  .sub-toggles { display: flex; gap: 24px; flex-wrap: wrap; margin-top: 12px; padding-top: 12px; padding-left: 16px; border-top: 1px solid #242730; border-left: 2px solid var(--teal-dark); transition: opacity 0.15s; }
  .sub-toggles.disabled { opacity: 0.45; }
  .tog-wrap { display: flex; align-items: center; gap: 10px; }
  .switch { position: relative; display: inline-block; width: 40px; height: 22px; flex-shrink: 0; }
  .switch input { opacity: 0; width: 0; height: 0; }
  .slider { position: absolute; cursor: pointer; inset: 0; background: #2d313b; border-radius: 22px; transition: 0.2s; border: 1px solid #3d424f; }
  .slider:before { position: absolute; content: ""; height: 16px; width: 16px; left: 2px; bottom: 2px; background: #cbd5e1; border-radius: 50%; transition: 0.2s; }
  .switch input:checked + .slider { background: var(--teal); border-color: var(--teal); }
  .switch input:checked + .slider:before { transform: translateX(18px); background: #0f1416; }
  .switch input:disabled + .slider { cursor: not-allowed; opacity: 0.5; }
  .dev-table-wrap { background: var(--card); border: 1px solid var(--border); border-radius: 10px; overflow-x: auto; }
  table.dev-tbl { width: 100%; border-collapse: collapse; font-size: 12px; }
  table.dev-tbl th { text-align: left; font-size: 10px; font-weight: 700; color: var(--subtle); padding: 10px 12px; border-bottom: 1px solid var(--border); text-transform: uppercase; letter-spacing: 0.4px; }
  table.dev-tbl td { padding: 10px 12px; border-bottom: 1px solid #232630; vertical-align: middle; }
  .badge { display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 10.5px; font-weight: 700; }
  .badge-ok { background: rgba(53,202,164,0.14); color: var(--teal); border: 1px solid rgba(53,202,164,0.35); }
  .badge-warn { background: rgba(245,158,11,0.14); color: var(--amber); border: 1px solid rgba(245,158,11,0.35); }
  .badge-off { background: rgba(248,113,113,0.14); color: #f87171; border: 1px solid rgba(248,113,113,0.35); }
  .mini-sub { display: flex; flex-direction: column; gap: 6px; padding-left: 10px; border-left: 2px solid #2e3340; }
  .mini-sub.disabled { opacity: 0.45; }
  .settings-page { padding: 20px; max-width: 1120px; margin: 0 auto; display: none; }
  .settings-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(360px, 1fr)); gap: 16px; }
  .form-field { display: flex; flex-direction: column; gap: 5px; margin-bottom: 12px; }
  .form-field label { font-size: 11px; font-weight: 700; color: var(--muted); text-transform: uppercase; letter-spacing: 0.4px; }
  .ret-mini { display: flex; align-items: center; gap: 4px; flex-wrap: wrap; }
  .ret-mini input[type=number] { width: 70px; padding: 4px 6px; font-size: 11.5px; }
  .storage-stat { font-variant-numeric: tabular-nums; }
</style>
</head>
<body>

<div class="company-topbar">
  <div class="company-brand" onclick="switchPage('dashboard')" title="Back to Dashboard">
    <img id="topBrandLogo" class="company-logo" src="__LOGO_URL__" alt="__COMPANY_NAME__">
    <h1 id="topBrandName" class="company-title">__COMPANY_NAME__</h1>
  </div>
  <div style="display:flex;align-items:center;gap:10px;">
    <button id="navSettingsBtn" class="nav-pill" onclick="switchPage('settings')">⚙️ Settings</button>
  </div>
</div>

<div class="topbar">
  <div class="brand">
    <div class="dot"></div>
    <span>SYSTEM RECORDER · ADMIN CONSOLE</span>
    <div class="nav-group">
      <button id="navDashBtn" class="nav-pill active" onclick="switchPage('dashboard')">📊 Dashboard</button>
      <button id="navDevsBtn" class="nav-pill" onclick="switchPage('devices')">🖥️ Devices (<span id="navDevCount">0</span>)</button>
    </div>
  </div>
  <div class="controls">
    <select id="deviceSelect" onchange="onSelectDevice()"><option value="">Loading users...</option></select>
    <button class="btn" onclick="loadDevices()">↻ Refresh</button>
    <button class="btn btn-danger" onclick="deleteCurrentDevice()">🗑 Remove User</button>
    <a class="btn" href="/adminnn/logout">Logout</a>
  </div>
</div>

<!-- DEDICATED ADMIN SETTINGS PAGE (/adminnn/settings) -->
<div class="settings-page" id="page-settings">
  <div class="settings-grid">
    <div class="card">
      <div class="card-title" style="color:var(--teal);font-size:12px;">SITE BRANDING (HEADER, LOGO &amp; FAVICON)</div>
      <div class="form-field">
        <label>Company Name (Header)</label>
        <input type="text" id="setCompanyName" maxlength="80" placeholder="nolymbs">
      </div>
      <div class="form-field">
        <label>Company Logo (Max 256×64 px)</label>
        <div style="display:flex;align-items:center;gap:12px;margin-bottom:6px;flex-wrap:wrap;">
          <img id="setLogoPreview" src="__LOGO_URL__" alt="Logo preview" style="max-width:256px;max-height:64px;object-fit:contain;background:#141518;border:1px solid var(--border);border-radius:6px;padding:4px;">
          <button class="btn" type="button" onclick="resetBrandingAsset('logo')">↺ Reset Default Logo</button>
        </div>
        <input type="file" id="setLogoFile" accept="image/png,image/jpeg,image/webp,image/gif" onchange="previewUploadFile('setLogoFile','setLogoPreview')">
      </div>
      <div class="form-field">
        <label>Site Favicon (.ico or .png)</label>
        <div style="display:flex;align-items:center;gap:12px;margin-bottom:6px;flex-wrap:wrap;">
          <img id="setFaviconPreview" src="__FAVICON_URL__" alt="Favicon preview" style="width:32px;height:32px;object-fit:contain;background:#141518;border:1px solid var(--border);border-radius:6px;padding:3px;">
          <button class="btn" type="button" onclick="resetBrandingAsset('favicon')">↺ Reset Default Favicon</button>
        </div>
        <input type="file" id="setFaviconFile" accept=".ico,image/x-icon,image/vnd.microsoft.icon,image/png,image/jpeg,image/webp" onchange="previewUploadFile('setFaviconFile','setFaviconPreview')">
      </div>
      <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap;">
        <button class="btn btn-primary" type="button" onclick="saveBrandingSettings()">Save Branding</button>
        <span id="brandingSaveStatus" style="font-size:12px;color:var(--muted);"></span>
      </div>
    </div>

    <div class="card">
      <div class="card-title" style="color:var(--blue);font-size:12px;">ADMIN PASSWORD</div>
      <p style="color:var(--muted);font-size:12px;margin:0 0 14px 0;">Update your Admin Panel sign-in password. Saved persistently in server config across container restarts.</p>
      <div class="form-field">
        <label>Current Password</label>
        <input type="password" id="setCurPw" autocomplete="current-password">
      </div>
      <div class="form-field">
        <label>New Password</label>
        <input type="password" id="setNewPw" autocomplete="new-password">
      </div>
      <div class="form-field">
        <label>Confirm New Password</label>
        <input type="password" id="setConfirmPw" autocomplete="new-password">
      </div>
      <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap;">
        <button class="btn btn-primary" type="button" onclick="changeAdminPassword()">Update Password</button>
        <span id="pwSaveStatus" style="font-size:12px;color:var(--muted);"></span>
      </div>
    </div>
  </div>
</div>

<!-- DEDICATED DEVICES & INGESTION POLICY PAGE (/adminnn/devices) -->
<div class="devices-page" id="page-devices">
  <div class="policy-card">
    <div class="policy-master-row">
      <div>
        <div style="font-size:14px;font-weight:700;color:#fff;">Storage Overview &amp; Bulk Cleanup</div>
        <div style="font-size:12px;color:var(--muted);margin-top:4px;" class="storage-stat">
          Total: <strong id="devTotAll" style="color:#fff;">0 B</strong> ·
          Screenshots: <span id="devTotShots" style="color:var(--blue);">0 B</span> ·
          Thumbnails: <span id="devTotThumbs" style="color:var(--purple);">0 B</span> ·
          Stats Files: <span id="devTotStats" style="color:var(--teal);">0 B</span>
        </div>
      </div>
      <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">
        <span id="clearAllStatus" style="font-size:11.5px;color:var(--muted);"></span>
        <button class="btn btn-danger" onclick="clearAllDevices('stats')">🗑 Clear All Users' Stats</button>
        <button class="btn btn-danger" onclick="clearAllDevices('screenshots')">🗑 Clear All Users' Screenshots</button>
      </div>
    </div>
  </div>

  <div class="policy-card">
    <div class="policy-master-row">
      <div>
        <div style="font-size:14px;font-weight:700;color:#fff;">Data &amp; Screenshot Retention (Global Defaults)</div>
        <div style="font-size:12px;color:var(--muted);margin-top:2px;">Set how many days to keep stats history and screenshots/thumbnails by default. You can also override either value per device below.</div>
      </div>
      <div style="display:flex;align-items:flex-end;gap:12px;flex-wrap:wrap;">
        <div class="shot-field">
          <label>Keep Stats (days)</label>
          <input type="number" id="glbRetStatsDays" min="1" max="3650" value="365">
        </div>
        <div class="shot-field">
          <label>Keep Screenshots (days)</label>
          <input type="number" id="glbRetShotsDays" min="1" max="365" value="7">
        </div>
        <button class="btn btn-primary" onclick="saveGlobalRetention()">Save Default Retention</button>
        <span id="retSaveStatus" style="font-size:11.5px;color:var(--muted);"></span>
      </div>
    </div>
  </div>

  <div class="policy-card">
    <div class="policy-master-row">
      <div>
        <div style="font-size:14px;font-weight:700;color:#fff;">Global Default Ingestion Toggles</div>
        <div id="globalPolicyNote" style="font-size:12px;color:var(--muted);margin-top:2px;">Applies to all devices set to Inherit Global. Turn Accept Data OFF by default to prevent newly added endpoints from uploading until enabled individually.</div>
      </div>
      <div style="display:flex;align-items:center;gap:16px;flex-wrap:wrap;">
        <div class="tog-wrap">
          <span style="font-size:12.5px;font-weight:700;color:var(--teal);">Accept Data (Master)</span>
          <label class="switch"><input type="checkbox" id="glbAcceptData" onchange="saveGlobalPolicy()"><span class="slider"></span></label>
        </div>
        <button class="btn" onclick="resetAllPolicies()">↺ Reset All to Inherit Default</button>
      </div>
    </div>
    <div class="sub-toggles" id="glbSubToggles">
      <div class="tog-wrap">
        <label class="switch"><input type="checkbox" id="glbAcceptTracking" onchange="saveGlobalPolicy()"><span class="slider"></span></label>
        <div>
          <div style="font-size:12.5px;font-weight:600;">Accept Tracking Data</div>
          <div style="font-size:11px;color:var(--muted);">Allow client telemetry metrics (/api/sync)</div>
        </div>
      </div>
      <div class="tog-wrap">
        <label class="switch"><input type="checkbox" id="glbAcceptScreenshots" onchange="saveGlobalPolicy()"><span class="slider"></span></label>
        <div>
          <div style="font-size:12.5px;font-weight:600;">Accept Screenshots</div>
          <div style="font-size:11px;color:var(--muted);">Allow client screenshot capture &amp; zip uploads</div>
        </div>
      </div>
    </div>
  </div>

  <div class="dev-table-wrap">
    <table class="dev-tbl">
      <thead>
        <tr>
          <th>Device / Installer User</th>
          <th>Windows User &amp; Machine</th>
          <th>Last Connected / IP</th>
          <th>Storage Usage</th>
          <th>Retention (Stats · Shots)</th>
          <th>Effective Status</th>
          <th>Mode</th>
          <th>Accept Data</th>
          <th>Sub-Toggles (Tracking · Screenshots)</th>
          <th>Actions</th>
        </tr>
      </thead>
      <tbody id="devicesPolicyTbody"></tbody>
    </table>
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
          <span class="card-title" style="color:var(--teal);margin:0;">SCREENSHOT CAPTURE SETTINGS</span>
          <span id="shotSettingsStatus" style="font-size:11.5px;color:var(--muted);">Applies globally to connected clients on next sync/upload (Retention moved to Devices page)</span>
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

<!-- SCREENSHOT LIGHTBOX MODAL -->
<div class="shot-modal" id="shotModal" onclick="if(event.target===this && !shotWasDragged)closeShotModal()">
  <div class="shot-modal-bar">
    <div id="shotModalCaption" style="font-size:13.5px;font-weight:700;color:#fff;">-</div>
    <div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap;">
      <button class="btn" onclick="zoomShotBy(1/1.25)" title="Zoom out (-)">−</button>
      <span id="shotZoomBadge" style="font-size:11.5px;color:var(--muted);min-width:40px;text-align:center;font-variant-numeric:tabular-nums;">100%</span>
      <button class="btn" onclick="zoomShotBy(1.25)" title="Zoom in (+)">+</button>
      <button class="btn" onclick="resetShotZoom()">Reset</button>
      <button class="btn" onclick="navShot(-1)">‹ Prev</button>
      <button class="btn" onclick="navShot(1)">Next ›</button>
      <button class="btn btn-danger" onclick="deleteModalShot()">Delete</button>
      <button class="btn" onclick="closeShotModal()">Close ✕</button>
    </div>
  </div>
  <div class="shot-modal-stage" id="shotModalStage" onclick="if(event.target===this && !shotWasDragged)closeShotModal()">
    <img id="shotModalImg" class="shot-modal-img" src="" alt="Screenshot preview" draggable="false">
  </div>
</div>

<script>
let currentDeviceId = null;
let currentData = null;
let allDevicesList = [];
let globalPolicy = { acceptData: true, acceptTracking: true, acceptScreenshots: true };
let retentionDefaults = { statsRetentionDays: 365, screenshotRetentionDays: 7 };
let storageTotals = { screenshotsBytes: 0, thumbsBytes: 0, statsBytes: 0, totalBytes: 0 };
let currentPage = window.location.pathname.includes('/settings') ? 'settings' : (window.location.pathname.includes('/devices') ? 'devices' : 'dashboard');
let currentActiveTab = 'mk';
let currentShots = [];
let currentShotIndex = -1;
let pendingLogoDataUrl = null;
let pendingFaviconDataUrl = null;

function switchPage(page) {
  currentPage = page;
  const isDevs = page === 'devices';
  const isSet = page === 'settings';
  const isDash = !isDevs && !isSet;
  document.getElementById('navDashBtn').classList.toggle('active', isDash);
  document.getElementById('navDevsBtn').classList.toggle('active', isDevs);
  document.getElementById('navSettingsBtn').classList.toggle('active', isSet);
  document.getElementById('page-devices').style.display = isDevs ? 'block' : 'none';
  document.getElementById('page-settings').style.display = isSet ? 'block' : 'none';
  document.getElementById('deviceSelect').style.display = isDash ? 'inline-block' : 'none';
  const hasDevices = allDevicesList.length > 0;
  document.getElementById('userBanner').style.display = (isDash && hasDevices) ? 'grid' : 'none';
  document.getElementById('mainWorkspace').style.display = (isDash && hasDevices) ? 'grid' : 'none';
  document.getElementById('emptyState').style.display = (isDash && !hasDevices) ? 'block' : 'none';
  try {
    const targetUrl = isSet ? '/adminnn/settings' : (isDevs ? '/adminnn/devices' : '/adminnn');
    if (window.location.pathname !== targetUrl) history.replaceState(null, '', targetUrl);
  } catch (e) {}
  if (isDevs) renderDevicesTable();
  if (isSet) loadBrandingSettings();
}

function renderGlobalPolicyUi() {
  const m = !!globalPolicy.acceptData;
  document.getElementById('glbAcceptData').checked = m;
  document.getElementById('glbAcceptTracking').checked = !!globalPolicy.acceptTracking;
  document.getElementById('glbAcceptScreenshots').checked = !!globalPolicy.acceptScreenshots;
  document.getElementById('glbAcceptTracking').disabled = !m;
  document.getElementById('glbAcceptScreenshots').disabled = !m;
  document.getElementById('glbSubToggles').classList.toggle('disabled', !m);
}

function renderStorageTotalsUi() {
  document.getElementById('devTotAll').textContent = fmtBytes(storageTotals.totalBytes || 0);
  document.getElementById('devTotShots').textContent = fmtBytes(storageTotals.screenshotsBytes || 0);
  document.getElementById('devTotThumbs').textContent = fmtBytes(storageTotals.thumbsBytes || 0);
  document.getElementById('devTotStats').textContent = fmtBytes(storageTotals.statsBytes || 0);
  const active = document.activeElement;
  if (!active || active.id !== 'glbRetStatsDays') {
    document.getElementById('glbRetStatsDays').value = retentionDefaults.statsRetentionDays ?? 365;
  }
  if (!active || active.id !== 'glbRetShotsDays') {
    document.getElementById('glbRetShotsDays').value = retentionDefaults.screenshotRetentionDays ?? 7;
  }
}

async function saveGlobalPolicy() {
  const payload = {
    acceptData: document.getElementById('glbAcceptData').checked,
    acceptTracking: document.getElementById('glbAcceptTracking').checked,
    acceptScreenshots: document.getElementById('glbAcceptScreenshots').checked
  };
  const res = await fetch('/adminnn/api/settings', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload)
  });
  if (res.ok) {
    const d = await res.json();
    globalPolicy = { acceptData: d.acceptData, acceptTracking: d.acceptTracking, acceptScreenshots: d.acceptScreenshots };
    renderGlobalPolicyUi();
    await loadDevices();
  }
}

async function saveGlobalRetention() {
  const statsDays = Math.max(1, Math.min(3650, parseInt(document.getElementById('glbRetStatsDays').value, 10) || 365));
  const shotsDays = Math.max(1, Math.min(365, parseInt(document.getElementById('glbRetShotsDays').value, 10) || 7));
  const stEl = document.getElementById('retSaveStatus');
  stEl.textContent = 'Saving & pruning...';
  stEl.style.color = 'var(--muted)';
  const res = await fetch('/adminnn/api/settings', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ statsRetentionDays: statsDays, screenshotRetentionDays: shotsDays })
  });
  if (res.ok) {
    const d = await res.json();
    retentionDefaults = { statsRetentionDays: d.statsRetentionDays, screenshotRetentionDays: d.screenshotRetentionDays };
    stEl.style.color = 'var(--teal)';
    stEl.textContent = `✓ Saved (Stats: ${d.statsRetentionDays}d · Shots: ${d.screenshotRetentionDays}d · Pruned ${d.pruned || 0} imgs, ${d.prunedStatsDays || 0} stat days)`;
    await loadDevices();
  } else {
    stEl.style.color = '#f87171';
    stEl.textContent = 'Failed to save retention';
  }
}

function renderDevicesTable() {
  const active = document.activeElement;
  if (active && active.tagName === 'INPUT' && document.getElementById('page-devices').contains(active)) {
    return;
  }
  const tbody = document.getElementById('devicesPolicyTbody');
  if (!allDevicesList.length) {
    tbody.innerHTML = '<tr><td colspan="10" style="color:var(--muted);padding:24px;text-align:center;">No devices registered yet. Devices register automatically on first startup or sync.</td></tr>';
    return;
  }
  const defStats = retentionDefaults.statsRetentionDays ?? 365;
  const defShots = retentionDefaults.screenshotRetentionDays ?? 7;
  tbody.innerHTML = allDevicesList.map((d, idx) => {
    const fullName = [d.first_name, d.last_name].filter(Boolean).join(' ');
    const isCustom = d.policy_mode === 'custom';
    const effData = !!d.effective_accept_data;
    const effTrack = !!d.effective_accept_tracking;
    const effShots = !!d.effective_accept_screenshots;
    let statusBadge = '<span class="badge badge-off">Paused</span>';
    if (effTrack && effShots) statusBadge = '<span class="badge badge-ok">Tracking + Screenshots</span>';
    else if (effTrack) statusBadge = '<span class="badge badge-warn">Tracking Only</span>';
    else if (effShots) statusBadge = '<span class="badge badge-warn">Screenshots Only</span>';

    const st = d.storage || {};
    const sShots = Number(st.screenshotsBytes || 0);
    const sThumbs = Number(st.thumbsBytes || 0);
    const sStats = Number(st.statsBytes || 0);
    const sTot = Number(st.totalBytes || (sShots + sThumbs + sStats));

    const rStats = d.stats_retention_days != null ? d.stats_retention_days : '';
    const rShots = d.screenshot_retention_days != null ? d.screenshot_retention_days : '';
    const hasCustomRet = rStats !== '' || rShots !== '';

    const lastStr = d.last_synced_at ? new Date(d.last_synced_at).toLocaleString() : 'Never';
    const subDisabled = !effData;
    return `<tr>
      <td>
        <div style="font-weight:700;color:#fff;">${esc(d.install_username || '(unnamed)')}${fullName ? ' · ' + esc(fullName) : ''}</div>
        <div style="font-size:10.5px;color:var(--subtle);font-family:monospace;">${esc(d.device_id)}</div>
      </td>
      <td>
        <div style="color:var(--blue);font-weight:600;">${esc(d.windows_username || '-')} @ ${esc(d.machine_name || '-')}</div>
        <div style="font-size:10.5px;color:var(--muted);">${esc(d.windows_version || '-')}</div>
      </td>
      <td>
        <div style="font-size:11.5px;">${esc(lastStr)}</div>
        <div style="font-size:10.5px;color:var(--subtle);">${esc(d.client_ip || '-')} · ${Number(d.screenshot_count||0)} imgs</div>
      </td>
      <td class="storage-stat">
        <div style="font-weight:700;color:#fff;">${fmtBytes(sTot)}</div>
        <div style="font-size:10.5px;color:var(--muted);">Shots: ${fmtBytes(sShots)} · Thumbs: ${fmtBytes(sThumbs)}</div>
        <div style="font-size:10.5px;color:var(--teal);">Stats: ${fmtBytes(sStats)}</div>
      </td>
      <td>
        <div class="ret-mini">
          <input id="retStats_${idx}" type="number" min="1" max="3650" value="${esc(rStats)}" placeholder="${defStats}d (S)" title="Stats retention days (blank = ${defStats}d default)">
          <input id="retShots_${idx}" type="number" min="1" max="365" value="${esc(rShots)}" placeholder="${defShots}d (P)" title="Screenshots retention days (blank = ${defShots}d default)">
          <button class="btn" style="padding:4px 8px;" onclick="saveDeviceRetention('${esc(d.device_id)}', ${idx})">Save</button>
          ${hasCustomRet ? `<button class="btn" style="padding:4px 7px;" title="Reset to global default" onclick="resetDeviceRetention('${esc(d.device_id)}')">↺</button>` : ''}
        </div>
      </td>
      <td>${statusBadge}</td>
      <td>
        <select onchange="onDeviceModeChange('${esc(d.device_id)}', this.value)">
          <option value="inherit" ${!isCustom ? 'selected' : ''}>Inherit Default</option>
          <option value="custom" ${isCustom ? 'selected' : ''}>Custom</option>
        </select>
      </td>
      <td>
        <label class="switch" title="Accept Data from this device">
          <input type="checkbox" ${effData ? 'checked' : ''} onchange="toggleDeviceFlag('${esc(d.device_id)}','data',this.checked)">
          <span class="slider"></span>
        </label>
      </td>
      <td>
        <div class="mini-sub ${subDisabled ? 'disabled' : ''}">
          <div class="tog-wrap">
            <label class="switch"><input type="checkbox" ${effTrack ? 'checked' : ''} ${subDisabled ? 'disabled' : ''} onchange="toggleDeviceFlag('${esc(d.device_id)}','tracking',this.checked)"><span class="slider"></span></label>
            <span style="font-size:11.5px;">Tracking Data</span>
          </div>
          <div class="tog-wrap">
            <label class="switch"><input type="checkbox" ${effShots ? 'checked' : ''} ${subDisabled ? 'disabled' : ''} onchange="toggleDeviceFlag('${esc(d.device_id)}','screenshots',this.checked)"><span class="slider"></span></label>
            <span style="font-size:11.5px;">Screenshots</span>
          </div>
        </div>
      </td>
      <td>
        <div style="display:flex;gap:5px;flex-wrap:wrap;">
          <button class="btn" onclick="openDeviceFromList('${esc(d.device_id)}')">View</button>
          <button class="btn btn-danger" style="padding:5px 8px;" ${sStats===0?'disabled':''} onclick="clearDeviceData('${esc(d.device_id)}','stats')">Clear Stats</button>
          <button class="btn btn-danger" style="padding:5px 8px;" ${(sShots+sThumbs)===0?'disabled':''} onclick="clearDeviceData('${esc(d.device_id)}','screenshots')">Clear Shots</button>
          <button class="btn btn-danger" onclick="deleteDeviceById('${esc(d.device_id)}')" title="Remove user completely">🗑</button>
        </div>
      </td>
    </tr>`;
  }).join('');
}

async function saveDeviceRetention(id, idx) {
  const sEl = document.getElementById('retStats_' + idx);
  const pEl = document.getElementById('retShots_' + idx);
  const sVal = sEl && sEl.value.trim() ? parseInt(sEl.value.trim(), 10) : null;
  const pVal = pEl && pEl.value.trim() ? parseInt(pEl.value.trim(), 10) : null;
  await fetch('/adminnn/api/device/' + encodeURIComponent(id) + '/retention', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ statsRetentionDays: sVal, screenshotRetentionDays: pVal })
  });
  await loadDevices();
}

async function resetDeviceRetention(id) {
  await fetch('/adminnn/api/device/' + encodeURIComponent(id) + '/retention', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ statsRetentionDays: null, screenshotRetentionDays: null })
  });
  await loadDevices();
}

async function clearDeviceData(id, target) {
  const label = target === 'stats' ? 'stats data' : 'screenshots & thumbnails';
  if (!confirm(`Clear all stored ${label} for this device to free storage?`)) return;
  const res = await fetch('/adminnn/api/device/' + encodeURIComponent(id) + '/clear', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ target })
  });
  if (res.ok) {
    const d = await res.json();
    document.getElementById('clearAllStatus').textContent = `✓ Freed ${fmtBytes(d.freedBytes || 0)}`;
  }
  await loadDevices();
}

async function clearAllDevices(target) {
  const label = target === 'stats' ? "ALL users' stats files" : "ALL users' screenshots & thumbnails";
  if (!confirm(`Delete ${label} across every device? This frees storage and cannot be undone.`)) return;
  const stEl = document.getElementById('clearAllStatus');
  stEl.textContent = 'Clearing...';
  const res = await fetch('/adminnn/api/devices/clear', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ target })
  });
  if (res.ok) {
    const d = await res.json();
    stEl.style.color = 'var(--teal)';
    stEl.textContent = `✓ Freed ${fmtBytes(d.freedBytes || 0)}`;
  }
  await loadDevices();
}

async function onDeviceModeChange(id, mode) {
  const dev = allDevicesList.find(x => x.device_id === id);
  const body = mode === 'inherit'
    ? { policyMode: 'inherit', acceptData: true, acceptTracking: true, acceptScreenshots: true }
    : {
        policyMode: 'custom',
        acceptData: dev ? !!dev.effective_accept_data : true,
        acceptTracking: dev ? !!dev.effective_accept_tracking : true,
        acceptScreenshots: dev ? !!dev.effective_accept_screenshots : true
      };
  await fetch('/adminnn/api/device/' + encodeURIComponent(id) + '/policy', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  });
  await loadDevices();
}

async function toggleDeviceFlag(id, kind, checked) {
  const dev = allDevicesList.find(x => x.device_id === id) || {};
  let aData = !!dev.effective_accept_data;
  let aTrack = dev.policy_mode === 'custom' ? !!dev.accept_tracking : !!globalPolicy.acceptTracking;
  let aShots = dev.policy_mode === 'custom' ? !!dev.accept_screenshots : !!globalPolicy.acceptScreenshots;
  if (kind === 'data') aData = checked;
  else if (kind === 'tracking') aTrack = checked;
  else if (kind === 'screenshots') aShots = checked;
  await fetch('/adminnn/api/device/' + encodeURIComponent(id) + '/policy', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ policyMode: 'custom', acceptData: aData, acceptTracking: aTrack, acceptScreenshots: aShots })
  });
  await loadDevices();
}

async function resetAllPolicies() {
  if (!confirm('Reset every device to inherit Global Default toggles?')) return;
  await fetch('/adminnn/api/devices/reset-policy', { method: 'POST' });
  await loadDevices();
}

async function openDeviceFromList(id) {
  currentDeviceId = id;
  document.getElementById('deviceSelect').value = id;
  switchPage('dashboard');
  await loadDeviceDetail(id);
}

async function deleteDeviceById(id) {
  if (!confirm('Remove this user record, stats data, and screenshots from the admin panel?')) return;
  await fetch('/adminnn/api/device/' + encodeURIComponent(id), { method: 'DELETE' });
  if (currentDeviceId === id) currentDeviceId = null;
  await loadDevices();
}

function previewUploadFile(inputId, previewImgId) {
  const inp = document.getElementById(inputId);
  if (!inp || !inp.files || !inp.files[0]) return;
  const reader = new FileReader();
  reader.onload = e => {
    const url = String(e.target.result || '');
    document.getElementById(previewImgId).src = url;
    if (inputId === 'setLogoFile') pendingLogoDataUrl = url;
    if (inputId === 'setFaviconFile') pendingFaviconDataUrl = url;
  };
  reader.readAsDataURL(inp.files[0]);
}

function applyBrandingDom(b) {
  if (!b) return;
  document.getElementById('topBrandName').textContent = b.companyName;
  document.getElementById('topBrandLogo').src = b.logoUrl;
  document.getElementById('setLogoPreview').src = b.logoUrl;
  document.getElementById('setFaviconPreview').src = b.faviconUrl;
  document.getElementById('siteFavicon').href = b.faviconUrl;
  document.title = b.companyName + ' — Admin Dashboard';
  const nameInp = document.getElementById('setCompanyName');
  if (nameInp && document.activeElement !== nameInp) nameInp.value = b.companyName;
}

async function loadBrandingSettings() {
  try {
    const res = await fetch('/adminnn/api/settings/branding');
    if (!res.ok) return;
    const b = await res.json();
    pendingLogoDataUrl = null;
    pendingFaviconDataUrl = null;
    applyBrandingDom(b);
  } catch (e) {}
}

async function saveBrandingSettings() {
  const stEl = document.getElementById('brandingSaveStatus');
  stEl.style.color = 'var(--muted)';
  stEl.textContent = 'Saving branding...';
  const payload = {
    companyName: (document.getElementById('setCompanyName').value || '').trim() || 'nolymbs'
  };
  if (pendingLogoDataUrl) payload.logoDataUrl = pendingLogoDataUrl;
  if (pendingFaviconDataUrl) payload.faviconDataUrl = pendingFaviconDataUrl;
  try {
    const res = await fetch('/adminnn/api/settings/branding', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    const d = await res.json();
    if (!res.ok) {
      stEl.style.color = '#f87171';
      stEl.textContent = d.detail || ('Failed (HTTP ' + res.status + ')');
      return;
    }
    pendingLogoDataUrl = null;
    pendingFaviconDataUrl = null;
    document.getElementById('setLogoFile').value = '';
    document.getElementById('setFaviconFile').value = '';
    applyBrandingDom(d);
    stEl.style.color = 'var(--teal)';
    stEl.textContent = '✓ Branding saved & applied';
  } catch (e) {
    stEl.style.color = '#f87171';
    stEl.textContent = 'Error saving branding';
  }
}

async function resetBrandingAsset(kind) {
  const payload = kind === 'logo' ? { resetLogo: true } : { resetFavicon: true };
  const res = await fetch('/adminnn/api/settings/branding', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload)
  });
  if (res.ok) {
    const d = await res.json();
    if (kind === 'logo') { pendingLogoDataUrl = null; document.getElementById('setLogoFile').value = ''; }
    if (kind === 'favicon') { pendingFaviconDataUrl = null; document.getElementById('setFaviconFile').value = ''; }
    applyBrandingDom(d);
    document.getElementById('brandingSaveStatus').style.color = 'var(--teal)';
    document.getElementById('brandingSaveStatus').textContent = `✓ Reset ${kind} to default`;
  }
}

async function changeAdminPassword() {
  const cur = document.getElementById('setCurPw').value;
  const nw = document.getElementById('setNewPw').value;
  const cf = document.getElementById('setConfirmPw').value;
  const stEl = document.getElementById('pwSaveStatus');
  stEl.style.color = 'var(--muted)';
  stEl.textContent = 'Updating...';
  try {
    const res = await fetch('/adminnn/api/settings/password', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ currentPassword: cur, newPassword: nw, confirmPassword: cf })
    });
    const d = await res.json();
    if (!res.ok) {
      stEl.style.color = '#f87171';
      stEl.textContent = d.detail || ('Failed (HTTP ' + res.status + ')');
      return;
    }
    document.getElementById('setCurPw').value = '';
    document.getElementById('setNewPw').value = '';
    document.getElementById('setConfirmPw').value = '';
    stEl.style.color = 'var(--teal)';
    stEl.textContent = '✓ Password updated persistently';
  } catch (e) {
    stEl.style.color = '#f87171';
    stEl.textContent = 'Error updating password';
  }
}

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
  allDevicesList = devices;
  if (data.globalPolicy) {
    globalPolicy = data.globalPolicy;
    renderGlobalPolicyUi();
  }
  if (data.retentionDefaults) retentionDefaults = data.retentionDefaults;
  if (data.storageTotals) storageTotals = data.storageTotals;
  renderStorageTotalsUi();
  document.getElementById('navDevCount').textContent = devices.length;

  if (devices.length === 0) {
    sel.innerHTML = '<option value="">No users synced</option>';
    switchPage(currentPage);
    return;
  }
  const prev = currentDeviceId;
  sel.innerHTML = devices.map(d => {
    const label = `${d.install_username || '(unnamed)'} — Win: ${d.windows_username || '?'} @ ${d.machine_name || '?'}`;
    return `<option value="${esc(d.device_id)}">${esc(label)}</option>`;
  }).join('');
  currentDeviceId = (prev && devices.some(d => d.device_id === prev)) ? prev : devices[0].device_id;
  sel.value = currentDeviceId;
  switchPage(currentPage);
  if (currentPage === 'dashboard') {
    await loadDeviceDetail(currentDeviceId);
  }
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
  } catch (e) {}
}

async function saveScreenshotSettings() {
  const interval = Math.max(1, Math.min(1440, parseInt(document.getElementById('cfgShotInterval').value, 10) || 5));
  const quality = Math.max(5, Math.min(100, parseInt(document.getElementById('cfgShotQuality').value, 10) || 30));
  const statusEl = document.getElementById('shotSettingsStatus');
  statusEl.textContent = 'Saving...';
  try {
    const res = await fetch('/adminnn/api/settings', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        screenshotIntervalMinutes: interval,
        screenshotQuality: quality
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
    statusEl.style.color = 'var(--teal)';
    statusEl.textContent = `✓ Saved (Every ${saved.screenshotIntervalMinutes}m · ${saved.screenshotQuality}% JPG)`;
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
            <img class="shot-thumb" src="/adminnn/api/screenshot/${s.id}/thumb" loading="lazy" alt="${esc(s.captured_date)} ${esc(s.captured_time)}">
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

let shotZoom = 1;
let shotPanX = 0;
let shotPanY = 0;
let isDraggingShot = false;
let shotDragOriginX = 0;
let shotDragOriginY = 0;
let shotDragRawX = 0;
let shotDragRawY = 0;
let shotWasDragged = false;

function clampShotPan() {
  if (shotZoom <= 1) {
    shotPanX = 0;
    shotPanY = 0;
    return;
  }
  const img = document.getElementById('shotModalImg');
  const stage = document.getElementById('shotModalStage');
  if (!img || !stage) return;
  const maxX = Math.max(80, ((img.clientWidth * shotZoom) - stage.clientWidth * 0.3) / 2);
  const maxY = Math.max(80, ((img.clientHeight * shotZoom) - stage.clientHeight * 0.3) / 2);
  shotPanX = Math.max(-maxX, Math.min(maxX, shotPanX));
  shotPanY = Math.max(-maxY, Math.min(maxY, shotPanY));
}

function applyShotTransform() {
  const img = document.getElementById('shotModalImg');
  const badge = document.getElementById('shotZoomBadge');
  if (!img) return;
  clampShotPan();
  img.style.transform = `translate(${shotPanX.toFixed(1)}px, ${shotPanY.toFixed(1)}px) scale(${shotZoom.toFixed(3)})`;
  img.classList.toggle('zoomed', shotZoom > 1.01);
  img.classList.toggle('dragging', isDraggingShot);
  if (badge) badge.textContent = Math.round(shotZoom * 100) + '%';
}

function resetShotZoom() {
  shotZoom = 1;
  shotPanX = 0;
  shotPanY = 0;
  isDraggingShot = false;
  shotWasDragged = false;
  applyShotTransform();
}

function setShotZoomAtPoint(nextScale, clientX, clientY) {
  const stage = document.getElementById('shotModalStage');
  const oldScale = shotZoom;
  nextScale = Math.max(1, Math.min(8, nextScale));
  if (nextScale < 1.03) {
    resetShotZoom();
    return;
  }
  if (stage && typeof clientX === 'number' && typeof clientY === 'number') {
    const rect = stage.getBoundingClientRect();
    const cx = clientX - (rect.left + rect.width / 2);
    const cy = clientY - (rect.top + rect.height / 2);
    const ratio = nextScale / oldScale;
    shotPanX = cx - (cx - shotPanX) * ratio;
    shotPanY = cy - (cy - shotPanY) * ratio;
  }
  shotZoom = nextScale;
  applyShotTransform();
}

function zoomShotBy(factor) {
  const stage = document.getElementById('shotModalStage');
  if (!stage) return;
  const rect = stage.getBoundingClientRect();
  let nextScale = shotZoom * factor;
  if (factor < 1 && nextScale < 1.05) nextScale = 1;
  setShotZoomAtPoint(nextScale, rect.left + rect.width / 2, rect.top + rect.height / 2);
}

function openShotModal(idx) {
  if (idx < 0 || idx >= currentShots.length) return;
  currentShotIndex = idx;
  const s = currentShots[idx];
  resetShotZoom();
  const img = document.getElementById('shotModalImg');
  img.onload = () => applyShotTransform();
  img.src = '/adminnn/api/screenshot/' + s.id;
  document.getElementById('shotModalCaption').textContent = `${s.captured_date} · ${s.captured_time} (24h) · ${fmtBytes(s.file_size)} · #${idx + 1} of ${currentShots.length}`;
  document.getElementById('shotModal').classList.add('open');
}

function closeShotModal() {
  resetShotZoom();
  document.getElementById('shotModal').classList.remove('open');
  document.getElementById('shotModalImg').src = '';
  currentShotIndex = -1;
}

(function initShotZoomPan() {
  const modal = document.getElementById('shotModal');
  const stage = document.getElementById('shotModalStage');
  const img = document.getElementById('shotModalImg');
  if (!modal || !stage || !img) return;

  window.addEventListener('wheel', e => {
    if (!modal.classList.contains('open')) return;
    let dy = e.deltaY;
    if (e.deltaMode === 1) dy *= 40;
    else if (e.deltaMode === 2) dy *= 400;
    if (!dy) return;
    e.preventDefault();
    e.stopPropagation();
    const step = Math.min(0.4, Math.max(0.08, Math.abs(dy) / 500));
    const factor = dy < 0 ? (1 + step) : (1 / (1 + step));
    let nextScale = shotZoom * factor;
    if (dy > 0 && nextScale < 1.04) nextScale = 1;
    setShotZoomAtPoint(nextScale, e.clientX, e.clientY);
  }, { passive: false, capture: true });

  img.addEventListener('dblclick', e => {
    e.preventDefault();
    if (shotZoom > 1.05) {
      resetShotZoom();
    } else {
      setShotZoomAtPoint(2.5, e.clientX, e.clientY);
    }
  });

  const startDrag = e => {
    if (e.button !== 0 || shotZoom <= 1.01) return;
    e.preventDefault();
    isDraggingShot = true;
    shotWasDragged = false;
    shotDragRawX = e.clientX;
    shotDragRawY = e.clientY;
    shotDragOriginX = e.clientX - shotPanX;
    shotDragOriginY = e.clientY - shotPanY;
    applyShotTransform();
  };
  img.addEventListener('mousedown', startDrag);
  stage.addEventListener('mousedown', e => {
    if (e.target === img || shotZoom <= 1.01) return;
    startDrag(e);
  });

  window.addEventListener('mousemove', e => {
    if (!isDraggingShot) return;
    if (Math.abs(e.clientX - shotDragRawX) > 3 || Math.abs(e.clientY - shotDragRawY) > 3) {
      shotWasDragged = true;
    }
    shotPanX = e.clientX - shotDragOriginX;
    shotPanY = e.clientY - shotDragOriginY;
    applyShotTransform();
  });

  const endDrag = () => {
    if (!isDraggingShot) return;
    isDraggingShot = false;
    applyShotTransform();
    setTimeout(() => { shotWasDragged = false; }, 0);
  };
  window.addEventListener('mouseup', endDrag);
  window.addEventListener('blur', endDrag);
})();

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
  else if (e.key === '+' || e.key === '=') zoomShotBy(1.25);
  else if (e.key === '-' || e.key === '_') zoomShotBy(1 / 1.25);
  else if (e.key === '0') resetShotZoom();
});

loadDevices();
loadScreenshotSettings();
setInterval(() => {
  if (currentPage === 'settings') return;
  if (currentPage === 'devices') {
    loadDevices();
  } else if (currentDeviceId) {
    loadDeviceDetail(currentDeviceId);
    if (currentActiveTab === 'shots' && currentShotIndex < 0) loadScreenshots(false);
  }
}, 15000);
</script>
</body>
</html>
"""
