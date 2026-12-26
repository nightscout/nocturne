import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  AidConfigurationPart,
  AidConfigurationSource,
  type AidConfigurationComparison,
  type AidConfigurationDto,
  type AidConfigurationHistory,
} from "#lib/api/index.js";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const asked = vi.hoisted(() => ({
  history: vi.fn(),
  comparison: vi.fn(),
}));
vi.mock("#lib/api/generated/aidConfigurations.generated.remote.js", () => ({
  getAidConfigurations: asked.history,
  compareAidConfigurations: asked.comparison,
}));

import AidSetupCard from "./AidSetupCard.svelte";
import AidSetupComparison from "./AidSetupComparison.svelte";

const HOUR = 3_600_000;
const from = Date.UTC(2026, 11, 1);
const to = from + 100 * HOUR;

const setup = (startHour: number, untilHour: number, more: Partial<AidConfigurationDto> = {}) => ({
  mills: from + startHour * HOUR,
  lastSeenMills: from + untilHour * HOUR,
  knownUntilMills: from + untilHour * HOUR,
  source: AidConfigurationSource.SettingsDocument,
  version: "4.0.1",
  pump: "Dash",
  aps: "OpenAPSSMBPlugin",
  settings: { smbinterval: 5, use_smb: true },
  ...more,
});

const changed = setup(60, 100, {
  changes: [
    { part: AidConfigurationPart.Version, before: "4.0.0", after: "4.0.1" },
    { part: AidConfigurationPart.Setting, setting: "smbinterval", before: 3, after: 5 },
    { part: AidConfigurationPart.Setting, setting: "use_smb", before: false, after: true },
    { part: AidConfigurationPart.Setting, setting: "simple_mode", after: false },
    { part: AidConfigurationPart.Insulin, before: "InsulinLyumjevPlugin" },
  ],
});

const history = (more: Partial<AidConfigurationHistory> = {}): AidConfigurationHistory => ({
  from,
  to,
  recorded: true,
  configurations: [setup(-20, 40, { version: "4.0.0" }), changed],
  unknown: [{ from: from + 40 * HOUR, to: from + 60 * HOUR }],
  ...more,
});

beforeEach(() => {
  pageState.data = { effectivePermissions: ["therapy.read"], reportTimeZone: "UTC" };
  asked.history.mockReset();
  asked.comparison.mockReset();
});
afterEach(() => {
  pageState.data = {};
});

describe("the AAPS setups of a range", () => {
  const show = (answer: AidConfigurationHistory) => {
    asked.history.mockImplementation(() => remoteQuery(() => answer));
    return render(AidSetupCard, { from, to });
  };

  it("lists the setups newest first, with the time between them that is not known", async () => {
    await show(history());

    await expect.element(page.getByText("Setup not known")).toBeVisible();
    const items = page
      .getByRole("listitem")
      .elements()
      .map((item) => item.textContent.replace(/\s+/g, " "));
    expect(items).toEqual([
      expect.stringMatching(/AAPS 4\.0\.1 · Dash From Dec 3, 2026, 12:00 PM/),
      expect.stringMatching(/Setup not known Dec 2, 2026, 4:00 PM – Dec 3, 2026, 12:00 PM/),
      expect.stringMatching(/AAPS 4\.0\.0 · Dash Nov 30, 2026, 4:00 AM – Dec 2, 2026, 4:00 PM/),
    ]);
    expect(asked.history).toHaveBeenCalledWith({
      from: new Date(from).toISOString(),
      to: new Date(to).toISOString(),
    });
  });

  it("says what changed, and sets apart what only one of the setups holds", async () => {
    await show(history());

    await expect.element(page.getByRole("row", { name: "AAPS version 4.0.0 4.0.1" })).toBeVisible();
    await expect.element(page.getByRole("row", { name: "SMB interval 3 min 5 min" })).toBeVisible();
    await expect.element(page.getByRole("row", { name: "SMB Off On" })).toBeVisible();
    expect(page.getByRole("row").elements()).toHaveLength(4);

    await page.getByText("No longer recorded (1)").click();
    await expect.element(page.getByText("Lyumjev")).toBeVisible();
    await page.getByText("Newly recorded (1)").click();
    await expect.element(page.getByText("Simple mode")).toBeVisible();
  });

  it("warns that simple mode overrules the settings it lists", async () => {
    await show(
      history({
        unknown: [],
        configurations: [setup(0, 100, { settings: { simple_mode: true, smbinterval: 5 } })],
      })
    );

    await page.getByText("All settings").click();
    await expect.element(page.getByText("OpenAPS SMB")).toBeVisible();
    await expect.element(page.getByText("5 min")).toBeVisible();
    await expect.element(page.getByText(/AAPS is in simple mode here/)).toBeVisible();
  });

  it.each([
    { on: "after the change", now: true, before: undefined, notes: 1 },
    { on: "before the change", now: false, before: true, notes: 1 },
    { on: "at no time", now: false, before: undefined, notes: 0 },
  ])("warns beside a change when simple mode was on $on", async ({ now, before, notes }) => {
    const part = AidConfigurationPart.Setting;
    const changes = [
      { part, setting: "autosens_max", before: 1.2, after: 1.5 },
      ...(before ? [{ part, setting: "simple_mode", before, after: now }] : []),
    ];
    const settings = { simple_mode: now };
    await show(history({ unknown: [], configurations: [setup(0, 100, { settings, changes })] }));

    await expect.element(page.getByRole("row", { name: /Maximum autosens/ })).toBeVisible();
    const outsideTheClosedList = page
      .getByText(/AAPS is in simple mode here/)
      .elements()
      .filter((note) => !note.closest("details"));
    expect(outsideTheClosedList).toHaveLength(notes);
  });

  it("says that a setup on both sides of a gap has one", async () => {
    await show(history({ configurations: [setup(0, 100)] }));

    await expect.element(page.getByText("Part of this time is not known.")).toBeVisible();
  });

  it("says where a list starts that does not reach back to the range asked for", async () => {
    await show(history({ from: from + 50 * HOUR, unknown: [], configurations: [setup(0, 100)] }));

    await expect.element(page.getByText(/This list starts at Dec 3, 2026, 2:00/)).toBeVisible();
  });

  it("does not tell a reader of a future range that their access is limited", async () => {
    await show(history({ from: from - HOUR, to: from - HOUR, unknown: [], configurations: [] }));

    await expect.element(page.getByText("This range is in the future.")).toBeVisible();
    expect(page.getByText(/last 24 hours/).query()).toBeNull();
  });

  it("shows a long history in parts", async () => {
    await show(
      history({
        unknown: [],
        configurations: Array.from({ length: 25 }, (_, i) => setup(i, i + 1)),
      })
    );

    await expect.element(page.getByRole("listitem").nth(19)).toBeInTheDocument();
    expect(page.getByRole("listitem").elements()).toHaveLength(20);
    await page.getByRole("button", { name: "Show more" }).click();
    await expect.element(page.getByRole("listitem").nth(24)).toBeInTheDocument();
  });

  it("says that the setup is not known for the whole range", async () => {
    await show(history({ configurations: [], unknown: [{ from, to }] }));

    await expect.element(page.getByText("Setup not known")).toBeVisible();
  });

  it("is absent for a person whose AAPS never sent a setup", async () => {
    await show(history({ recorded: false, configurations: [], unknown: [{ from, to }] }));

    expect(asked.history).toHaveBeenCalled();
    expect(page.getByText("AAPS setup").query()).toBeNull();
  });

  it("asks for nothing without access to therapy settings", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"] };
    await show(history());

    expect(asked.history).not.toHaveBeenCalled();
    expect(page.getByText("AAPS setup").query()).toBeNull();
  });

  it("says when it did not load", async () => {
    asked.history.mockImplementation(() => remoteQueryError(new Error("down")));
    await render(AidSetupCard, { from, to });

    await expect.element(page.getByText(/The AAPS setup did not load/)).toBeVisible();
  });
});

