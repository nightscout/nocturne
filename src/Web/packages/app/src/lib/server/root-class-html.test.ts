import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: false, dev: false }));
vi.mock("$app/state", () => ({}));
vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

const { renderRootClasses } = await import("./root-class-html");

const PAGE = '<!doctype html><html lang="en" class="dark"><head></head><body></body></html>';

const prefsCookie = (prefs: unknown) => encodeURIComponent(JSON.stringify(prefs));
const cookiesOf = (value: string | undefined) => ({
  get: (name: string) => (name === "nocturne-prefs" ? value : undefined),
});
const member = (preferences?: object) =>
  ({
    isShareHost: false,
    isAuthenticated: true,
    isGuestSession: false,
    user: { preferences },
  }) as unknown as App.Locals;
const anonymous = {
  isShareHost: false,
  isAuthenticated: false,
  isGuestSession: false,
} as unknown as App.Locals;
const shareOf = (tenantPresentation?: object) =>
  ({
    isShareHost: true,
    isAuthenticated: false,
    isGuestSession: false,
    tenantPresentation,
  }) as unknown as App.Locals;
const guestOf = (tenantPresentation: object) =>
  ({
    isShareHost: false,
    isAuthenticated: true,
    isGuestSession: true,
    tenantPresentation,
  }) as unknown as App.Locals;
const render = (value: string | undefined) => renderRootClasses(PAGE, cookiesOf(value), anonymous);

describe("renderRootClasses", () => {
  it("drops the dark class from the shipped app.html", () => {
    const appHtml = readFileSync(new URL("../../app.html", import.meta.url), "utf8");
    const html = renderRootClasses(
      appHtml,
      { get: () => prefsCookie({ colorScheme: "light" }) },
      anonymous
    );
    expect(appHtml).toContain('class="dark"');
    expect(html).not.toContain('class="dark"');
  });

  it("renders a light scheme without the dark class, naming the surface the watercolour stills show", () => {
    const html = render(prefsCookie({ glucoseUnits: "mmol", colorScheme: "light" }));
    expect(html).not.toContain("dark");
    expect(html).toContain('<html lang="en" data-nwc-surface="light">');
  });

  it.each([
    ["dark", prefsCookie({ colorScheme: "dark" })],
    ["system", prefsCookie({ colorScheme: "system" })],
    ["a missing cookie", undefined],
    ["a cookie without a scheme", prefsCookie({ glucoseUnits: "mmol" })],
    ["an unknown scheme", prefsCookie({ colorScheme: "sepia" })],
    ["a non-string scheme", prefsCookie({ colorScheme: 1 })],
    ["malformed JSON", "%7Bnot-json"],
    ["a malformed escape", "%E0%A4%A"],
    ["a non-object payload", prefsCookie("light")],
  ])("keeps the dark class for %s", (_, value) => {
    expect(render(value)).toBe(PAGE);
  });
});

describe("range palette class", () => {
  const html = (cookie: object | undefined, locals = anonymous) =>
    renderRootClasses(PAGE, cookiesOf(cookie && prefsCookie(cookie)), locals);

  it("adds the distinct palette's class from the device cookie", () => {
    expect(html({ glucoseRangePalette: "clarity" })).toContain(
      '<html lang="en" class="dark range-palette-clarity">'
    );
  });

  it("keeps it beside a light scheme", () => {
    expect(html({ colorScheme: "light", glucoseRangePalette: "clarity" })).toContain(
      '<html lang="en" class="range-palette-clarity" data-nwc-surface="light">'
    );
  });

  it("adds it from the member's saved preference", () => {
    expect(html(undefined, member({ glucoseRangePalette: "clarity" }))).toContain(
      "range-palette-clarity"
    );
  });

  it("lets the member's saved preference win over the cookie", () => {
    expect(html({ glucoseRangePalette: "clarity" }, member({ glucoseRangePalette: "theme" }))).toBe(
      PAGE
    );
  });

  it("ignores the viewer's cookie on a share host", () => {
    expect(html({ glucoseRangePalette: "clarity" }, shareOf())).toBe(PAGE);
  });

  it("draws a share with its owner's palette", () => {
    expect(html(undefined, shareOf({ glucoseRangePalette: "clarity" }))).toContain(
      "range-palette-clarity"
    );
  });

  it.each([
    ["the theme palette", { glucoseRangePalette: "theme" }],
    ["no palette", { colorScheme: "dark" }],
    ["an unknown palette", { glucoseRangePalette: "neon" }],
    ["no cookie", undefined],
  ])("adds no class for %s", (_, cookie) => {
    expect(html(cookie)).toBe(PAGE);
  });
});

