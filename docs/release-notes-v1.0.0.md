# Flowpull v1.0.0

First public release of **Flowpull** — a lightweight, local-first, zero-telemetry native Windows download manager and accelerator built clean-room on **C# / WPF / .NET 10 (LTS)** with a **TypeScript Chromium Manifest V3** extension.

## Highlights

- **Single-GET Probe & Dynamic Work Stealing**: Probes with a single `GET Range: bytes=0-` request (no redundant `HEAD`). Idle workers dynamically steal the largest remaining segment at a 4 KiB-aligned midpoint with positioned `RandomAccess.WriteAsync` writes into `.flowpart`.
- **Anti-Corruption Validation**: Rejects mismatched `ETag`/`Last-Modified` validators, invalid/overlapping `Content-Range`, unexpected `Content-Type` switches, and disguised short error bodies before writing bytes to disk.
- **Adaptive Connection Scaling**: Starts conservatively, scales upward only while throughput improves, and backs off on HTTP `429`/`503` or stalled `0 B/s` workers.
- **Crash-Safe SQLite WAL Persistence**: Jobs, segment checkpoints, queues, schedules, categories, proxy rules, and settings persist safely across crashes and upgrades (`%LocalAppData%\Flowpull\flowpull.db`).
- **3-Zone Midnight Sapphire UI & 8-Stop Spectrum Segment Map**: Left navigation rail, live Ratewall-style telemetry ribbon, spacious download rows with `HTTP`/`SOCKS5` badges, and a collapsible Inspector Drawer featuring a 60s speed graph and colorful 8-stop spectrum segment map. Includes `sapphire`, `dark`, `light`, `abyssal`, and `arctic` themes.
- **IDM-Style Browser Capture Popup (MV3 Extension)**: Captures downloads from Chrome, Edge, Brave, and Vivaldi with accurate RFC 6265bis `SameSite=Strict` / `__Host-` cookie handling and opens **`Add New Download`** prefilled with URL, filename, matched category, and captured headers before starting.
- **Proxy Rules, Rate Limiting, Queues & Batch Import**: Per-download `Direct`/`System`/`HTTP`/`SOCKS5` proxy overrides, wildcard domain rules, monotonic global & per-download token-bucket limiters, multi-queue scheduler, clipboard monitor, and `[01-10]` / wildcard / `.txt` batch import.
- **GitHub Releases Auto-Updater**: Checks `S-M-M-Mahmoodi/Flowpull` over HTTPS on startup (toggleable in **Settings → Updates**), verifies SHA-256 checksums, protects `*.db` / `*.flowpart` files, and supports both silent Inno Setup upgrades and staged ZIP updates with rollback.

## Downloads

| File | Size | .NET 10 Required? | SHA-256 |
| :--- | :---: | :---: | :--- |
| `Flowpull-v1.0.0-win-x64-Setup.exe` *(Recommended)* | 52.42 MB | No | `6d5c1d590b7a0cea9d64f0ad0907086dc52e719621867bee93bbe71ff791b8ea` |
| `Flowpull-v1.0.0-win-x64-FrameworkDependent-Setup.exe` | 3.43 MB | Yes | `c50fefeb51bad2ebc5380927faa4724d0176711c93e903cadd4dd4e8e755190f` |
| `Flowpull-v1.0.0-win-x64-standalone-portable.zip` | 100.16 MB | No | `5845b630e0ad6d5537c6a72e12dbb8dd8e89ddeb014ed1195a3be302bca6534c` |
| `Flowpull-v1.0.0-win-x64-portable.zip` | 2.05 MB | Yes | `7d72b595f47b06d09715ba0c7090997406bdda1123e59d14c2f9b3c3c253e784` |

> **Per-User & Unsigned Notice:** No Administrator privileges are required. Flowpull binaries are currently unsigned (`NotSigned`), so Windows SmartScreen may prompt on first run.

## Verification

- `dotnet build Flowpull.sln -c Release`: **0 Warning(s), 0 Error(s)**
- `dotnet test Flowpull.sln -c Release`: **68/68 Passed**
- Chromium extension `npm test`: **9/9 Passed**
