import { mergeCookieHeaders, selectCookiesForRequest } from "./cookies.js";
import type { BrowserCookie, NativeDownloadMessage } from "./types.js";

export const CONTEXT_MENU_ID = "flowpull-download-link";

export interface ContextMenuClickInfo {
  linkUrl?: string;
  srcUrl?: string;
  pageUrl?: string;
  frameUrl?: string;
}

export interface ContextMenuTarget {
  url: string;
  referrer?: string;
}

function isHttpUrl(raw: string | undefined): raw is string {
  if (!raw) {
    return false;
  }
  try {
    const parsed = new URL(raw);
    return parsed.protocol === "http:" || parsed.protocol === "https:";
  } catch {
    return false;
  }
}

/**
 * Resolves the downloadable HTTP/HTTPS URL and optional referrer from a context-menu click.
 * Prefers linkUrl over srcUrl and rejects non-HTTP schemes such as javascript:, data:, blob:, or mailto:.
 */
export function resolveContextMenuTargetUrl(info: ContextMenuClickInfo): ContextMenuTarget | null {
  const candidate = isHttpUrl(info.linkUrl)
    ? info.linkUrl
    : (isHttpUrl(info.srcUrl) ? info.srcUrl : undefined);

  if (!candidate) {
    return null;
  }

  const referrerCandidate = isHttpUrl(info.frameUrl)
    ? info.frameUrl
    : (isHttpUrl(info.pageUrl) ? info.pageUrl : undefined);

  return {
    url: candidate,
    referrer: referrerCandidate
  };
}

/**
 * Builds the native messaging download payload for a context-menu action while enforcing
 * RFC 6265bis SameSite=Strict and __Host- cookie scoping.
 */
export function buildContextMenuNativeMessage(
  targetUrl: string,
  referrer: string | undefined,
  cookies: readonly BrowserCookie[],
  capturedHeaders?: Readonly<Record<string, string>>,
  nowMs?: number
): NativeDownloadMessage {
  const eligibleCookies = selectCookiesForRequest(cookies, targetUrl, referrer, {
    nowMs,
    isTopLevelGetNavigation: true
  });

  const headers: Record<string, string> = {};
  let capturedCookieHeader: string | undefined;

  if (capturedHeaders) {
    for (const [key, value] of Object.entries(capturedHeaders)) {
      if (key.toLowerCase() === "cookie") {
        capturedCookieHeader = value;
      } else {
        headers[key] = value;
      }
    }
  }

  const mergedCookie = mergeCookieHeaders(capturedCookieHeader, eligibleCookies);
  if (mergedCookie) {
    headers["Cookie"] = mergedCookie;
  }

  if (!headers["Referer"] && referrer) {
    headers["Referer"] = referrer;
  }

  return {
    command: "add_download",
    url: targetUrl,
    headers: Object.keys(headers).length > 0 ? headers : undefined,
    referrer,
    startImmediately: true
  };
}
