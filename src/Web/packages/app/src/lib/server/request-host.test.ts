import { describe, expect, it, vi } from "vitest";
import {
  SETUP_TENANT_COOKIE,
  extractTenantSlug,
  getEffectiveHost,
  isShareHost,
  setupSlugToPrepend,
  withSetupSlug,
} from "./request-host";

describe("isShareHost", () => {
  it("matches the {token}.share.{baseDomain} form", () => {
    expect(isShareHost("k7m2q9x4r3wt.share.nocturne.run")).toBe(true);
    expect(isShareHost("k7m2q9x4r3wt.share.localhost:1612")).toBe(true);
    expect(isShareHost("ABCDEF123456.SHARE.nocturne.run")).toBe(true);
  });

  it("rejects bare tenant hosts and the apex", () => {
    expect(isShareHost("rhys.nocturne.run")).toBe(false);
    expect(isShareHost("as-notrune.nocturne.run")).toBe(false);
    expect(isShareHost("nocturne.run")).toBe(false);
  });

  it("rejects a slug that merely contains 'share'", () => {
    expect(isShareHost("myshare.nocturne.run")).toBe(false);
    expect(isShareHost("shared.nocturne.run")).toBe(false);
  });

  it("matches with a port or trailing dot", () => {
    expect(isShareHost("abc.share.nocturne.run:443")).toBe(true);
    expect(isShareHost("abc.share.nocturne.run.")).toBe(true);
  });

  it("rejects the literal share label without a token", () => {
    expect(isShareHost("share.nocturne.run")).toBe(false);
  });

  it("handles null and undefined", () => {
    expect(isShareHost(null)).toBe(false);
    expect(isShareHost(undefined)).toBe(false);
  });
});

describe("extractTenantSlug", () => {
  it("strips a two-label base domain", () => {
    expect(extractTenantSlug("rhys.nocturne.run", "nocturne.run")).toBe("rhys");
  });

  it("returns null on the apex", () => {
    expect(extractTenantSlug("nocturne.run", "nocturne.run")).toBeNull();
  });

  // A base domain may have any number of labels. These two cases are what
  // hostname label-counting got wrong: it read the apex's own first label as a
  // tenant slug.
  it("strips a base domain with more than two labels", () => {
    expect(extractTenantSlug("bob.nocturne.example.com", "nocturne.example.com")).toBe("bob");
  });

  it("returns null on the apex of a base domain with more than two labels", () => {
    expect(extractTenantSlug("nocturne.example.com", "nocturne.example.com")).toBeNull();
  });

  it("returns null for a host outside the base domain", () => {
    expect(extractTenantSlug("bob.example.com", "nocturne.example.com")).toBeNull();
    expect(extractTenantSlug("evil-nocturne.run", "nocturne.run")).toBeNull();
  });

  it("ignores ports on either side", () => {
    expect(extractTenantSlug("sleepy.nocturne.localhost:1612", "nocturne.localhost:1612")).toBe(
      "sleepy"
    );
    expect(extractTenantSlug("sleepy.nocturne.localhost", "nocturne.localhost:1612")).toBe(
      "sleepy"
    );
  });

  // Matches SubdomainParser: the suffix compares case-insensitively, but the
  // slug keeps the host's casing because the tenant lookup is case-sensitive.
  it("matches the suffix case-insensitively and preserves the slug's case", () => {
    expect(extractTenantSlug("RHYS.Nocturne.Run", "nocturne.run")).toBe("RHYS");
  });

  it("returns the share host's token-and-label rather than a tenant", () => {
    expect(extractTenantSlug("tok.share.nocturne.run", "nocturne.run")).toBe("tok.share");
  });

  it("returns null when the base domain is missing", () => {
    expect(extractTenantSlug("rhys.nocturne.run", null)).toBeNull();
    expect(extractTenantSlug("rhys.nocturne.run", "")).toBeNull();
    expect(extractTenantSlug(null, "nocturne.run")).toBeNull();
  });
});

describe("setupSlugToPrepend", () => {
  /** A browser presenting the setup cookie left by whoever last ran the wizard here. */
  const setupCookie = {
    get: (name: string) => (name === SETUP_TENANT_COOKIE ? "acme" : undefined),
  };

  const noCookies = { get: () => undefined };

  it("names the setup tenant on a host that does not start with it", () => {
    expect(setupSlugToPrepend("nocturne.run", setupCookie)).toBe("acme");
  });

  it("names nothing without the setup cookie", () => {
    expect(setupSlugToPrepend("nocturne.run", noCookies)).toBeNull();
  });

  it("names nothing on the setup tenant's own host", () => {
    expect(setupSlugToPrepend("acme.nocturne.run", setupCookie)).toBeNull();
  });

  it("still names the setup tenant on a host that only shares its first letters", () => {
    expect(setupSlugToPrepend("acmeco.nocturne.run", setupCookie)).toBe("acme");
  });

  it("names nothing without a host", () => {
    expect(setupSlugToPrepend(null, setupCookie)).toBeNull();
  });

  it("leaves a share host alone, whatever the browser carries", () => {
    expect(setupSlugToPrepend("k7m2q9x4r3wt.share.nocturne.run", setupCookie)).toBeNull();
  });

  it("leaves the wrapped host alone, so the API sees the exact host it serves links on", () => {
    vi.stubEnv("BASE_DOMAIN", "nocturne.run");
    try {
      expect(setupSlugToPrepend("wrapped.nocturne.run", setupCookie)).toBeNull();
    } finally {
      vi.unstubAllEnvs();
    }
  });
});

describe("withSetupSlug", () => {
  it("keeps the apex of a single-site install, which already resolves the setup tenant", () => {
    expect(withSetupSlug("nocturne.run", "acme", "acme")).toBe("nocturne.run");
  });

  it("names the setup tenant's host on an apex that resolves no tenant (multi-site)", () => {
    expect(withSetupSlug("nocturne.run", "acme", null)).toBe("acme.nocturne.run");
    expect(withSetupSlug("nocturne.run", "acme", undefined)).toBe("acme.nocturne.run");
  });

  it("names the setup tenant's host on an apex that resolves another tenant", () => {
    expect(withSetupSlug("nocturne.run", "acme", "other")).toBe("acme.nocturne.run");
  });
});

describe("getEffectiveHost", () => {
  it("is the host the hooks resolved for the request", () => {
    expect(getEffectiveHost({ effectiveHost: "acme.nocturne.run" })).toBe("acme.nocturne.run");
    expect(getEffectiveHost({ effectiveHost: null })).toBeNull();
  });
});
