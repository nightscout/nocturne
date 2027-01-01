import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  GlucoseStatus,
  OverviewRuleSet,
  TenantOverviewAttentionKind,
  TenantOverviewGoalsState,
  TenantPersonEntryKind,
  type TenantOverviewResponse,
  type TenantPersonDetail,
} from "@nocturne/api-client";
import { makeGoal, makeProgress } from "#lib/components/goals/goal-fixtures.js";
import { makeDetail, makePerson, minutesAgo } from "./people-fixtures.js";
import { handlers } from "./people-overview-mock.js";
import { pendingQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { setDefaultFont } from "#lib/test-utils/default-font.js";

const overview = $state<{ data: TenantOverviewResponse | undefined }>({
  data: undefined,
});

/** One shared slot, as a late response lands: whichever query it was asked by. */
const response = $state<{ data: TenantPersonDetail | undefined; error: unknown }>({
  data: undefined,
  error: undefined,
});

const reads = vi.hoisted(() => ({
  opened: [] as string[],
  refreshed: [] as string[],
  rules: [] as unknown[],
  reviews: [] as { tenantId: string; days: number }[],
  goals: [] as unknown[],
  overviews: [] as { goals?: boolean | null }[],
}));

const nav = vi.hoisted(() => ({ address: new URL("http://localhost/") }));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  replaceState: (url: string | URL) => {
    nav.address = new URL(url, nav.address.href);
  },
}));

vi.mock(
  "#lib/websocket/websocket-client.svelte.js",
  () => import("./people-socket-fixture.svelte.js")
);

vi.mock(
  "#lib/api/generated/myTenants.generated.remote.js",
  () => import("./people-overview-mock.js")
);

handlers.overview = (request) => {
  reads.overviews.push(request);
  return remoteQuery(() => overview.data);
};
handlers.review = pendingQuery;
handlers.personReview = (args) => {
  reads.reviews.push(args);
  return pendingQuery();
};
handlers.person = ({ tenantId, rules, goals }) => {
  reads.opened.push(tenantId);
  reads.rules.push(rules);
  reads.goals.push(goals);
  return remoteQuery(() => response.data, {
    error: () => response.error,
    loading: () => !response.data,
    refresh: () => {
      reads.refreshed.push(tenantId);
    },
  });
};

import PeoplePage from "./PeoplePage.svelte";

const amy = makePerson({ slug: "amy" });
const bob = makePerson({ slug: "bob" });
const others = Array.from({ length: 3 }, (_, i) => makePerson({ slug: `person${i}` }));

async function openAt(search: string, people = [amy, bob, ...others]) {
  overview.data = { tenants: people };
  pageState.url = new URL(`http://localhost/${search}`);
  nav.address = new URL(pageState.url.href);
  return render(PeoplePage);
}

function row(slug: string): HTMLElement {
  const found = page
    .getByTestId("person-row")
    .elements()
    .find((element) => element.getAttribute("data-person") === slug);
  if (!found) throw new Error(`no row for ${slug}`);
  return found as HTMLElement;
}

function panel() {
  return page.getByTestId("person-panel");
}

beforeEach(async () => {
  await page.viewport(1100, 900);
  pageState.data = { baseDomain: "example.com" };
  overview.data = undefined;
  response.data = undefined;
  response.error = undefined;
  reads.opened = [];
  reads.refreshed = [];
  reads.rules = [];
  reads.reviews = [];
  reads.goals = [];
  reads.overviews = [];
});

afterEach(() => {
  vi.useRealTimers();
});

