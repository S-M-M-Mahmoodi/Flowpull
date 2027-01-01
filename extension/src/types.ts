export type CookieSameSite = "no_restriction" | "lax" | "strict" | "unspecified";

export interface BrowserCookie {
  name: string;
  value: string;
  domain: string;
  hostOnly: boolean;
  path: string;
  secure: boolean;
  httpOnly?: boolean;
  sameSite?: CookieSameSite;
  expirationDate?: number;
}

export interface ExtensionSettings {
  enabled: boolean;
  minFileSizeKb: number;
  excludedDomains: string[];
  interceptExtensions: string[];
}

export const DEFAULT_SETTINGS: ExtensionSettings = {
  enabled: true,
  minFileSizeKb: 0,
  excludedDomains: [],
  interceptExtensions: []
};

export interface CapturedRequestContext {
  url: string;
  method: string;
  initiator?: string;
  documentUrl?: string;
  headers: Record<string, string>;
  capturedAtMs: number;
}

export interface DownloadFilterCandidate {
  url: string;
  finalUrl?: string;
  filename?: string;
  mime?: string;
  fileSize?: number;
}

export interface NativeDownloadMessage {
  command: "add_download";
  url: string;
  fileName?: string;
  headers?: Record<string, string>;
  referrer?: string;
  startImmediately?: boolean;
}

export interface NativeResponse {
  ok: boolean;
  error?: string;
  data?: Record<string, unknown>;
}
