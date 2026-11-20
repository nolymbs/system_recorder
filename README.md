# System Recorder (Mouse, Key, Window & Network Monitor)

A powerful, dark-themed Windows productivity application and hardware monitor that tracks your daily and lifetime **keystrokes**, **mouse clicks**, **mouse travel distance**, **system uptime**, **active application usage**, and **network data transfer (download, upload, total)**. It features an interactive wide dashboard, 9-box daily comparative analytics (7 days + MIN + MAX), and a customizable **Taskbar Speed & System Overlay** displaying real-time upload/download speeds, CPU%, and RAM% directly above or docked to your Windows taskbar.

Official Repository: [https://github.com/nolymbs/system_recorder.git](https://github.com/nolymbs/system_recorder.git)

---

## ✨ Key Features

### 1. 📊 Enlarged Multi-Tab Dashboard & Persistent Live Activity Panel
- **Expansive ~1120px Dark UI** organized into clean tabs:
  - 🖱️ **Mouse & Keyboard**: Daily inputs, distance, uptime, and streak analytics.
  - 🪟 **App Usage**: Top foreground application tracker & detailed duration log.
  - 🌐 **Network Traffic**: Daily bandwidth consumption & process network transfer.
  - ⚡ **Taskbar Overlay Settings**: Real-time styling, font, color, and dock controls.
- **Persistent Live Activity Side Panel**:
  - Real-time counters updated instantly as you type and move your mouse.
  - Real-time **Mouse Movement Distance** (meters & kilometers).
  - Current **Active Foreground Program**.
  - Live **Internet Speed** (Upload & Download in B/s, KB/s, MB/s).
  - Live **Hardware Metrics** (CPU% and RAM%).

---

### 2. 🖱️ Mouse Travel Distance Tracking
- Monitors raw cursor displacement ($dx, dy$) across all monitors in real time.
- Converts pixel movement to physical meters and kilometers using standard 96 DPI metrics.
- Provides daily travel distance comparisons and all-time total distance traversed.

---

### 3. 📈 Independent 4-Category Daily Scaling & 9 Rounded Day Cards
- In the **Mouse & Keyboard** tab, bars are scaled independently per category rather than sharing one global ceiling:
  1. **Keyboard Keys**: A-Z keys (`#35caa4`) and Other keys (`#19786a`) share their own key scale (`maxKeys`).
  2. **Mouse Clicks**: Left click (`#38bdf8`) and Right click (`#a855f7`) share their own click scale (`maxClicks`).
  3. **System Uptime**: Daily uptime (`#f59e0b`) scales against a full 24-hour day (86,400 seconds).
  4. **Mouse Travel Distance**: Cursor distance (`#ec4899`) scales to its own maximum distance (`maxDist`).
- **9 Curved Cards**: Displays the last 7 calendar days + **MIN** (lowest recorded day) + **MAX** (highest recorded day), each inside sleek cards with rounded edges (`CornerRadius="8"`).
- **Zero Scroll Wheel Counting**: Scroll wheel movement is excluded from press counts.

---

### 4. 🪟 Active Window Programs Tracker (Application Names, Not Tab Titles)
- Accurately captures the foreground application's executable identity (e.g., `Google Chrome`, `File Explorer`, `VLC media player`, `Discord`, `Visual Studio Code`) instead of transient browser tab titles or document names.
- **Top 5 Active Windows Chart**: Clean horizontal bar chart showing your top 5 most-used programs for the current day.
- **Detailed All-Programs Box**: Scrollable directory displaying every application's usage duration today and all-time.
- **Instant Search Filter**: Quickly filter through tracked programs in real time.

---

### 5. 🌐 Network Data Usage & Bandwidth Tracker
- Tracks cumulative network transfer across all active non-loopback network interfaces:
  - ⬇️ **Download**
  - ⬆️ **Upload**
  - 🔄 **Total Data**
- **9-Card Daily Network Chart**: 3-bar comparative chart (Download `#38bdf8`, Upload `#a855f7`, Total `#35caa4`) across the last 7 days + **MIN** recorded transfer + **MAX** recorded transfer.
- **Per-Process Network I/O Sampling**: Measures per-process I/O deltas to identify which foreground or background applications consume the most download and upload bandwidth.

---

### 6. 🚀 Taskbar Internet Speed & Hardware Monitor Overlay
- Floating/dockable overlay designed to sit on your taskbar (matching `↑: 2.49 KB/s` and `↓: 19.6 KB/s` plus `CPU: X%` and `RAM: Y%`).
- **Full Customization**:
  - **Toggles**: Show or hide CPU, RAM, Upload Speed, and Download Speed individually.
  - **Typography**: Select custom Font Family and adjust Font Size dynamically.
  - **Individual Colors**: Customize Hex color codes for Upload, Download, CPU, and RAM.
  - **Taskbar Docking**: Automatically pin right next to your Windows system notification area (`Shell_TrayWnd`), or freely drag and lock position anywhere on your screens.
  - **Quick Controls**: Double-click the overlay to instantly open the main System Recorder window.

---

### 7. 🛡️ Privacy First & Low Overhead
- Stores **only aggregated counters and elapsed times** — *never* records keystroke contents, typed passwords, or visited URLs.
- High-efficiency Win32 kernel hooks (`GetSystemTimes`, `GlobalMemoryStatusEx`, `GetTickCount64`, `GetProcessIoCounters`) consume negligible CPU (<0.2%) and minimal memory.
- Silent startup support (`--minimized`) starts monitoring immediately on Windows boot without requiring manual opening.

---

## 🚀 How to Install & Run

### 1 Complete Executable (`Setup.exe` / `SystemRecorder.exe`)
The software is provided as **1 complete, self-contained executable** with full assembly metadata and Windows compatibility manifests:

1. Double-click **`Setup.exe`** (or `SystemRecorder.exe`) in the root directory.
2. The modern setup interface will appear with options:
   - [x] Create Desktop shortcut
   - [x] Create Start Menu shortcut
   - [x] Start with Windows on boot (minimized to system tray)
   - [x] Launch System Recorder after installation
3. Click **Install & Start**. The application will:
   - Install cleanly to `%LOCALAPPDATA%\Programs\SystemRecorder`
   - Register automatically in **Windows Installed Programs** (`Settings -> Apps -> Installed apps` and `Control Panel -> Programs and Features`)
   - Create desktop and start menu shortcuts using native Windows Shell COM
   - Start immediately and monitor in real time!

### Portable Mode (No Installation Needed)
If you prefer not to install, click **Run Portably** in the setup window or run `SystemRecorder.exe` directly.

### 🗑️ How to Uninstall
You can uninstall System Recorder at any time through standard Windows methods:
- Go to **Windows Settings > Apps > Installed apps** (or Control Panel), locate **System Recorder**, and click **Uninstall**.
- Or run `SystemRecorder.exe --uninstall`.
- Or run `Uninstall.bat`.

---

## 🛠️ Building from Source

To compile the application and generate the executables:
```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
This script automatically compiles the 64-bit WPF application with full assembly attributes and manifests, creating:
- `Setup.exe` (1-click installer and setup wizard)
- `SystemRecorder.exe` (main application binary)