describe("selecting a person", () => {
  it("marks the row and puts the slug in the URL on a click", async () => {
    await openAt("");
    response.data = makeDetail(amy);

    await page.getByRole("link", { name: /Amy/ }).first().click();

    expect(row("amy").getAttribute("aria-current")).toBe("true");
    expect(row("bob").getAttribute("aria-current")).toBeNull();
    expect(nav.address.searchParams.get("person")).toBe("amy");
  });

  it("opens from the keyboard", async () => {
    await openAt("");
    response.data = makeDetail(amy);

    row("amy").focus();
    await userEvent.keyboard("{Enter}");

    await expect.element(panel()).toBeVisible();
    expect(nav.address.searchParams.get("person")).toBe("amy");
  });

  it("opens the person named in the URL", async () => {
    response.data = makeDetail(bob);
    await openAt("?person=bob");

    await expect.element(panel()).toBeVisible();
    expect(row("bob").getAttribute("aria-current")).toBe("true");
  });

  it("reads the open person with their goals, and lists each goal with its value, distance and change", async () => {
    const goal = makeGoal({
      value: 70,
      progress: makeProgress({ value: 54, distance: -16, previousValue: 66, change: -12 }),
    });
    response.data = makeDetail({
      ...bob,
      goals: {
        state: TenantOverviewGoalsState.Judged,
        goals: [goal],
        met: 0,
        judged: 1,
        notJudged: 0,
      },
    });
    await openAt("?person=bob");

    await expect.element(panel().getByRole("heading", { name: "Goals" })).toBeVisible();
    await expect
      .element(panel().getByTestId("goal-standing"))
      .toMatchTextContent(/^Not met, 16 points below · Down 12 points$/);
    await expect.element(panel().getByTestId("goal-pin")).toHaveAttribute("data-head", "hollow");
    expect(reads.goals.length).toBeGreaterThan(0);
    expect(reads.goals).toEqual(reads.goals.map(() => true));
  });

  it("reads the open person again soon while their goals are still being read", async () => {
    const goal = makeGoal({ progress: undefined });
    response.data = makeDetail({
      ...bob,
      goals: {
        state: TenantOverviewGoalsState.Pending,
        goals: [goal],
        met: 0,
        judged: 0,
        notJudged: 1,
      },
    });
    await openAt("?person=bob");

    await expect.element(panel().getByText("Loading progress…")).toBeVisible();
    expect(reads.refreshed).toEqual([]);
    await expect.poll(() => reads.refreshed, { timeout: 9_000 }).toContain("id-bob");
  }, 15_000);

  it("asks the list for goals only while the Review lens shows the Goals column", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy").first()).toBeVisible();
    expect(reads.overviews.length).toBeGreaterThan(0);
    expect(reads.overviews.every((request) => request.goals === undefined)).toBe(true);
  });

  it("asks the list for no goals in the Review lens's own columns", async () => {
    await openAt("?lens=review");
    await expect.element(page.getByText("Amy").first()).toBeVisible();
    expect(reads.overviews.every((request) => request.goals === undefined)).toBe(true);
  });

  it("asks the list for goals in the Review lens with the Goals column", async () => {
    await openAt("?lens=review&cols=time-in-ranges.goals");
    await expect.element(page.getByText("Amy").first()).toBeVisible();
    expect(reads.overviews.at(-1)?.goals).toBe(true);
  });

  it("reads the open person with the viewer's own flag rules, as the list does", async () => {
    response.data = makeDetail(bob);
    await openAt("?person=bob");

    await expect.element(panel()).toBeVisible();
    expect(reads.rules.length).toBeGreaterThan(0);
    expect(reads.rules).toEqual(reads.rules.map(() => OverviewRuleSet.All));
  });

  it("opens nothing for a slug that is not in the list, and drops it from the URL", async () => {
    await openAt("?person=nobody");

    await expect.element(page.getByText("Person0")).toBeVisible();
    await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    await expect.poll(() => nav.address.searchParams.has("person")).toBe(false);
    expect(panel().elements()).toHaveLength(0);
    expect(reads.opened).toHaveLength(0);
  });

  it("closes the panel, clears the URL and moves focus when the person leaves the list", async () => {
    response.data = makeDetail(amy);
    await openAt("?person=amy");
    await expect.element(panel()).toBeVisible();
    page.getByRole("button", { name: "Close" }).element().focus();

    overview.data = { tenants: [bob, ...others] };

    await expect.poll(() => panel().elements().length).toBe(0);
    expect(nav.address.searchParams.has("person")).toBe(false);
    expect(document.activeElement).toBe(page.getByRole("heading", { level: 1 }).element());
  });
});

