import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { SetupHubStatus } from "#lib/api/index.js";

vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("#lib/test-stubs/Artwork.test-stub.svelte")).default,
  DropSurface: (await import("#lib/test-stubs/DropSurface.test-stub.svelte")).default,
  DropGroup: (await import("#lib/test-stubs/Passthrough.test-stub.svelte")).default,
  ConfirmationBackground: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
  hostSurface: () => "light",
  watchSurface: () => () => {},
  getPresentation: () => "animated",
  WARM_IDLE_TIMEOUT_MS: 0,
  getEngineHost: () => ({ ready: true, booting: null }),
}));

const hub = $state({ status: undefined as unknown });
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => remoteQuery(() => hub.status),
}));

const tenant = vi.hoisted(() => ({
  relationship: {} as { relationship?: string; patientName?: string },
  setUnits: vi.fn(),
  setRelationship: vi.fn(),
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => tenant.relationship),
  setPatientRelationship: tenant.setRelationship,
  getUnitsAndTimezone: () =>
    remoteQuery(() => ({ glucoseUnits: "mmol", timezone: "Pacific/Auckland" })),
  setUnitsAndTimezone: tenant.setUnits,
}));
const sources = vi.hoisted(() => ({
  overview: undefined as unknown,
  afterRefresh: undefined as unknown,
  asked: vi.fn(),
}));
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getServicesOverview: () => {
    sources.asked();
    return remoteQuery(() => sources.overview, {
      refresh: () => {
        sources.overview = sources.afterRefresh ?? sources.overview;
      },
    });
  },
}));
const members = vi.hoisted(() => ({ stepDown: vi.fn(), goto: vi.fn() }));
vi.mock("#lib/api/generated/memberInvites.generated.remote.js", () => ({
  stepDown: members.stepDown,
}));
vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () =>
    remoteQuery(() => [
      {
        id: "role-caretaker",
        slug: "caretaker",
        name: "Caretaker",
        accessLevel: "ReadAndLogTreatments",
      },
    ]),
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: members.goto,
}));
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  applyPreferences: vi.fn(),
}));

import {
  AlertsProblemCause,
  MissingTherapySetting,
  SetupHubItemKey,
  SetupHubItemState,
  TherapyCalculation,
} from "#lib/api/index.js";
import { page as appPage } from "$app/state";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
import { writePlan } from "#lib/setup-plan/plan-storage.js";
import SetupHub from "./SetupHub.svelte";
import { words } from "#lib/test-utils/words.js";

/** The stored items; the lasting therapy-gaps item is listed only while a gap exists. */
const KEYS = Object.values(SetupHubItemKey).filter(
  (key) => key !== SetupHubItemKey.TherapySettingsIncomplete
);

function hubWith(resolved: number): SetupHubStatus {
  const items = KEYS.map((key, i) => ({
    key,
    state:
      i >= resolved
        ? SetupHubItemState.Open
        : i % 2 === 0
          ? SetupHubItemState.Done
          : SetupHubItemState.NotForMe,
  }));
  return {
    items,
    resolvedCount: resolved,
    openCount: KEYS.length - resolved,
    totalCount: KEYS.length,
    revision: `r${resolved}`,
    showStrip: resolved < KEYS.length,
  };
}

beforeEach(() => {
  sessionStorage.clear();
  tenant.relationship = {};
  tenant.setUnits.mockReset().mockResolvedValue({});
  tenant.setRelationship.mockReset().mockResolvedValue({});
  members.stepDown.mockReset().mockResolvedValue({ success: true });
  members.goto.mockReset().mockResolvedValue(undefined);
});

function handingOver(handover: SetupHubStatus["handover"]): SetupHubStatus {
  return { ...hubWith(2), handover };
}

