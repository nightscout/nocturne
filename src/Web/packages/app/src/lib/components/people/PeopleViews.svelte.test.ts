import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { emulateTouch, isBelow } from "#lib/test-stubs/touch-device.js";
import { flushSync } from "svelte";
import { error } from "@sveltejs/kit";
import { page as pageState } from "$app/state";
import {
  FlagRuleComparison,
  GlucoseStatus,
  NotificationUrgency,
  OverviewRuleSet,
  PeopleFilterKind,
  PeopleLens,
  PeopleSortColumn,
  PeopleSortDirection,
  TenantOverviewAttentionKind,
  type FlagRuleSummary,
  type PeopleViewSummary,
  type StaffGroup,
  type TenantOverviewItem,
  type TenantReviewResponse,
} from "@nocturne/api-client";
import {
  PeopleOverviewRequestSchema,
  PeopleReviewRequestSchema,
  PeopleViewOrderRequestSchema,
  PeopleViewRequestSchema,
} from "@nocturne/api-client/schemas";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { makeRule } from "./flag-rule-fixtures.js";
import { makePerson, makeReview, makeReviewEntry } from "./people-fixtures.js";
import { handlers } from "./people-overview-mock.js";
import { pendingQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import { RULES_PENDING_REREAD_MS } from "./people-overview.svelte.js";

const BIRCH = "0193b6a0-0000-7000-8000-000000000001";
const TEAM = "0193b6a0-0000-7000-8000-0000000000e1";
const OAK = "0193b6a0-0000-7000-8000-000000000002";
const PINE = "0193b6a0-0000-7000-8000-000000000003";
const LOWS = "0193b6a0-0000-7000-8000-0000000000a1";
const FORTNIGHT = "0193b6a0-0000-7000-8000-0000000000a2";
const STALE = "0193b6a0-0000-7000-8000-0000000000a3";
const CREATED = "0193b6a0-0000-7000-8000-0000000000a4";

const birch: StaffGroup = {
  id: BIRCH,
  name: "Birch cabin",
  teamName: "Camp Wren",
  sharesName: false,
};
const MEAN_FILTER = "fact.glucose_statistics.mean.14.above.180";

const lows: PeopleViewSummary = {
  view: {
    id: LOWS,
    name: "Lows",
    position: 0,
    query: {
      filters: [{ kind: PeopleFilterKind.Flagged }],
      sort: { column: PeopleSortColumn.Glucose, direction: PeopleSortDirection.Descending },
    },
    lens: PeopleLens.Now,
  },
  groupGone: false,
  teamGone: false,
};
const fortnight: PeopleViewSummary = {
  view: {
    id: FORTNIGHT,
    name: "Fortnight",
    position: 1,
    query: { search: "a" },
    lens: PeopleLens.Review,
    reviewDays: 30,
  },
  groupGone: false,
  teamGone: false,
};
const stale: PeopleViewSummary = {
  view: {
    id: STALE,
    name: "Old cabin",
    position: 2,
    query: {
      filters: [
        { kind: PeopleFilterKind.InGroup, groupId: "0193b6a0-0000-7000-8000-0000000000ff" },
      ],
    },
    lens: PeopleLens.Now,
  },
  groupGone: true,
  teamGone: false,
};

const state = $state<{
  groups: StaffGroup[] | undefined;
  views: PeopleViewSummary[] | undefined;
  viewsError: unknown;
  limit: number;
  tenants: TenantOverviewItem[];
  /** The people one overview read answers with, where a test gives each tab its own. */
  peopleOf: (args: Record<string, unknown>) => TenantOverviewItem[];
  pending: number;
  review: TenantReviewResponse | undefined;
  /**
   * A read this says has not answered yet has no value, as a new remote query has none until it
   * answers.
   */
  unanswered: (args: Record<string, unknown>) => boolean;
  facts: "ready" | "loading" | "failed";
  /** The viewer's own flag rules. */
  rules: FlagRuleSummary[];
}>({
  groups: [],
  views: [],
  viewsError: undefined,
  limit: 20,
  tenants: [],
  peopleOf: () => [],
  pending: 0,
  review: undefined,
  unanswered: () => false,
  facts: "ready",
  rules: [],
});

/** What the API answers to the next read of the views. */
const server = { views: [] as PeopleViewSummary[] };

const calls = vi.hoisted(() => ({
  overview: [] as Record<string, unknown>[],
  review: [] as Record<string, unknown>[],
  groupReads: 0,
  viewReads: 0,
  reviewRefreshes: 0,
  create: vi.fn(async (_request: unknown): Promise<unknown> => ({})),
  update: vi.fn(async (_args: unknown): Promise<unknown> => ({})),
  remove: vi.fn(async (_viewId: unknown): Promise<unknown> => ({})),
  reorder: vi.fn(async (_request: unknown): Promise<unknown> => ({})),
}));
const nav = vi.hoisted(() => ({
  afterNavigate: () => {},
  address: new URL("http://localhost/"),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  replaceState: (url: string | URL) => {
    nav.address = new URL(url, nav.address.href);
  },
  afterNavigate: (callback: () => void) => {
    nav.afterNavigate = callback;
  },
}));

vi.mock("#lib/utils/refresh-on-return.svelte.js", () => ({ refreshOnVisible: () => {} }));
vi.mock(
  "#lib/websocket/websocket-client.svelte.js",
  () => import("./people-socket-fixture.svelte.js")
);

vi.mock(
  "#lib/api/generated/myTenants.generated.remote.js",
  () => import("./people-overview-mock.js")
);

handlers.groups = () => remoteQuery(() => state.groups, { refresh: () => void calls.groupReads++ });
handlers.overview = (args) => {
  calls.overview.push(args);
  return remoteQuery(
    () =>
      state.unanswered(args)
        ? undefined
        : {
            tenants: state.peopleOf(args),
            peopleWithRulesPending: state.pending,
            peopleLeftOutPending: args.query?.filters?.some(
              (filter: { kind?: PeopleFilterKind }) => filter.kind === PeopleFilterKind.Fact
            )
              ? state.pending
              : 0,
          },
    { loading: () => state.unanswered(args) }
  );
};
handlers.person = pendingQuery;
handlers.review = (args) => {
  calls.review.push(args);
  return remoteQuery(() => (state.unanswered(args) ? undefined : state.review), {
    loading: () => state.unanswered(args),
    refresh: () => void calls.reviewRefreshes++,
  });
};

vi.mock("#lib/api/generated/peopleViews.generated.remote.js", () => ({
  getPeopleViews: () =>
    remoteQuery(() => (state.views ? { views: state.views, limit: state.limit } : undefined), {
      error: () => state.viewsError,
      refresh: async () => {
        calls.viewReads++;
        await Promise.resolve();
        state.views = server.views;
      },
    }),
  createPeopleView: (request: unknown) => calls.create(request),
  updatePeopleView: (args: unknown) => calls.update(args),
  deletePeopleView: (viewId: unknown) => calls.remove(viewId),
  reorderPeopleViews: (request: unknown) => calls.reorder(request),
}));

vi.mock("#lib/api/generated/flagRules.generated.remote.js", async () => {
  const fixtures = await import("./flag-rule-fixtures.js");
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const settled = { refresh: async () => {} };
  return {
    getFlagRuleFacts: () =>
      remoteQuery(
        () =>
          state.facts === "ready"
            ? { presets: fixtures.FLAG_PRESETS, facts: fixtures.FLAG_FACTS }
            : undefined,
        {
          error: () => (state.facts === "failed" ? new Error("down") : undefined),
          refresh: async () => {
            state.facts = "ready";
          },
        }
      ),
    getFlagRules: () => remoteQuery(() => ({ rules: state.rules, limit: 20 }), settled),
    getTeamFlagRules: () => remoteQuery(() => ({ rules: [], limit: 20 }), settled),
    previewFlagRule: () =>
      remoteQuery(() => ({ flagged: 0, checked: 0, pending: 0, cannotCheck: 0 }), settled),
  };
});

vi.mock("#lib/api/generated/teams.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getMyTeams: () =>
      remoteQuery(
        () => ({
          items: [
            {
              id: "0193b6a0-0000-7000-8000-0000000000e1",
              name: "Ward 4",
              kind: "Staff",
            },
          ],
          canCreate: false,
        }),
        { refresh: async () => {} }
      ),
  };
});

import PeoplePage from "./PeoplePage.svelte";

function flagged(slug: string): TenantOverviewItem {
  return makePerson({
    slug,
    status: GlucoseStatus.Low,
    attention: [
      { kind: TenantOverviewAttentionKind.GlucoseOutOfRange, level: NotificationUrgency.Urgent },
    ],
  });
}

const PEOPLE = ["amy", "bo", "cy", "di", "ed", "fay"];

async function openAt(search: string) {
  pageState.url = new URL(`http://localhost/people${search}`);
  nav.address = new URL(pageState.url.href);
  return render(PeoplePage);
}

const tab = (name: string | RegExp) => page.getByRole("tab", { name });
const filterMenu = () => page.getByTestId("people-filter-menu");
const openViewName = () => page.getByTestId("people-view-open");
const viewItem = (name: string | RegExp) => page.getByRole("menuitemradio", { name });
const menuItem = (name: string | RegExp) => page.getByRole("menuitem", { name });

async function openFilterMenu() {
  await filterMenu().click();
  await overlayFocused();
}

async function chooseView(name: string | RegExp) {
  await openFilterMenu();
  await viewItem(name).click();
}

async function startSaveAsNew() {
  await openFilterMenu();
  await menuItem(/^Save as new view/).click();
  await expect.element(page.getByTestId("people-view-new")).toBeVisible();
}

function itemNames(role: "menuitemradio" | "tab" | "option") {
  return page
    .getByRole(role)
    .elements()
    .map((item) => item.textContent?.replace(/\s+/g, " ").trim());
}
const lastOverview = () => calls.overview.at(-1);
const lastReview = () => calls.review.at(-1);

function names() {
  return page
    .getByTestId("person-row")
    .elements()
    .map((row) => row.querySelector("p")?.textContent?.trim());
}

function sortedHeader() {
  return document.querySelector<HTMLElement>(
    "[data-testid='people-column-labels'] [role=columnheader][aria-sort]"
  );
}

/** The names of the column headings that aria-sort marks. */
function sortedHeadings() {
  return Array.from(
    document.querySelectorAll<HTMLElement>(
      "[data-testid='people-column-labels'] [role=columnheader][aria-sort]"
    )
  ).map((header) =>
    (header.querySelector("button")?.getAttribute("aria-label") ?? header.textContent)
      ?.replace(/\s+/g, " ")
      .trim()
  );
}