describe("colour theme class", () => {
  const html = (cookie: object | undefined, locals = anonymous) =>
    renderRootClasses(PAGE, cookiesOf(cookie && prefsCookie(cookie)), locals);

  it.each([
    ["trio", "trio-theme"],
    ["aaps", "aaps-theme"],
  ])("adds the %s theme's class from the device cookie", (colorTheme, className) => {
    expect(html({ colorTheme })).toBe(
      `<!doctype html><html lang="en" class="dark ${className}"><head></head><body></body></html>`
    );
  });

  it("adds the classic theme's class", () => {
    expect(html({ colorTheme: "classic" })).toContain(
      '<html lang="en" class="dark classic-theme">'
    );
  });

  it("adds no class for the default theme", () => {
    expect(html({ colorTheme: "nocturne" })).toBe(PAGE);
  });

  it.each([
    ["no theme", { colorScheme: "dark" }],
    ["an unknown theme", { colorTheme: "sepia" }],
    ["no cookie", undefined],
  ])("adds no class for %s", (_, cookie) => {
    expect(html(cookie)).toBe(PAGE);
  });

  it("keeps it beside a light scheme and the range palette", () => {
    expect(
      html({
        colorTheme: "trio",
        colorScheme: "light",
        glucoseRangePalette: "clarity",
      })
    ).toContain(
      '<html lang="en" class="trio-theme range-palette-clarity" data-nwc-surface="light">'
    );
  });

  it("adds it from the member's saved preference, which wins over the cookie", () => {
    expect(html({ colorTheme: "trio" }, member({ colorTheme: "aaps" }))).toContain(
      'class="dark aaps-theme"'
    );
    expect(html({ colorTheme: "trio" }, member({ colorTheme: "nocturne" }))).toBe(PAGE);
  });

  it("ignores the viewer's cookie on a share host", () => {
    expect(html({ colorTheme: "trio" }, shareOf())).toBe(PAGE);
  });

  it("draws a share with its owner's theme", () => {
    expect(html({ colorTheme: "aaps" }, shareOf({ colorTheme: "trio" }))).toContain(
      'class="dark trio-theme"'
    );
  });

  it("draws a guest with the tenant's theme where the guest has chosen none", () => {
    expect(html(undefined, guestOf({ colorTheme: "trio" }))).toContain('class="dark trio-theme"');
  });

  it("keeps a guest's own theme over the tenant's", () => {
    expect(html({ colorTheme: "aaps" }, guestOf({ colorTheme: "trio" }))).toContain(
      'class="dark aaps-theme"'
    );
  });
});

describe("surface of a theme that is dark by itself", () => {
  const html = (cookie: object) =>
    renderRootClasses(PAGE, cookiesOf(prefsCookie(cookie)), anonymous);

  it("names the dark surface for nightscout beside a stored light scheme", () => {
    const rendered = html({ colorTheme: "nightscout", colorScheme: "light" });
    expect(rendered).toContain('<html lang="en" class="nightscout-theme" data-nwc-surface="dark">');
    expect(rendered).not.toContain('data-nwc-surface="light"');
  });

  it.each(["dark", "system"])(
    "names the dark surface for nightscout beside a %s scheme",
    (colorScheme) => {
      expect(html({ colorTheme: "nightscout", colorScheme })).toContain(
        '<html lang="en" class="dark nightscout-theme" data-nwc-surface="dark">'
      );
    }
  );

  it("names the dark surface for nightscout with no stored scheme", () => {
    expect(html({ colorTheme: "nightscout" })).toContain(
      '<html lang="en" class="dark nightscout-theme" data-nwc-surface="dark">'
    );
  });

  it.each(["dark", "system"])(
    "names no surface for a theme with a light block beside a %s scheme",
    (colorScheme) => {
      expect(html({ colorTheme: "trio", colorScheme })).toContain(
        '<html lang="en" class="dark trio-theme"><head>'
      );
    }
  );

  it("keeps the light surface for a theme with a light block", () => {
    expect(html({ colorTheme: "trio", colorScheme: "light" })).toContain(
      '<html lang="en" class="trio-theme" data-nwc-surface="light">'
    );
  });
});
