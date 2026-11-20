# Mouse and Key Press Counter

A sleek, modern, dark-themed Windows productivity application that tracks your daily and all-time **keystrokes**, **mouse clicks**, and **system uptime** with separate daily bars for **A-Z keys vs. other keys**, **left clicks vs. right clicks**, and **daily uptime**.

![Mouse and Key Press Counter](src/Resources/app.ico)

---

## ✨ Features

- **Daily System Uptime Tracking**:
  - Automatically calculates your PC's active uptime for each day using Windows kernel timers (`GetTickCount64`).
  - Seamlessly tracks uptime even if the computer was booted before opening the app or left on past midnight.
  - Visual **Amber Bar** in the daily chart representing uptime relative to a 24-hour day.
- **2 Input Groups with 4 Bars + 1 Uptime Bar (5 Daily Bars Total)**:
  - ⌨️ **Keyboard Group**:
    - **A-Z Keys** (Bright Cyan `#35caa4`): Letters A through Z.
    - **Other Keys** (Deep Teal `#19786a`): Numbers, Space, Enter, Modifiers, etc.
  - 🖱️ **Mouse Group**:
    - **Left Clicks** (Sky Blue `#38bdf8`): Standard left button clicks.
    - **Right Clicks** (Purple `#a855f7`): Context menu / right button clicks.
  - ⏱️ **Uptime Group**:
    - **Daily Uptime** (Warm Amber `#f59e0b`): Visual percentage of the 24-hour day your PC was on.
- **No Scroll Wheel Moves**:
  - Scroll wheel rotations are not counted, keeping metrics focused on deliberate clicks and keystrokes.
- **Interactive Daily Tooltips**:
  Hovering over any day column displays a full detailed breakdown:
  ```text
  Wednesday, 14 November
  ─────────────────────────
  Keyboard: 5,412
    • A-Z Keys:    3,850
    • Other Keys:  1,562
  ─────────────────────────
  Mouse:    1,268
    • Left Click:  1,020
    • Right Click:   248
  ─────────────────────────
  System Uptime:   8h 24m
  ─────────────────────────
  Total Presses:   6,680
  ```
- **Privacy First (Zero Logging)**:
  - Stores **only aggregate numbers and statistics** — *never* records text, typed characters, passwords, or mouse coordinates.
  - 100% offline; zero telemetry or network calls.
- **Visual Analytics**:
  - **Today's Total & Comparisons**: Dynamic calculation (e.g., *presses today · 24% above your usual*).
  - **Streak Tracker**: Tracks consecutive active days (*X days in a row*).
  - **Today Breakdown**: Live counts for A-Z keys, other keys, left clicks, right clicks, system uptime today, and personal best day.
  - **All-Time Section**: Proportional 4-segment ratio progress bar and total lifetime uptime.
- **Settings Overlay**:
  - Live overview of all-time keys, clicks, and total uptime.
  - **Restart the key count** (resets all keyboard keys with confirmation).
  - **Restart the click count** (resets all mouse clicks with confirmation).
  - **Start with Windows**: Starts silently in the tray on boot and records immediately.
  - **Clean Exit**: Flushes stats, unhooks listeners, and closes cleanly.
- **System Tray Integration**:
  - Minimizes to the Windows System Tray notification area.
  - Hover tooltip displays live today counts and uptime.
  - Single-click or double-click to restore.

---

## 🚀 How to Install

### Option 1: Standalone Installer (`Setup.exe`)
1. Double-click **`Setup.exe`** in the root directory.
2. Select your desired options:
   - [x] Create Desktop shortcut
   - [x] Create Start Menu shortcut
   - [x] Start with Windows on startup
   - [x] Launch application after install
3. Click **Install**. Everything will be installed to `%LOCALAPPDATA%\Programs\MouseAndKeyCounter` and start immediately!

### Option 2: One-Click Script (`Install.bat`)
Double-click **`Install.bat`**. It will automatically launch the installer.

### Option 3: Portable (No Installation)
Run the standalone portable binary directly:
`bin\Release\MouseAndKeyCounter.exe`

---

## 🗑️ How to Uninstall

- Run **`Uninstall.bat`** from the project directory, or from `%LOCALAPPDATA%\Programs\MouseAndKeyCounter\Uninstall.bat`.
- It will cleanly terminate the app, remove shortcuts, and clear the Windows startup registry key.

---

## 🛠️ Building from Source

To build from source on any modern Windows machine:
```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
This builds both `bin\Release\MouseAndKeyCounter.exe` and the self-contained single-file `Setup.exe`.
