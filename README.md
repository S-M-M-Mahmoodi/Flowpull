# Flowpull

> **Author & Software Architect:** S.M.M.MAHMOODI  
> **Copyright:** &copy; 2026 S.M.M.MAHMOODI  
> **License:** MIT License  
> **Version:** `1.0.1`

[![Version](https://img.shields.io/badge/version-1.0.1-blue.svg)](https://github.com/S-M-M-Mahmoodi/Flowpull/releases/tag/v1.0.1)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4.svg)](https://github.com/S-M-M-Mahmoodi/Flowpull)
[![.NET](https://img.shields.io/badge/.NET-10%20LTS%20(WPF)-512BD4.svg)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
[![Tests](https://img.shields.io/badge/tests-87%20C%23%20%7C%209%20extension%20passed-brightgreen.svg)](https://github.com/S-M-M-Mahmoodi/Flowpull)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

A lightweight, local-first, zero-telemetry native Windows download manager and accelerator built **clean-room** on **C# / WPF / .NET 10 (LTS)** with a **TypeScript Chromium Manifest V3** extension.

Flowpull follows the same engineering principles as **Ratewall**: crisp native desktop performance, low idle footprint, **no Electron, no WebView2, no accounts, no telemetry, no admin rights required (`asInvoker`), and no background cloud calls**.

> **Network Usage Note:** During normal operation Flowpull only connects to the URLs you explicitly choose to download (directly or via your configured proxy). The only optional background request is **Check for Updates on Startup** (enabled by default, toggleable in **Settings → Updates**), which checks the official `api.github.com/repos/S-M-M-Mahmoodi/Flowpull/releases/latest` endpoint over HTTPS with SHA-256 verification.

---

## Download

Pre-built binaries and installers are built for **Windows 10 / 11 (x64)** (see the [Releases page](https://github.com/S-M-M-Mahmoodi/Flowpull/releases)):

| Package | Approx. Size | .NET 10 Required? | Notes |
| :--- | :---: | :---: | :--- |
| **`Flowpull-v1.0.1-win-x64-standalone-setup.exe`** *(Recommended)* | ~52.4 MB | **No** (bundles .NET 10 runtime) | Per-user Inno Setup installer (`%LocalAppData%\Programs\Flowpull`), zero UAC prompt, offline-ready |
| **`Flowpull-v1.0.1-win-x64-setup.exe`** | ~3.4 MB | **Yes** ([.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)) | Lightweight per-user installer; preserves database across upgrades |
| **`Flowpull-v1.0.1-win-x64-standalone-portable.zip`** | ~100.2 MB | **No** (bundles .NET 10 runtime) | Portable self-contained single-file `Flowpull.exe` and `Flowpull.NativeHost.exe` |
| **`Flowpull-v1.0.1-win-x64-portable.zip`** | ~2.1 MB | **Yes** ([.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)) | Lightweight portable archive |

> **Per-User & Data Safety Note:** Flowpull installs into `%LocalAppData%\Programs\Flowpull` without Administrator privileges and stores its SQLite database separately at `%LocalAppData%\Flowpull\flowpull.db`. Reinstalling or upgrading in place preserves all downloads, checkpoints, queues, proxy rules, and settings.
>
> **Code Signing & SmartScreen Notice:** `Flowpull.exe` is currently **unsigned** (`NotSigned`), so Windows SmartScreen may display a standard *"Windows protected your PC"* prompt on first run.

---

## Screenshots

### Main Window — Midnight Sapphire (Default)
3-zone native workspace with the Ratewall-style live telemetry ribbon, spacious download rows with `HTTP`/`SOCKS5` proxy badges, and the collapsible right-side Inspector featuring a 60-second speed chart and **8-stop spectrum Segment Map**.

![Flowpull Main Window - Midnight Sapphire](docs/screenshots/main-window.png)

### Main Window — Light Theme
Full native light palette with live theme switching from the sidebar footer.

![Flowpull Main Window - Light Theme](docs/screenshots/main-window-light.png)

### Main Window — Abyssal Teal Theme
Alternative built-in dark theme (also supports `dark`, `arctic`, `sapphire`, `abyssal`, and `light` via `--theme`).

![Flowpull Main Window - Abyssal Teal](docs/screenshots/main-window-abyssal.png)

---

## Core Features

- **3-Zone Signature Desktop UI**: Left navigation rail (`All Downloads`, `Active`, `Queued`, `Completed`, `Paused`, `Errors`, Categories, Queues, IPC status badge), center telemetry ribbon (`THROUGHPUT`, `ACTIVITY`, clickable `SPEED CAP`, `STORAGE`) with virtualized download table, and collapsible right-side **Inspector Drawer** (hero progress, 60s speed graph, 8-stop spectrum `SEGMENT MAP`, worker rows `01`–`08`, transfer metadata).
- **Browser Capture Popup & Context Menu**: Clicking a download link in Chromium opens **`Add New Download`** prefilled with URL, filename, auto-matched category/directory, and all captured cookies/headers — starting only when you click **Download Now** (toggleable in **Settings → General**). You can also right-click any link, image, video, or audio item and choose **Download with Flowpull**.
- **Floating Per-Download Progress Window**: Optional floating progress window per active transfer with live speed, ETA, remaining/downloaded bytes, spectrum file map, individual segment progress bars, checksum badge, non-blocking warnings, pause/resume/cancel, and completion actions.
- **Refresh Download Link**: When a signed or temporary link expires (HTTP `403`/`410`), supply a fresh URL and resume seamlessly from your existing `.flowpart` progress without losing downloaded bytes.
- **Checksum Integrity Verification (SHA-256 / MD5)**: Attach an optional SHA-256 or MD5 hash when adding a download (or from the Inspector drawer) to verify downloaded files automatically upon completion or on demand.
- **Site Logins (HTTP Basic / Digest Auth)**: Automatic login prompt on `401`/`403` authentication challenges and a **Site Logins Manager** storing passwords encrypted with Windows DPAPI (`CurrentUser`).
- **Drag & Drop Link Import**: Drop a single link onto the main window to open **Add New Download**, or drop multiple links / `.url` shortcuts to populate **Batch Import**.
- **Queues & Time Scheduler**: Multiple queues with independent concurrency limits, start/stop time windows (including overnight spans), active day masks, and stop actions (`Pause` or `Let active finish`).
- **Batch & Pattern Import**: Import URL lists from `.txt` files or expand inline numeric/alpha ranges (`https://example.com/file[01-10].rar`) and wildcard patterns (`file_*.rar`) with zero-padding, step, and live preview.
- **Clipboard Monitor**: Event-driven `WM_CLIPBOARDUPDATE` listener with configurable watched extensions and a non-intrusive top banner (`Download` / `Options` / `Dismiss`).
- **Domain Auto-Proxy Rules**: Match exact hosts or wildcards (`*.example.com`) with priority ordering to automatically assign `Direct`, `System`, `HTTP`, or `SOCKS5` (with optional auth), plus manual per-download override and live rule tester.
- **GitHub Releases Auto-Updater**: Checks `S-M-M-Mahmoodi/Flowpull` over HTTPS on startup (toggleable in **Settings → Updates**), detects `Standalone` vs. `Framework-Dependent` and **Installer** vs. **Portable ZIP**, verifies **SHA-256**, protects `*.db` / `*.flowpart` files, and supports silent Inno Setup upgrade or staged ZIP replacement with `_backup_updates` rollback.
- **System Tray & Single Instance**: Single-instance mutex (`Local\Flowpull.SingleInstance.v1`), tray icon quick actions (`Show`, `Add Download`, `Pause All`, `Resume All`, `Exit`), optional close-to-tray, and HKCU Windows startup (`--minimized`).

---

## Solution Layout

| Project / Directory | Description |
| :--- | :--- |
| `src/Flowpull.Engine` | Pure async HTTP download engine (zero UI, zero DB) |
| `src/Flowpull.Core` | SQLite WAL store, download orchestrator, queues, scheduler, proxy rules, clipboard/batch parsers, Named Pipe IPC, GitHub Releases updater |
| `src/Flowpull.NativeHost` | Lightweight Chromium Native Messaging host (stdio JSON ↔ current-user Named Pipe, auto-launch) |
| `src/Flowpull.App` | Native WPF desktop app (.NET 10, 3-zone Midnight Sapphire UI + floating progress & capture dialogs) |
| `extension/` | Single TypeScript MV3 build targeting Chrome, Edge, Brave, and Vivaldi |
| `installer/` | Per-user Inno Setup 6 script (`Flowpull.iss`, LZMA2/max, HKCU startup cleanup) |
| `tests/Flowpull.TestServer` | Local HTTP/1.1 fault-injection server + local HTTP proxy + RFC 1928/1929 SOCKS5 proxy |
| `tests/Flowpull.Tests` | xUnit unit, integration, NativeHost E2E, updater security, and full-stack stress tests with SHA-256 verification |
| `scripts/` | `register-native-host.ps1` (HKCU browser registration) & `publish-win-x64.ps1` (ZIPs + Setup installers) |

---

## Key Safety & Engineering Guarantees

- **Single-GET Probe & Dynamic Work Stealing**: Probes with a single `GET` carrying `Range: bytes=0-` (no redundant `HEAD`). Worker #0 streams directly from the probe response; idle workers steal the largest remaining range at a 4 KiB-aligned midpoint above `MinSplitSizeBytes` using reservation-guarded atomic boundaries and positioned `RandomAccess.WriteAsync` writes into a single `.flowpart` file.
- **Anti-Corruption Validation**: Rejects mismatched `ETag`/`Last-Modified` validators, invalid/overlapping `Content-Range`, unexpected `Content-Type` switches to `text/html`/`text/plain`, and disguised short error bodies (e.g. `"too many connections"` returned as `200`/`206` at offset `0`) **before** writing bytes to disk.
- **Adaptive Connection Scaling**: Starts conservatively (default `4` connections) and scales upward toward the configured max only while aggregate throughput improves. Automatically scales down with jittered exponential backoff on HTTP `429`/`503` and reconnects stalled `0 B/s` workers via a per-read stall watchdog.
- **Crash-Safe SQLite WAL Persistence & DPAPI**: Persists jobs, exact segment checkpoints, queues, schedules, categories, proxy rules, site logins, checksums, and settings using `Microsoft.Data.Sqlite` with per-connection `synchronous=NORMAL` / `foreign_keys=ON` / `busy_timeout=5000`, `PRAGMA user_version` schema migrations (`v3`), and Windows DPAPI (`CurrentUser`) encryption for stored proxy passwords, site login passwords, and browser headers/cookies. Recovers interrupted jobs cleanly after crashes or sleep/resume (`AutoResumeInterruptedOnStartup`, respecting queue schedules).
- **Monotonic Token-Bucket Rate Limiting**: Enforces live **global** and **per-download** bandwidth caps across all active workers without stalling unrelated tasks.
- **Accurate Browser Cookie Handling (MV3)**: Enforces RFC 6265bis schemeful same-site checks, `__Host-` / `__Secure-` invariants, and `SameSite=Strict` scoping so authenticated same-origin downloads (e.g. Nextcloud WebDAV) keep strict cookies without leaking them on cross-site requests.
- **Hardened Auto-Updater**: Allows only HTTPS downloads from official `github.com/S-M-M-Mahmoodi/Flowpull` and GitHub release CDNs (re-validated after redirects), blocks loopback/private/raw IP hosts, verifies SHA-256 digests when present, rejects Zip Slip traversal and unexpected file extensions, and rolls back automatically on error.

---

## Prerequisites

- **Windows 10 / 11 (x64)**
- **For Framework-Dependent build:** `.NET 10 Windows Desktop Runtime (x64)`
- **For Standalone builds:** No runtime required
- **For building from source:** `.NET 10 SDK` (configured via `global.json`), `Node.js / npm` (for `extension/`), and optionally **Inno Setup 6** (`JRSoftware.InnoSetup`) for building `Setup.exe`

---

## Build, Test & Publish

### .NET 10 Solution
```powershell
# Build (warnings treated as errors)
dotnet build Flowpull.sln -c Release

# Run full unit, integration, NativeHost E2E, updater, and stress tests (87/87)
dotnet test Flowpull.sln -c Release --no-build
```

### Chromium MV3 Extension
```powershell
cd extension
npm install
npm run build
npm test   # 9/9 cookie & filter tests
```

### Packaging (`win-x64`)
```powershell
# Build extension, publish both builds, create ZIPs & SHA256SUMS.txt
powershell -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Version "1.0.1" -CreateZip

# Also build both Inno Setup 6 installers (Standalone + Framework-Dependent)
powershell -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Version "1.0.1" -CreateZip -CreateInstaller
```

---

## Chromium Extension Setup (Chrome / Edge / Brave / Vivaldi)

1. Open `chrome://extensions` (or `edge://extensions`, `brave://extensions`, `vivaldi://extensions`).
2. Enable **Developer mode** and click **Load unpacked**.
3. Select the `extension/` folder:
   - Installed via Setup: `%LocalAppData%\Programs\Flowpull\extension`
   - Portable / source checkout: `extension/` (must contain `manifest.json` and built `dist/`)
4. Copy the generated 32-character **Extension ID** (without angle brackets `<` `>`).
5. Register the Native Messaging host for the current user (no Administrator privileges required):
   ```powershell
   powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\Flowpull\register-native-host.ps1" -ExtensionId "YOUR_32_CHAR_ID"
   ```
   *(When running from a source checkout, run `.\scripts\register-native-host.ps1` instead.)*
6. Click the Flowpull extension icon — the popup should show **Connected**.

To remove the HKCU registry entries and manifest later:
```powershell
powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\Flowpull\register-native-host.ps1" -Unregister
```

---

## Keyboard Shortcuts

| Shortcut | Action | Description |
| :--- | :--- | :--- |
| <kbd>Ctrl</kbd> + <kbd>N</kbd> | **New Download** | Open the `Add New Download` dialog |
| <kbd>Ctrl</kbd> + <kbd>K</kbd> | **Focus Search** | Jump to and select the search filter box |
| <kbd>Enter</kbd> | **Download Now** | Confirm and start inside `Add New Download` |
| <kbd>Esc</kbd> | **Cancel / Close** | Dismiss capture popups and dialogs cleanly |
| **Double-click** | **Open / Details** | Opens finished files, or opens the Progress Dialog for active/paused jobs |

---

## CLI Flags

| Flag | Purpose |
| :--- | :--- |
| `--minimized` | Start minimized to the System Tray (used by Windows startup entry) |
| `--data-dir <path>` | Override the SQLite data directory (default: `%LocalAppData%\Flowpull`) |
| `--theme <name>` | Override UI theme (`sapphire`, `dark`, `light`, `abyssal`, `arctic`) |
| `--smoke-test` | Initialize DB & UI, verify startup/shutdown, and exit with code `0` |
| `--demo-live` | Launch interactively populated with sample demo downloads |
| `--demo-screenshot <path>` | Render the demo main window off-screen to a PNG file and exit |
| `<http/https URL>` | Open `Add New Download` prefilled with the given URL |

---

## Manual Verification Checklist

- **Browser capture popup:** Click a direct download link in Chromium; verify **`Add New Download`** opens with URL, filename, matched category, and `Browser headers attached`, and only starts after clicking **Download Now**.
- **Multi-segment acceleration:** Download a large Range-capable URL and verify all active segment bars advance independently in the **Inspector** `SEGMENT MAP` and the final file matches SHA-256.
- **Auto-proxy rule:** Add a wildcard rule pointing to an HTTP/SOCKS5 proxy, type a matching URL in **Add New Download**, and confirm the live matched rule preview updates immediately.
- **SameSite=Strict authenticated download:** Log into a self-hosted Nextcloud/WebDAV instance in Chromium, click a file download, and confirm strict cookies are preserved.
- **Crash / restart resume:** Start a large download, terminate `Flowpull.exe` mid-flight, reopen it, and resume the job without losing completed segments.
- **Batch pattern import:** Open **Batch** → enter `https://example.com/file[01-10].rar` → click **Preview** → confirm 10 zero-padded URLs are generated.
- **Auto-updater check:** Open **Settings → Updates** → click **Check for Updates** to verify GitHub Releases API connectivity and version/flavor detection.

---

## License & Attribution

- Flowpull source code: [MIT License](LICENSE) — `Copyright (c) 2026 S.M.M.MAHMOODI`
- Third-party notices: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
