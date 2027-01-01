import type { DownloadFilterCandidate, ExtensionSettings } from "./types.js";

function matchesHostPattern(hostname: string, pattern: string): boolean {
  const host = hostname.trim().toLowerCase().replace(/\.+$/, "");
  const pat = pattern.trim().toLowerCase().replace(/\.+$/, "");
  if (!host || !pat) {
    return false;
  }

  const escaped = pat.replace(/[.+^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*").replace(/\?/g, ".");
  const regex = new RegExp(`^${escaped}$`, "i");
  return regex.test(host);
}

export function shouldInterceptDownload(
  candidate: DownloadFilterCandidate,
  settings: ExtensionSettings
): boolean {
  if (!settings.enabled) {
    return false;
  }

  const rawUrl = candidate.finalUrl || candidate.url;
  let parsed: URL;
  try {
    parsed = new URL(rawUrl);
  } catch {
    return false;
  }

  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    return false;
  }

  for (const domain of settings.excludedDomains) {
    if (matchesHostPattern(parsed.hostname, domain)) {
      return false;
    }
  }

  if (candidate.mime && candidate.mime.toLowerCase().startsWith("text/html")) {
    return false;
  }

  if (
    settings.minFileSizeKb > 0 &&
    candidate.fileSize !== undefined &&
    candidate.fileSize > 0 &&
    candidate.fileSize < settings.minFileSizeKb * 1024
  ) {
    return false;
  }

  if (settings.interceptExtensions.length > 0) {
    const fileLabel = (candidate.filename || parsed.pathname || "").toLowerCase();
    const matched = settings.interceptExtensions.some((ext) => {
      const normalized = ext.trim().toLowerCase();
      const suffix = normalized.startsWith(".") ? normalized : `.${normalized}`;
      return fileLabel.endsWith(suffix);
    });
    if (!matched) {
      return false;
    }
  }

  return true;
}
