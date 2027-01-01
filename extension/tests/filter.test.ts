import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { shouldInterceptDownload } from "../src/filter.js";
import { DEFAULT_SETTINGS, type ExtensionSettings } from "../src/types.js";

describe("Download interception filter", () => {
  it("skips non-HTTP schemes, disabled mode, and text/html MIME responses", () => {
    assert.equal(shouldInterceptDownload({ url: "blob:https://example.com/123" }, DEFAULT_SETTINGS), false);
    assert.equal(shouldInterceptDownload({ url: "data:text/plain,hello" }, DEFAULT_SETTINGS), false);
    assert.equal(
      shouldInterceptDownload({ url: "https://example.com/archive.zip" }, { ...DEFAULT_SETTINGS, enabled: false }),
      false
    );
    assert.equal(
      shouldInterceptDownload({ url: "https://example.com/page", mime: "text/html; charset=utf-8" }, DEFAULT_SETTINGS),
      false
    );
  });

  it("respects excluded wildcard domains and minimum file size threshold", () => {
    const settings: ExtensionSettings = {
      enabled: true,
      minFileSizeKb: 512,
      excludedDomains: ["*.internal.local", "skip.example.com"],
      interceptExtensions: []
    };

    assert.equal(shouldInterceptDownload({ url: "https://files.internal.local/a.zip", fileSize: 10_000_000 }, settings), false);
    assert.equal(shouldInterceptDownload({ url: "https://skip.example.com/a.zip", fileSize: 10_000_000 }, settings), false);
    assert.equal(shouldInterceptDownload({ url: "https://cdn.example.com/tiny.bin", fileSize: 100 * 1024 }, settings), false);
    assert.equal(shouldInterceptDownload({ url: "https://cdn.example.com/big.iso", fileSize: 2 * 1024 * 1024 }, settings), true);
  });

  it("respects explicit extension allow-list when configured", () => {
    const settings: ExtensionSettings = {
      ...DEFAULT_SETTINGS,
      interceptExtensions: [".zip", "rar"]
    };

    assert.equal(shouldInterceptDownload({ url: "https://cdn.example.com/release.zip" }, settings), true);
    assert.equal(shouldInterceptDownload({ url: "https://cdn.example.com/part01.rar" }, settings), true);
    assert.equal(shouldInterceptDownload({ url: "https://cdn.example.com/photo.png" }, settings), false);
  });
});
