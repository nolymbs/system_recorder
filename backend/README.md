# System Recorder — Self-Hosted Docker Backend

A lightweight, self-hosted **FastAPI + SQLite** telemetry backend and **Admin Web Dashboard (`/adminnn`)** for System Recorder, pre-built and published automatically on **GitHub Container Registry (GHCR)**: `ghcr.io/nolymbs/system_recorder:latest`.

## Features
- **Health Check (`GET /`)**: Returns `"server is healthy"` (`200 OK`) when SQLite & config mounts are operational, or `"server is not healthy"` (`503`) otherwise.
- **SQLite Persistence**: Stores device registrations, installer profiles, Windows usernames, system specs, live metrics, and full historical `DailyHistory` analytics inside a persistent SQLite database (`WAL` mode).
- **Mountable Volumes**:
  - `/Docker/systemrecorder/data:/app/data` — SQLite database storage (`/app/data/system_recorder.db`)
  - `/Docker/systemrecorder/config:/app/config` — Persistent config directory & signed session secrets
- **Protected Admin Dashboard (`/adminnn`)**:
  - Username & password configured directly via environment variables in `docker-compose.yaml` (`ADMIN_USERNAME` and `ADMIN_PASSWORD`).
  - Displays full user info up top (Installer Username, First/Last Name, Actual Windows Username, Machine Name, CPU, RAM, GPU, Windows OS Version & Build) and mirrors the exact desktop tabs & live sidebar (`Mouse & Keyboard`, `App Usage`, `Network Traffic`).

## Quick Start with Docker Compose (GHCR Image)

1. Save `docker-compose.yaml` on your server (or clone this repo):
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
         - ADMIN_PASSWORD=YourStrongPasswordHere
         - DB_PATH=/app/data/system_recorder.db
         - CONFIG_PATH=/app/config
         - PORT=8033
       volumes:
         - /Docker/systemrecorder/data:/app/data
         - /Docker/systemrecorder/config:/app/config
   ```

2. Pull and start the container:
   ```bash
   docker compose pull
   docker compose up -d
   ```
   *(Note: If the GHCR package visibility is still set to Private on GitHub, either change Package Visibility to Public in your GitHub Packages settings or run `docker login ghcr.io` first.)*

3. Verify server health:
   ```bash
   curl http://localhost:8033/
   # Output: server is healthy
   ```

4. Open the Admin Dashboard in your browser:
   ```
   http://YOUR-SERVER-IP:8033/adminnn
   ```

5. Connect the Windows App:
   - During **Setup.exe**, check **Enable Custom Server Sync** on Step 2 and enter `http://YOUR-SERVER-IP:8033` (or your HTTPS domain).
   - Or open **Settings (⚙) → Sync data to server (⚙)** inside System Recorder at any time.