/** The items of the sort menu, which it opens and closes again. */
async function sortOptions() {
  await page.getByTestId("people-sort").click();
  await expect.element(page.getByRole("option").first()).toBeVisible();
  const options = itemNames("option");
  await userEvent.keyboard("{Escape}");
  await expect.poll(() => page.getByRole("option").elements()).toHaveLength(0);
  return options;
}

/**
 * Picks a kind of filter from the menu: it opens the editor, or adds the filter where the kind
 * takes no value.
 */
async function chooseFilter(label: string) {
  await openFilterMenu();
  await menuItem(label).click();
}

function rejection(status: number, code?: string) {
  try {
    error(status, "Request rejected", code ? { code } : {});
  } catch (thrown) {
    return thrown;
  }
}

beforeEach(async () => {
  await page.viewport(1100, 900);
  pageState.data = { baseDomain: "example.com" };
  pageState.shallow = null;
  state.groups = [birch];
  state.views = [lows, fortnight];
  server.views = [lows, fortnight];
  state.viewsError = undefined;
  state.limit = 20;
  state.tenants = PEOPLE.map((slug) => makePerson({ slug }));
  state.peopleOf = () => state.tenants;
  state.pending = 0;
  state.review = undefined;
  state.unanswered = () => false;
  state.facts = "ready";
  state.rules = [];
  calls.overview.length = 0;
  calls.review.length = 0;
  calls.groupReads = 0;
  calls.viewReads = 0;
  calls.reviewRefreshes = 0;
  for (const command of [calls.create, calls.update, calls.remove, calls.reorder]) {
    command.mockReset();
    command.mockImplementation(async () => ({}));
  }
  glucoseUnits.current = "mg/dl";
});

afterEach(() => {
  vi.useRealTimers();
  glucoseUnits.current = "mg/dl";
});

describe("the tab strip and the filter control", () => {
  it("lists Everyone and the groups as tabs that each control the list, and the views in the filter menu in their order", async () => {
    await openAt("");

    await expect.element(page.getByRole("tablist", { name: "Lists of people" })).toBeVisible();
    expect(itemNames("tab")).toEqual(["Everyone", "Birch cabin"]);
    const panel = page.getByRole("tabpanel").element();
    for (const each of page.getByRole("tab").elements()) {
      expect(each.getAttribute("aria-controls")).toBe(panel.id);
    }
    expect(panel.getAttribute("aria-labelledby")).toBe(tab("Everyone").element().id);
    await expect.element(filterMenu()).toHaveAccessibleName("Filter");
    expect(page.getByTestId("people-views-menu").elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Add a filter" }).elements()).toHaveLength(0);

    await openFilterMenu();
    expect(itemNames("menuitemradio")).toEqual(["Lows", "Fortnight"]);
    expect(viewItem("Lows").element().getAttribute("aria-checked")).toBe("false");
    await expect.element(menuItem(/^Save as new view/)).toBeVisible();
    await expect.element(menuItem(/^Manage views/)).toBeVisible();
  });

  it("keeps the whole filter menu in a low window, where it scrolls to its last item", async () => {
    await page.viewport(1280, 480);
    await openAt("");
    await openFilterMenu();

    const menu = page.getByRole("menu").element();
    await expect
      .poll(() => menu.getBoundingClientRect().bottom)
      .toBeLessThanOrEqual(window.innerHeight);
    expect(menu.getBoundingClientRect().top).toBeGreaterThanOrEqual(0);
    menuItem("Manage views").element().scrollIntoView({ block: "nearest" });
    expect(menuItem("Manage views").element().getBoundingClientRect().bottom).toBeLessThanOrEqual(
      window.innerHeight
    );
  });

  it("puts the saved views, then the kinds of filter, then save and manage in the one menu", async () => {
    await openAt("");
    await openFilterMenu();

    const order = page
      .getByRole("menu")
      .element()
      .querySelectorAll(
        "[role='menuitemradio'], [role='menuitem'], [data-slot='dropdown-menu-group-heading']"
      );
    const label = (item: Element) => {
      const copy = item.cloneNode(true) as Element;
      copy.querySelector("[data-slot='dropdown-menu-item-reason']")?.remove();
      return copy.textContent?.replace(/\s+/g, " ").trim();
    };
    expect([...order].map(label)).toEqual([
      "Saved views",
      "Lows",
      "Fortnight",
      "Add a filter",
      "A figure of their data",
      "Age at least",
      "Age at most",
      "Therapy type",
      "Flagged only",
      "A goal is not met",
      "No goals set",
      "Followed directly",
      "Followed through a team",
      "In a group",
      "Save as new view",
      "Manage views",
    ]);
  });

  it("puts the tabs in one row at the width of their labels", async () => {
    state.groups = [
      birch,
      { id: OAK, name: "Low in the last day", teamName: "Camp Wren", sharesName: false },
    ];
    await openAt("");
    await expect.element(tab("Low in the last day")).toBeVisible();

    const boxes = page
      .getByRole("tab")
      .elements()
      .map((each) => each.getBoundingClientRect());
    expect(new Set(boxes.map((box) => Math.round(box.top))).size).toBe(1);
    expect(new Set(boxes.map((box) => Math.round(box.height))).size).toBe(1);
    expect(Math.round(boxes[0].width)).toBeLessThan(Math.round(boxes[2].width));
  });

  it("puts the groups in one labelled select where the tabs do not fit, beside the one filter control", async () => {
    await page.viewport(390, 900);
    state.groups = [
      birch,
      { id: OAK, name: "Paediatrics", teamName: "Camp Wren", sharesName: false },
      { id: PINE, name: "Low in the last day", teamName: "Camp Wren", sharesName: false },
    ];
    await openAt("");

    const list = page.getByRole("button", { name: /^List:/ });
    await expect.element(list).toHaveAccessibleName("List: Everyone");
    const selectLine = page.getByTestId("people-tabs-select").element().getBoundingClientRect();
    const tabsLine = page.getByTestId("people-tabs-line").element().getBoundingClientRect();
    expect(selectLine.height).toBe(tabsLine.height);
    expect(page.getByRole("tab").elements()).toHaveLength(0);
    expect(page.getByRole("tabpanel").elements()).toHaveLength(0);
    await list.click();
    expect(itemNames("option")).toEqual([
      "Everyone",
      "Birch cabin",
      "Paediatrics",
      "Low in the last day",
    ]);
    await page.getByRole("option", { name: "Paediatrics" }).click();
    await expect.poll(() => nav.address.search).toBe(`?group=${OAK}`);
    await expect.element(list).toHaveAccessibleName("List: Paediatrics");

    expect(filterMenu().elements()).toHaveLength(1);
    expect(page.getByTestId("people-views-actions").elements()).toHaveLength(0);
    await chooseView("Lows");
    await expect.poll(() => nav.address.search).toBe(`?view=${LOWS}`);
    await expect.element(list).toHaveAccessibleName("List: Lows");
    await expect.element(openViewName()).toMatchTextContent("Lows");

    await list.click();
    await page.getByRole("option", { name: "Everyone" }).click();
    await expect.poll(() => nav.address.search).toBe("");
    await expect.element(list).toHaveAccessibleName("List: Everyone");

    await page.viewport(1400, 900);
    await expect.element(tab("Low in the last day")).toBeVisible();
    expect(page.getByRole("button", { name: /^List:/ }).elements()).toHaveLength(0);
  });

  it("selects no tab while a view is open, leads the filters' line with its name, and keeps one tab in the tab order", async () => {
    await openAt(`?view=${LOWS}`);

    await expect.element(openViewName()).toMatchTextContent("View: Lows");
    const line = page.getByTestId("people-filter-line").element();
    expect(line.firstElementChild).toBe(openViewName().element());
    expect(line.textContent?.replace(/\s+/g, " ").trim()).toBe("View: Lows Flagged only");
    for (const each of page.getByRole("tab").elements())
      expect(each.getAttribute("aria-selected")).toBe("false");
    expect(
      page
        .getByRole("tab")
        .elements()
        .map((each) => each.getAttribute("tabindex"))
    ).toEqual(["0", "-1"]);
    expect(page.getByRole("tabpanel").elements()).toHaveLength(0);
    await openFilterMenu();
    expect(viewItem("Lows").element().getAttribute("aria-checked")).toBe("true");
  });

  it("opens a view from the menu, and Everyone again from its tab", async () => {
    await openAt("");
    await chooseView("Lows");

    await expect.poll(() => nav.address.search).toBe(`?view=${LOWS}`);
    await expect.element(openViewName()).toMatchTextContent("Lows");
    await tab("Everyone").click();
    await expect.poll(() => nav.address.search).toBe("");
    expect(openViewName().elements()).toHaveLength(0);
    expect(page.getByTestId("people-filter-line").elements()).toHaveLength(0);
  });

  it("keeps the open view and its changes while the keyboard moves through the tabs and back", async () => {
    await openAt(`?view=${LOWS}&q=bo`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
    const before = page.getByRole("link", { name: "Wall display" });
    before.element().focus();

    await userEvent.keyboard("{Tab}");
    await expect.element(tab("Everyone")).toHaveFocus();
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(tab("Birch cabin")).toHaveFocus();
    await userEvent.keyboard("{Tab}");
    await expect.element(page.getByTestId("people-search")).toHaveFocus();
    expect(nav.address.search).toBe(`?view=${LOWS}&q=bo`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();

    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    await expect.element(tab("Birch cabin")).toHaveFocus();
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    await expect.element(before).toHaveFocus();
    expect(nav.address.search).toBe(`?view=${LOWS}&q=bo`);
    for (const each of page.getByRole("tab").elements())
      expect(each.getAttribute("aria-selected")).toBe("false");
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
  });

  it("opens a tab the keyboard reaches while a view is open only on Enter", async () => {
    await openAt(`?view=${LOWS}&q=bo`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
    tab("Everyone").element().focus();
    await userEvent.keyboard("{ArrowRight}");
    expect(nav.address.search).toBe(`?view=${LOWS}&q=bo`);

    await userEvent.keyboard("{Enter}");
    await expect.element(tab("Birch cabin")).toHaveAttribute("aria-selected", "true");
    expect(nav.address.search).toBe(`?group=${BIRCH}`);
  });

  it("offers Everyone as a tab to a viewer with views and no groups, who returns to it from a view", async () => {
    state.groups = [];
    await openAt(`?view=${LOWS}`);
    await expect.element(openViewName()).toMatchTextContent("Lows");
    expect(itemNames("tab")).toEqual(["Everyone"]);

    await tab("Everyone").click();
    await expect.poll(() => nav.address.search).toBe("");
    await expect.element(tab("Everyone")).toHaveAttribute("aria-selected", "true");
    await openFilterMenu();
    expect(itemNames("menuitemradio")).toEqual(["Lows", "Fortnight"]);
  });

  it("shows no tabs to a viewer with no groups and no views", async () => {
    state.groups = [];
    state.views = [];
    await openAt("");
    await expect.element(filterMenu()).toBeVisible();
    expect(page.getByRole("tablist").elements()).toHaveLength(0);
    expect(page.getByRole("tabpanel").elements()).toHaveLength(0);
  });

  it("says in the menu that the viewer has no views, and offers Manage views, which makes one", async () => {
    state.views = [];
    await openAt("");
    await openFilterMenu();
    await expect.element(page.getByRole("menu")).toMatchTextContent("You have no views.");
    expect(page.getByRole("menuitemradio").elements()).toHaveLength(0);
    await menuItem(/^Manage views/).click();
    await expect
      .element(page.getByTestId("people-views-manager"))
      .toMatchTextContent("You have no views.");
    expect(
      page.getByRole("button", { name: "New view" }).element().hasAttribute("aria-disabled")
    ).toBe(false);
  });

  it("says in a view's name that its group is gone, and why it matches no one", async () => {
    state.views = [lows, stale];
    await openAt("");

    await openFilterMenu();
    await expect
      .element(viewItem("Old cabin Group gone"))
      .toMatchTextContent(/Old cabin\s*·\s*Group gone/);
    expect(viewItem("Old cabin Group gone").element().hasAttribute("aria-label")).toBe(false);
    await viewItem("Old cabin Group gone").click();
    await expect
      .element(page.getByTestId("people-view-group-gone"))
      .toMatchTextContent(
        'This view has an "In a group" filter for a group you are no longer in. That filter matches no one.'
      );
  });

  it("says, for a view whose team the viewer follows no one through, only that, not that the viewer left it", async () => {
    state.views = [{ ...lows, teamGone: true }];
    await openAt(`?view=${LOWS}`);

    await expect
      .element(page.getByTestId("people-view-team-gone"))
      .toMatchTextContent(
        'This view has a "Followed through a team" filter. You follow no one through that team, so that filter matches no one.'
      );
    expect(page.getByText(/no longer in|not yours/).elements()).toHaveLength(0);
    await openFilterMenu();
    await expect
      .element(viewItem("Lows No one through team"))
      .toMatchTextContent(/Lows\s*·\s*No one through team/);
  });

  it("says when a view's group is gone and its team follows no one", async () => {
    state.views = [{ ...stale, teamGone: true }];
    await openAt("");
    await openFilterMenu();
    await expect
      .element(viewItem("Old cabin Group gone, no one through team"))
      .toMatchTextContent(/Old cabin\s*·\s*Group gone, no one through team/);
  });

  it("falls back to everyone for a view the viewer does not have, without the groups", async () => {
    state.groups = undefined;
    await openAt("?view=0193b6a0-0000-7000-8000-0000000000ee");

    await expect
      .element(
        page.getByText("You have no view with that link. The list shows everyone you follow.")
      )
      .toBeVisible();
    expect(nav.address.searchParams.has("view")).toBe(false);
    expect(calls.groupReads).toBe(0);
    expect(calls.overview.every((args) => !("group" in args))).toBe(true);
  });

  it("offers no Manage views, and says why, while the views are read and when they did not load", async () => {
    state.views = undefined;
    await openAt("");
    await openFilterMenu();
    await expect.element(menuItem(/^Manage views/)).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(menuItem(/^Manage views/))
      .toHaveAccessibleDescription("Loading your views…");
    await expect
      .element(page.getByTestId("people-views-none"))
      .toMatchTextContent("Loading your views…");
    await menuItem(/^Manage views/).click({ force: true });
    expect(page.getByTestId("people-views-manager").elements()).toHaveLength(0);

    state.viewsError = new Error("down");
    await expect
      .element(menuItem(/^Manage views/))
      .toHaveAccessibleDescription("Your views did not load.");
    await expect
      .element(page.getByTestId("people-views-none"))
      .toMatchTextContent("Your views did not load.");
    expect(page.getByText(/You have 0 views/).elements()).toHaveLength(0);
  });

  it("falls back to everyone when the views do not load", async () => {
    state.views = undefined;
    state.viewsError = new Error("down");
    await openAt(`?view=${LOWS}`);

    await expect
      .element(page.getByText("Your views did not load. The list shows everyone you follow."))
      .toBeVisible();
  });

  it("reads the views again before it refuses a view a navigation names", async () => {
    await openAt("");
    await expect.element(filterMenu()).toBeVisible();
    const created = { ...lows, view: { ...lows.view, id: CREATED, name: "New one", position: 2 } };
    server.views = [lows, fortnight, created];

    pageState.url = new URL(`http://localhost/people?view=${CREATED}`);
    nav.afterNavigate();

    await expect.element(openViewName()).toMatchTextContent("New one");
    expect(calls.viewReads).toBe(1);
    expect(page.getByText(/You have no view with that link/).elements()).toHaveLength(0);
  });
});

describe("the reads", () => {
  it("reads Everyone and a group with every rule and no query, and a view with its own query and no group", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    expect(lastOverview()).toEqual({ rules: OverviewRuleSet.All });

    await tab("Birch cabin").click();
    await expect.poll(lastOverview).toEqual({ group: BIRCH, rules: OverviewRuleSet.All });

    await chooseView("Lows");
    await expect.poll(lastOverview).toEqual({
      rules: OverviewRuleSet.All,
      query: lows.view.query,
    });
    for (const args of calls.overview)
      expect(PeopleOverviewRequestSchema.safeParse(args).success).toBe(true);
    expect(nav.address.search).toBe(`?view=${LOWS}`);
  });

  it("reads a view with the address's unsaved changes over its own query", async () => {
    await openAt(`?view=${LOWS}&q=bo&sort=none`);
    await expect.element(page.getByText("Amy")).toBeVisible();

    expect(lastOverview()).toEqual({
      rules: OverviewRuleSet.All,
      query: { search: "bo", filters: [{ kind: PeopleFilterKind.Flagged }] },
    });
    await expect.element(page.getByTestId("people-search")).toHaveValue("bo");
  });

  it("opens a Review view in its period and reads the review with every rule and its query", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(`?view=${FORTNIGHT}`);

    await expect
      .poll(lastReview)
      .toEqual({ rules: OverviewRuleSet.All, days: 30, query: { search: "a" } });
    expect(PeopleReviewRequestSchema.safeParse(lastReview()).success).toBe(true);
    await expect
      .element(page.getByRole("radio", { name: "30 days" }))
      .toHaveAttribute("aria-checked", "true");
    expect(nav.address.search).toBe(`?view=${FORTNIGHT}`);
  });

  it("reads a group with the filters its address holds", async () => {
    await openAt(`?group=${BIRCH}&filters=flagged,age-at-least.18`);
    await expect.element(page.getByText("Amy")).toBeVisible();

    expect(lastOverview()).toEqual({
      group: BIRCH,
      rules: OverviewRuleSet.All,
      query: {
        filters: [
          { kind: PeopleFilterKind.Flagged },
          { kind: PeopleFilterKind.AgeAtLeast, years: 18 },
        ],
      },
    });
  });

  it("says, while people are checked for a data filter, that the list may grow, counted by the lens's own read", async () => {
    state.pending = 3;
    state.review = {
      ...makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug })))),
      peopleLeftOutPending: 1,
    };
    await openAt("?filters=fact.glucose_statistics.timeBelow.14.above.4");

    await expect
      .element(page.getByTestId("people-still-checking"))
      .toMatchTextContent("Still checking 3 people. The list may grow.");

    await page.getByRole("radio", { name: "Review" }).click();
    await expect
      .element(page.getByTestId("people-still-checking"))
      .toMatchTextContent("Still checking 1 person. The list may grow.");
  });

  it.each(["peopleWithRulesPending", "peopleLeftOutPending"])(
    "reads the review again sooner while the review counts people in %s",
    async (count) => {
      vi.useFakeTimers();
      state.review = {
        ...makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug })))),
        [count]: 2,
      };
      await openAt("?lens=review&days=14");
      flushSync();

      await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS - 1);
      expect(calls.reviewRefreshes).toBe(0);
      await vi.advanceTimersByTimeAsync(1);
      expect(calls.reviewRefreshes).toBe(1);
    }
  );

  it("does not read the review again sooner once no one is pending", async () => {
    vi.useFakeTimers();
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt("?lens=review&days=14");
    flushSync();

    await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS * 4);
    expect(calls.reviewRefreshes).toBe(0);
  });

  it("says nothing of people being checked when the query has no data filter", async () => {
    state.pending = 3;
    await openAt("?filters=flagged");
    await expect.element(page.getByText("Amy")).toBeVisible();
    expect(page.getByTestId("people-still-checking").elements()).toHaveLength(0);
  });

  it("says no one matches when a query leaves no one", async () => {
    state.tenants = [];
    await openAt("?q=zed");
    await expect.element(page.getByRole("heading", { name: "No people match" })).toBeVisible();
  });
});

