import type { BrowserCookie } from "./types.js";

const MULTI_PART_SUFFIXES = new Set([
  "co.uk", "org.uk", "ac.uk", "gov.uk",
  "com.au", "net.au", "org.au",
  "co.nz", "co.jp", "ne.jp", "or.jp",
  "co.ir", "ac.ir", "org.ir", "gov.ir",
  "com.br", "com.cn", "com.tr", "co.in", "co.za"
]);

function isIpLiteral(hostname: string): boolean {
  if (hostname.includes(":")) {
    return true; // IPv6
  }
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(hostname);
}

/**
 * Extracts the registrable domain (eTLD+1) using a compact public suffix list
 * covering common multi-part ccTLDs while handling IPs and localhost cleanly.
 */
export function getRegistrableDomain(hostname: string): string {
  const clean = hostname.trim().toLowerCase().replace(/\.+$/, "");
  if (!clean || clean === "localhost" || isIpLiteral(clean)) {
    return clean;
  }

  const parts = clean.split(".");
  if (parts.length <= 2) {
    return clean;
  }

  const lastTwo = `${parts[parts.length - 2]}.${parts[parts.length - 1]}`;
  if (MULTI_PART_SUFFIXES.has(lastTwo) && parts.length >= 3) {
    return `${parts[parts.length - 3]}.${lastTwo}`;
  }

  return lastTwo;
}

/**
 * Returns the RFC 6265bis schemeful site string (scheme + registrable domain).
 */
export function getSchemefulSite(rawUrl: string): string | null {
  try {
    const parsed = new URL(rawUrl);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return null;
    }
    return `${parsed.protocol}//${getRegistrableDomain(parsed.hostname)}`;
  } catch {
    return null;
  }
}

/**
 * Determines whether a request from initiatorUrl to targetUrl is same-site (schemeful).
 * Empty/missing initiator represents a direct browser navigation and is treated as same-site.
 */
export function isSameSiteRequest(targetUrl: string, initiatorUrl?: string | null): boolean {
  if (!initiatorUrl || initiatorUrl.trim() === "" || initiatorUrl === "null") {
    return true;
  }

  const targetSite = getSchemefulSite(targetUrl);
  const initiatorSite = getSchemefulSite(initiatorUrl);
  if (!targetSite || !initiatorSite) {
    return false;
  }

  return targetSite === initiatorSite;
}

function domainMatches(requestHost: string, cookieDomain: string, hostOnly: boolean): boolean {
  const host = requestHost.toLowerCase().replace(/\.+$/, "");
  const dom = cookieDomain.toLowerCase().replace(/^\./, "").replace(/\.+$/, "");

  if (hostOnly) {
    return host === dom;
  }

  return host === dom || host.endsWith(`.${dom}`);
}

function pathMatches(requestPath: string, cookiePath: string): boolean {
  const normalizedCookiePath = cookiePath || "/";
  if (requestPath === normalizedCookiePath) {
    return true;
  }

  if (requestPath.startsWith(normalizedCookiePath)) {
    if (normalizedCookiePath.endsWith("/")) {
      return true;
    }
    return requestPath.charAt(normalizedCookiePath.length) === "/";
  }

  return false;
}

export interface SelectCookieOptions {
  nowMs?: number;
  isTopLevelGetNavigation?: boolean;
}

/**
 * Selects cookies eligible for the target download request while faithfully enforcing
 * RFC 6265bis SameSite=Strict/Lax/None, Secure, and __Host- / __Secure- prefix invariants.
 */
export function selectCookiesForRequest(
  cookies: readonly BrowserCookie[],
  targetUrl: string,
  initiatorUrl?: string | null,
  options: SelectCookieOptions = {}
): BrowserCookie[] {
  let parsed: URL;
  try {
    parsed = new URL(targetUrl);
  } catch {
    return [];
  }

  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    return [];
  }

  const isHttps = parsed.protocol === "https:";
  const nowMs = options.nowMs ?? Date.now();
  const isTopLevelGet = options.isTopLevelGetNavigation ?? true;
  const sameSite = isSameSiteRequest(targetUrl, initiatorUrl);

  const eligible = cookies.filter((cookie) => {
    if (!cookie.name) {
      return false;
    }

    if (cookie.expirationDate !== undefined && cookie.expirationDate * 1000 <= nowMs) {
      return false;
    }

    if (cookie.secure && !isHttps) {
      return false;
    }

    // __Host- prefix strictly requires HTTPS, Secure, host-only, and path === "/"
    if (cookie.name.startsWith("__Host-")) {
      if (!isHttps || !cookie.secure || !cookie.hostOnly || (cookie.path || "/") !== "/") {
        return false;
      }
    }

    // __Secure- prefix strictly requires HTTPS and Secure
    if (cookie.name.startsWith("__Secure-")) {
      if (!isHttps || !cookie.secure) {
        return false;
      }
    }

    if (!domainMatches(parsed.hostname, cookie.domain, cookie.hostOnly)) {
      return false;
    }

    if (!pathMatches(parsed.pathname || "/", cookie.path || "/")) {
      return false;
    }

    const mode = cookie.sameSite ?? "unspecified";
    if (mode === "strict") {
      return sameSite;
    }

    if (mode === "lax" || mode === "unspecified") {
      return sameSite || isTopLevelGet;
    }

    // "no_restriction"
    return true;
  });

  // Sort longest path first per RFC 6265 section 5.4.
  eligible.sort((a, b) => (b.path || "/").length - (a.path || "/").length);
  return eligible;
}

export function formatCookieHeader(cookies: readonly BrowserCookie[]): string {
  return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
}

/**
 * Merges a captured webRequest Cookie header with cookies selected from chrome.cookies
 * without duplicating cookie names. Selected cookies are strictly filtered for SameSite / __Host-.
 */
export function mergeCookieHeaders(
  capturedHeader: string | undefined,
  selectedCookies: readonly BrowserCookie[]
): string | undefined {
  const ordered = new Map<string, string>();

  if (capturedHeader) {
    for (const part of capturedHeader.split(";")) {
      const idx = part.indexOf("=");
      if (idx <= 0) {
        continue;
      }
      const name = part.slice(0, idx).trim();
      const val = part.slice(idx + 1).trim();
      if (name) {
        ordered.set(name, val);
      }
    }
  }

  for (const cookie of selectedCookies) {
    if (!ordered.has(cookie.name)) {
      ordered.set(cookie.name, cookie.value);
    }
  }

  if (ordered.size === 0) {
    return undefined;
  }

  return Array.from(ordered.entries())
    .map(([k, v]) => `${k}=${v}`)
    .join("; ");
}
