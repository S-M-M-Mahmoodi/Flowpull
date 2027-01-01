import type { NativeResponse } from "./types.js";

export const NATIVE_HOST_NAME = "com.flowpull.native_host";

export function sendNativeMessage(message: unknown): Promise<NativeResponse> {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST_NAME, message, (response) => {
        if (chrome.runtime.lastError) {
          resolve({
            ok: false,
            error: chrome.runtime.lastError.message || "Native messaging host unavailable."
          });
          return;
        }

        if (response && typeof response === "object" && "ok" in response) {
          resolve(response as NativeResponse);
          return;
        }

        resolve({ ok: false, error: "Unexpected response from native host." });
      });
    } catch (err) {
      resolve({
        ok: false,
        error: err instanceof Error ? err.message : "Failed to call native host."
      });
    }
  });
}
