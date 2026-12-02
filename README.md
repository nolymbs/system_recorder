# System Recorder (Mouse, Key, Window & Network Monitor)

A powerful, dark-themed Windows productivity application and hardware monitor that tracks your daily and lifetime **keystrokes**, **mouse clicks**, **mouse travel distance**, **system uptime**, **active application usage**, and **network data transfer (download, upload, total)**. It features an interactive wide dashboard, 9-box daily comparative analytics (7 days + MIN + MAX), a customizable **2-Column Stacked Native Taskbar Monitor** (Upload/Download & CPU/RAM with zero jitter), and built-in **Data Backup & Restore (Export/Import)**.

Official Repository: [https://github.com/nolymbs/system_recorder.git](https://github.com/nolymbs/system_recorder.git)

---

## 📥 Direct Downloads for Windows (64-bit)

Download directly from the repository:

| Package | Format | Direct Download Link | Description |
|---|---|---|---|
| **Single Installer** | `.exe` | [**Download Setup.exe**](https://github.com/nolymbs/system_recorder/raw/main/setup/Setup.exe) | Single standalone installer that installs to `Program Files` with desktop and Start menu shortcuts. |
| **Portable ZIP Archive** | `.zip` | [**Download SystemRecorder.zip**](https://github.com/nolymbs/system_recorder/raw/main/setup/SystemRecorder.zip) | Portable standalone package containing `Setup.exe`, `SystemRecorder.exe`, and documentation. |

---

## ✨ Key Features

### 1. 📊 Enlarged Multi-Tab Dashboard & Persistent Live Activity Panel
- **Expansive ~1120px Dark UI** organized into clean tabs:
  - 🖱️ **Mouse & Keyboard**: Daily inputs, distance (always in meters with 1 decimal place), uptime, and streak analytics.
  - 🪟 **App Usage**: Top 10 foreground application tracker & detailed duration log.
  - 🌐 **Network Traffic**: 4 summary cards (Today, This Month, This Year, Total) & process network transfer.
  - ⚡ **Taskbar Overlay Settings**: Real-time styling, interactive color wheel picker dialog, and native taskbar docking.
- **Persistent Live Activity Side Panel**:
  - Real-time counters updated instantly as you type and move your mouse.
  - Real-time **Mouse Movement Distance** formatted to 1 decimal in meters (`{0:N1} m`, never converting to km).
  - Current **Active Foreground Program**.
  - Live **Internet Speed** (Upload & Download in B/s, KB/s, MB/s).
  - Live **Hardware Metrics** (CPU% and RAM%).

---

### 2. ⚡ 2-Column Stacked Native Taskbar Monitor (Zero Jitter)
- Sits seamlessly directly inside your Windows taskbar right beside the notification tray area:
  - **Column 1 (Hardware)**: CPU on top, RAM on bottom.
  - **Column 2 (Network)**: Upload speed on top, Download speed on bottom.
- **Zero Jitter / Constant Width**: Components have fixed widths and right-aligned speed readouts, ensuring the monitor occupies a dedicated, stable space that never shifts or shakes as speed varies between `0 B/s` and `999 KB/s`.
- **Space Reservation**: Automatically bounds the taskbar button area (`MSTaskSwWClass`) so task buttons never slide over or under the monitor.
- **Interactive Color Wheel**: Includes visual color chips and a full Windows 2D Color Spectrum picker dialog (`System.Windows.Forms.ColorDialog`) for CPU, RAM, Upload, and Download colors.

---

### 3. 💾 Data Storage in Documents & Export / Import Backup
- **Automatic Storage**: All recorded data is stored in your personal `Documents\System Recorder\stats.json` folder.
- **Seamless Migration**: Automatically detects and migrates legacy data from `%AppData%` so no history is lost.
- **Export Data Backup**: Click **Export Backup** in Settings to save a timestamped JSON backup file (`SystemRecorder_Backup_YYYYMMDD.json`) to any drive or USB.
- **Import / Restore Data**: When switching or reinstalling Windows, click **Import Backup** to instantly restore all past days, keystrokes, clicks, distance, and network usage!
- **Quick Access**: Click **Open Data Folder in Documents** to view the raw storage file directly in File Explorer.

---

### 4. 🖱️ Mouse Travel Distance Tracking
- Monitors raw cursor displacement ($dx, dy$) across all monitors in real time.
- Converts pixel movement to physical meters using standard 96 DPI metrics.
- Formatted with 1 decimal place in meters (`1,250.4 m`, never converting to kilometers).

---

### 5. 📈 Independent 4-Category Daily Scaling & 9 Rounded Day Cards
- In the **Mouse & Keyboard** tab, bars are scaled independently per category rather than sharing one global ceiling:
  1. **Keyboard Keys**: A-Z keys (`#35caa4`) and Other keys (`#19786a`) share their own key scale (`maxKeys`).
  2. **Mouse Clicks**: Left click (`#38bdf8`) and Right click (`#a855f7`) share their own click scale (`maxClicks`).
  3. **System Uptime**: Daily uptime (`#f59e0b`) scales against a full 24-hour day (86,400 seconds).
  4. **Mouse Travel Distance**: Cursor distance (`#ec4899`) scales to its own maximum distance (`maxDist`).
- **9 Curved Cards**: Displays the last 7 calendar days + **MIN** (lowest recorded day) + **MAX** (highest recorded day), each inside sleek cards with rounded edges (`CornerRadius="8"`).

---

### 6. 🪟 Top 10 Active Window Programs Tracker
- Accurately captures the foreground application's executable identity (e.g., `Google Chrome`, `File Explorer`, `VLC media player`, `Discord`, `Visual Studio Code`) instead of transient browser tab titles or document names.
- **Top 10 Active Windows Chart**: Clean horizontal bar chart showing your top 10 most-used programs for the current day with 10 distinct vibrant colors.
- **Detailed All-Programs Box**: Scrollable directory displaying every application's usage duration today and all-time with live instant search filtering.

---

### 7. 🌐 True Internet Data Transfer (Excludes Local Disk I/O)
- Tracks cumulative Internet data transfer across active Internet network interfaces (excluding local disk read/write, loopback, and virtual VMware/WSL adapters):
  - ⬇️ **Download**
  - ⬆️ **Upload**
  - 🔄 **Total Data**
- **4 Dedicated Summary Cards**: Real-time traffic cards for **Today**, **This Month**, **This Year**, and **All-Time Total**.
- **9-Card Daily Network Chart**: 3-bar comparative chart across the last 7 days + **MIN** + **MAX**.
- **Per-Process Internet Traffic Attribution**: Uses Win32 IP Helper APIs to identify active communicating Internet sockets (TCP/UDP) and attribute network bandwidth exclusively to active communicating processes — local file copies, VLC playing local media, and SSD benchmarks are never counted as network data!

---

### 8. 🔒 Encrypted Backups, Privacy First & Dual Server Sync
- Stores **only aggregated counters and elapsed times** — *never* records keystroke contents, typed passwords, or visited URLs.
- **Encrypted Export / Import**: Backup archives (`*.srbackup`) are encrypted with AES-256-CBC + HMAC-SHA256 and encoded as Base64 so users cannot view or tamper with backup files in plain text.
- High-efficiency Win32 kernel hooks and APIs (`GetSystemTimes`, `GlobalMemoryStatusEx`, `GetTickCount64`, `GetExtendedTcpTable`) consume negligible CPU (<0.2%) and minimal memory.
- Silent startup support (`--minimized`) starts monitoring immediately on Windows boot without requiring manual opening.
- **Multi-Endpoint Sync**: Connects to the built-in default endpoint (`systemrecorder.nolymbs.com`) and optionally syncs simultaneously to a second self-hosted server configured during Setup or via **Settings → Sync data to server (⚙)**.

---

## 🐳 Self-Hosted Docker Backend

You can deploy your own private System Recorder backend using **Docker Compose** and **SQLite** in minutes:

### 1. Clone or Download the `backend/` Folder
```bash
git clone https://github.com/nolymbs/system_recorder.git
cd system_recorder/backend
```

### 2. Configure `docker-compose.yaml` (Prebuilt GHCR Image)
Save [backend/docker-compose.yaml](backend/docker-compose.yaml), update `ADMIN_USERNAME` / `ADMIN_PASSWORD`, and use the mountable paths (`/Docker/systemrecorder/data` for SQLite DB & screenshots and `/Docker/systemrecorder/config` for runtime config):
```yaml
services:
  system-recorder-backend:
    image: ghcr.io/nolymbs/system_recorder:latest
    container_name: system-recorder-backend
    restart: unless-stopped
    ports:
      - "8033:8033"
    environment:
      - ADMIN_USERNAME=admin
      - ADMIN_PASSWORD=changeme123
      - UPLOAD_ENCRYPTION_PASSWORD=SystemRecorderTransitKey2026
      - DEFAULT_ACCEPT_DATA=true
      - REQUIRE_TRANSIT_ENCRYPTION=false
      - DB_PATH=/app/data/system_recorder.db
      - CONFIG_PATH=/app/config
      - SCREENSHOTS_DIR=/app/data/screenshots
      - PORT=8033
    volumes:
      - /Docker/systemrecorder/data:/app/data
      - /Docker/systemrecorder/config:/app/config
    healthcheck:
      test: ["CMD-SHELL", "python -c \"import os, urllib.request; port = os.environ.get('PORT', '8033'); r = urllib.request.urlopen(f'http://127.0.0.1:{port}/api/health'); assert r.status == 200\""]
      interval: 30s
      timeout: 10s
      retries: 3
      start_period: 15s
```

### 3. Pull & Start the Backend Server
```bash
docker compose pull
docker compose up -d
```

### 4. Verify Health & Open Admin Panel
- **Health Check URL (`GET /`)**: Returns `server is healthy` when SQLite and config storage are operational (`server is not healthy` on error).
- **Admin Dashboard URL**: Open `http://YOUR-SERVER-IP:8033/adminnn` and log in using `ADMIN_USERNAME` and `ADMIN_PASSWORD` from `docker-compose.yaml`.
  - Inspect all connected machines with top User Profile & Hardware specs (Installer Username, Full Name, Actual Windows Username, OS Build, CPU, RAM, GPU) alongside the exact **Mouse & Keyboard**, **App Usage**, **Network Traffic**, and **Live Monitor** views.

### 5. Connect the Windows App
1. In the **Setup Wizard (`Setup.exe`)**, complete Step 1 (**User Name**, **First Name**, **Last Name**).
2. On Step 2, check **Enable Custom Server Sync** and enter your server URL (e.g. `http://YOUR-SERVER-IP:8033` or `https://stats.yourdomain.com`).
3. Or configure/test it anytime via **Settings (⚙) → Sync data to server (⚙)** inside the running app. System Recorder will sync concurrently to both `systemrecorder.nolymbs.com` and your custom backend.

---

## 🚀 How to Install & Run

### 1 Complete Executable (`Setup.exe` / `SystemRecorder.exe`)
The software is provided as **1 complete, self-contained executable** with full assembly metadata and Windows compatibility manifests:

1. Double-click **`Setup.exe`** (or `SystemRecorder.exe`) in the root directory or `setup/Setup.exe`.
2. The modern setup interface will appear with options:
   - [x] Create Desktop shortcut
   - [x] Create Start Menu shortcut
   - [x] Start with Windows on boot (minimized to system tray)
   - [x] Launch System Recorder after installation
3. Click **Install & Start**. The application will:
   - Install cleanly to `C:\Program Files\SystemRecorder`
   - Register automatically in **Windows Installed Programs** (`Settings -> Apps -> Installed apps` and `Control Panel -> Programs and Features`)
   - Create desktop and start menu shortcuts using native Windows Shell COM
   - Start immediately and monitor in real time!

### Portable Mode (No Installation Needed)
If you prefer not to install, download **`SystemRecorder.zip`**, extract it, and run `SystemRecorder.exe` directly.

### 🗑️ How to Uninstall
You can uninstall System Recorder at any time through standard Windows methods:
- Go to **Windows Settings > Apps > Installed apps** (or Control Panel), locate **System Recorder**, and click **Uninstall**.
- Or run `SystemRecorder.exe --uninstall`.
- Or run `Uninstall.bat`.

---

## 🛠️ Building from Source

To compile the application and generate the packages:
```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
This script automatically compiles the 64-bit application and creates:
- `setup/Setup.exe` (1-click installer and setup wizard)
- `setup/SystemRecorder.zip` (portable archive with direct download packaging)
- Root copies of both for convenient direct access
