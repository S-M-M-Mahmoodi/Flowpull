import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  formatCookieHeader,
  getRegistrableDomain,
  isSameSiteRequest,
  mergeCookieHeaders,
  selectCookiesForRequest
} from "../src/cookies.js";
import type { BrowserCookie } from "../src/types.js";

describe("SameSite and __Host- cookie handling", () => {
  it("handles multi-part public suffixes for registrable domains", () => {
    assert.equal(getRegistrableDomain("files.app.example.co.uk"), "example.co.uk");
    assert.equal(getRegistrableDomain("cloud.example.com"), "example.com");
    assert.equal(getRegistrableDomain("127.0.0.1"), "127.0.0.1");
    assert.equal(getRegistrableDomain("localhost"), "localhost");
  });

  it("distinguishes same-site vs cross-site requests accurately (schemeful)", () => {
    assert.equal(
      isSameSiteRequest("https://cloud.example.com/remote.php/dav/files/u/a.zip", "https://cloud.example.com/apps/files/"),
      true
    );
    assert.equal(
      isSameSiteRequest("https://cdn.example.co.uk/a.zip", "https://app.example.co.uk/downloads"),
      true
    );
    assert.equal(
      isSameSiteRequest("https://cloud.example.com/a.zip", "https://evil.example.co.uk/page"),
      false
    );
    // Scheme mismatch is cross-site per RFC 6265bis.
    assert.equal(
      isSameSiteRequest("https://cloud.example.com/a.zip", "http://cloud.example.com/page"),
      false
    );
    // Empty initiator (direct navigation) is same-site.
    assert.equal(isSameSiteRequest("https://cloud.example.com/a.zip", undefined), true);
  });

  it("keeps SameSite=Strict and __Host- cookies for same-origin Nextcloud WebDAV downloads", () => {
    const cookies: BrowserCookie[] = [
      {
        name: "__Host-nc_sameSiteCookiestrict",
        value: "true",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "strict"
      },
      {
        name: "oc_sessionPassphrase",
        value: "secret-pass",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "lax"
      }
    ];

    const selected = selectCookiesForRequest(
      cookies,
      "https://cloud.example.com/remote.php/dav/files/alice/backup.tar.gz",
      "https://cloud.example.com/index.php/apps/files/"
    );

    assert.equal(selected.length, 2);
    assert.equal(
      formatCookieHeader(selected),
      "__Host-nc_sameSiteCookiestrict=true; oc_sessionPassphrase=secret-pass"
    );
  });

  it("strips SameSite=Strict cookies on cross-site downloads while keeping Lax for top-level GET", () => {
    const cookies: BrowserCookie[] = [
      {
        name: "__Host-strict",
        value: "1",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "strict"
      },
      {
        name: "lax_token",
        value: "2",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "lax"
      },
      {
        name: "cross_none",
        value: "3",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "no_restriction"
      }
    ];

    const selected = selectCookiesForRequest(
      cookies,
      "https://cloud.example.com/files/doc.pdf",
      "https://other-site.org/article",
      { isTopLevelGetNavigation: true }
    );

    assert.deepEqual(selected.map((c) => c.name), ["lax_token", "cross_none"]);
  });

  it("rejects invalid __Host- cookies, insecure scheme downgrades, and expired cookies", () => {
    const nowMs = Date.parse("2027-01-01T00:00:00Z");
    const cookies: BrowserCookie[] = [
      {
        name: "__Host-bad-domain",
        value: "x",
        domain: ".example.com",
        hostOnly: false,
        path: "/",
        secure: true,
        sameSite: "strict"
      },
      {
        name: "__Host-bad-path",
        value: "x",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/app",
        secure: true,
        sameSite: "strict"
      },
      {
        name: "expired",
        value: "x",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "lax",
        expirationDate: nowMs / 1000 - 60
      },
      {
        name: "valid",
        value: "ok",
        domain: "cloud.example.com",
        hostOnly: true,
        path: "/",
        secure: true,
        sameSite: "strict"
      }
    ];

    const httpsSelected = selectCookiesForRequest(
      cookies,
      "https://cloud.example.com/file.zip",
      "https://cloud.example.com/",
      { nowMs }
    );
    assert.deepEqual(httpsSelected.map((c) => c.name), ["valid"]);

    const httpSelected = selectCookiesForRequest(
      cookies,
      "http://cloud.example.com/file.zip",
      "http://cloud.example.com/",
      { nowMs }
    );
    assert.equal(httpSelected.length, 0);
  });

  it("merges captured Cookie header with selected cookies without duplicating names", () => {
    const merged = mergeCookieHeaders("a=1; b=2", [
      { name: "b", value: "override", domain: "x.com", hostOnly: true, path: "/", secure: true },
      { name: "__Host-strict", value: "3", domain: "x.com", hostOnly: true, path: "/", secure: true }
    ]);
    assert.equal(merged, "a=1; b=2; __Host-strict=3");
  });
});
