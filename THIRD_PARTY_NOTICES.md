# Third-Party Notices

Flowpull is built clean-room with minimal dependencies, zero telemetry, and zero cloud accounts.

## 1. Runtime & Shipped Dependencies

- **.NET 10 Runtime / Windows Desktop Runtime** — MIT License (Microsoft Corporation)
  - Framework-dependent package (`Flowpull-v0.1.0-win-x64.zip`) requires `.NET 10 Windows Desktop Runtime (x64)` on the target machine.
  - Standalone package (`Flowpull-v0.1.0-win-x64-standalone.zip`) bundles the self-contained Microsoft .NET 10 runtime (`win-x64`).
- **Microsoft.Data.Sqlite** — MIT License (Microsoft Corporation)
- **SQLitePCLRaw** (`SQLitePCLRaw.core`, `SQLitePCLRaw.bundle_e_sqlite3`, `SQLitePCLRaw.provider.e_sqlite3`, `SQLitePCLRaw.config.e_sqlite3`) — Apache License 2.0 (Eric Sink / SourceGear)
- **SQLite** — Public Domain (SQLite Consortium)

## 2. Native Windows APIs (OS-Provided)

- `dwmapi.dll` (dark native title bar via `DwmSetWindowAttribute`)
- `user32.dll` / `gdi32.dll` (`WM_CLIPBOARDUPDATE` listener, icon handle cleanup)
- Named Pipes (`PipeOptions.CurrentUserOnly`) and HKCU Registry keys (no Administrator privileges required)

## 3. Extension Build-Only Dependencies (`extension/`)

- **TypeScript** — Apache License 2.0 (Microsoft Corporation). Used only at build time; compiled plain ES2022 JS runs directly inside Chromium MV3.

## 4. Test-Only Dependencies (Not Shipped)

- **Microsoft.NET.Test.Sdk** — MIT License (Microsoft Corporation)
- **xUnit** (`xunit`, `xunit.runner.visualstudio`) — Apache License 2.0 (xUnit contributors)