describe("the search", () => {
  it("reads the list for the search once the typing stops, not on every key", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();

    await userEvent.type(page.getByTestId("people-search"), "bo");

    await expect
      .poll(() => (lastOverview()?.query as { search?: string } | undefined)?.search)
      .toBe("bo");
    const searches = calls.overview.flatMap((args) => {
      const search = (args.query as { search?: string } | undefined)?.search;
      return search ? [search] : [];
    });
    expect(searches.every((search) => search === "bo")).toBe(true);
    expect(nav.address.searchParams.get("q")).toBe("bo");
  });
});

describe("the filters", () => {
  it("says filters combine with AND", async () => {
    await openAt("");
    await chooseFilter("Age at least");
    await expect
      .element(page.getByTestId("people-filter-editor"))
      .toMatchTextContent(
        "Filters combine with AND: the list shows a person only if the person matches all the filters."
      );
  });

  it("puts the control on the search's line, and opens the editor of the kind picked, with the focus in it", async () => {
    await openAt("");
    await expect.element(filterMenu()).toBeVisible();
    const search = page.getByTestId("people-search").element().getBoundingClientRect();
    const button = filterMenu().element().getBoundingClientRect();
    expect(
      Math.abs(button.top + button.height / 2 - (search.top + search.height / 2))
    ).toBeLessThan(4);
    expect(page.getByTestId("people-filter-editor").elements()).toHaveLength(0);

    await chooseFilter("Age at least");
    const editor = page.getByRole("group", { name: "Age at least" });
    await expect.element(editor).toBeVisible();
    await expect.element(editor).toHaveFocus();
    expect(page.getByTestId("people-filter-kind").elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Cancel" }).click();
    await expect.element(filterMenu()).toHaveFocus();
    expect(page.getByTestId("people-filter-editor").elements()).toHaveLength(0);
    expect(nav.address.searchParams.has("filters")).toBe(false);
  });

  it("adds an age bound as a chip, reads it and writes it in the address, and removes it", async () => {
    await openAt("");
    await chooseFilter("Age at least");
    await page.getByRole("spinbutton", { name: "Age in years" }).fill("18");
    await page.getByRole("button", { name: "Add filter" }).click();

    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Age is at least 18 years");
    await expect
      .poll(() => (lastOverview()?.query as { filters?: unknown[] } | undefined)?.filters)
      .toEqual([{ kind: PeopleFilterKind.AgeAtLeast, years: 18 }]);
    expect(nav.address.searchParams.get("filters")).toBe("age-at-least.18");

    await page.getByRole("button", { name: "Remove the filter: Age is at least 18 years" }).click();
    await expect.poll(lastOverview).toEqual({ rules: OverviewRuleSet.All });
    expect(nav.address.searchParams.has("filters")).toBe(false);
  });

  it("adds an age upper bound", async () => {
    await openAt("");
    await chooseFilter("Age at most");
    await page.getByRole("spinbutton", { name: "Age in years" }).fill("12");
    await page.getByRole("button", { name: "Add filter" }).click();
    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Age is at most 12 years");
  });

  it("adds therapy types, any of them", async () => {
    await openAt("");
    await chooseFilter("Therapy type");
    await expect.element(page.getByRole("button", { name: "Add filter" })).toBeDisabled();
    await page.getByRole("checkbox", { name: "Injections" }).click();
    await page.getByRole("checkbox", { name: "Pump", exact: true }).click();
    await page.getByRole("button", { name: "Add filter" }).click();

    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Therapy type: Pump or Injections");
    await expect
      .poll(() => (lastOverview()?.query as { filters?: unknown[] } | undefined)?.filters)
      .toEqual([{ kind: PeopleFilterKind.Therapy, therapyTypes: ["Pump", "Injections"] }]);
  });

  it("adds a goal not met and no goals, each at once and only one time", async () => {
    await openAt("");
    await chooseFilter("A goal is not met");
    await chooseFilter("No goals set");
    await expect
      .poll(() => (lastOverview()?.query as { filters?: unknown[] } | undefined)?.filters)
      .toEqual([{ kind: PeopleFilterKind.GoalNotMet }, { kind: PeopleFilterKind.NoGoals }]);
    await openFilterMenu();
    expect(menuItem("A goal is not met").element().getAttribute("aria-disabled")).toBe("true");
  });

  it("adds flagged only, followed directly, a team and a group", async () => {
    await openAt("");
    await chooseFilter("Flagged only");
    await expect.element(page.getByTestId("people-filter")).toMatchTextContent("Flagged only");
    expect(page.getByTestId("people-filter-editor").elements()).toHaveLength(0);
    await chooseFilter("Followed directly");
    await chooseFilter("Followed through a team");
    await page.getByLabelText("Team", { exact: true }).click();
    await page.getByRole("option", { name: "Ward 4" }).click();
    await page.getByRole("button", { name: "Add filter" }).click();
    await chooseFilter("In a group");
    await page.getByLabelText("Group", { exact: true }).click();
    await page.getByRole("option", { name: "Birch cabin" }).click();
    await page.getByRole("button", { name: "Add filter" }).click();

    await expect
      .poll(() =>
        page
          .getByTestId("people-filter")
          .elements()
          .map((chip) => chip.textContent?.trim())
      )
      .toEqual([
        "Flagged only",
        "Followed directly",
        "Followed through Ward 4",
        "In the group Birch cabin",
      ]);
    expect((lastOverview()?.query as { filters?: unknown[] }).filters).toEqual([
      { kind: PeopleFilterKind.Flagged },
      { kind: PeopleFilterKind.SourceDirect },
      { kind: PeopleFilterKind.SourceTeam, teamId: TEAM },
      { kind: PeopleFilterKind.InGroup, groupId: BIRCH },
    ]);
    expect(nav.address.searchParams.get("filters")).toBe(
      `flagged,direct,team.${TEAM},group.${BIRCH}`
    );
    expect(PeopleOverviewRequestSchema.safeParse(lastOverview()).success).toBe(true);
  });

  it("offers a kind that takes no value only once, and says why it is not offered again", async () => {
    await openAt("?filters=flagged");
    await openFilterMenu();

    const flaggedOnly = menuItem(/^Flagged only/);
    await expect.element(flaggedOnly).toHaveAttribute("aria-disabled", "true");
    await expect.element(flaggedOnly).toHaveAccessibleDescription("This filter is active.");
    expect(
      menuItem(/^Followed directly/)
        .element()
        .getAttribute("aria-disabled")
    ).not.toBe("true");
    await flaggedOnly.click({ force: true });
    await userEvent.keyboard("{Escape}");
    expect(nav.address.searchParams.get("filters")).toBe("flagged");
    expect(page.getByTestId("people-filter").elements()).toHaveLength(1);

    await page.getByRole("button", { name: "Remove the filter: Flagged only" }).click();
    await openFilterMenu();
    expect(
      menuItem(/^Flagged only/)
        .element()
        .getAttribute("aria-disabled")
    ).not.toBe("true");
  });

  it("closes an open editor when a kind that takes no value is picked", async () => {
    await openAt("");
    await chooseFilter("Age at least");
    await expect.element(page.getByTestId("people-filter-editor")).toBeVisible();

    await chooseFilter("Followed directly");
    await expect.element(page.getByTestId("people-filter")).toMatchTextContent("Followed directly");
    expect(page.getByTestId("people-filter-editor").elements()).toHaveLength(0);
  });

  it("names a group whose name another group shares with its team, on the option and the chip", async () => {
    state.groups = [{ ...birch, sharesName: true }];
    await openAt("");
    await chooseFilter("In a group");
    await page.getByLabelText("Group", { exact: true }).click();
    await expect.element(page.getByRole("option", { name: "Birch cabin Camp Wren" })).toBeVisible();
    await page.getByRole("option", { name: "Birch cabin Camp Wren" }).click();
    await page.getByRole("button", { name: "Add filter" }).click();

    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent(/In the group Birch cabin\s*·\s*Camp Wren/);
    await expect
      .element(
        page.getByRole("button", { name: "Remove the filter: In the group Birch cabin, Camp Wren" })
      )
      .toBeVisible();
  });

  it("states no value on a data filter's chip while the facts load, and offers to read them again when they fail", async () => {
    glucoseUnits.current = "mmol";
    state.facts = "loading";
    await openAt(`?filters=${MEAN_FILTER}`);

    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Loading the data filter…");
    expect(page.getByTestId("people-filter").element().textContent).not.toMatch(/\d/);

    state.facts = "failed";
    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("A filter by a figure of their data");
    expect(page.getByTestId("people-filter").element().textContent).not.toMatch(/\d/);
    await expect
      .element(page.getByTestId("people-filter-facts-failed"))
      .toMatchTextContent("The list of figures did not load. The data filters show no values.");

    await page
      .getByTestId("people-filter-facts-failed")
      .getByRole("button", { name: "Try again" })
      .click();
    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Mean glucose in the last 14 days is above 10.0 mmol/L");
    expect(page.getByTestId("people-filter-facts-failed").elements()).toHaveLength(0);
  });

  it("adds a data filter from the rule's fact picker, with no level, a glucose value in mmol/L sent in mg/dL", async () => {
    glucoseUnits.current = "mmol";
    await openAt("");
    await chooseFilter("A figure of their data");

    await expect.element(page.getByText("Suggested filters")).toBeVisible();
    await page.getByRole("button", { name: "More facts" }).click();
    await page.getByTestId("flag-rule-fact-picker").click();
    await page.getByRole("option", { name: "Mean glucose" }).click();
    expect(page.getByText("Level", { exact: true }).elements()).toHaveLength(0);
    await page.getByRole("spinbutton", { name: "Value" }).fill("10");
    await page.getByRole("button", { name: "Add filter" }).click();

    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Mean glucose in the last 14 days is above 10.0 mmol/L");
    const [filter] = (lastOverview()?.query as { filters: Record<string, unknown>[] }).filters;
    expect(filter.kind).toBe(PeopleFilterKind.Fact);
    expect(filter.field).toBe("mean");
    expect(filter.days).toBe(14);
    expect(filter.value).toBeCloseTo(180, 0);
    expect(filter).not.toHaveProperty("level");
    expect(PeopleOverviewRequestSchema.safeParse(lastOverview()).success).toBe(true);
  });

  it("takes no more filters than the API allows, and says why", async () => {
    await openAt(`?filters=${Array(10).fill("flagged").join(",")}`);

    await expect
      .element(page.getByTestId("people-filters-limit"))
      .toMatchTextContent("You have 10 filters, the maximum. Remove a filter to add a new filter.");
    await openFilterMenu();
    const add = menuItem(/^Add a filter/);
    await expect.element(add).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(add)
      .toHaveAccessibleDescription(
        "You have 10 filters, the maximum. Remove a filter to add a new filter."
      );
    expect(menuItem("Flagged only").elements()).toHaveLength(0);
    expect(itemNames("menuitemradio")).toEqual(["Lows", "Fortnight"]);
  });
});

describe("the flag rule chips", () => {
  const BELOW_FILTER = "fact.glucose_statistics.timeBelow.14.above.4";
  const chip = () => page.getByTestId("people-rule-chip");

  beforeEach(() => {
    state.rules = [{ rule: makeRule(), cannotCheckCount: 0 }];
  });

  it("filters the list by a rule's own condition on a press, in the address, and takes the filter off on the next", async () => {
    await openAt("");
    await expect.element(chip()).toHaveAttribute("aria-pressed", "false");
    await chip().click();

    await expect.element(chip()).toHaveAttribute("aria-pressed", "true");
    expect(nav.address.searchParams.get("filters")).toBe(BELOW_FILTER);
    await expect
      .element(page.getByTestId("people-filter"))
      .toMatchTextContent("Time below consensus range in the last 14 days is above 4%");
    await expect
      .poll(() => (lastOverview()?.query as { filters?: unknown[] } | undefined)?.filters)
      .toEqual([
        {
          kind: PeopleFilterKind.Fact,
          dataset: "glucose_statistics",
          field: "timeBelow",
          days: 14,
          comparison: FlagRuleComparison.Above,
          value: 4,
        },
      ]);
    expect(PeopleOverviewRequestSchema.safeParse(lastOverview()).success).toBe(true);

    await chip().click();
    await expect.element(chip()).toHaveAttribute("aria-pressed", "false");
    expect(nav.address.searchParams.has("filters")).toBe(false);
    await expect.poll(lastOverview).toEqual({ rules: OverviewRuleSet.All });
  });

  it("shows a chip as pressed for an equal filter the viewer added by hand, and not once it is removed", async () => {
    await openAt(`?filters=flagged,${BELOW_FILTER}`);
    await expect.element(chip()).toHaveAttribute("aria-pressed", "true");

    await page
      .getByRole("button", {
        name: "Remove the filter: Time below consensus range in the last 14 days is above 4%",
      })
      .click();
    await expect.element(chip()).toHaveAttribute("aria-pressed", "false");
    expect(nav.address.searchParams.get("filters")).toBe("flagged");
  });

  it("keeps the chips in reach when a rule's filter leaves no one, and shows none to a viewer who follows no one", async () => {
    state.tenants = [];
    await openAt(`?filters=${BELOW_FILTER}`);
    await expect.element(page.getByRole("heading", { name: "No people match" })).toBeVisible();
    await expect.element(chip()).toHaveAttribute("aria-pressed", "true");

    await chip().click();
    await expect
      .element(page.getByRole("heading", { name: "You follow no other people" }))
      .toBeVisible();
    expect(page.getByTestId("people-rule-strip").elements()).toHaveLength(0);
  });

  it("opens a view that holds a rule's filter with the rule's chip pressed", async () => {
    state.views = [
      {
        ...lows,
        view: {
          ...lows.view,
          query: {
            filters: [
              {
                kind: PeopleFilterKind.Fact,
                dataset: "glucose_statistics",
                field: "timeBelow",
                days: 14,
                comparison: FlagRuleComparison.Above,
                value: 4,
              },
            ],
          },
        },
      },
    ];
    await openAt(`?view=${LOWS}`);

    await expect.element(chip()).toHaveAttribute("aria-pressed", "true");
    await chip().click();
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
    expect(nav.address.search).toBe(`?view=${LOWS}&filters=`);
  });
});

describe("the sort", () => {
  it("sorts by a heading, then reverses, then clears, with aria-sort, and keeps the API's order", async () => {
    state.tenants = [
      flagged("fay"),
      ...["ed", "amy", "di", "bo"].map((slug) => makePerson({ slug })),
    ];
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    const glucose = page.getByRole("button", { name: "Glucose, mg/dL" });
    const header = () => glucose.element().closest("[role='columnheader']");

    await glucose.click();
    await expect.poll(() => header()?.getAttribute("aria-sort")).toBe("ascending");
    expect((lastOverview()?.query as { sort?: unknown }).sort).toEqual({
      column: PeopleSortColumn.Glucose,
      direction: PeopleSortDirection.Ascending,
    });
    expect(nav.address.searchParams.get("sort")).toBe("glucose.asc");
    expect(names()).toEqual(["Fay", "Ed", "Amy", "Di", "Bo"]);

    await glucose.click();
    await expect.poll(() => header()?.getAttribute("aria-sort")).toBe("descending");
    expect(nav.address.searchParams.get("sort")).toBe("glucose.desc");

    await glucose.click();
    await expect.poll(() => header()?.hasAttribute("aria-sort")).toBe(false);
    expect(lastOverview()).toEqual({ rules: OverviewRuleSet.All });
    expect(nav.address.searchParams.has("sort")).toBe(false);
  });

  it("keeps the sort menu in step with a heading through its three presses, and marks the heading of a sort from the menu", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    const menu = page.getByTestId("people-sort");
    const glucose = page.getByRole("button", { name: "Glucose, mg/dL" });
    await expect.element(menu).toMatchTextContent("Flagged first, then by name");

    await glucose.click();
    await expect.element(menu).toMatchTextContent("Glucose, lowest first");
    await glucose.click();
    await expect.element(menu).toMatchTextContent("Glucose, highest first");
    await glucose.click();
    await expect.element(menu).toMatchTextContent("Flagged first, then by name");

    await menu.click();
    await page.getByRole("option", { name: "Reservoir, highest first" }).click();
    await expect.poll(() => sortedHeadings()).toEqual(["Reservoir"]);
    expect(sortedHeader()?.getAttribute("aria-sort")).toBe("descending");
    expect(nav.address.searchParams.get("sort")).toBe("reservoir.desc");

    await glucose.click();
    await expect.element(menu).toMatchTextContent("Glucose, lowest first");
    await expect.poll(() => sortedHeadings()).toEqual(["Glucose, mg/dL"]);
  });

  it("shows the sort menu in the toolbar at a narrow and a wide width", async () => {
    await page.viewport(375, 900);
    const view = await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    const toolbarMenu = page.getByTestId("people-query").getByTestId("people-sort");
    await expect.element(toolbarMenu).toBeVisible();
    expect(page.getByTestId("people-column-labels").element()).not.toBeVisible();
    view.unmount();

    await page.viewport(1100, 900);
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    await expect.element(toolbarMenu).toBeVisible();
    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(page.getByTestId("people-rows").getByTestId("people-sort").elements()).toHaveLength(0);
  });

  it("shows a saved view's sort as the chosen item in the menu", async () => {
    await openAt(`?view=${LOWS}`);
    const menu = page.getByTestId("people-sort");
    await expect.element(menu).toMatchTextContent("Glucose, highest first");

    await menu.click();
    await expect
      .element(page.getByRole("option", { name: "Glucose, highest first" }))
      .toHaveAttribute("aria-selected", "true");
  });

  const SORT_MENU_CASES = [
    { name: "Now with its own columns", address: "" },
    { name: "Now with other columns", address: "?cols=reading-age.iob.trackers" },
    { name: "Review with its own columns", address: "?lens=review&days=14" },
    {
      name: "Review with other columns",
      address: "?lens=review&days=14&cols=time-in-ranges.time-above.gri.goals",
    },
  ];

  async function openSortMenuCase(address: string) {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(address);
    await expect.element(page.getByText("Amy")).toBeVisible();
    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    const menu = page.getByTestId("people-sort");
    const shown = () => menu.element().textContent?.replace(/\s+/g, " ").trim();
    return { menu, shown, offered: (await sortOptions()).slice(1) };
  }

  it.each(SORT_MENU_CASES)(
    "offers in the menu each sort of the headings shown: $name",
    async ({ address }) => {
      const { shown, offered } = await openSortMenuCase(address);

      const headingButtons = page
        .getByTestId("people-column-labels")
        .getByRole("button")
        .elements()
        .filter(
          (button): button is HTMLElement =>
            button instanceof HTMLElement && button.dataset.testid !== "ranges-sort"
        );
      expect(headingButtons.length).toBeGreaterThan(1);
      for (const button of headingButtons) {
        for (let press = 0; press < 2; press++) {
          const before = shown();
          button.click();
          await vi.waitFor(() => expect(shown()).not.toBe(before));
          expect(offered).toContain(shown());
        }
        button.click();
      }
    }
  );

  const SORT_MENU_HALVES = SORT_MENU_CASES.flatMap((menuCase) => [
    { ...menuCase, half: "first" as const },
    { ...menuCase, half: "second" as const },
  ]);

  it.each(SORT_MENU_HALVES)(
    "marks one heading for each sort the menu offers, half $half: $name",
    async ({ address, half }) => {
      const { menu, shown, offered } = await openSortMenuCase(address);

      for (const option of offered.filter((_, at) => at % 2 === (half === "first" ? 0 : 1))) {
        await userEvent.click(menu.element());
        const item = await vi.waitFor(() => {
          const found = Array.from(document.querySelectorAll<HTMLElement>("[role=option]")).find(
            (candidate) => candidate.textContent?.replace(/\s+/g, " ").trim() === option
          );
          expect(found).toBeDefined();
          return found!;
        });
        // A click by position can land on the next item: it scrolls a long list first, and the scroll button
        // that then appears moves the items.
        item.dispatchEvent(new PointerEvent("pointerup", { bubbles: true, cancelable: true }));
        await vi.waitFor(() => expect(shown()).toBe(option));
        await vi.waitFor(() => expect(sortedHeadings()).toHaveLength(1));
      }
    }
  );

  it("offers a below band in the menu with the Time below column hidden, and marks the Time in ranges heading", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt("?lens=review&days=14&cols=time-in-ranges.time-above.gri.goals");
    await expect.element(page.getByText("Amy")).toBeVisible();
    const menu = page.getByTestId("people-sort");

    await menu.click();
    await page.getByRole("option", { name: "Below 70, highest first", exact: true }).click();

    await expect
      .poll(() => sortedHeadings())
      .toEqual(["Time in ranges, sort by Glycemia Risk Index"]);
    expect(sortedHeader()?.getAttribute("aria-sort")).toBe("descending");
  });

  it("names the GMI and CV sorts in the menu of the Review lens", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt("?lens=review&days=14");
    await expect.element(page.getByText("Amy")).toBeVisible();

    const offered = await sortOptions();
    for (const name of [
      "GMI, lowest first",
      "GMI, highest first",
      "CV, lowest first",
      "CV, highest first",
    ]) {
      expect(offered).toContain(name);
    }
  });

  it("keeps the list and the header's focus while each sort is read, and says the kept list is being updated", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    await expect.element(page.getByText("6 people.")).toBeVisible();
    const glucose = page.getByRole("button", { name: "Glucose, mg/dL" });
    const header = () => glucose.element().closest("[role='columnheader']");
    const list = () => page.getByTestId("people-list").element();
    const rows = () => page.getByTestId("people-rows").element();

    async function expectKept(order: string[]) {
      await expect.poll(() => list().getAttribute("aria-busy")).toBe("true");
      await expect
        .element(page.getByTestId("people-updating"))
        .toMatchTextContent("Updating the list…");
      expect(page.getByText(/^\d+ (people|person)\.$/).elements()).toHaveLength(0);
      expect(rows().classList.contains("opacity-60")).toBe(true);
      expect(names()).toEqual(order);
      expect(page.getByText("Loading…").elements()).toHaveLength(0);
      expect(document.activeElement).toBe(glucose.element());
    }

    async function expectFresh(order: string[]) {
      await expect.poll(() => list().hasAttribute("aria-busy")).toBe(false);
      await expect.poll(names).toEqual(order);
      await expect.element(page.getByText(`${order.length} people.`)).toBeVisible();
      expect(page.getByTestId("people-updating").elements()).toHaveLength(0);
      expect(rows().classList.contains("opacity-60")).toBe(false);
      expect(document.activeElement).toBe(glucose.element());
    }

    state.unanswered = (args) => "query" in args;
    await glucose.click();
    await expect.poll(() => header()?.getAttribute("aria-sort")).toBe("ascending");
    await expectKept(["Amy", "Bo", "Cy", "Di", "Ed", "Fay"]);

    state.tenants = ["fay", "ed", "di", "cy", "bo"].map((slug) => makePerson({ slug }));
    state.unanswered = () => false;
    await expectFresh(["Fay", "Ed", "Di", "Cy", "Bo"]);
    expect(header()?.getAttribute("aria-sort")).toBe("ascending");

    state.unanswered = (args) => "query" in args;
    await glucose.click();
    await expect.poll(() => header()?.getAttribute("aria-sort")).toBe("descending");
    await expectKept(["Fay", "Ed", "Di", "Cy", "Bo"]);

    state.tenants = ["bo", "cy", "di", "ed", "fay"].map((slug) => makePerson({ slug }));
    state.unanswered = () => false;
    await expectFresh(["Bo", "Cy", "Di", "Ed", "Fay"]);
    expect(header()?.getAttribute("aria-sort")).toBe("descending");

    await glucose.click();
    await expect.poll(() => header()?.hasAttribute("aria-sort")).toBe(false);
    await expectFresh(["Bo", "Cy", "Di", "Ed", "Fay"]);
  });

  it("shows no pending line and no empty state of an earlier query while a data filter's new read runs", async () => {
    state.pending = 3;
    state.tenants = [];
    await openAt("?filters=fact.glucose_statistics.timeBelow.14.above.4");
    await expect.element(page.getByRole("heading", { name: "No people match" })).toBeVisible();
    await expect
      .element(page.getByTestId("people-still-checking"))
      .toMatchTextContent("Still checking 3 people. The list may grow.");

    state.unanswered = (args) => (args.query as { search?: string } | undefined)?.search === "a";
    await userEvent.type(page.getByTestId("people-search"), "a");

    await expect
      .poll(() => page.getByTestId("people-list").element().getAttribute("aria-busy"))
      .toBe("true");
    await expect
      .element(page.getByTestId("people-updating"))
      .toMatchTextContent("Updating the list…");
    expect(page.getByTestId("people-still-checking").elements()).toHaveLength(0);
    expect(page.getByRole("heading", { name: "No people match" }).elements()).toHaveLength(0);
    expect(page.getByText(/^\d+ (people|person)\.$/).elements()).toHaveLength(0);

    state.unanswered = () => false;
    await expect.element(page.getByRole("heading", { name: "No people match" })).toBeVisible();
    await expect
      .element(page.getByTestId("people-still-checking"))
      .toMatchTextContent("Still checking 3 people. The list may grow.");
    expect(page.getByTestId("people-list").element().hasAttribute("aria-busy")).toBe(false);
  });

  it("keeps the rows' order under a review sort until the review of the new query answers", async () => {
    state.review = makeReview(
      ["cy", "amy", "fay", "bo", "ed", "di"].map((slug) => makeReviewEntry(makePerson({ slug })))
    );
    await openAt("?lens=review&days=14&sort=time-in-range.desc");
    await expect.poll(names).toEqual(["Cy", "Amy", "Fay", "Bo", "Ed", "Di"]);

    state.unanswered = (args) =>
      (args.query as { search?: string } | undefined)?.search === "a" && "days" in args;
    await userEvent.type(page.getByTestId("people-search"), "a");

    await expect
      .poll(() => page.getByTestId("people-list").element().getAttribute("aria-busy"))
      .toBe("true");
    expect(names()).toEqual(["Cy", "Amy", "Fay", "Bo", "Ed", "Di"]);

    state.review = makeReview(
      ["di", "ed", "bo", "fay", "amy", "cy"].map((slug) => makeReviewEntry(makePerson({ slug })))
    );
    state.unanswered = () => false;
    await expect.poll(names).toEqual(["Di", "Ed", "Bo", "Fay", "Amy", "Cy"]);
    expect(page.getByTestId("people-list").element().hasAttribute("aria-busy")).toBe(false);
  });

  it("shows nothing of the previous view's people under a review sort until the new view's review answers", async () => {
    const byRange = {
      column: PeopleSortColumn.TimeInRange,
      direction: PeopleSortDirection.Descending,
    };
    const reviewed = (view: PeopleViewSummary, search?: string): PeopleViewSummary => ({
      ...view,
      view: {
        ...view.view,
        query: { sort: byRange, search },
        lens: PeopleLens.Review,
        reviewDays: 14,
      },
    });
    state.views = [reviewed(lows), reviewed(fortnight, "o")];
    const people = (...slugs: string[]) => slugs.map((slug) => makePerson({ slug }));
    state.peopleOf = (args) =>
      (args.query as { search?: string } | undefined)?.search === "o"
        ? people("cy", "di")
        : people("amy", "bo");
    state.review = makeReview(["amy", "bo"].map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(`?view=${LOWS}`);
    await expect.poll(names).toEqual(["Amy", "Bo"]);

    state.unanswered = (args) =>
      "days" in args && (args.query as { search?: string } | undefined)?.search === "o";
    await chooseView("Fortnight");

    await expect.poll(names).toEqual(["Cy", "Di"]);
    expect(page.getByTestId("people-list").element().getAttribute("aria-busy")).toBe("true");
  });

  it("shows the tab's people in the list's order, not the old period's review order, until the new period's review answers", async () => {
    state.review = makeReview(
      ["cy", "amy", "fay", "bo", "ed", "di"].map((slug) => makeReviewEntry(makePerson({ slug })))
    );
    await openAt("?lens=review&days=14&sort=time-in-range.desc");
    await expect.poll(names).toEqual(["Cy", "Amy", "Fay", "Bo", "Ed", "Di"]);

    state.unanswered = (args) => args.days === 30;
    await page.getByRole("radio", { name: "30 days" }).click();

    await expect
      .poll(() => page.getByTestId("people-list").element().getAttribute("aria-busy"))
      .toBe("true");
    expect(names()).toEqual(["Amy", "Bo", "Cy", "Di", "Ed", "Fay"]);

    state.review = makeReview(
      ["di", "ed", "bo", "fay", "amy", "cy"].map((slug) => makeReviewEntry(makePerson({ slug })))
    );
    state.unanswered = () => false;
    await expect.poll(names).toEqual(["Di", "Ed", "Bo", "Fay", "Amy", "Cy"]);
    expect(page.getByTestId("people-list").element().hasAttribute("aria-busy")).toBe(false);
  });

  it("says Loading only for the first read", async () => {
    state.unanswered = () => true;
    await openAt("");
    await expect.element(page.getByText("Loading…")).toBeVisible();
    expect(page.getByTestId("person-row").elements()).toHaveLength(0);
  });

  it("shows no sort the Review lens does not show, from an address or a Now view opened in Review", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt("?lens=review&days=14&sort=glucose.asc");

    await expect.poll(lastReview).toEqual({ rules: OverviewRuleSet.All, days: 14 });
    await expect.element(page.getByText("Amy")).toBeVisible();
    expect(document.querySelectorAll("[aria-sort]")).toHaveLength(0);
  });

  it("saves a Now view opened in Review without the sort Review does not show", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(`?view=${LOWS}&lens=review`);

    await expect.poll(lastReview).toEqual({
      rules: OverviewRuleSet.All,
      days: 14,
      query: { filters: [{ kind: PeopleFilterKind.Flagged }] },
    });
    await page.getByRole("button", { name: "Save changes", exact: true }).click();

    await expect.poll(() => calls.update.mock.calls.length).toBe(1);
    const { request } = calls.update.mock.calls[0][0] as { request: unknown };
    expect(request).toEqual({
      name: "Lows",
      query: { filters: [{ kind: PeopleFilterKind.Flagged }] },
      lens: PeopleLens.Review,
      reviewDays: 14,
    });
    expect(PeopleViewRequestSchema.safeParse(request).success).toBe(true);
  });

  it("lists the Review lens in the review's order under a sort by a review figure", async () => {
    state.tenants = PEOPLE.map((slug) => makePerson({ slug }));
    state.review = makeReview(
      ["cy", "amy", "fay", "bo", "ed", "di"].map((slug) => makeReviewEntry(makePerson({ slug })))
    );
    await openAt("?lens=review&days=14&sort=time-in-range.desc");

    await expect.poll(names).toEqual(["Cy", "Amy", "Fay", "Bo", "Ed", "Di"]);
    expect((lastReview()?.query as { sort?: unknown }).sort).toEqual({
      column: PeopleSortColumn.TimeInRange,
      direction: PeopleSortDirection.Descending,
    });
  });

  it("keeps the list's order in the Review lens with no review sort", async () => {
    state.review = makeReview(
      ["cy", "amy", "fay", "bo", "ed", "di"].map((slug) => makeReviewEntry(makePerson({ slug })))
    );
    await openAt("?lens=review&days=14");

    await expect.poll(names).toEqual(["Amy", "Bo", "Cy", "Di", "Ed", "Fay"]);
    expect(lastReview()).toEqual({ rules: OverviewRuleSet.All, days: 14 });
  });

  it("drops a sort the Review lens does not show when the lens changes", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt("?sort=glucose.asc");
    await expect.element(page.getByText("Amy")).toBeVisible();

    await page.getByRole("radio", { name: "Review" }).click();

    await expect.poll(lastReview).toEqual({ rules: OverviewRuleSet.All, days: 14 });
    expect(nav.address.searchParams.has("sort")).toBe(false);
  });
});

