import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { buildContextMenuNativeMessage, resolveContextMenuTargetUrl } from "../src/contextMenu.js";
import type { BrowserCookie } from "../src/types.js";

describe("contextMenu", () => {
  it("prefers linkUrl over srcUrl and passes frameUrl as referrer", () => {
    const target = resolveContextMenuTargetUrl({
      linkUrl: "https://files.example.com/archive.zip",
      srcUrl: "https://cdn.example.com/thumb.png",
      pageUrl: "https://example.com/page",
      frameUrl: "https://example.com/frame"
    });

    assert.deepEqual(target, {
      url: "https://files.example.com/archive.zip",
      referrer: "https://example.com/frame"
    });
  });

  it("falls back to srcUrl when linkUrl is missing or non-HTTP", () => {
    const target = resolveContextMenuTargetUrl({
      linkUrl: "javascript:void(0)",
      srcUrl: "https://cdn.example.com/video.mp4",
      pageUrl: "https://example.com/watch"
    });

    assert.deepEqual(target, {
      url: "https://cdn.example.com/video.mp4",
      referrer: "https://example.com/watch"
    });
  });

  it("rejects non-HTTP schemes such as data:, blob:, javascript:, and mailto:", () => {
    assert.equal(resolveContextMenuTargetUrl({ linkUrl: "javascript:alert(1)" }), null);
    assert.equal(resolveContextMenuTargetUrl({ srcUrl: "data:image/png;base64,AAAA" }), null);
    assert.equal(resolveContextMenuTargetUrl({ srcUrl: "blob:https://example.com/123" }), null);
    assert.equal(resolveContextMenuTargetUrl({ linkUrl: "mailto:user@example.com" }), null);
  });

  it("enforces SameSite=Strict and __Host- invariants on context menu downloads", () => {
    const cookies: BrowserCookie[] = [
      {
        name: "__Host-session",
        value: "valid-host",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "strict"
      },
      {
        name: "__Host-bad-path",
        value: "should-drop",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/sub",
        secure: true,
        sameSite: "lax"
      },
      {
        name: "cross_lax",
        value: "lax-ok",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "lax"
      }
    ];

    const sameSiteMsg = buildContextMenuNativeMessage(
      "https://cloud.example.com/files/doc.pdf",
      "https://cloud.example.com/dashboard",
      cookies
    );
    assert.equal(sameSiteMsg.headers?.["Cookie"], "__Host-session=valid-host; cross_lax=lax-ok");
    assert.equal(sameSiteMsg.headers?.["Referer"], "https://cloud.example.com/dashboard");

    const crossSiteMsg = buildContextMenuNativeMessage(
      "https://cloud.example.com/files/doc.pdf",
      "https://other.org/article",
      cookies
    );
    assert.equal(crossSiteMsg.headers?.["Cookie"], "cross_lax=lax-ok");
    assert.equal(crossSiteMsg.headers?.["Referer"], "https://other.org/article");
  });
});