describe("the AAPS setups of two periods", () => {
  const a = { from: new Date(from), to: new Date(to), label: "Prior 14 days" };
  const b = { from: new Date(to), to: new Date(to + 100 * HOUR), label: "Last 14 days" };
  const show = (answer: Partial<AidConfigurationComparison>) => {
    asked.comparison.mockImplementation(() =>
      remoteQuery(() => ({ a: history(), b: history({ unknown: [] }), ...answer }))
    );
    return render(AidSetupComparison, { a, b });
  };

  it("sets the last setups side by side under the names of the periods", async () => {
    await show({
      differences: [
        { part: AidConfigurationPart.Setting, setting: "openapsmb_max_iob", before: 5, after: 7 },
      ],
    });

    await expect
      .element(page.getByRole("row", { name: "Setting Prior 14 days Last 14 days" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("row", { name: "Maximum IOB for SMB 5 U 7 U" }))
      .toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Prior 14 days" })).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Last 14 days" })).toBeVisible();
    await expect.element(page.getByText("Setup not known")).toBeVisible();
    expect(asked.comparison).toHaveBeenCalledWith({
      aFrom: a.from.toISOString(),
      aTo: a.to.toISOString(),
      bFrom: b.from.toISOString(),
      bTo: b.to.toISOString(),
    });
  });

  it("warns beside the differences when a period ended in simple mode", async () => {
    await show({
      b: history({ configurations: [setup(0, 100, { settings: { simple_mode: true } })] }),
      differences: [
        { part: AidConfigurationPart.Setting, setting: "openapsmb_max_iob", before: 5, after: 7 },
      ],
    });

    await expect.element(page.getByText(/AAPS is in simple mode here/).first()).toBeVisible();
  });

  it("does not call two setups the same when one is not known", async () => {
    await show({ differences: undefined });

    await expect.element(page.getByText(/There is no comparison/)).toBeVisible();
    expect(page.getByText(/is the same in both periods/).query()).toBeNull();
  });

  it("says when both periods ended with one setup", async () => {
    await show({ differences: [] });

    await expect.element(page.getByText(/is the same in both periods/)).toBeVisible();
  });

  it("tells a viewer of the last 24 hours that a period lies before them", async () => {
    await show({
      a: { from: to, to, recorded: true, configurations: [], unknown: [] },
      differences: undefined,
    });

    await expect.element(page.getByText(/You can see only the last 24 hours/)).toBeVisible();
  });

  it("is absent for a person whose AAPS never sent a setup", async () => {
    const none = history({ recorded: false, configurations: [] });
    await show({ a: none, b: none, differences: undefined });

    expect(page.getByText("AAPS setup").query()).toBeNull();
  });
});
