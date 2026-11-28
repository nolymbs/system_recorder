# System Recorder — Self-Hosted Docker Backend

A lightweight, self-hosted **FastAPI + SQLite** telemetry backend and **Admin Web Dashboard (`/adminnn`)** for System Recorder.

## Features
- **Health Check (`GET /`)**: Returns `"server is healthy"` (`200 OK`) when SQLite & config mounts are operational, or `"server is not healthy"` (`503`) otherwise.
- **SQLite Persistence**: Stores device registrations, installer profiles, Windows usernames, system specs, live metrics, and full historical `DailyHistory` analytics inside a persistent SQLite database (`WAL` mode).
- **Mountable Volumes**:
  - `./data:/app/data` — SQLite database storage (`/app/data/system_recorder.db`)
  - `./config:/app/config` — Persistent config directory & signed session secrets
- **Protected Admin Dashboard (`/adminnn`)**:
  - Username & password configured directly via environment variables in `docker-compose.yaml` (`ADMIN_USERNAME` and `ADMIN_PASSWORD`).
  - Displays full user info up top (Installer Username, First/Last Name, Actual Windows Username, Machine Name, CPU, RAM, GPU, Windows OS Version & Build) and mirrors the exact desktop tabs & live sidebar (`Mouse & Keyboard`, `App Usage`, `Network Traffic`).

## Quick Start with Docker Compose

1. Create a folder for your backend and place `docker-compose.yaml`, `Dockerfile`, `requirements.txt`, and `app.py` inside it (or clone this repo):
   ```bash
   git clone https://github.com/nolymbs/system_recorder.git
   cd system_recorder/backend
   ```

2. Edit `docker-compose.yaml` to set your preferred port, admin credentials, and volume paths:
   ```yaml
   environment:
     - ADMIN_USERNAME=admin
     - ADMIN_PASSWORD=YourStrongPasswordHere
     - DB_PATH=/app/data/system_recorder.db
     - CONFIG_PATH=/app/config
   volumes:
     - ./data:/app/data
     - ./config:/app/config
   ```

3. Build and start the container:
   ```bash
   docker compose up -d --build
   ```

4. Verify server health:
   ```bash
   curl http://localhost:8080/
   # Output: server is healthy
   ```

5. Open the Admin Dashboard in your browser:
   ```
   http://YOUR-SERVER-IP:8080/adminnn
   ```

6. Connect the Windows App:
   - During **Setup.exe**, check **Enable Custom Server Sync** on Step 2 and enter `http://YOUR-SERVER-IP:8080` (or your HTTPS domain).
   - Or open **Settings (⚙) → Sync data to server (⚙)** inside System Recorder at any time.
