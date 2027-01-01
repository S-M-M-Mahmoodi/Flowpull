# Flowpull v1.0.1

Phase 1 stabilization, security hardening, and bug-fix release addressing every P0 issue and high-value P1 finding from the `v1.0.0` technical audit.

## Highlights & Fixes

### Engine & File Integrity
- **Fixed `ResponseValidator` false positives**: Extensionless HTML pages (e.g. `https://example.com/`, `/about`) and small `.txt`/`.log`/`.json` files containing phrases like `"access denied"` or `"rate limit"` (even under `application/octet-stream`) now download cleanly while disguised error bodies on binary downloads remain blocked.
- **Full `Content-Disposition` support + Add dialog probe**: `Add New Download` performs a lightweight debounced server probe (`Range: bytes=0-0`) to display file size, resumability, and server-suggested filename. Extensionless downloads automatically rename on completion using `Content-Disposition` and re-resolve their category.
- **Specific filesystem error codes**: Replaced generic `HttpError` for disk failures with `DiskFull`, `AccessDenied`, and `InvalidPath`.

### Queues, Scheduler & Live Control
- **Added `PauseReason` (`None`, `User`, `Schedule`, `Interrupted`) & persisted `IsManuallyStopped`**:
  - `QueueScheduler` now resumes **only** schedule-paused downloads and never overrides downloads manually paused by the user.
  - `DispatchQueuesAsync` enforces schedule windows on startup and dispatch.
  - Manual queue stops persist across restarts.
- **Startup Auto-Resume (`AutoResumeInterruptedOnStartup`)**: Enabled by default (`Settings → General`). Safely recovers only crash-interrupted (`Probing`/`Downloading`) jobs while respecting queue schedule windows.
- **Orphan-free deletes & new context menu actions**: Deleting a custom queue or category atomically reassigns downloads to defaults. Added **Move to Queue**, **Restart from Beginning**, and live **Speed Limit** controls directly to the download context menu.
- **Live per-download rate limiting**: `UpdatePerDownloadRateLimitAsync` now updates the active worker's `ByteRateLimiter` immediately without restarting the transfer.
- **`ResumeAllAsync` fix**: Resumes only `Paused` downloads and skips `Failed` items to prevent retry loops.

### Security, Persistence & Stability
- **SQLite schema versioning (`PRAGMA user_version = 1`) & migrations**: Legacy `v1.0.0` databases migrate automatically without losing data. All readers now resolve columns by name.
- **Per-connection SQLite PRAGMAs**: `synchronous=NORMAL`, `foreign_keys=ON`, and `busy_timeout=5000` now apply on every opened connection.
- **Windows DPAPI secret protection (`ISecretProtector`)**: `proxy_password` and `headers_json` (including captured cookies/auth tokens) are encrypted using `CurrentUser` DPAPI (`dpapi:v1:` prefix) on Windows with a cross-platform `NoOpSecretProtector` fallback for Linux/tests. Legacy plaintext values remain readable and are encrypted during migration; corrupt ciphers safely degrade without crashing.
- **Race-free job state updates**: Synchronized concurrent `OnCheckpointAsync` and `Progress<T>` updates inside `DownloadManager.RunJobAsync`.
- **Global exception handling, rotating logs & clean shutdown**: Added `DispatcherUnhandledException`, `AppDomain.UnhandledException`, and `TaskScheduler.UnobservedTaskException` handlers writing to `%LocalAppData%\Flowpull\logs\flowpull.log`, guarded `async void` UI handlers, and awaited `CleanShutdownAsync()` when closing with `CloseToTray = false`.
- **Extension, Updater & CI**:
  - Fixed `extension/src/popup.ts` overwriting `interceptExtensions` with `[]` on save.
  - Portable ZIP updater now prunes `_backup_updates` to retain only the 2 newest backups.
  - Added cross-platform binary resolution for NativeHost tests on Linux.
  - Added `.github/workflows/ci.yml` (Windows full build/tests + extension tests, Linux Core/Engine/NativeHost tests).

## Verification

- `dotnet build Flowpull.sln -c Release`: **0 Warning(s), 0 Error(s)**
- `dotnet test Flowpull.sln -c Release`: **82/82 Passed**
- Chromium extension `npm run build && npm test`: **9/9 Passed**
- WPF desktop `--smoke-test`: **Passed (`exit=0`, `dbCreated=True`)**

> **Release Binaries Note:** Per repository workflow, `v1.0.1` Setup and Portable release archives will be built and attached separately when requested.
