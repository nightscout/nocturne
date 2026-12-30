import { render } from "vitest-browser-svelte";
import { page as browser } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { tick } from "svelte";
import { error } from "@sveltejs/kit";
import { page } from "$app/state";
import {
  createQueryResource,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { tryToLeave } from "#lib/test-stubs/app-navigation.js";
import { formatMediumDate } from "#lib/utils/formatting.js";
import { accessEndDate, accessEndInstant } from "./access-end.js";

// The framework registers a query instance from an `$effect.pre` created wherever the query was
// constructed, and a command's single-flight refresh reaches only the instances still registered.
// Modelling that here is what makes the card's `$derived`-held query observable: a query the
// component has stopped consuming is released, and the refresh below then has nothing to write to.
let registered = 0;

// Sixteen bullets and a sixteen-character token, matching ShareTokenGenerator.TokenLength;
// the component only echoes what it is handed, so a shorter fixture would still pass while
// documenting a shape the server never sends.
const REDACTED_URL = `https://${"•".repeat(16)}.share.example.com`;
const PLAIN_URL = "https://abcdefghjkmnpqrs.share.example.com";

/** The share read as the wire carries it: absent URLs are `null`. */
interface ShareState {
  enabled: boolean;
  url: string | null;
  redactedUrl: string | null;
  canReveal: boolean;
  fullHistory: boolean;
  scopes: string[];
  shareableScopes: string[];
  newLinkScopes: string[];
  linkCreatedAt: string | null;
  lastAccessedAt: string | null;
  callerAccessEndsAt: string | null;
  callerMayNotAddScopes?: boolean;
  callerMayNotShareScopes?: string[];
}

const SHAREABLE_SCOPES = [
  "alerts.read",
  "devices.read",
  "food.read",
  "glucose.read",
  "heartrate.read",
  "reports.read",
  "stepcount.read",
  "treatments.read",
];

const enabledShare: ShareState = {
  enabled: true,
  url: null,
  redactedUrl: REDACTED_URL,
  canReveal: true,
  fullHistory: false,
  scopes: ["glucose.read"],
  shareableScopes: SHAREABLE_SCOPES,
  newLinkScopes: ["glucose.read"],
  linkCreatedAt: "2026-12-01T08:00:00.123456Z",
  lastAccessedAt: null,
  callerAccessEndsAt: null,
};
const disabledShare: ShareState = {
  enabled: false,
  url: null,
  redactedUrl: null,
  canReveal: false,
  fullHistory: false,
  scopes: [],
  shareableScopes: SHAREABLE_SCOPES,
  newLinkScopes: ["glucose.read"],
  linkCreatedAt: null,
  lastAccessedAt: null,
  callerAccessEndsAt: null,
};

let share = $state.raw<ShareState>(enabledShare);
let readState: "answered" | "loading" | "failed" = "answered";

function registerShareQuery() {
  registered += 1;
  $effect.pre(() => () => {
    registered -= 1;
  });
  if (readState === "loading") return createQueryResource(() => new Promise<ShareState>(() => {}));
  if (readState === "failed") return remoteQueryError<ShareState>(new Error("unreachable"));
  return remoteQuery(() => share, {
    refresh: async () => {
      if (refreshFails) throw new Error("unreachable");
      if (turnedOffElsewhere) share = disabledShare;
      if (madeElsewhere) share = madeElsewhere;
    },
  });
}

/** The link was turned off in another tab, which this card learns when it reads the link again. */
let turnedOffElsewhere = false;
let refreshFails = false;
const refuseWhenOff = async () => {
  if (turnedOffElsewhere) error(409, "Refused.", { code: "share_link_off" });
};
/** The link another tab made, which this card learns when it reads the link again. */
let madeElsewhere: ShareState | null = null;
const setShareLinkFullHistory = vi.fn(async () => {
  await refuseWhenOff();
  if (madeElsewhere) share = madeElsewhere;
});
interface ScopeRequest {
  scope: string;
  request: { shared: boolean };
}
/** Changes that category alone of what the link shares now, which this card may not have read. */
const setShareLinkScope = vi.fn(async ({ scope, request }: ScopeRequest) => {
  await refuseWhenOff();
  const now = madeElsewhere ?? share;
  const others = now.scopes.filter((s) => s !== scope);
  share = { ...now, scopes: request.shared ? [...others, scope] : others };
});

const NEW_URL = "https://srqpnmkjhgfedcba.share.example.com";
const newerShare: ShareState = { ...enabledShare, linkCreatedAt: "2026-12-01T09:00:00.654321Z" };
interface RotateRequest {
  replace: boolean;
  linkCreatedAt?: string;
}
const rotateShareLink = vi.fn(async (request: RotateRequest): Promise<ShareState> => {
  if (request.replace) await refuseWhenOff();
  else if (madeElsewhere) error(409, "Refused.", { code: "share_link_on" });
  if (madeElsewhere && request.linkCreatedAt !== madeElsewhere.linkCreatedAt)
    error(409, "Refused.", { code: "share_link_replaced" });
  share = newerShare;
  return { ...newerShare, url: NEW_URL };
});

let disableCall: Promise<unknown> | null = null;

const disableShareLink = vi.fn(() => {
  disableCall = (async () => {
    // A round trip, so the optimistic override has flushed before the refresh comes back.
    await tick();
    if (registered > 0) share = disabledShare;
    return disabledShare;
  })();
  return disableCall;
});

let revealResult: ShareState = { ...enabledShare, url: PLAIN_URL, canReveal: true };
const revealShareLink = vi.fn(async () => revealResult);

/** Another tab makes a new link, of which this card has read nothing yet. */
function replaceElsewhere(made: ShareState = newerShare) {
  madeElsewhere = made;
  revealResult = { ...made, url: NEW_URL };
}

/**
 * Collects what is copied. defineProperty, since navigator.clipboard is getter-only in a real
 * browser.
 */
function stubClipboard(writeText?: (text: string) => Promise<void>): string[] {
  const copied: string[] = [];
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: { writeText: writeText ?? (async (text: string) => void copied.push(text)) },
  });
  return copied;
}