describe("SetupHub", () => {
  it("lists every item with where it stands, and counts the resolved ones", async () => {
    hub.status = hubWith(3);
    await render(SetupHub);

    await expect.element(page.getByTestId("hub-progress")).toMatchTextContent(/3 of 6 set up/);
    const done = page.getByTestId("hub-item-connect-data");
    await expect.element(done).toHaveAttribute("data-state", "Done");
    await expect.element(done).toHaveAttribute("data-mark-shown", "false");
    await expect.element(done.getByText("Done")).toBeVisible();

    const setAside = page.getByTestId("hub-item-alerts");
    await expect.element(setAside.getByText("Not for me")).toBeVisible();
    await expect.element(setAside).not.toHaveAttribute("data-mark-shown");

    await expect.element(page.getByTestId("hub-item-about")).toHaveAttribute("data-state", "Open");
  });

  it("says of alerts that were set up that they are not sent, and why", async () => {
    const stored = hubWith(6);
    hub.status = {
      ...stored,
      items: stored.items?.map((item) =>
        item.key === SetupHubItemKey.Alerts
          ? {
              ...item,
              state: SetupHubItemState.Open,
              canSetAside: false,
              alertsProblem: {
                cause: AlertsProblemCause.NoRecipient,
                notSent: true,
                ruleName: "Urgent low",
              },
            }
          : item
      ),
    };
    await render(SetupHub);

    const row = page.getByTestId("hub-item-alerts");
    await expect.element(row.getByText("Not sending")).toBeVisible();
    await expect
      .element(row.getByTestId("alerts-problem"))
      .toMatchTextContent(/Urgent low: The channel has no recipient\./);
    expect(row.getByText("Done").elements()).toHaveLength(0);
  });

  it("lists each missing therapy setting and where it is not known without it", async () => {
    const stored = hubWith(0);
    hub.status = {
      ...stored,
      items: [
        ...(stored.items ?? []),
        {
          key: SetupHubItemKey.TherapySettingsIncomplete,
          state: SetupHubItemState.Open,
          canSetAside: false,
          gaps: [
            {
              setting: MissingTherapySetting.InsulinActionTime,
              turnsOff: [
                TherapyCalculation.InsulinOnBoardChart,
                TherapyCalculation.InsulinOnBoardRetrospective,
                TherapyCalculation.CarbsOnBoardChart,
                TherapyCalculation.CarbsOnBoardRetrospective,
              ],
            },
            {
              setting: MissingTherapySetting.AbsorptionRate,
              turnsOff: [
                TherapyCalculation.CarbsOnBoardChart,
                TherapyCalculation.CarbsOnBoardRetrospective,
                TherapyCalculation.CarbsOnBoardWidget,
              ],
            },
          ],
        },
      ],
    };
    await render(SetupHub);

    const gaps = page
      .getByTestId("hub-item-therapy-settings-incomplete")
      .getByTestId("therapy-setting-gaps");
    await expect
      .element(gaps)
      .toMatchTextContent(
        "No insulin action time. Not known without it: Insulin on board on the chart, Insulin on board in the retrospective, Carbs on board on the chart, Carbs on board in the retrospective."
      );
    await expect
      .element(gaps)
      .toMatchTextContent(
        "No carbs absorbed per hour. Not known without it: Carbs on board on the chart, Carbs on board in the retrospective, Carbs on board on the dashboard."
      );
    expect(gaps.element().querySelector("a")).toBeNull();
  });

  it("shows no painting in the header", async () => {
    hub.status = hubWith(4);
    await render(SetupHub);

    await expect.element(page.getByTestId("hub-header")).toBeVisible();
    expect(page.getByTestId("hub-header").getByTestId("artwork").query()).toBeNull();
  });

  it("speaks of the patient by name", async () => {
    hub.status = hubWith(0);
    tenant.relationship = { relationship: "Caregiver", patientName: "Sam" };
    await render(SetupHub);

    await expect
      .element(page.getByRole("heading", { name: "Set Nocturne up for Sam." }))
      .toBeVisible();
    await expect.element(page.getByText("Choose who else can see Sam's data.")).toBeVisible();
    await expect
      .element(page.getByTestId("basics-who"))
      .toMatchTextContent("Sam, someone you care for");
  });

  it("opens a finished hub collapsed to all set up", async () => {
    hub.status = hubWith(6);
    await render(SetupHub);

    await expect.element(page.getByTestId("hub-all-set")).toBeVisible();
    await expect.element(page.getByTestId("hub-header")).not.toBeInTheDocument();
  });

  it("washes, then collapses, when it was last seen unfinished", async () => {
    sessionStorage.setItem("nocturne.setup-hub.open", "true");
    hub.status = hubWith(6);
    await render(SetupHub);

    await expect.element(page.getByTestId("hub-header")).toBeVisible();
    await expect
      .poll(() => page.getByTestId("hub-all-set").query(), { timeout: 6000 })
      .not.toBeNull();
    expect(sessionStorage.getItem("nocturne.setup-hub.open")).toBe("false");
  });

  it("remembers an unfinished hub as open", async () => {
    hub.status = hubWith(2);
    await render(SetupHub);

    await expect.element(page.getByTestId("hub-header")).toBeVisible();
    await expect.poll(() => sessionStorage.getItem("nocturne.setup-hub.open")).toBe("true");
  });

  it("edits the units from Basics, saying which unit therapy settings are entered in", async () => {
    hub.status = hubWith(2);
    await render(SetupHub);

    await expect.element(page.getByTestId("basics-units")).toMatchTextContent(/mmol\/L/);
    await expect.element(page.getByText(words("are entered in this unit"))).toBeVisible();

    await page.getByRole("button", { name: "Change" }).nth(1).click();
    await page.getByRole("radio", { name: /mg\/dL/ }).click();
    await page.getByRole("button", { name: "Save" }).click();

    expect(tenant.setUnits).toHaveBeenCalledWith({
      glucoseUnits: "mg/dl",
      timezone: "Pacific/Auckland",
    });
  });

  describe("handed over by a helper", () => {
    const recipient = {
      helperName: "Alex",
      callerIsHelper: false,
      recipientJoined: true,
      recipientAnswered: false,
      canStepDown: false,
    };

    beforeEach(() => {
      tenant.relationship = { relationship: "Helper", patientName: "Sam" };
    });

    it("tells the recipient who set it up, and asks who it is for without the helper's answer", async () => {
      hub.status = handingOver(recipient);
      await render(SetupHub);

      await expect
        .element(page.getByRole("heading", { name: "Alex set up Nocturne for you." }))
        .toBeVisible();
      await expect.element(page.getByText("A few things only you can decide.")).toBeVisible();
      const question = page.getByTestId("hub-recipient-question");
      await expect.element(question.getByRole("radio", { name: /^Me/ })).toBeVisible();
      await expect
        .element(question.getByRole("radio", { name: /Someone I care for/ }))
        .toBeVisible();
      expect(
        question.getByRole("radio", { name: /setting it up for someone else/ }).elements()
      ).toHaveLength(0);
      await expect.element(page.getByTestId("basics-who")).toMatchTextContent("Not answered yet");
      await expect
        .element(page.getByTestId("hub-item-connect-data"))
        .toHaveAttribute("data-state", "Done");
      expect(page.getByTestId("hub-step-down").query()).toBeNull();
    });

    it("saves the recipient's answer over the helper's, and keeps the ticks", async () => {
      hub.status = handingOver(recipient);
      tenant.setRelationship.mockImplementation(async () => {
        hub.status = handingOver({ ...recipient, recipientAnswered: true });
        return {};
      });
      await render(SetupHub);

      const question = page.getByTestId("hub-recipient-question");
      await question.getByRole("radio", { name: /^Me/ }).click();
      await question.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() =>
        expect(tenant.setRelationship).toHaveBeenCalledWith(
          expect.objectContaining({ relationship: "Self" })
        )
      );
      await expect.poll(() => page.getByTestId("hub-recipient-question").query()).toBeNull();
      await expect
        .element(page.getByTestId("hub-item-connect-data"))
        .toHaveAttribute("data-state", "Done");
    });

    it("stops asking once the recipient has answered", async () => {
      hub.status = handingOver({ ...recipient, recipientAnswered: true });
      tenant.relationship = { relationship: "Self" };
      await render(SetupHub);

      await expect
        .element(page.getByRole("heading", { name: "Make Nocturne yours." }))
        .toBeVisible();
      expect(page.getByTestId("hub-recipient-question").query()).toBeNull();
      await expect.element(page.getByTestId("basics-who")).toMatchTextContent("You");
    });

    it("offers the helper no step down before the recipient has joined", async () => {
      hub.status = handingOver({ ...recipient, callerIsHelper: true, recipientJoined: false });
      await render(SetupHub);

      await expect
        .element(page.getByRole("heading", { name: "Set Nocturne up for Sam." }))
        .toBeVisible();
      expect(page.getByTestId("hub-step-down").query()).toBeNull();
      expect(page.getByTestId("hub-recipient-question").query()).toBeNull();
    });

    it("lets the helper step down once they can, and sends them to the dashboard", async () => {
      hub.status = handingOver({ ...recipient, callerIsHelper: true, canStepDown: true });
      await render(SetupHub);

      const card = page.getByTestId("hub-step-down");
      await expect.element(card.getByText("Can see and log treatments")).toBeVisible();
      await expect
        .element(
          card.getByText(
            "They can also log insulin and carbs, change alerts, and set up data sources."
          )
        )
        .toBeVisible();
      await card.getByRole("button", { name: "Step down" }).click();
      await page.getByRole("alertdialog").getByRole("button", { name: "Step down" }).click();

      await vi.waitFor(() => expect(members.stepDown).toHaveBeenCalled());
      await vi.waitFor(() => expect(members.goto).toHaveBeenCalledWith("/"));
    });
  });
});