describe("closing the panel", () => {
  beforeEach(() => {
    response.data = makeDetail(amy);
  });

  it("closes on Escape and returns focus to the row", async () => {
    await openAt("?person=amy");
    await expect.element(panel()).toBeVisible();

    await userEvent.keyboard("{Escape}");

    await expect.poll(() => panel().elements().length).toBe(0);
    expect(nav.address.searchParams.has("person")).toBe(false);
    expect(document.activeElement).toBe(row("amy"));
  });

  it("closes with the close button and returns focus to the row", async () => {
    await openAt("?person=amy");

    await page.getByRole("button", { name: "Close" }).click();

    await expect.poll(() => panel().elements().length).toBe(0);
    expect(document.activeElement).toBe(row("amy"));
  });

  it("closes the sheet on Escape and returns focus to the row", async () => {
    await page.viewport(700, 900);
    await openAt("?person=amy");
    await expect.element(panel()).toBeVisible();

    await userEvent.keyboard("{Escape}");

    await expect.poll(() => panel().elements().length).toBe(0);
    expect(document.activeElement).toBe(row("amy"));
  });
});

describe("the URL", () => {
  beforeEach(() => {
    response.data = makeDetail(amy);
  });

  it("keeps the lens and period through opening and closing", async () => {
    await openAt("?lens=review&days=30");

    await page.getByRole("link", { name: /Amy/ }).first().click();
    expect(nav.address.searchParams.get("lens")).toBe("review");
    expect(nav.address.searchParams.get("days")).toBe("30");

    await page.getByRole("button", { name: "Close" }).click();
    expect(nav.address.searchParams.get("lens")).toBe("review");
    expect(nav.address.searchParams.get("days")).toBe("30");
  });

  it("keeps the person through a lens change", async () => {
    await openAt("?person=amy");
    await expect.element(panel()).toBeVisible();

    await page.getByRole("radio", { name: "Review" }).click();

    expect(nav.address.searchParams.get("person")).toBe("amy");
    expect(nav.address.searchParams.get("lens")).toBe("review");
    await expect.element(panel()).toBeVisible();
  });
});