vi.mock("#lib/api/generated/shareLinks.generated.remote.js", () => ({
  getShareLink: () => registerShareQuery(),
  disableShareLink: () => disableShareLink(),
  revealShareLink: () => revealShareLink(),
  rotateShareLink: (request: RotateRequest) => rotateShareLink(request),
  setShareLinkFullHistory: () => setShareLinkFullHistory(),
  setShareLinkScope: (change: ScopeRequest) => setShareLinkScope(change),
}));

import PublicAccessCard from "./PublicAccessCard.svelte";

async function regenerate() {
  await browser.getByRole("button", { name: "Regenerate" }).click();
  await expect
    .element(browser.getByText("Regenerating invalidates the current link immediately."))
    .toBeVisible();
  await browser.getByRole("button", { name: "Regenerate" }).last().click();
}

describe("PublicAccessCard", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    registered = 0;
    disableCall = null;
    turnedOffElsewhere = false;
    refreshFails = false;
    madeElsewhere = null;
    share = enabledShare;
    readState = "answered";
    revealResult = { ...enabledShare, url: PLAIN_URL, canReveal: true };
    page.data = { effectivePermissions: ["*"] };
  });

  it("settles on the off state after turning public access off", async () => {
    await render(PublicAccessCard);

    await expect.element(browser.getByTestId("public-access-window")).toBeVisible();

    await browser.getByTestId("public-access-toggle").click();

    await vi.waitFor(() => expect(disableCall).not.toBeNull());
    await disableCall;
    await tick();
    await tick();

    expect(document.querySelector('[data-testid="public-access-window"]')).toBeNull();
    expect(document.body.textContent).toContain("Public access is off.");
  });

  it("says what a new link shares, as the API answers it, before public access is turned on", async () => {
    share = { ...disabledShare, newLinkScopes: ["glucose.read", "heartrate.read"] };
    await render(PublicAccessCard);

    await expect
      .element(browser.getByTestId("public-access-new-link"))
      .toMatchTextContent(
        "A new link shares data from the last 24 hours: Blood glucose and Heart rate."
      );
    await expect.element(browser.getByTestId("public-access-toggle")).toBeEnabled();
  });

  it("offers no category and no time window while the link is off", async () => {
    share = disabledShare;
    await render(PublicAccessCard);

    await expect.element(browser.getByTestId("public-access-new-link")).toBeVisible();
    expect(browser.getByRole("switch").elements()).toHaveLength(1);
    expect(browser.getByRole("radio").elements()).toHaveLength(0);
  });

  it.each([
    ["a category", "switch", "Treatments", setShareLinkScope],
    ["the time window", "radio", "All history", setShareLinkFullHistory],
  ] as const)(
    "says that a change to %s was not saved when the link is off, and shows it as off",
    async (_name, role, name, command) => {
      turnedOffElsewhere = true;
      await render(PublicAccessCard);

      await browser.getByRole(role, { name }).click();

      await expect
        .element(browser.getByText("Public access is off, so your change was not saved."))
        .toBeVisible();
      await expect.element(browser.getByTestId("public-access-new-link")).toBeVisible();
      await expect.element(browser.getByTestId("public-access-toggle")).not.toBeChecked();
      expect(document.querySelector('[data-testid="public-access-window"]')).toBeNull();
      expect(command).toHaveBeenCalledTimes(1);
    }
  );

  it("does not turn public access on again when the link to regenerate is off", async () => {
    turnedOffElsewhere = true;
    await render(PublicAccessCard);

    await regenerate();

    await expect
      .element(browser.getByText("Public access is off, so there is no link to replace."))
      .toBeVisible();
    await expect.element(browser.getByTestId("public-access-new-link")).toBeVisible();
    await expect.element(browser.getByTestId("public-access-toggle")).not.toBeChecked();
    expect(rotateShareLink.mock.calls).toEqual([
      [{ replace: true, linkCreatedAt: enabledShare.linkCreatedAt }],
    ]);
  });

  it("shows the new link after it regenerates one that is on", async () => {
    await render(PublicAccessCard);

    await regenerate();

    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
    expect(rotateShareLink.mock.calls).toEqual([
      [{ replace: true, linkCreatedAt: enabledShare.linkCreatedAt }],
    ]);
  });

  it("does not replace a link made in another tab until it shows that link", async () => {
    await render(PublicAccessCard);
    replaceElsewhere({ ...newerShare, scopes: ["glucose.read", "treatments.read"] });

    await regenerate();

    await expect
      .element(browser.getByText("The link was replaced elsewhere, so nothing was changed."))
      .toBeVisible();
    await expect.element(browser.getByRole("switch", { name: "Treatments" })).toBeChecked();
    expect(document.body.textContent).not.toContain(NEW_URL);
    expect(browser.getByText("Regenerating invalidates").elements()).toHaveLength(0);
    expect(share).toBe(madeElsewhere);

    await regenerate();

    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
    expect(browser.getByText("The link was replaced elsewhere").elements()).toHaveLength(0);
    expect(rotateShareLink.mock.calls).toEqual([
      [{ replace: true, linkCreatedAt: enabledShare.linkCreatedAt }],
      [{ replace: true, linkCreatedAt: newerShare.linkCreatedAt }],
    ]);
  });

  const REPLACED = "The link was replaced elsewhere, so nothing was changed.";

  it("does not ask for a second confirm when the new link could not be read", async () => {
    refreshFails = true;
    await render(PublicAccessCard);
    replaceElsewhere();

    await regenerate();

    await expect
      .element(browser.getByText(`${REPLACED} The new link could not be loaded. Reload the page.`))
      .toBeVisible();
  });

  it.each([
    ["a category", { callerMayNotShareScopes: ["treatments.read"] }],
    ["the history", { callerMayNotAddScopes: true }],
  ])(
    "does not ask for a second confirm from a person who may not share %s",
    async (_what, held) => {
      await render(PublicAccessCard);
      replaceElsewhere({ ...newerShare, scopes: ["glucose.read", "treatments.read"], ...held });

      await regenerate();

      await expect.element(browser.getByText(REPLACED, { exact: true })).toBeVisible();
      await expect.element(browser.getByRole("button", { name: "Regenerate" })).toBeDisabled();
      expect(browser.getByText("select Regenerate again").elements()).toHaveLength(0);
    }
  );

  it("says that public access is off when the link that replaced it was turned off", async () => {
    rotateShareLink.mockImplementationOnce(async () =>
      error(409, "Refused.", { code: "share_link_replaced" })
    );
    await render(PublicAccessCard);
    turnedOffElsewhere = true;

    await regenerate();

    await expect
      .element(browser.getByText("Public access is off, so there is no link to replace."))
      .toBeVisible();
    expect(browser.getByText(REPLACED).elements()).toHaveLength(0);
  });

  it("says that the link was replaced when a try without an answer finds a newer link", async () => {
    rotateShareLink.mockImplementationOnce(async () => {
      madeElsewhere = newerShare;
      throw new Error("The answer was lost.");
    });
    await render(PublicAccessCard);
    await regenerate();
    await expect
      .element(
        browser.getByText(
          "The link was replaced. To replace the link that is on now, select Regenerate again.",
          { exact: true }
        )
      )
      .toBeVisible();

    await regenerate();

    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
  });

  it.each([
    ["the link is the same", false],
    ["the link could not be read", true],
  ])("asks to try again after a try without an answer when %s", async (_state, unreadable) => {
    rotateShareLink.mockImplementationOnce(async () => {
      throw new Error("The answer was lost.");
    });
    await render(PublicAccessCard);
    if (unreadable) {
      refreshFails = true;
      replaceElsewhere();
    }

    await regenerate();

    await expect
      .element(browser.getByText("Could not regenerate the link. Try again."))
      .toBeVisible();
  });

  it("does not take the older link for a new one when the read after a refusal failed", async () => {
    rotateShareLink.mockImplementationOnce(async () => ({ ...newerShare, url: NEW_URL }));
    await render(PublicAccessCard);
    await regenerate();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
    replaceElsewhere({ ...newerShare, linkCreatedAt: "2026-12-01T10:00:00.111222Z" });
    refreshFails = true;

    await regenerate();

    await expect
      .element(browser.getByText("The new link could not be loaded. Reload the page."))
      .toBeVisible();
  });

  it("closes the question when the card reads another link", async () => {
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Regenerate" }).click();
    const question = browser.getByText("Regenerating invalidates the current link immediately.");
    await expect.element(question).toBeVisible();

    share = newerShare;

    await vi.waitFor(() => expect(question.elements()).toHaveLength(0));
  });

  it("replaces the link it made itself when the read after it failed", async () => {
    rotateShareLink.mockImplementationOnce(async () => ({ ...newerShare, url: NEW_URL }));
    await render(PublicAccessCard);
    await regenerate();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);

    await regenerate();

    await vi.waitFor(() =>
      expect(rotateShareLink).toHaveBeenLastCalledWith({
        replace: true,
        linkCreatedAt: newerShare.linkCreatedAt,
      })
    );
  });

  it("does not say that it replaces a link when it turns public access on", async () => {
    share = disabledShare;
    await render(PublicAccessCard);

    await browser.getByTestId("public-access-toggle").click();

    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
    expect(rotateShareLink.mock.calls).toEqual([[{ replace: false }]]);
  });

  it("does not replace a link that another tab turned on, and shows it as on", async () => {
    share = disabledShare;
    replaceElsewhere();
    const onEnabled = vi.fn();
    await render(PublicAccessCard, { onEnabled });

    await browser.getByTestId("public-access-toggle").click();

    await expect
      .element(browser.getByText("Public access is already on, so the link was not replaced."))
      .toBeVisible();
    await expect.element(browser.getByTestId("public-access-toggle")).toBeChecked();
    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();
    expect(rotateShareLink.mock.calls).toEqual([[{ replace: false }]]);
    expect(onEnabled).toHaveBeenCalledTimes(1);

    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
  });

  it("copies the link that works now, not the one it showed before another tab replaced it", async () => {
    const copied = stubClipboard();
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
    replaceElsewhere();

    await browser.getByRole("button", { name: "Copy" }).click();

    await vi.waitFor(() => expect(copied).toEqual([NEW_URL]));
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
  });

  it.each([
    { when: "later", linkCreatedAt: newerShare.linkCreatedAt },
    { when: "by a server whose clock is behind", linkCreatedAt: "2026-12-01T07:00:00.000Z" },
  ])(
    "says what the link it copies shares when another tab made that link $when",
    async ({ linkCreatedAt }) => {
      const copied = stubClipboard();
      await render(PublicAccessCard);
      await expect.element(browser.getByText("the last 24 hours", { exact: true })).toBeVisible();
      replaceElsewhere({ ...enabledShare, linkCreatedAt, fullHistory: true });

      await browser.getByRole("button", { name: "Copy" }).click();

      await vi.waitFor(() => expect(copied).toEqual([NEW_URL]));
      await expect.element(browser.getByText("your entire history", { exact: true })).toBeVisible();
      await browser.getByRole("button", { name: "Show the link" }).click();
      await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
    }
  );

  it("copies nothing, and says so, when the link it was given was replaced meanwhile", async () => {
    const copied = stubClipboard();
    await render(PublicAccessCard);
    madeElsewhere = newerShare;
    await browser.getByRole("radio", { name: "All history" }).click();

    await browser.getByRole("button", { name: "Copy" }).click();

    await expect.element(browser.getByText("Could not copy the link. Try again.")).toBeVisible();
    expect(copied).toEqual([]);
  });

  it("copies nothing when it cannot read what another tab's link shares, and says so", async () => {
    const copied = stubClipboard();
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toBeVisible();
    replaceElsewhere({ ...newerShare, fullHistory: true });
    refreshFails = true;

    await browser.getByRole("button", { name: "Copy" }).click();

    await expect.element(browser.getByText("Could not copy the link. Try again.")).toBeVisible();
    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();
    expect(copied).toEqual([]);
  });

  it("copies nothing when another tab's link was turned off before the card could read it", async () => {
    const copied = stubClipboard();
    await render(PublicAccessCard);
    replaceElsewhere();
    turnedOffElsewhere = true;
    madeElsewhere = null;

    await browser.getByRole("button", { name: "Copy" }).click();

    await expect
      .element(browser.getByText("Public access is off, so there is no link to show or copy."))
      .toBeVisible();
    await expect.element(browser.getByTestId("public-access-toggle")).not.toBeChecked();
    expect(copied).toEqual([]);
  });

  it("does not show the old link while it turns on a link that was turned off elsewhere", async () => {
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
    madeElsewhere = disabledShare;
    await browser.getByRole("radio", { name: "All history" }).click();
    await expect.element(browser.getByTestId("public-access-toggle")).not.toBeChecked();
    rotateShareLink.mockImplementationOnce(() => new Promise(() => {}));

    await browser.getByTestId("public-access-toggle").click();

    await expect.element(browser.getByTestId("public-access-toggle")).toBeChecked();
    expect(document.body.textContent).not.toContain(PLAIN_URL);
  });

  it("takes a link off the screen once it reads that another tab replaced it", async () => {
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
    replaceElsewhere();

    await browser.getByRole("radio", { name: "All history" }).click();

    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();
    expect(document.body.textContent).not.toContain(PLAIN_URL);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
  });

  it("copies the new link without putting it on screen after the replaced one left it", async () => {
    const copied = stubClipboard();
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
    replaceElsewhere();
    await browser.getByRole("radio", { name: "All history" }).click();
    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();

    await browser.getByRole("button", { name: "Copy" }).click();

    await vi.waitFor(() => expect(copied).toEqual([NEW_URL]));
    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();
    expect(document.body.textContent).not.toContain(NEW_URL);
  });

  it("copies nothing when the link cannot be read, and says so", async () => {
    const copied = stubClipboard();
    await render(PublicAccessCard);
    await browser.getByRole("button", { name: "Show the link" }).click();
    await expect.element(browser.getByTestId("public-access-url")).toBeVisible();
    revealShareLink.mockRejectedValueOnce(new Error("unreachable"));

    await browser.getByRole("button", { name: "Copy" }).click();

    await expect.element(browser.getByText("Could not copy the link. Try again.")).toBeVisible();
    expect(copied).toEqual([]);
  });

  it("says how to copy the link when the browser refuses the clipboard", async () => {
    stubClipboard(() => Promise.reject(new Error("denied")));
    await render(PublicAccessCard);

    await browser.getByRole("button", { name: "Copy" }).click();

    await expect
      .element(
        browser.getByText(
          "Could not copy to the clipboard. Show the link, then select it and copy it manually."
        )
      )
      .toBeVisible();

    await browser.getByRole("button", { name: "Show the link" }).click();
    await browser.getByRole("button", { name: "Copy" }).click();
    await expect
      .element(
        browser.getByText("Could not copy to the clipboard. Select the link and copy it manually.")
      )
      .toBeVisible();
  });

  it("still copies the link it made when the server cannot show that link again", async () => {
    const copied = stubClipboard();
    const unreadable = { ...newerShare, canReveal: false };
    rotateShareLink.mockImplementationOnce(async () => {
      share = unreadable;
      return { ...unreadable, url: NEW_URL };
    });
    revealResult = unreadable;
    await render(PublicAccessCard);
    await regenerate();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);

    await browser.getByRole("button", { name: "Copy" }).click();

    await vi.waitFor(() => expect(copied).toEqual([NEW_URL]));
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(NEW_URL);
  });

  it.each(["Show the link", "Copy"])(
    "says that there is no link for %s when it is off, and shows it as off",
    async (name) => {
      turnedOffElsewhere = true;
      revealResult = disabledShare;
      await render(PublicAccessCard);

      await browser.getByRole("button", { name }).click();

      await expect
        .element(browser.getByText("Public access is off, so there is no link to show or copy."))
        .toBeVisible();
      await expect.element(browser.getByTestId("public-access-new-link")).toBeVisible();
      await expect.element(browser.getByTestId("public-access-toggle")).not.toBeChecked();
      expect(document.body.textContent).not.toContain("Nocturne can no longer show you");
    }
  );

  it("describes a new link with 24 hours while a change to the time window still runs", async () => {
    turnedOffElsewhere = true;
    let refuseCategory!: () => void;
    setShareLinkScope.mockImplementationOnce(() =>
      new Promise<void>((resolve) => (refuseCategory = resolve)).then(refuseWhenOff)
    );
    let refuseWindow!: () => void;
    setShareLinkFullHistory.mockImplementationOnce(() =>
      new Promise<void>((resolve) => (refuseWindow = resolve)).then(refuseWhenOff)
    );
    await render(PublicAccessCard);

    await browser.getByRole("switch", { name: "Treatments" }).click();
    await browser.getByRole("radio", { name: "All history" }).click();
    await expect.poll(() => setShareLinkFullHistory.mock.calls.length).toBe(1);
    refuseCategory();

    await expect
      .element(browser.getByTestId("public-access-new-link"))
      .toMatchTextContent("A new link shares data from the last 24 hours");
    refuseWindow();
  });

  it("does not describe a new link while one is on", async () => {
    await render(PublicAccessCard);

    await expect.element(browser.getByTestId("public-access-window")).toBeVisible();
    expect(document.querySelector('[data-testid="public-access-new-link"]')).toBeNull();
  });

  it("changes only the category that is switched, when another tab turned one off", async () => {
    share = { ...enabledShare, scopes: ["glucose.read", "food.read"] };
    madeElsewhere = { ...enabledShare, scopes: ["glucose.read"] };
    await render(PublicAccessCard);
    await expect.element(browser.getByRole("switch", { name: "Food" })).toBeChecked();

    await browser.getByRole("switch", { name: "Treatments" }).click();

    await expect.element(browser.getByRole("switch", { name: "Food" })).not.toBeChecked();
    await expect.element(browser.getByRole("switch", { name: "Treatments" })).toBeChecked();
    expect(setShareLinkScope.mock.calls).toEqual([
      [{ scope: "treatments.read", request: { shared: true } }],
    ]);
  });

  it("sends switches in the order they were made, and shows each at once", async () => {
    const answers: (() => void)[] = [];
    const answerLater = async ({ scope, request }: ScopeRequest) => {
      await new Promise<void>((resolve) => answers.push(resolve));
      const others = share.scopes.filter((s) => s !== scope);
      share = { ...share, scopes: request.shared ? [...others, scope] : others };
    };
    setShareLinkScope
      .mockImplementationOnce(answerLater)
      .mockImplementationOnce(answerLater)
      .mockImplementationOnce(answerLater);
    await render(PublicAccessCard);
    const treatments = browser.getByRole("switch", { name: "Treatments" });
    const food = browser.getByRole("switch", { name: "Food" });

    await treatments.click();
    await food.click();
    await treatments.click();

    await expect.element(food).toBeChecked();
    await expect.element(treatments).not.toBeChecked();
    await expect.poll(() => answers.length).toBe(1);
    answers[0]();
    await expect.poll(() => answers.length).toBe(2);
    await expect.element(treatments).not.toBeChecked();
    answers[1]();
    await expect.poll(() => answers.length).toBe(3);
    answers[2]();

    await expect.poll(() => share.scopes).toEqual(["glucose.read", "food.read"]);
    await expect.element(food).toBeChecked();
    await expect.element(treatments).not.toBeChecked();
    expect(setShareLinkScope.mock.calls.map(([call]) => call)).toEqual([
      { scope: "treatments.read", request: { shared: true } },
      { scope: "food.read", request: { shared: true } },
      { scope: "treatments.read", request: { shared: false } },
    ]);
  });

  /** Leaves the first switch unanswered until the returned function is called. */
  function holdFirstSwitch() {
    let answer!: () => void;
    setShareLinkScope.mockImplementationOnce(async () => {
      await new Promise<void>((resolve) => (answer = resolve));
      await refuseWhenOff();
    });
    return () => answer();
  }

  it("does not send a switch that waits to the link that is on after public access was turned off", async () => {
    const answerFirst = holdFirstSwitch();
    await render(PublicAccessCard);
    await browser.getByRole("switch", { name: "Food" }).click();
    await browser.getByRole("switch", { name: "Treatments" }).click();
    const access = browser.getByTestId("public-access-toggle");

    await access.click();
    await expect.element(browser.getByTestId("public-access-new-link")).toBeVisible();
    await access.click();
    await expect.poll(() => rotateShareLink.mock.calls.length).toBe(1);
    answerFirst();

    await expect.element(browser.getByRole("switch", { name: "Treatments" })).not.toBeChecked();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(setShareLinkScope).toHaveBeenCalledTimes(1);
  });

  it("takes back every switch, and sends no other one, when the link was turned off elsewhere", async () => {
    const answerFirst = holdFirstSwitch();
    await render(PublicAccessCard);
    await browser.getByRole("switch", { name: "Food" }).click();
    await browser.getByRole("switch", { name: "Treatments" }).click();

    turnedOffElsewhere = true;
    answerFirst();

    await expect
      .element(browser.getByText("Public access is off, so your change was not saved."))
      .toBeVisible();
    await expect.element(browser.getByTestId("public-access-toggle")).not.toBeChecked();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(setShareLinkScope).toHaveBeenCalledTimes(1);
  });

  it("shows what another tab shares once that made the server refuse a switch", async () => {
    madeElsewhere = {
      ...enabledShare,
      scopes: ["glucose.read", "food.read"],
      callerMayNotShareScopes: ["food.read"],
    };
    setShareLinkScope.mockImplementationOnce(async () => error(403, "You cannot share this."));
    await render(PublicAccessCard);

    await browser.getByRole("switch", { name: "Treatments" }).click();

    await expect.element(browser.getByText("You cannot share this.")).toBeVisible();
    await expect.element(browser.getByRole("switch", { name: "Food" })).toBeChecked();
    await expect.element(browser.getByRole("switch", { name: "Treatments" })).toBeDisabled();
  });

  it("asks before the page is left while a switch is not answered", async () => {
    const answerFirst = holdFirstSwitch();
    await render(PublicAccessCard);
    const leave = () => tryToLeave(null);
    expect(leave()).toBe(false);

    await browser.getByRole("switch", { name: "Food" }).click();
    await expect.poll(leave).toBe(true);
    expect(tryToLeave("/settings")).toBe(false);
    answerFirst();

    await expect.poll(leave).toBe(false);
  });

  it("takes back only the switch that was refused, and still sends the next one", async () => {
    setShareLinkScope.mockImplementationOnce(async () => error(403, "You cannot share this."));
    await render(PublicAccessCard);

    await browser.getByRole("switch", { name: "Treatments" }).click();
    await browser.getByRole("switch", { name: "Food" }).click();

    await expect.element(browser.getByRole("switch", { name: "Treatments" })).not.toBeChecked();
    await expect.element(browser.getByRole("switch", { name: "Food" })).toBeChecked();
    await expect.poll(() => share.scopes).toEqual(["glucose.read", "food.read"]);
  });

  it("names each category the link can share, with what it holds", async () => {
    await render(PublicAccessCard);

    await expect.element(browser.getByLabelText("Blood glucose")).toBeVisible();
    await expect.element(browser.getByText("CGM readings and current value")).toBeVisible();
    await expect.element(browser.getByLabelText("Food & meals")).toBeVisible();
    await expect.element(browser.getByText("Meals and nutrition log")).toBeVisible();
  });

  it("lists the shared and the hidden categories with each name in its own casing", async () => {
    share = { ...enabledShare, scopes: ["glucose.read", "heartrate.read"] };
    await render(PublicAccessCard);

    await expect
      .element(browser.getByText(/the last 24 hours: Blood glucose and Heart rate\./))
      .toBeVisible();
    await expect
      .element(browser.getByText(/They cannot see: Treatments, Device status, Alerts,/))
      .toBeVisible();
  });

  it("shows the link redacted until asked, and does not fetch it before then", async () => {
    await render(PublicAccessCard);

    await expect
      .element(browser.getByTestId("public-access-url-redacted"))
      .toMatchTextContent(REDACTED_URL);
    // The secret must not ride along on the read that renders the card.
    expect(revealShareLink).not.toHaveBeenCalled();

    await browser.getByTestId("public-access-reveal").click();

    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
    expect(revealShareLink).toHaveBeenCalledTimes(1);

    await browser.getByTestId("public-access-reveal").click();

    await expect
      .element(browser.getByTestId("public-access-url-redacted"))
      .toMatchTextContent(REDACTED_URL);
    await browser.getByTestId("public-access-reveal").click();
    await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
    expect(revealShareLink).toHaveBeenCalledTimes(2);
  });

  it("copies without putting the link on screen", async () => {
    const clipboard = stubClipboard();

    await render(PublicAccessCard);
    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();

    await browser.getByRole("button", { name: "Copy" }).click();

    await vi.waitFor(() => expect(clipboard).toEqual([PLAIN_URL]));
    // The point of fetching separately from showing: the link reaches the clipboard
    // without ever being rendered where someone behind you could read it.
    expect(document.querySelector('[data-testid="public-access-url"]')).toBeNull();
    await expect.element(browser.getByTestId("public-access-url-redacted")).toBeVisible();
  });

  it("withdraws the controls when the reveal finds the link unreadable", async () => {
    // A changed instance key: the columns still show a ciphertext, so the card renders
    // the controls, and only the attempt can discover the copy no longer decrypts.
    revealResult = { ...enabledShare, url: null, canReveal: false };
    await render(PublicAccessCard);

    await browser.getByTestId("public-access-reveal").click();

    await vi.waitFor(() =>
      expect(document.querySelector('[data-testid="public-access-reveal"]')).toBeNull()
    );
    expect(document.body.textContent?.replace(/\s+/g, " ")).toContain(
      "Nocturne can no longer show you what the link is"
    );
  });

  it("offers no way to see a link the server cannot reproduce", async () => {
    share = { ...enabledShare, canReveal: false };
    await render(PublicAccessCard);

    await expect
      .element(browser.getByTestId("public-access-url-redacted"))
      .toMatchTextContent(REDACTED_URL);
    expect(document.querySelector('[data-testid="public-access-reveal"]')).toBeNull();
    // Normalised: the copy wraps across source lines, so the rendered text carries
    // the template's own newlines and indentation mid-sentence.
    expect(document.body.textContent?.replace(/\s+/g, " ")).toContain(
      "Nocturne can no longer show you what the link is"
    );
  });
  describe("for a caller whose access ends on a date", () => {
    const lastDay = "2030-06-15";
    const reason = () =>
      `Your access ends on ${formatMediumDate(accessEndDate(accessEndInstant(lastDay)))}, so you cannot change public sharing.`;

    it("disables every control that changes sharing, and says why with the date", async () => {
      share = { ...enabledShare, callerAccessEndsAt: accessEndInstant(lastDay) };
      await render(PublicAccessCard);

      const line = browser.getByTestId("public-access-locked");
      await expect.element(line).toMatchTextContent(reason());

      await expect.element(browser.getByTestId("public-access-toggle")).toBeDisabled();
      await expect.element(browser.getByRole("button", { name: "Regenerate" })).toBeDisabled();
      const switches = browser.getByRole("switch").elements();
      expect(switches.length).toBeGreaterThan(SHAREABLE_SCOPES.length);
      for (const control of switches) {
        expect(
          control.hasAttribute("disabled") || control.getAttribute("aria-disabled") === "true"
        ).toBe(true);
        expect(control.getAttribute("aria-describedby")).toBe("public-access-locked");
      }
      const windowItems = browser.getByTestId("public-access-window").getByRole("radio").elements();
      expect(windowItems.length).toBe(2);
      for (const item of windowItems) {
        expect(item.hasAttribute("disabled") || item.getAttribute("data-disabled") !== null).toBe(
          true
        );
        expect(item.getAttribute("aria-describedby")).toBe("public-access-locked");
      }
      await expect
        .element(browser.getByRole("button", { name: "Regenerate" }))
        .toHaveAttribute("aria-describedby", "public-access-locked");
    });

    it("still shows the link", async () => {
      share = { ...enabledShare, callerAccessEndsAt: accessEndInstant(lastDay) };
      await render(PublicAccessCard);

      await expect.element(browser.getByTestId("public-access-locked")).toBeVisible();
      await browser.getByTestId("public-access-reveal").click();

      await expect.element(browser.getByTestId("public-access-url")).toMatchTextContent(PLAIN_URL);
      expect(revealShareLink).toHaveBeenCalledTimes(1);
    });

    it("disables the switch that turns sharing on when it is off", async () => {
      share = { ...disabledShare, callerAccessEndsAt: accessEndInstant(lastDay) };
      await render(PublicAccessCard);

      await expect.element(browser.getByTestId("public-access-locked")).toBeVisible();
      await expect.element(browser.getByTestId("public-access-toggle")).toBeDisabled();
    });
  });

  it("disables nothing and shows no reason for a caller whose access does not end", async () => {
    await render(PublicAccessCard);

    await expect.element(browser.getByTestId("public-access-window")).toBeVisible();

    await expect.element(browser.getByTestId("public-access-toggle")).toBeEnabled();
    await expect.element(browser.getByRole("button", { name: "Regenerate" })).toBeEnabled();
    for (const control of browser.getByRole("switch").elements()) {
      expect(control.hasAttribute("disabled")).toBe(false);
    }
    expect(document.querySelector('[data-testid="public-access-locked"]')).toBeNull();
    expect(document.getElementById("public-access-adding-locked")).toBeNull();
  });

  it("lets a caller who may not add a category only turn one off, and says why", async () => {
    share = { ...enabledShare, fullHistory: true, callerMayNotAddScopes: true };
    await render(PublicAccessCard);

    await expect.element(browser.getByRole("switch", { name: "Blood glucose" })).toBeEnabled();
    await expect.element(browser.getByTestId("public-access-toggle")).toBeEnabled();
    const off = browser
      .getByRole("switch")
      .elements()
      .filter((control) => control.getAttribute("aria-checked") === "false");
    expect(off).toHaveLength(SHAREABLE_SCOPES.length - 1);
    for (const control of off) {
      expect(control.hasAttribute("disabled")).toBe(true);
      expect(control.getAttribute("aria-describedby")).toBe("public-access-adding-locked");
    }
    await expect
      .element(
        browser.getByText(
          "You can see the last 24 hours only. This link shares all history, so you cannot show the link, replace it, or add a category."
        )
      )
      .toBeVisible();
    for (const name of ["Show the link", "Copy", "Regenerate"]) {
      const control = browser.getByRole("button", { name });
      await expect.element(control).toBeDisabled();
      await expect
        .element(control)
        .toHaveAttribute("aria-describedby", "public-access-adding-locked");
    }
  });

  describe("for a caller whose access does not include every category", () => {
    const callerMayNotShareScopes = SHAREABLE_SCOPES.filter((s) => s !== "glucose.read");

    it("disables what hands out a link with such a category, and says why", async () => {
      share = {
        ...enabledShare,
        scopes: ["glucose.read", "treatments.read"],
        callerMayNotShareScopes,
      };
      await render(PublicAccessCard);

      await expect
        .element(browser.getByTestId("public-access-withheld"))
        .toMatchTextContent(
          "This link shares Treatments, which your own access does not include. You cannot show the link, replace it, or share all history."
        );
      for (const name of ["Show the link", "Copy", "Regenerate"])
        await expect.element(browser.getByRole("button", { name })).toBeDisabled();
      await expect.element(browser.getByRole("radio", { name: "All history" })).toBeDisabled();
      await expect.element(browser.getByTestId("public-access-toggle")).toBeEnabled();
      await expect.element(browser.getByRole("switch", { name: "Treatments" })).toBeEnabled();
      const glucose = browser.getByRole("switch", { name: "Blood glucose" });
      await expect.element(glucose).toBeDisabled();
      await expect
        .element(glucose)
        .toHaveAttribute("aria-describedby", "public-access-not-shareable");
    });

    it("leaves a link to categories they hold open to them, and locks only the others", async () => {
      share = { ...enabledShare, callerMayNotShareScopes };
      await render(PublicAccessCard);

      await expect.element(browser.getByRole("switch", { name: "Blood glucose" })).toBeEnabled();
      await expect.element(browser.getByRole("switch", { name: "Treatments" })).toBeDisabled();
      for (const name of ["Show the link", "Copy", "Regenerate"])
        await expect.element(browser.getByRole("button", { name })).toBeEnabled();
      expect(document.querySelector('[data-testid="public-access-withheld"]')).toBeNull();
    });

    it("disables the main switch when a new link would share a category they do not hold", async () => {
      share = { ...disabledShare, callerMayNotShareScopes: ["glucose.read"] };
      await render(PublicAccessCard);

      await expect
        .element(browser.getByTestId("public-access-withheld"))
        .toMatchTextContent(
          "A new link shares Blood glucose, which your own access does not include. You cannot turn on public access."
        );
      const toggle = browser.getByTestId("public-access-toggle");
      await expect.element(toggle).toBeDisabled();
      await expect.element(toggle).toHaveAttribute("aria-describedby", "public-access-withheld");
    });
  });

  describe.each([
    [
      "a caller whose access ends",
      { ...enabledShare, callerAccessEndsAt: accessEndInstant("2030-06-15") },
    ],
    ["a caller whose access does not end", enabledShare],
  ])("before the read answers, for %s", (_name, answer) => {
    it("keeps the main switch disabled while the read loads, and says nothing is off", async () => {
      share = answer;
      readState = "loading";
      await render(PublicAccessCard);

      await expect.element(browser.getByText("Public access", { exact: true })).toBeVisible();
      await expect.element(browser.getByTestId("public-access-toggle")).toBeDisabled();
      expect(document.body.textContent).not.toContain("Public access is off.");
      expect(document.body.textContent).not.toContain("did not load");
    });

    it("states that the read failed, offers to try again, and keeps the switch disabled", async () => {
      share = answer;
      readState = "failed";
      await render(PublicAccessCard);

      await expect
        .element(browser.getByText("The public access settings did not load."))
        .toBeVisible();
      await expect.element(browser.getByRole("button", { name: "Try again" })).toBeVisible();
      await expect.element(browser.getByTestId("public-access-toggle")).toBeDisabled();
      expect(document.body.textContent).not.toContain("Public access is off.");
    });
  });
});
