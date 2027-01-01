Stability, security, and usability improvements across the download engine, scheduler, persistence layer, and desktop app.

## What's New

- **Live server probe & `Content-Disposition` support**: `Add New Download` now shows file size, resumability, and server-suggested filename before starting. Downloads from extensionless URLs automatically rename on completion while preserving custom names entered manually by the user.
- **Startup Auto-Resume**: Automatically resumes downloads interrupted by a crash, app close, or Windows restart (`Settings → General`, enabled by default) while respecting queue schedules and never overriding manually paused downloads.
- **Improved Queues & Scheduler**:
  - Scheduled queues only resume downloads paused by the schedule and enforce time windows on startup and dispatch.
  - Manual queue stops persist across restarts.
  - Deleting a custom queue or category safely moves its downloads to the default queue/category.
  - Added **Move to Queue**, **Restart from Beginning**, and live **Speed Limit** controls to the download context menu.
- **Live per-download speed limiting**: Changing a download's speed cap now takes effect immediately while downloading.
- **Improved `Resume All`**: Resumes only paused downloads and skips failed items.
- **Stronger security & crash safety**:
  - Proxy passwords and saved browser headers/cookies are now encrypted using Windows DPAPI (`CurrentUser`), with seamless compatibility for existing databases.
  - Automatic SQLite schema migrations (`PRAGMA user_version`) and per-connection WAL/foreign-key safeguards.
  - Global exception handling with rotating logs (`%LocalAppData%\Flowpull\logs\flowpull.log`) and clean shutdown handling.
- **Validation & error fixes**:
  - Fixed false-positive rejections on extensionless HTML pages and small or multi-segment text/log/CSV/JSON files containing error phrases.
  - Clearer error classification for `DiskFull`, `AccessDenied`, and `InvalidPath`, failing immediately mid-stream instead of retrying unnecessarily.
  - Fixed Chromium extension popup clearing `interceptExtensions` on save.
  - Portable ZIP updater now retains only the 2 newest backups in `_backup_updates`.

## Verification

- `dotnet build Flowpull.sln -c Release`: **0 Warning(s), 0 Error(s)**
- `dotnet test Flowpull.sln -c Release`: **87/87 Passed**
- Chromium extension `npm run build && npm test`: **9/9 Passed**
- WPF desktop `--smoke-test`: **Passed**