describe("what the panel shows", () => {
  it("states the current reading with its unit and age", async () => {
    response.data = makeDetail(amy);
    await openAt("?person=amy");

    await expect.element(panel().getByTestId("bg-delta")).toMatchTextContent("mg/dL");
    await expect.element(panel().getByTestId("reading-age")).toMatchTextContent("5m ago");
  });

  it("drops the arrow and delta of a stale reading", async () => {
    const stale = makePerson({ slug: "amy", status: GlucoseStatus.Stale });
    response.data = makeDetail(stale);
    await openAt("?person=amy", [stale, bob, ...others]);

    await expect.element(panel().getByTestId("reading-age")).toBeVisible();
    expect(panel().getByTestId("bg-delta").elements()).toHaveLength(0);
    expect(panel().getByRole("img", { name: /flat/i }).elements()).toHaveLength(0);
  });

  it("states a change of 0, which is not an unknown change", async () => {
    const steady = makePerson({ slug: "amy" });
    steady.latest = { ...steady.latest!, delta: 0 };
    response.data = makeDetail(steady);
    await openAt("?person=amy", [steady, bob, ...others]);

    await expect.element(panel().getByTestId("bg-delta")).toMatchTextContent(/^[+]?0\s+mg\/dL$/);
  });

  it("lists the reasons the person is flagged", async () => {
    const flagged = makePerson({
      slug: "amy",
      attention: [{ kind: TenantOverviewAttentionKind.NoRecentReading }],
    });
    response.data = makeDetail(flagged);
    await openAt("?person=amy", [flagged, bob, ...others]);

    await expect.element(panel().getByTestId("attention-reasons")).toBeVisible();
  });

  it("draws the 24-hour trace with the unit beside its heading", async () => {
    response.data = makeDetail(amy);
    await openAt("?person=amy");

    await expect.element(panel().getByText("Last 24 hours")).toBeVisible();
    await expect.element(panel().getByTestId("person-day-trace")).toBeVisible();
    await expect.element(panel().getByText("mg/dL").first()).toBeVisible();
    expect(panel().getByTestId("person-day-trace").element().querySelector("svg")).not.toBeNull();
  });

  it("says there are no readings when the day has none", async () => {
    response.data = makeDetail(amy, { readings: [] });
    await openAt("?person=amy");

    await expect.element(panel().getByText("No readings in the last 24 hours.")).toBeVisible();
    expect(panel().getByTestId("person-day-trace").elements()).toHaveLength(0);
  });

  it("states IOB and omits the values that are unknown", async () => {
    const partial = makePerson({
      slug: "amy",
      therapy: { iob: 1.5, iobKnown: true, cob: 0, cobKnown: false },
      devices: {},
    });
    response.data = makeDetail(partial);
    await openAt("?person=amy", [partial, bob, ...others]);

    const line = panel().getByTestId("person-status-line");
    await expect.element(line).toMatchTextContent("IOB");
    await expect.element(line).toMatchTextContent("1.50 U");
    await expect.element(line).not.toMatchTextContent("COB");
    await expect.element(line).not.toMatchTextContent("Reservoir");
  });

  it("omits an insulin on board of 0 that the server says is not known", async () => {
    const unknown = makePerson({
      slug: "amy",
      therapy: { iob: 0, iobKnown: false, cob: 20, cobKnown: true },
    });
    response.data = makeDetail(unknown);
    await openAt("?person=amy", [unknown, bob, ...others]);

    const line = panel().getByTestId("person-status-line");
    await expect.element(line).toMatchTextContent("20 g");
    await expect.element(line).not.toMatchTextContent("IOB");
  });

  it("states how long ago the pump gave the reservoir amount", async () => {
    const pumping = makePerson({
      slug: "amy",
      devices: { reservoirUnits: 120, reservoirAt: minutesAgo(200) },
    });
    response.data = makeDetail(pumping);
    await openAt("?person=amy", [pumping, bob, ...others]);

    await expect
      .element(panel().getByTestId("person-status-line"))
      .toMatchTextContent(/120 U\s*· 3h ago/);
  });

  it("states a bolus of 0 U, which is not a missing amount", async () => {
    response.data = makeDetail(amy, {
      entries: [{ kind: TenantPersonEntryKind.Bolus, timestamp: minutesAgo(30), units: 0 }],
    });
    await openAt("?person=amy");

    await panel()
      .getByRole("button", { name: /Recent entries/ })
      .click();
    await expect.element(panel().getByTestId("person-entries")).toMatchTextContent("0.00 U");
  });

  it("lists each entry with its kind, its amount with a unit and its age", async () => {
    response.data = makeDetail(amy);
    await openAt("?person=amy");

    const trigger = panel().getByRole("button", { name: /Recent entries/ });
    await expect.element(trigger).toHaveAttribute("aria-expanded", "false");
    await expect.element(panel().getByTestId("person-entries-count")).toMatchTextContent("2");
    await expect.element(panel().getByTestId("person-entries")).not.toBeVisible();

    await trigger.click();

    await expect.element(trigger).toHaveAttribute("aria-expanded", "true");
    const entries = panel().getByTestId("person-entries");
    await expect.element(entries).toBeVisible();
    await expect.element(entries).toMatchTextContent("Bolus");
    await expect.element(entries).toMatchTextContent("4.50 U");
    await expect.element(entries).toMatchTextContent("30m ago");
    await expect.element(entries).toMatchTextContent("Carbs");
    await expect.element(entries).toMatchTextContent("45 g");
    const age = entries.element().querySelector("li span[title]");
    expect(age?.getAttribute("title")).toBeTruthy();
  });

  it("leaves out a missing amount and a kind it does not know", async () => {
    response.data = makeDetail(amy, {
      entries: [
        { kind: TenantPersonEntryKind.Carbs, timestamp: minutesAgo(10) },
        { kind: "Unknown" as TenantPersonEntryKind, timestamp: minutesAgo(20), grams: 9 },
      ],
    });
    await openAt("?person=amy");

    await expect.element(panel().getByTestId("person-entries-count")).toMatchTextContent("1");
    await panel()
      .getByRole("button", { name: /Recent entries/ })
      .click();
    const entries = panel().getByTestId("person-entries");
    await expect.element(entries).toMatchTextContent("Carbs");
    await expect.element(entries).not.toMatchTextContent("0 g");
    await expect.element(entries).not.toMatchTextContent("9 g");
    expect(entries.element().querySelectorAll("li")).toHaveLength(1);
  });

  it("opens and closes the recent entries from the keyboard", async () => {
    response.data = makeDetail(amy);
    await openAt("?person=amy");

    const trigger = panel().getByRole("button", { name: /Recent entries/ });
    await expect.element(trigger).toBeVisible();
    (trigger.element() as HTMLElement).focus();
    await userEvent.keyboard("{Enter}");
    await expect.element(panel().getByTestId("person-entries")).toBeVisible();

    await userEvent.keyboard(" ");
    await expect.element(trigger).toHaveAttribute("aria-expanded", "false");
  });

  it("reads the person's glucose by hour for 14 days, under the 24-hour chart", async () => {
    response.data = makeDetail(amy);
    await openAt("?person=amy");

    const profile = panel().getByTestId("person-profile");
    await expect
      .element(profile.getByTestId("person-profile-period"))
      .toMatchTextContent("Last 14 days");
    expect(reads.reviews.at(-1)).toEqual({ tenantId: amy.tenantId, days: 14 });
    const trace = panel().getByTestId("person-day-trace").element();
    expect(
      trace.compareDocumentPosition(profile.element()) & Node.DOCUMENT_POSITION_FOLLOWING
    ).toBeTruthy();
  });

  it("says there are no entries when the list is empty", async () => {
    response.data = makeDetail(amy, { entries: [] });
    await openAt("?person=amy");

    await expect
      .element(panel().getByText("No boluses or carbs in the last 24 hours."))
      .toBeVisible();
  });

  it.each([
    ["null, as the API sends them", null as unknown as undefined],
    ["absent", undefined],
  ])("says treatments are not accessible when the entries are %s", async (_name, entries) => {
    response.data = makeDetail(amy, { entries });
    await openAt("?person=amy");

    await expect
      .element(panel().getByText("You do not have access to this person's treatments."))
      .toBeVisible();
    expect(panel().getByText("No boluses or carbs in the last 24 hours.").elements()).toHaveLength(
      0
    );
  });
});

