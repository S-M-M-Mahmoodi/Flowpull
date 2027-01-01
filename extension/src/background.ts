import { CONTEXT_MENU_ID, buildContextMenuNativeMessage, resolveContextMenuTargetUrl } from "./contextMenu.js";
import { mergeCookieHeaders, selectCookiesForRequest } from "./cookies.js";
import { shouldInterceptDownload } from "./filter.js";
import { sendNativeMessage } from "./native.js";
import {
  DEFAULT_SETTINGS,
  type BrowserCookie,
  type CapturedRequestContext,
  type ExtensionSettings,
  type NativeDownloadMessage
} from "./types.js";

const CAPTURE_TTL_MS = 120_000;
const MAX_CAPTURE_ENTRIES = 500;
const CAPTURED_HEADER_NAMES = new Set(["cookie", "referer", "user-agent", "authorization"]);

const requestCache = new Map<string, CapturedRequestContext>();

function pruneCache(nowMs: number): void {
  for (const [key, entry] of requestCache) {
    if (nowMs - entry.capturedAtMs > CAPTURE_TTL_MS) {
      requestCache.delete(key);
    }
  }
  while (requestCache.size > MAX_CAPTURE_ENTRIES) {
    const oldestKey = requestCache.keys().next().value;
    if (oldestKey === undefined) {
      break;
    }
    requestCache.delete(oldestKey);
  }
}

async function loadSettings(): Promise<ExtensionSettings> {
  return new Promise((resolve) => {
    chrome.storage.local.get(["settings"], (result) => {
      const stored = result?.settings as Partial<ExtensionSettings> | undefined;
      resolve({
        enabled: stored?.enabled ?? DEFAULT_SETTINGS.enabled,
        minFileSizeKb: stored?.minFileSizeKb ?? DEFAULT_SETTINGS.minFileSizeKb,
        excludedDomains: Array.isArray(stored?.excludedDomains) ? stored.excludedDomains : [],
        interceptExtensions: Array.isArray(stored?.interceptExtensions) ? stored.interceptExtensions : []
      });
    });
  });
}

async function getCookiesForUrl(url: string, incognito: boolean): Promise<BrowserCookie[]> {
  const storeId = await new Promise<string | undefined>((resolve) => {
    chrome.cookies.getAllCookieStores((stores) => {
      const match = stores.find((s) => (incognito ? s.id !== "0" : s.id === "0"));
      resolve(match?.id);
    });
  });

  return new Promise((resolve) => {
    chrome.cookies.getAll(storeId ? { url, storeId } : { url }, (cookies) => {
      resolve(
        (cookies || []).map((c) => ({
          name: c.name,
          value: c.value,
          domain: c.domain,
          hostOnly: c.hostOnly,
          path: c.path,
          secure: c.secure,
          httpOnly: c.httpOnly,
          sameSite: c.sameSite,
          expirationDate: c.expirationDate
        }))
      );
    });
  });
}

async function resolveTabUrl(tabId: number | undefined): Promise<string | undefined> {
  if (tabId === undefined || tabId < 0) {
    return undefined;
  }
  return new Promise((resolve) => {
    chrome.tabs.get(tabId, (tab) => {
      if (chrome.runtime.lastError) {
        resolve(undefined);
        return;
      }
      resolve(tab?.url);
    });
  });
}

chrome.webRequest.onBeforeSendHeaders.addListener(
  (details) => {
    const headers: Record<string, string> = {};
    for (const h of details.requestHeaders || []) {
      if (h.value !== undefined && CAPTURED_HEADER_NAMES.has(h.name.toLowerCase())) {
        headers[h.name] = h.value;
      }
    }

    const nowMs = Date.now();
    requestCache.set(details.url, {
      url: details.url,
      method: details.method,
      initiator: details.initiator,
      documentUrl: details.documentUrl,
      headers,
      capturedAtMs: nowMs
    });
    pruneCache(nowMs);
  },
  { urls: ["<all_urls>"] },
  ["requestHeaders", "extraHeaders"]
);

