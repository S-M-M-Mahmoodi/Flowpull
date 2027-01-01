### What's New

- **Refresh Download Link**: When a temporary or signed download URL expires (HTTP `403`/`410`), Flowpull prompts for a fresh URL and resumes from your existing `.flowpart` progress without re-downloading completed bytes. You can also trigger **Refresh Download Link** manually from the Inspector drawer or context menu.
- **Browser Context Menu ("Download with Flowpull")**: Right-click any link, image, video, or audio element in Chrome, Edge, Brave, or Vivaldi to send it directly to Flowpull with accurate `SameSite=Strict` and `__Host-` cookie scoping.
- **Drag & Drop URL Import**: Drag one link onto the Flowpull window to open **Add New Download**, or drag multiple links / `.url` shortcuts to populate **Batch Import**.
- **Checksum Verification (SHA-256 / MD5)**: Optionally enter an expected SHA-256 or MD5 hash when adding a download (or from the Inspector drawer) to verify file integrity automatically after completion or on demand.
- **Site Logins (HTTP Basic / Digest Auth)**: Automatic login prompt for password-protected downloads (`401` / `403` with `WWW-Authenticate`) and a dedicated **Site Logins Manager** with Windows DPAPI (`CurrentUser`) encryption at rest.

### Reliability & Polish

- **Manual Proxy Override on Probe**: The live preview probe in **Add New Download** now uses the manual proxy override selected in the dialog and detects `HTTP 401` authentication requirements before you start.
- **Single-Stream Error Handling**: Fatal filesystem errors (`DiskFull`, `AccessDenied`, `InvalidPath`) now stop immediately in both the initial probe worker and single-stream retry fallback instead of retrying unnecessarily.
- **Non-Blocking Plain-Text Response Warnings**: Extensionless URLs that return a short `text/plain` response containing error phrases now complete with a clear warning banner in the Inspector and floating progress window.
- **Chromium Extension v1.1.0**: Updated to match the new context-menu capture action.
