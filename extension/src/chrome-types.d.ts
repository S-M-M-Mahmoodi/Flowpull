// Minimal strict declarations for the Chromium MV3 APIs used by Flowpull.
declare namespace chrome {
  namespace runtime {
    interface LastError {
      message?: string;
    }
    const lastError: LastError | undefined;
    function sendNativeMessage(
      application: string,
      message: unknown,
      responseCallback?: (response: unknown) => void
    ): void;
    function sendMessage(message: unknown, responseCallback?: (response: unknown) => void): void;
    const onMessage: {
      addListener(
        callback: (
          message: unknown,
          sender: unknown,
          sendResponse: (response?: unknown) => void
        ) => boolean | void
      ): void;
    };
    const onInstalled: {
      addListener(callback: () => void): void;
    };
    const onStartup: {
      addListener(callback: () => void): void;
    };
  }

  namespace storage {
    interface StorageArea {
      get(keys?: string[] | Record<string, unknown>, callback?: (items: Record<string, unknown>) => void): void;
      set(items: Record<string, unknown>, callback?: () => void): void;
    }
    const local: StorageArea;
  }

  namespace webRequest {
    interface HttpHeader {
      name: string;
      value?: string;
    }
    interface WebRequestHeadersDetails {
      requestId: string;
      url: string;
      method: string;
      initiator?: string;
      documentUrl?: string;
      requestHeaders?: HttpHeader[];
    }
    const onBeforeSendHeaders: {
      addListener(
        callback: (details: WebRequestHeadersDetails) => void,
        filter: { urls: string[] },
        extraInfoSpec?: string[]
      ): void;
    };
  }

  namespace cookies {
    interface Cookie {
      name: string;
      value: string;
      domain: string;
      hostOnly: boolean;
      path: string;
      secure: boolean;
      httpOnly: boolean;
      sameSite: "no_restriction" | "lax" | "strict" | "unspecified";
      session: boolean;
      expirationDate?: number;
      storeId: string;
    }
    function getAll(details: { url?: string; storeId?: string }, callback: (cookies: Cookie[]) => void): void;
    function getAllCookieStores(callback: (stores: { id: string; tabIds: number[] }[]) => void): void;
  }

  namespace downloads {
    interface DownloadItem {
      id: number;
      url: string;
      finalUrl?: string;
      referrer?: string;
      filename: string;
      mime?: string;
      fileSize?: number;
      totalBytes?: number;
      incognito?: boolean;
      tabId?: number;
    }
    const onDeterminingFilename: {
      addListener(
        callback: (
          downloadItem: DownloadItem,
          suggest: (suggestion?: { filename?: string; conflictAction?: string }) => void
        ) => boolean | void
      ): void;
    };
    function cancel(downloadId: number, callback?: () => void): void;
    function erase(query: { id: number }, callback?: () => void): void;
  }

  namespace tabs {
    interface Tab {
      id?: number;
      url?: string;
      incognito?: boolean;
    }
    function get(tabId: number, callback: (tab: Tab) => void): void;
  }

  namespace contextMenus {
    type ContextType = "all" | "page" | "frame" | "selection" | "link" | "editable" | "image" | "video" | "audio";
    interface CreateProperties {
      id: string;
      title: string;
      contexts: ContextType[];
      targetUrlPatterns?: string[];
    }
    interface OnClickData {
      menuItemId: string | number;
      linkUrl?: string;
      srcUrl?: string;
      pageUrl?: string;
      frameUrl?: string;
    }
    function create(properties: CreateProperties, callback?: () => void): void;
    function removeAll(callback?: () => void): void;
    const onClicked: {
      addListener(callback: (info: OnClickData, tab?: tabs.Tab) => void): void;
    };
  }
}