chrome.downloads.onDeterminingFilename.addListener((downloadItem, suggest) => {
  void (async () => {
    try {
      const settings = await loadSettings();
      const targetUrl = downloadItem.finalUrl || downloadItem.url;

      const intercepted = shouldInterceptDownload(
        {
          url: downloadItem.url,
          finalUrl: downloadItem.finalUrl,
          filename: downloadItem.filename,
          mime: downloadItem.mime,
          fileSize: downloadItem.totalBytes && downloadItem.totalBytes > 0 ? downloadItem.totalBytes : downloadItem.fileSize
        },
        settings
      );

      if (!intercepted) {
        suggest();
        return;
      }

      const captured = requestCache.get(targetUrl) || requestCache.get(downloadItem.url);
      const tabUrl = await resolveTabUrl(downloadItem.tabId);
      const initiatorUrl = captured?.initiator || captured?.documentUrl || downloadItem.referrer || tabUrl;

      const allCookies = await getCookiesForUrl(targetUrl, Boolean(downloadItem.incognito));
      const eligibleCookies = selectCookiesForRequest(allCookies, targetUrl, initiatorUrl, {
        isTopLevelGetNavigation: true
      });

      const headers: Record<string, string> = {};
      if (captured?.headers) {
        for (const [k, v] of Object.entries(captured.headers)) {
          if (k.toLowerCase() !== "cookie") {
            headers[k] = v;
          }
        }
      }

      const capturedCookieHeader = captured?.headers
        ? Object.entries(captured.headers).find(([k]) => k.toLowerCase() === "cookie")?.[1]
        : undefined;

      const mergedCookie = mergeCookieHeaders(capturedCookieHeader, eligibleCookies);
      if (mergedCookie) {
        headers["Cookie"] = mergedCookie;
      }

      if (!headers["Referer"] && downloadItem.referrer) {
        headers["Referer"] = downloadItem.referrer;
      }

      const fileName = downloadItem.filename ? downloadItem.filename.split(/[\\/]/).pop() : undefined;
      const message: NativeDownloadMessage = {
        command: "add_download",
        url: targetUrl,
        fileName,
        headers: Object.keys(headers).length > 0 ? headers : undefined,
        referrer: downloadItem.referrer || initiatorUrl,
        startImmediately: true
      };

      const response = await sendNativeMessage(message);
      if (response.ok) {
        chrome.downloads.cancel(downloadItem.id, () => {
          chrome.downloads.erase({ id: downloadItem.id });
        });
      } else {
        // Fail-open: let Chromium continue the download normally if Flowpull host is unavailable.
        suggest();
      }
    } catch {
      suggest();
    }
  })();

  return true;
});

function registerContextMenus(): void {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: CONTEXT_MENU_ID,
      title: "Download with Flowpull",
      contexts: ["link", "image", "video", "audio"],
      targetUrlPatterns: ["http://*/*", "https://*/*"]
    });
  });
}

chrome.runtime.onInstalled.addListener(() => {
  registerContextMenus();
});

chrome.runtime.onStartup.addListener(() => {
  registerContextMenus();
});

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId !== CONTEXT_MENU_ID) {
    return;
  }

  void (async () => {
    try {
      const target = resolveContextMenuTargetUrl({
        linkUrl: info.linkUrl,
        srcUrl: info.srcUrl,
        pageUrl: info.pageUrl || tab?.url,
        frameUrl: info.frameUrl
      });

      if (!target) {
        return;
      }

      const captured = requestCache.get(target.url);
      const cookies = await getCookiesForUrl(target.url, Boolean(tab?.incognito));
      const message = buildContextMenuNativeMessage(
        target.url,
        target.referrer,
        cookies,
        captured?.headers
      );

      await sendNativeMessage(message);
    } catch {
      // Ignore context-menu native host failures silently.
    }
  })();
});

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  const cmd = (message as { command?: string } | undefined)?.command;
  if (cmd === "ping" || cmd === "show_main_window") {
    void sendNativeMessage({ command: cmd }).then((res) => sendResponse(res));
    return true;
  }
  return false;
});