describe("saving", () => {
  it("lets the arrow keys reach a disabled item, which is described by its reason and does nothing", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    await openFilterMenu();
    const save = menuItem(/^Save as new view/);
    for (let step = 0; step < 16 && document.activeElement !== save.element(); step++) {
      await userEvent.keyboard("{ArrowDown}");
    }

    await expect.element(save).toHaveFocus();
    await expect.element(save).toHaveAccessibleName("Save as new view");
    await expect
      .element(save)
      .toHaveAccessibleDescription(
        "First add a search, a filter or a sort, select Review, or change the columns."
      );
    await userEvent.keyboard("{Enter}");
    await expect.element(page.getByRole("menu")).toBeVisible();
    expect(page.getByTestId("people-view-new").elements()).toHaveLength(0);
  });

  it("disables Save as new view, and says why, until there is something to keep", async () => {
    await openAt("");
    await expect.element(page.getByText("Amy")).toBeVisible();
    await openFilterMenu();
    await expect.element(menuItem(/^Save as new view/)).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(menuItem(/^Save as new view/))
      .toMatchTextContent(
        "First add a search, a filter or a sort, select Review, or change the columns."
      );
    await userEvent.keyboard("{Escape}");

    await chooseFilter("Flagged only");
    await openFilterMenu();
    expect(
      menuItem(/^Save as new view/)
        .element()
        .getAttribute("aria-disabled")
    ).not.toBe("true");
    expect(
      page
        .getByRole("menu")
        .getByText(/You (have|cannot)|First add/)
        .elements()
    ).toHaveLength(0);
  });

  it("saves the search, filters, sort and lens as a new view and opens it, its address holding only the view", async () => {
    calls.create.mockImplementation(async () => {
      const created = {
        ...lows,
        view: { ...lows.view, id: CREATED, name: "Ward lows", position: 2 },
      };
      state.views = [lows, fortnight, created];
      return created.view;
    });
    await openAt(`?filters=flagged&q=a&sort=glucose.desc`);
    await startSaveAsNew();
    await page.getByRole("textbox", { name: "Name" }).fill(" Ward lows ");
    await page.getByRole("dialog").getByRole("button", { name: "Save as new view" }).click();

    await expect.element(openViewName()).toMatchTextContent("Ward lows");
    const request = calls.create.mock.calls[0][0];
    expect(request).toEqual({
      name: "Ward lows",
      query: {
        search: "a",
        filters: [{ kind: PeopleFilterKind.Flagged }],
        sort: { column: PeopleSortColumn.Glucose, direction: PeopleSortDirection.Descending },
      },
      lens: PeopleLens.Now,
    });
    expect(PeopleViewRequestSchema.safeParse(request).success).toBe(true);
    expect(nav.address.search).toBe(`?view=${CREATED}`);
  });

  it("says, saving from a group, that a view starts from everyone", async () => {
    await openAt(`?group=${BIRCH}&filters=flagged`);
    await startSaveAsNew();
    await expect
      .element(page.getByTestId("people-view-from-group"))
      .toMatchTextContent(
        'A view starts from everyone you follow, not only this group. To keep to this group, add the filter "In a group".'
      );
  });

  it("shows the API's reason in place when the name is taken", async () => {
    calls.create.mockRejectedValue(rejection(409, "people_view_name_taken"));
    await openAt("?filters=flagged");
    await startSaveAsNew();
    await page.getByRole("textbox", { name: "Name" }).fill("Lows");
    await page.getByRole("dialog").getByRole("button", { name: "Save as new view" }).click();

    await expect
      .element(page.getByRole("dialog").getByRole("alert"))
      .toMatchTextContent("You have a view with this name. Use a different name.");
    await expect
      .element(page.getByRole("textbox", { name: "Name" }))
      .toHaveAttribute("aria-invalid", "true");
  });

  it("never calls a failure of the server a taken name", async () => {
    calls.create.mockRejectedValue(rejection(500));
    await openAt("?filters=flagged");
    await startSaveAsNew();
    await page.getByRole("textbox", { name: "Name" }).fill("Lows");
    await page.getByRole("dialog").getByRole("button", { name: "Save as new view" }).click();

    await expect
      .element(page.getByRole("dialog").getByRole("alert"))
      .toMatchTextContent("Could not save the view. Try again.");
    expect(page.getByRole("textbox", { name: "Name" }).element().hasAttribute("aria-invalid")).toBe(
      false
    );
  });

  it("disables Save as new view at the limit, and says why", async () => {
    state.limit = 2;
    await openAt("?filters=flagged");

    await openFilterMenu();
    await expect.element(menuItem(/^Save as new view/)).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(page.getByRole("menu").getByText(/You (have|cannot)|First add/))
      .toMatchTextContent("You have 2 views, the maximum. Delete a view to save a new view.");
    expect(getComputedStyle(menuItem(/^Save as new view/).element()).opacity).toBe("1");
  });

  it("offers Save changes on a view only with unsaved changes, and saves them over it", async () => {
    calls.update.mockImplementation(async (args) => {
      const { request } = args as { request: { query: typeof lows.view.query } };
      state.views = [{ ...lows, view: { ...lows.view, query: request.query } }, fortnight];
      return {};
    });
    await openAt(`?view=${LOWS}`);
    await expect.element(page.getByText("Amy")).toBeVisible();
    expect(page.getByRole("button", { name: "Save changes", exact: true }).elements()).toHaveLength(
      0
    );

    await openFilterMenu();
    expect(menuItem(/^Save changes/).elements()).toHaveLength(0);
    await userEvent.keyboard("{Escape}");

    await userEvent.type(page.getByTestId("people-search"), "bo");
    await expect
      .element(page.getByTestId("people-view-unsaved"))
      .toMatchTextContent("Changes not saved");
    const line = page.getByTestId("people-filter-line").element();
    expect(line.textContent?.replace(/\s+/g, " ").trim()).toBe(
      "View: Lows Flagged only Changes not saved Save changes Discard changes"
    );
    await page.getByRole("button", { name: "Save changes", exact: true }).click();

    await expect.poll(() => calls.update.mock.calls.length).toBe(1);
    const args = calls.update.mock.calls[0][0] as { viewId: string; request: unknown };
    expect(args.viewId).toBe(LOWS);
    expect(args.request).toEqual({
      name: "Lows",
      query: { search: "bo", ...lows.view.query },
      lens: PeopleLens.Now,
    });
    expect(PeopleViewRequestSchema.safeParse(args.request).success).toBe(true);
    await expect.poll(() => nav.address.search).toBe(`?view=${LOWS}`);
    expect(page.getByTestId("people-view-unsaved").elements()).toHaveLength(0);
  });

  it("saves the changes from the menu too, beside Save as new view", async () => {
    await openAt(`?view=${LOWS}&q=bo`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
    await openFilterMenu();
    await expect.element(menuItem(/^Save as new view/)).toBeVisible();
    await menuItem(/^Save changes/).click();

    await expect.poll(() => calls.update.mock.calls.length).toBe(1);
    expect((calls.update.mock.calls[0][0] as { viewId: string }).viewId).toBe(LOWS);
  });

  it("says in place when the changes to a view do not save", async () => {
    calls.update.mockRejectedValue(rejection(500));
    await openAt(`?view=${LOWS}&q=bo`);
    await page.getByRole("button", { name: "Save changes", exact: true }).click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Could not save the view. Try again.");
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
  });

  it("discards the changes to a view, back to the view as saved", async () => {
    await openAt(`?view=${FORTNIGHT}&q=bo&days=90`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
    await page.getByRole("button", { name: "Discard changes" }).click();

    await expect.poll(() => nav.address.search).toBe(`?view=${FORTNIGHT}`);
    await expect.element(page.getByTestId("people-search")).toHaveValue("a");
    await expect
      .element(page.getByRole("radio", { name: "30 days" }))
      .toHaveAttribute("aria-checked", "true");
    expect(page.getByTestId("people-view-unsaved").elements()).toHaveLength(0);
    expect(calls.update).not.toHaveBeenCalled();
  });

  it("keeps what the viewer types while a save runs, as a change over the saved view", async () => {
    let finish = () => {};
    calls.update.mockImplementation(
      (args) =>
        new Promise((resolve) => {
          finish = () => {
            const { request } = args as { request: { query: typeof lows.view.query } };
            state.views = [{ ...lows, view: { ...lows.view, query: request.query } }, fortnight];
            resolve({});
          };
        })
    );
    await openAt(`?view=${LOWS}&q=bo`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
    await page.getByRole("button", { name: "Save changes", exact: true }).click();
    await expect.poll(() => calls.update.mock.calls.length).toBe(1);

    await userEvent.type(page.getByTestId("people-search"), "b");
    await expect.poll(() => nav.address.searchParams.get("q")).toBe("bob");
    finish();

    await expect.poll(() => state.views?.[0].view.query?.search).toBe("bo");
    await expect.element(page.getByTestId("people-search")).toHaveValue("bob");
    await expect.poll(() => nav.address.search).toBe(`?view=${LOWS}&q=bob`);
    await expect.element(page.getByTestId("people-view-unsaved")).toBeVisible();
  });

  it("leaves the address of another tab alone when a save ends after the viewer left the view", async () => {
    let finish = () => {};
    calls.update.mockImplementation(
      () =>
        new Promise((resolve) => {
          finish = () => resolve({});
        })
    );
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(`?view=${FORTNIGHT}&q=bo`);
    await page.getByRole("button", { name: "Save changes", exact: true }).click();
    await expect.poll(() => calls.update.mock.calls.length).toBe(1);

    await tab("Everyone").click();
    await expect.poll(() => nav.address.search).toBe("?lens=review&days=30");
    finish();
    await expect.poll(() => calls.update.mock.settledResults[0]?.type).toBe("fulfilled");
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(nav.address.search).toBe("?lens=review&days=30");
  });

  it("saves a Review view's lens and period", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(`?view=${FORTNIGHT}`);
    await page.getByRole("radio", { name: "90 days" }).click();
    await expect.poll(() => nav.address.search).toBe(`?view=${FORTNIGHT}&lens=review&days=90`);
    await page.getByRole("button", { name: "Save changes", exact: true }).click();

    await expect.poll(() => calls.update.mock.calls.length).toBe(1);
    expect((calls.update.mock.calls[0][0] as { request: unknown }).request).toEqual({
      name: "Fortnight",
      query: { search: "a" },
      lens: PeopleLens.Review,
      reviewDays: 90,
    });
  });
});

describe("a demo subject", () => {
  const clinic = {
    baseDomain: "example.com",
    refusedAsDemoSubject: true,
    refusedStaffWritesAsDemoSubject: false,
    demoPersona: "clinic",
  };

  it("keeps and manages views as the clinic persona, which the demo lets write them", async () => {
    pageState.data = clinic;
    await openAt("?filters=flagged");

    await openFilterMenu();
    expect(
      menuItem(/^Save as new view/)
        .element()
        .getAttribute("aria-disabled")
    ).not.toBe("true");
    expect(
      menuItem(/^Manage views/)
        .element()
        .getAttribute("aria-disabled")
    ).not.toBe("true");
    expect(
      page
        .getByRole("menu")
        .getByText(/You (have|cannot)|First add/)
        .elements()
    ).toHaveLength(0);
  });

  it("disables saving and managing views, and says why, where the demo refuses the staff writes", async () => {
    pageState.data = { ...clinic, refusedStaffWritesAsDemoSubject: true };
    await openAt(`?view=${LOWS}&q=bo`);

    await expect
      .element(page.getByRole("button", { name: "Save changes", exact: true }))
      .toBeDisabled();
    await expect
      .element(page.getByTestId("people-views-demo"))
      .toMatchTextContent("You cannot save views in the demo.");
    await expect.element(page.getByRole("button", { name: "Discard changes" })).toBeEnabled();
    await openFilterMenu();
    await expect.element(menuItem(/^Save changes/)).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(menuItem(/^Save changes/))
      .toHaveAccessibleDescription("You cannot save views in the demo.");
    await expect.element(menuItem(/^Save as new view/)).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(menuItem(/^Save as new view/))
      .toMatchTextContent("You cannot save views in the demo.");
    await expect.element(menuItem(/^Manage views/)).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(menuItem(/^Manage views/))
      .toMatchTextContent("You cannot change views in the demo.");
  });

  it("disables saving views for the personal persona", async () => {
    pageState.data = {
      baseDomain: "example.com",
      refusedAsDemoSubject: true,
      refusedStaffWritesAsDemoSubject: true,
      demoPersona: null,
    };
    await openAt("?filters=flagged");

    await openFilterMenu();
    await expect.element(menuItem(/^Save as new view/)).toHaveAttribute("aria-disabled", "true");
  });
});

describe("managing views", () => {
  async function manage() {
    await openFilterMenu();
    await menuItem(/^Manage views/).click();
    await expect.element(page.getByTestId("people-views-manager")).toBeVisible();
  }

  const dialog = () => page.getByRole("dialog");

  async function startNewView() {
    await manage();
    await page.getByRole("button", { name: "New view" }).click();
    await expect.element(page.getByTestId("people-view-draft")).toBeVisible();
    await expect.element(dialog().getByRole("textbox", { name: "Name" })).toHaveFocus();
  }

  it("puts the buttons of a view below its name on a phone", async () => {
    const original = [window.innerWidth, window.innerHeight] as const;
    await emulateTouch(true);
    await page.viewport(360, 800);
    try {
      await openAt("");
      await manage();
      const row = page.getByTestId("people-view-row").first();
      const buttons = row.getByRole("button").elements();
      const name = row.element().querySelector("span")!;

      expect(buttons).toHaveLength(4);
      for (const button of buttons) expect(isBelow(button, name)).toBe(true);
    } finally {
      await emulateTouch(false);
      await page.viewport(...original);
    }
  });

  it("offers in the editor's Sort what the toolbar menu offers", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt("?lens=review&days=14");
    await expect.element(page.getByText("Amy")).toBeVisible();
    const inToolbar = await sortOptions();

    await startNewView();
    await dialog().getByRole("radio", { name: "Review" }).click();
    await dialog().getByLabelText("Sort").click();
    await expect.element(page.getByRole("option").first()).toBeVisible();
    const inEditor = itemNames("option");

    expect(inToolbar).toContain("GMI, highest first");
    expect(inEditor).toEqual(inToolbar);
  });

  it("lists in the editor a sort its columns no longer offer, as the toolbar menu does", async () => {
    state.review = makeReview(PEOPLE.map((slug) => makeReviewEntry(makePerson({ slug }))));
    await openAt(
      "?lens=review&days=14&sort=gmi.desc&cols=time-in-ranges.time-below.time-in-range-change.hourly-profile.cv.wear"
    );
    await expect.element(page.getByText("Amy")).toBeVisible();
    const inToolbar = await sortOptions();
    expect(inToolbar).toContain("GMI, highest first");
    expect(inToolbar).not.toContain("GMI, lowest first");

    await startNewView();
    await dialog().getByRole("radio", { name: "Review" }).click();
    await dialog().getByLabelText("Sort").click();
    await page.getByRole("option", { name: "GMI, highest first" }).click();
    await dialog().getByTestId("people-columns-menu").click();
    await page.getByRole("menuitemcheckbox", { name: "GMI" }).click();
    await userEvent.keyboard("{Escape}");
    await expect
      .element(page.getByRole("menuitemcheckbox", { name: "GMI" }))
      .not.toBeInTheDocument();

    const sort = dialog().getByLabelText("Sort");
    await expect.element(sort).toMatchTextContent("GMI, highest first");
    await sort.click();
    await expect.element(page.getByRole("option").first()).toBeVisible();
    expect(itemNames("option")).toEqual(inToolbar);
    await expect
      .element(page.getByRole("option", { name: "GMI, highest first" }))
      .toHaveAttribute("aria-selected", "true");
  });

  it("makes a new view with a name, a search, a filter, the Review lens, a period and a sort, and lists it", async () => {
    calls.create.mockImplementation(async () => {
      const created = {
        ...fortnight,
        view: { ...fortnight.view, id: CREATED, name: "Paeds review", position: 2 },
      };
      state.views = [lows, fortnight, created];
      return created.view;
    });
    await openAt("");
    await startNewView();
    await expect.element(dialog().getByRole("heading", { name: "New view" })).toBeVisible();
    await expect
      .element(page.getByTestId("people-view-draft-empty"))
      .toMatchTextContent(
        "First add a search, a filter or a sort, select Review, or change the columns."
      );
    const save = dialog().getByRole("button", { name: "Save view" });
    await dialog().getByRole("textbox", { name: "Name" }).fill(" Paeds review ");
    await expect.element(save).toBeDisabled();

    await dialog().getByRole("searchbox", { name: "Search by name" }).fill("a");
    expect(page.getByTestId("people-view-draft-empty").elements()).toHaveLength(0);
    await dialog().getByRole("button", { name: "Add a filter" }).click();
    expect(page.getByRole("menuitemradio").elements()).toHaveLength(0);
    expect(menuItem(/^Manage views/).elements()).toHaveLength(0);
    await menuItem("Age at least").click();
    await dialog().getByRole("spinbutton", { name: "Age in years" }).fill("18");
    await dialog().getByRole("button", { name: "Add filter" }).click();
    await expect
      .element(dialog().getByTestId("people-filter"))
      .toMatchTextContent("Age is at least 18 years");

    await dialog().getByLabelText("Sort").click();
    await page.getByRole("option", { name: "Glucose, lowest first" }).click();
    await dialog().getByRole("radio", { name: "Review" }).click();
    await expect
      .element(dialog().getByLabelText("Sort"))
      .toMatchTextContent("Flagged first, then by name");
    await dialog().getByRole("radio", { name: "30 days" }).click();
    await dialog().getByLabelText("Sort").click();
    await page.getByRole("option", { name: "Time in range, lowest first" }).click();
    await save.click();

    await expect.poll(() => calls.create.mock.calls.length).toBe(1);
    const request = calls.create.mock.calls[0][0];
    expect(request).toEqual({
      name: "Paeds review",
      query: {
        search: "a",
        filters: [{ kind: PeopleFilterKind.AgeAtLeast, years: 18 }],
        sort: { column: PeopleSortColumn.TimeInRange, direction: PeopleSortDirection.Ascending },
      },
      lens: PeopleLens.Review,
      reviewDays: 30,
    });
    expect(PeopleViewRequestSchema.safeParse(request).success).toBe(true);
    await expect.poll(() => page.getByTestId("people-view-row").elements().length).toBe(3);
    expect(page.getByTestId("people-view-draft").elements()).toHaveLength(0);
    await expect.element(page.getByRole("button", { name: "New view" })).toHaveFocus();
    expect(nav.address.search).toBe("");
  });

  it("leaves a new view unmade on Cancel, and starts the next one empty", async () => {
    await openAt("");
    await startNewView();
    await dialog().getByRole("textbox", { name: "Name" }).fill("Draft");
    await dialog().getByRole("radio", { name: "Review" }).click();
    await dialog().getByRole("button", { name: "Cancel" }).click();

    await expect.element(dialog().getByRole("heading", { name: "Your views" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "New view" })).toHaveFocus();
    expect(calls.create).not.toHaveBeenCalled();
    await page.getByRole("button", { name: "New view" }).click();
    await expect.element(dialog().getByRole("textbox", { name: "Name" })).toHaveValue("");
    await expect
      .element(dialog().getByRole("radio", { name: "Now" }))
      .toHaveAttribute("aria-checked", "true");
  });

  it("shows the API's reason at the name of a new view when the name is taken, and keeps the draft", async () => {
    calls.create.mockRejectedValue(rejection(409, "people_view_name_taken"));
    await openAt("");
    await startNewView();
    await dialog().getByRole("textbox", { name: "Name" }).fill("Lows");
    await dialog().getByRole("radio", { name: "Review" }).click();
    await dialog().getByRole("button", { name: "Save view" }).click();

    const input = dialog().getByRole("textbox", { name: "Name" });
    await expect.element(input).toHaveAttribute("aria-invalid", "true");
    await expect
      .element(input)
      .toHaveAccessibleDescription("You have a view with this name. Use a different name.");
    await expect.element(page.getByTestId("people-view-draft")).toBeVisible();
  });

  it("disables New view at the most views, and says why beside it", async () => {
    state.limit = 2;
    await openAt("");
    await manage();

    const create = page.getByRole("button", { name: "New view" });
    await expect.element(create).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(create)
      .toHaveAccessibleDescription(
        "You have 2 views, the maximum. Delete a view to save a new view."
      );
    await expect
      .element(page.getByTestId("people-views-limit"))
      .toMatchTextContent("You have 2 views, the maximum. Delete a view to save a new view.");
    create.element().focus();
    await userEvent.keyboard("{Enter}");
    expect(page.getByTestId("people-view-draft").elements()).toHaveLength(0);
  });

  it("renames a view, keeping its query and lens", async () => {
    await openAt("");
    await manage();
    await page.getByRole("button", { name: "Rename Lows" }).click();
    await page.getByRole("textbox", { name: "Name of the view" }).fill("Lows now");
    await page.getByRole("button", { name: "Save", exact: true }).click();

    await expect.poll(() => calls.update.mock.calls.length).toBe(1);
    const args = calls.update.mock.calls[0][0] as { viewId: string; request: unknown };
    expect(args).toEqual({
      viewId: LOWS,
      request: { name: "Lows now", query: lows.view.query, lens: PeopleLens.Now },
    });
    expect(PeopleViewRequestSchema.safeParse(args.request).success).toBe(true);
  });

  it("shows the API's reason in place when a new name is taken", async () => {
    calls.update.mockRejectedValue(rejection(409, "people_view_name_taken"));
    await openAt("");
    await manage();
    await page.getByRole("button", { name: "Rename Lows" }).click();
    await page.getByRole("textbox", { name: "Name of the view" }).fill("Fortnight");
    await page.getByRole("button", { name: "Save", exact: true }).click();

    const input = page.getByRole("textbox", { name: "Name of the view" });
    await expect.element(input).toHaveAttribute("aria-invalid", "true");
    await expect
      .element(input)
      .toHaveAccessibleDescription("You have a view with this name. Use a different name.");
    expect(page.getByTestId("people-view-row").first().getByRole("alert").elements()).toHaveLength(
      1
    );
  });

  it("moves a view up and down, the first not up and the last not down", async () => {
    await openAt("");
    await manage();

    await expect.element(page.getByRole("button", { name: "Move Lows up" })).toBeDisabled();
    await expect.element(page.getByRole("button", { name: "Move Fortnight down" })).toBeDisabled();
    await page.getByRole("button", { name: "Move Fortnight up" }).click();

    await expect.poll(() => calls.reorder.mock.calls.length).toBe(1);
    const request = calls.reorder.mock.calls[0][0];
    expect(request).toEqual({ viewIds: [FORTNIGHT, LOWS] });
    expect(PeopleViewOrderRequestSchema.safeParse(request).success).toBe(true);
  });

  it("deletes a view only after a confirm, and leaves its tab for everyone", async () => {
    calls.remove.mockImplementation(async () => {
      state.views = [fortnight];
      return {};
    });
    await openAt(`?view=${LOWS}`);
    await manage();
    await page.getByRole("button", { name: "Delete Lows" }).click();
    expect(calls.remove).not.toHaveBeenCalled();
    await page.getByRole("button", { name: "Delete view" }).click();

    await expect.poll(() => calls.remove.mock.calls.length).toBe(1);
    expect(calls.remove).toHaveBeenCalledWith(LOWS);
    await expect.poll(() => nav.address.search).toBe("");
    expect(page.getByText(/You have no view with that link/).elements()).toHaveLength(0);
  });
});
