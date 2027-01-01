import { DEFAULT_SETTINGS, type ExtensionSettings, type NativeResponse } from "./types.js";

const connBadge = document.getElementById("connBadge") as HTMLDivElement;
const enabledCheck = document.getElementById("enabledCheck") as HTMLInputElement;
const minSizeInput = document.getElementById("minSizeInput") as HTMLInputElement;
const excludedInput = document.getElementById("excludedInput") as HTMLTextAreaElement;
const saveBtn = document.getElementById("saveBtn") as HTMLButtonElement;
const openBtn = document.getElementById("openBtn") as HTMLButtonElement;
const statusText = document.getElementById("statusText") as HTMLDivElement;

function checkConnection(): void {
  chrome.runtime.sendMessage({ command: "ping" }, (res) => {
    const response = res as NativeResponse | undefined;
    if (response?.ok) {
      connBadge.textContent = "Connected";
      connBadge.classList.add("ok");
    } else {
      connBadge.textContent = "Offline";
      connBadge.classList.remove("ok");
    }
  });
}

let loadedInterceptExtensions: string[] = [];

function loadSettings(): void {
  chrome.storage.local.get(["settings"], (result) => {
    const s = (result?.settings as Partial<ExtensionSettings> | undefined) ?? DEFAULT_SETTINGS;
    enabledCheck.checked = s.enabled ?? true;
    minSizeInput.value = String(s.minFileSizeKb ?? 0);
    excludedInput.value = (s.excludedDomains ?? []).join("\n");
    loadedInterceptExtensions = Array.isArray(s.interceptExtensions) ? [...s.interceptExtensions] : [];
  });
}

saveBtn.addEventListener("click", () => {
  const settings: ExtensionSettings = {
    enabled: enabledCheck.checked,
    minFileSizeKb: Math.max(0, Number.parseInt(minSizeInput.value, 10) || 0),
    excludedDomains: excludedInput.value
      .split(/\r?\n/)
      .map((line) => line.trim())
      .filter((line) => line.length > 0),
    interceptExtensions: loadedInterceptExtensions
  };

  chrome.storage.local.set({ settings }, () => {
    statusText.textContent = "Settings saved locally.";
    setTimeout(() => {
      statusText.textContent = "";
    }, 2000);
  });
});

openBtn.addEventListener("click", () => {
  chrome.runtime.sendMessage({ command: "show_main_window" }, () => {
    setTimeout(checkConnection, 600);
  });
});

loadSettings();
checkConnection();