describe("a person without an id", () => {
  it("shows the failed state, not a loading line", async () => {
    const nameless = makePerson({ slug: "amy", tenantId: undefined });
    await openAt("?person=amy", [nameless, bob, ...others]);

    await expect.element(page.getByText("This person's data did not load.")).toBeVisible();
    expect(page.getByText("Loading…").elements()).toHaveLength(0);
  });
});

describe("the link to the person's site", () => {
  beforeEach(() => {
    response.data = makeDetail(amy);
  });

  it("points at the person's own site", async () => {
    await openAt("?person=amy");

    await expect
      .element(page.getByRole("link", { name: "Open Amy's site" }))
      .toHaveAttribute("href", expect.stringContaining("//amy.example.com"));
  });

  it("is absent without a base domain", async () => {
    pageState.data = { baseDomain: null };
    await openAt("?person=amy");

    await expect.element(panel()).toBeVisible();
    expect(page.getByRole("link", { name: /Open .* site/ }).elements()).toHaveLength(0);
  });

  it("links each row to this page with the person open", async () => {
    await openAt("");

    await expect.element(page.getByText("Person0")).toBeVisible();
    for (const element of page.getByTestId("person-row").elements()) {
      expect(element.getAttribute("href")).toBe(`/?person=${element.getAttribute("data-person")}`);
    }
  });
});