describe("the plan of a setup guide link", () => {
  beforeEach(() => {
    hub.status = hubWith(3);
    writePlan({ ids: ["dexcom"] });
  });
  afterEach(() => {
    sources.afterRefresh = undefined;
    writePlan(null);
    appPage.data = {};
  });

  it("is asked of the owner", async () => {
    appPage.data = { effectivePermissions: ["*"] };
    await render(SetupHub);

    await expect.element(page.getByTestId("plan-question")).toBeVisible();
  });

  const badges = () =>
    page
      .getByTestId(/^hub-item-/)
      .elements()
      .filter((row) => row.textContent.includes("From your plan"))
      .map((row) => row.getAttribute("data-testid"));

  it("has a badge on each row of the list that it is about", async () => {
    appPage.data = { effectivePermissions: ["*"], user: { subjectId: "subject-1" } };
    writePlan({ ids: ["dexcom", "guest-link"], acceptedBy: "subject-1" });
    const done = await render(SetupHub);
    // The first of the rows are done here, and a row that is done has nothing left from the plan.
    await expect.poll(badges).toEqual(["hub-item-sharing"]);
    await done.unmount();

    hub.status = hubWith(0);
    sources.overview = { availableConnectors: [{ id: "dexcom" }] };
    await render(SetupHub);
    await expect.poll(badges).toEqual(["hub-item-connect-data", "hub-item-sharing"]);
  });

  it.each([
    ["the source is connected", ["dexcom"], [{ id: "dexcom", isConfigured: true }]],
    ["only the guide moves the app", ["loop"], [{ id: "nightscout", isConfigured: true }]],
  ] as const)("puts no badge on the row for a source when %s", async (_, ids, connectors) => {
    appPage.data = { effectivePermissions: ["*"], user: { subjectId: "subject-1" } };
    writePlan({ ids: [...ids, "guest-link"], acceptedBy: "subject-1" });
    hub.status = hubWith(0);
    sources.overview = { availableConnectors: [...connectors] };
    await render(SetupHub);
    await expect.poll(badges).toEqual(["hub-item-sharing"]);
  });

  it("puts no badge on the list before the yes, or without a plan", async () => {
    appPage.data = { effectivePermissions: ["*"], user: { subjectId: "subject-1" } };
    const asked = await render(SetupHub);
    await expect.element(page.getByTestId("plan-question")).toBeVisible();
    expect(badges()).toEqual([]);
    await asked.unmount();

    writePlan(null);
    await render(SetupHub);
    await expect.element(page.getByTestId("hub-progress")).toBeVisible();
    expect(badges()).toEqual([]);
  });

  it("is asked of nobody else", async () => {
    appPage.data = { effectivePermissions: ["tenant.settings"] };
    await render(SetupHub);

    await expect.element(page.getByTestId("hub-progress")).toBeVisible();
    expect(page.getByTestId("plan-question").elements()).toHaveLength(0);
  });

  describe("in use on a site whose list has no row to connect data", () => {
    /** Every row but the one to connect data, open unless `states` says otherwise. */
    const rows = (states: Partial<Record<SetupHubItemKey, SetupHubItemState>>): SetupHubStatus => {
      const open = hubWith(0);
      const items = open.items!.filter(({ key }) => key !== SetupHubItemKey.ConnectData);
      return { ...open, items: items.map((i) => ({ ...i, state: states[i.key!] ?? i.state })) };
    };
    const use = (...ids: PlanProductId[]) => {
      hub.status = rows({});
      appPage.data = { effectivePermissions: ["*"], user: { subjectId: "subject-1" } };
      writePlan({ ids, acceptedBy: "subject-1" });
    };
    const left = () => page.getByRole("group", { name: "Your plan" });

    it("has a way to the second source after the first is connected, with nothing in the address", async () => {
      use("dexcom", "glooko");
      sources.overview = {
        availableConnectors: [{ id: "dexcom", isConfigured: true }, { id: "glooko" }],
      };
      await render(SetupHub);

      const link = left().getByRole("link", { name: "Connect Glooko" });
      await expect.element(link).toHaveAttribute("href", "/setup/connect-data");
      expect(left().getByRole("link").elements()).toHaveLength(1);
      await link.click();
      expect(members.goto).toHaveBeenCalledWith("/setup/connect-data", {
        state: { connectSource: "glooko" },
      });
    });

    it("sends an app to the guide while Nightscout is connected, and keeps another source", async () => {
      use("nightscout", "loop", "myfitnesspal");
      sources.overview = {
        availableConnectors: [{ id: "nightscout", isConfigured: true }, { id: "myfitnesspal" }],
        activeDataSources: [{ sourceType: "loop", connectorId: "nightscout" }],
      };
      await render(SetupHub);

      await expect.element(left()).toMatchTextContent(/Move Loop with the guide\./);
      const links = left().getByRole("link");
      expect(links.elements().map((link) => link.textContent?.trim())).toEqual([
        "Connect MyFitnessPal",
      ]);
    });

    it("has a way to an app on a site without Nightscout, and none to what the app covers", async () => {
      use("dexcom", "loop");
      sources.overview = { availableConnectors: [{ id: "dexcom" }] };
      await render(SetupHub);

      await expect.element(left().getByRole("link", { name: "Connect Loop" })).toBeVisible();
      expect(left().getByRole("link").elements()).toHaveLength(1);
      expect(left().element().textContent).not.toContain("with the guide");
    });

    it.each([SetupHubItemState.Done, SetupHubItemState.NotForMe])(
      "leaves out a row that is %s",
      async (state) => {
        use("guest-link", "email");
        const status = rows({ [SetupHubItemKey.Sharing]: state });
        hub.status = status;
        sources.overview = {};
        await render(SetupHub);

        await expect.element(left().getByRole("link", { name: "Alerts" })).toBeVisible();
        expect(left().getByRole("link", { name: "Sharing" }).elements()).toHaveLength(0);
      }
    );

    it("leads to sharing and alerts, and names what the guide has", async () => {
      use("dexcom", "guest-link", "email", "clock");
      sources.overview = { availableConnectors: [{ id: "dexcom", isConfigured: true }] };
      await render(SetupHub);

      await expect
        .element(left().getByRole("link", { name: "Sharing" }))
        .toHaveAttribute("href", "/setup/sharing");
      await expect
        .element(left().getByRole("link", { name: "Alerts" }))
        .toHaveAttribute("href", "/setup/alerts");
      await expect.element(left()).toMatchTextContent(/Do these from the guide: A clock/);
      expect(left().element().textContent).not.toContain("Still to do");
    });

    it.each([
      ["both lines", ["dexcom", "glooko", "guest-link", "email"], /Still to do:.*Also in:/],
      ["the sources only", ["dexcom", "glooko"], /Still to do:/],
      ["the rows only", ["dexcom", "guest-link"], /Also in:/],
    ] as const)("has one badge, for %s", async (_, ids, lines) => {
      use(...ids);
      sources.overview = {
        availableConnectors: [{ id: "dexcom", isConfigured: true }, { id: "glooko" }],
      };
      await render(SetupHub);

      await expect.element(left()).toMatchTextContent(lines);
      expect(left().getByText("From your plan").elements()).toHaveLength(1);
    });

    it("says that nothing is left when it is all connected", async () => {
      use("dexcom");
      sources.overview = { availableConnectors: [{ id: "dexcom", isConfigured: true }] };
      await render(SetupHub);

      await expect
        .element(left())
        .toMatchTextContent("This setup has nothing more to do from your plan.");
    });

    it("has no link to a source that was connected after the list was last read", async () => {
      use("glooko", "myfitnesspal");
      sources.overview = { availableConnectors: [{ id: "glooko" }, { id: "myfitnesspal" }] };
      sources.afterRefresh = {
        availableConnectors: [{ id: "glooko", isConfigured: true }, { id: "myfitnesspal" }],
      };
      await render(SetupHub);

      await expect
        .element(left().getByRole("link", { name: "Connect MyFitnessPal" }))
        .toBeVisible();
      expect(left().getByRole("link", { name: "Connect Glooko" }).elements()).toHaveLength(0);
    });

    it("reads the sources only after the yes", async () => {
      use("dexcom");
      writePlan({ ids: ["dexcom"] });
      guidePlan.restore();
      sources.asked.mockClear();
      await render(SetupHub);
      await expect.element(page.getByTestId("plan-question")).toBeVisible();
      expect(sources.asked).not.toHaveBeenCalled();

      await page.getByRole("button", { name: "Use this plan" }).click();
      await vi.waitFor(() => expect(sources.asked).toHaveBeenCalled());
    });
  });
});