describe("reading the person", () => {
  it("reads on selection and again for the person selected next", async () => {
    await openAt("");
    expect(reads.opened).toHaveLength(0);

    await page.getByRole("link", { name: /Amy/ }).first().click();
    expect(reads.opened).toContain("id-amy");

    await page.getByRole("link", { name: /Bob/ }).first().click();
    expect(reads.opened).toContain("id-bob");
  });

  it("reads again on the minute tick only while the panel is open", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    response.data = makeDetail(amy);
    await openAt("?person=amy");
    await expect.element(panel()).toBeVisible();

    vi.advanceTimersByTime(60_000);
    expect(reads.refreshed).toEqual(["id-amy"]);

    await page.getByRole("button", { name: "Close" }).click();
    await expect.poll(() => panel().elements().length).toBe(0);
    vi.advanceTimersByTime(180_000);
    expect(reads.refreshed).toEqual(["id-amy"]);
  });

  it("never shows a late response under the person now selected", async () => {
    await openAt("");
    await page.getByRole("link", { name: /Amy/ }).first().click();
    await page.getByRole("link", { name: /Bob/ }).first().click();

    response.data = makeDetail(amy, { entries: [] });
    await expect.element(page.getByText("Loading…")).toBeVisible();
    expect(panel().getByText("No boluses or carbs in the last 24 hours.").elements()).toHaveLength(
      0
    );

    response.data = makeDetail(bob);
    await expect.element(panel().getByTestId("person-entries-trigger")).toBeVisible();
  });

  it("shows the name while the read is pending", async () => {
    await openAt("?person=amy");

    await expect.element(page.getByText("Loading…")).toBeVisible();
    await expect.element(panel().getByRole("heading", { name: "Amy" })).toBeVisible();
  });

  it("states that the read failed and retries it", async () => {
    response.error = new Error("boom");
    await openAt("?person=amy");

    await expect.element(page.getByText("This person's data did not load.")).toBeVisible();
    await expect.element(panel().getByRole("heading", { name: "Amy" })).toBeVisible();

    await page.getByRole("button", { name: "Try again" }).click();
    expect(reads.refreshed).toEqual(["id-amy"]);
  });
});

describe("where the panel sits", () => {
  beforeEach(() => {
    response.data = makeDetail(amy);
  });

  it("waits for the room that a larger default font needs before it sits beside the list", async () => {
    await setDefaultFont(24);
    try {
      await page.viewport(1300, 900);
      await openAt("?person=amy");

      await expect.element(page.getByRole("dialog")).toBeVisible();
      await page.viewport(1600, 900);
      await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
      await expect.element(panel()).toBeVisible();
    } finally {
      await setDefaultFont(16);
    }
  });

  it("sits beside the list at a wide container, about 24rem wide", async () => {
    await openAt("?person=amy");
    await expect.element(panel()).toBeVisible();

    const aside = page.getByRole("complementary").element().getBoundingClientRect();
    const list = row("amy").getBoundingClientRect();
    expect(aside.left).toBeGreaterThanOrEqual(list.right);
    expect(aside.width).toBeGreaterThanOrEqual(380);
    expect(aside.width).toBeLessThanOrEqual(390);
    expect(page.getByRole("dialog").elements()).toHaveLength(0);
  });

  it("names the landmark for the person and clears the sticky banner offset", async () => {
    document.documentElement.style.setProperty("--app-sticky-top", "40px");
    try {
      await openAt("?person=amy");

      const aside = page.getByRole("complementary", { name: "Amy" });
      await expect.element(aside).toBeVisible();
      expect(getComputedStyle(aside.element()).top).toBe("56px");
    } finally {
      document.documentElement.style.removeProperty("--app-sticky-top");
    }
  });

  it("compares the content width, not the padded width, with the threshold", async () => {
    document.body.style.width = "910px";
    try {
      await openAt("?person=amy");

      await expect.element(page.getByRole("dialog")).toBeVisible();
      expect(page.getByRole("complementary").elements()).toHaveLength(0);
    } finally {
      document.body.style.width = "";
    }
  });

  it("is a sheet over the list below that", async () => {
    await page.viewport(700, 900);
    await openAt("?person=amy");

    await expect.element(page.getByRole("dialog")).toBeVisible();
    expect(page.getByRole("dialog").element().contains(panel().element())).toBe(true);
    expect(page.getByRole("complementary").elements()).toHaveLength(0);
  });

  it("keeps the list rows inside 320px with the sheet closed", async () => {
    await page.viewport(320, 700);
    await openAt("");

    await expect.element(page.getByText("Person0")).toBeVisible();
    for (const element of page.getByTestId("person-row").elements()) {
      expect(element.scrollWidth).toBeLessThanOrEqual(element.clientWidth);
    }
  });
});
