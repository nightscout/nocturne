import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import { page as pageState } from "$app/state";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import {
  RawMmolScheduleKind,
  TherapyGlucoseField,
  type RawMmolSchedule,
} from "@nocturne/api-client";

const server = vi.hoisted(() => ({
  schedules: [] as unknown[],
  reads: 0,
  answers: [] as unknown[],
  refuse: null as unknown,
  query: null as { refresh: () => Promise<void> } | null,
}));

async function answer(kind: string, args: { id: string }) {
  if (server.refuse) throw server.refuse;
  server.answers.push({ kind, ...args });
  server.schedules = server.schedules.filter((s) => (s as RawMmolSchedule).id !== args.id);
  await server.query?.refresh();
}

vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  getRawMmolSchedules: () => {
    server.reads++;
    return (server.query = remoteQuery(() => server.schedules, { refresh: () => {} }));
  },
  confirmRawMmolSchedule: (args: { id: string }) => answer("confirm", args),
  correctRawMmolSchedule: (args: { id: string }) => answer("correct", args),
}));

import RawMmolSchedulesAlert from "./RawMmolSchedulesAlert.svelte";

const target: RawMmolSchedule = {
  kind: RawMmolScheduleKind.TargetRange,
  id: "0199a000-0000-7000-8000-000000000001",
  profileName: "Weekday@@@@@1700000000000",
  displayName: "Weekday",
  revision: "r1",
  entries: [
    { time: "00:00", low: 6.1, high: 6.1 },
    { time: "06:00", low: 5.5, high: 7 },
  ],
};

const isf: RawMmolSchedule = {
  kind: RawMmolScheduleKind.Sensitivity,
  id: "0199a000-0000-7000-8000-000000000002",
  profileName: "Weekday@@@@@1700000000000",
  displayName: "Weekday",
  revision: "r2",
  entries: [{ time: "00:00", value: 12 }],
};

const notice = () => page.getByRole("region", { name: "Check these profile values" });
const button = (name: string, of: string) =>
  notice().getByRole("group", { name: of }).getByRole("button", { name });
const field = (name: string) => page.getByRole("spinbutton", { name });

async function type(name: string, value: string) {
  await userEvent.fill(field(name), value);
  await userEvent.tab();
}

describe("RawMmolSchedulesAlert", () => {
  beforeEach(() => {
    server.schedules = [target, isf];
    server.reads = 0;
    server.answers.length = 0;
    server.refuse = null;
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    glucoseUnits.current = "mg/dl";
  });

  afterEach(async () => {
    await page.viewport(1000, 800);
    glucoseUnits.current = "mg/dl";
  });

  it("shows nothing when nothing is in doubt", async () => {
    server.schedules = [];
    await render(RawMmolSchedulesAlert, {});

    await expect.poll(() => server.reads).toBeGreaterThan(0);
    expect(notice().elements()).toHaveLength(0);
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });

  it.each([[["therapy.read"]], [[]]])(
    "shows nothing to a reader with %j, and does not ask the server",
    async (effectivePermissions) => {
      pageState.data = { effectivePermissions };
      await render(RawMmolSchedulesAlert, {});

      expect(notice().elements()).toHaveLength(0);
      expect(server.reads).toBe(0);
    }
  );

  it("shows it to the owner", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    await render(RawMmolSchedulesAlert, {});

    await expect.element(notice()).toBeVisible();
  });

  it("names each schedule and shows its stored values", async () => {
    await render(RawMmolSchedulesAlert, {});

    await expect
      .element(notice().getByRole("heading", { name: "Weekday: Target range" }))
      .toBeVisible();
    await expect.element(notice().getByText("6.1 mg/dL", { exact: true })).toBeVisible();
    await expect.element(notice().getByText("5.5 to 7 mg/dL", { exact: true })).toBeVisible();
    await expect.element(notice().getByText("12 mg/dL/U", { exact: true })).toBeVisible();
    expect(
      notice()
        .getByText(/mmol\/L\)/)
        .elements()
    ).toHaveLength(0);
  });

  it("also shows a mmol/L reader what the values are in mmol/L", async () => {
    glucoseUnits.current = "mmol";
    await render(RawMmolSchedulesAlert, {});

    await expect
      .element(notice().getByRole("listitem").first())
      .toHaveTextContent("00:00 6.1 mg/dL (0.3 mmol/L)");
    await expect
      .element(notice().getByRole("listitem").nth(1))
      .toHaveTextContent("06:00 5.5 to 7 mg/dL (0.3 to 0.4 mmol/L)");
    await expect
      .element(notice().getByRole("listitem").last())
      .toHaveTextContent("00:00 12 mg/dL/U (0.7 mmol/L/U)");
  });

  it("says that the values are right, and keeps the focus in the notice", async () => {
    await render(RawMmolSchedulesAlert, {});

    await button("These values are right", "Weekday: Target range").click();

    await expect
      .poll(() => server.answers)
      .toEqual([{ kind: "confirm", id: target.id, request: { revision: "r1" } }]);
    await expect
      .element(notice().getByRole("heading", { name: "Weekday: Target range" }))
      .not.toBeInTheDocument();
    await expect.element(notice().getByRole("heading", { name: /ISF/ })).toBeVisible();
    await expect.poll(() => document.activeElement).toBe(notice().element().parentElement);
  });

  it("goes away after the last answer", async () => {
    server.schedules = [isf];
    await render(RawMmolSchedulesAlert, {});

    await button("These values are right", "Weekday: Insulin sensitivity (ISF)").click();

    await expect.element(notice()).not.toBeInTheDocument();
  });

  it("corrects targets in mg/dL", async () => {
    await render(RawMmolSchedulesAlert, {});
    await button("Correct the values", "Weekday: Target range").click();
    await overlayFocused();
    await expect.element(page.getByText("Low and high (mg/dL)")).toBeVisible();

    await type("Low from 00:00", "110");
    await type("High from 00:00", "110");
    await type("Low from 06:00", "99");
    await type("High from 06:00", "126");
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => server.answers)
      .toEqual([
        {
          kind: "correct",
          id: target.id,
          request: {
            revision: "r1",
            glucoseUnits: "mg/dl",
            targetRange: [
              { time: "00:00", low: 110, high: 110 },
              { time: "06:00", low: 99, high: 126 },
            ],
          },
        },
      ]);
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    await expect.poll(() => document.activeElement).toBe(notice().element().parentElement);
  });

  it("corrects a sensitivity in mmol/L, in the unit the dialog opened with", async () => {
    glucoseUnits.current = "mmol";
    await render(RawMmolSchedulesAlert, {});
    await button("Correct the values", "Weekday: Insulin sensitivity (ISF)").click();
    await overlayFocused();
    await expect.element(page.getByText("mmol/L/U").first()).toBeVisible();
    await expect.element(field("Insulin sensitivity (ISF) from 00:00")).toHaveValue(0.7);

    glucoseUnits.current = "mg/dl";
    await type("Insulin sensitivity (ISF) from 00:00", "12");
    await expect.element(page.getByRole("dialog").getByText("mmol/L/U").first()).toBeVisible();
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => server.answers)
      .toEqual([
        {
          kind: "correct",
          id: isf.id,
          request: {
            revision: "r2",
            glucoseUnits: "mmol",
            sensitivity: [{ time: "00:00", value: 12 }],
            othersAreRight: false,
          },
        },
      ]);
  });

  it("asks whether the sensitivities that were not changed are right, but never about targets", async () => {
    await render(RawMmolSchedulesAlert, {});
    const unchanged = page.getByRole("checkbox", {
      name: "The values that I did not change are right",
    });
    await button("Correct the values", "Weekday: Target range").click();
    await overlayFocused();
    await expect.element(unchanged).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Cancel" }).click();
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();

    await button("Correct the values", "Weekday: Insulin sensitivity (ISF)").click();
    await overlayFocused();
    await unchanged.click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => server.answers)
      .toEqual([
        expect.objectContaining({
          id: isf.id,
          request: expect.objectContaining({ othersAreRight: true }),
        }),
      ]);
  });

  it("does not carry that answer over to the next correction", async () => {
    await render(RawMmolSchedulesAlert, {});
    const unchanged = page.getByRole("checkbox");
    const open = async () => {
      await button("Correct the values", "Weekday: Insulin sensitivity (ISF)").click();
      await overlayFocused();
    };
    await open();
    await unchanged.click();
    await expect.element(unchanged).toBeChecked();
    await page.getByRole("button", { name: "Cancel" }).click();
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();

    await open();

    await expect.element(unchanged).not.toBeChecked();
    await page.getByRole("button", { name: "Save" }).click();
    await expect
      .poll(() => server.answers)
      .toEqual([
        expect.objectContaining({ request: expect.objectContaining({ othersAreRight: false }) }),
      ]);
  });

  it("keeps what was typed when the server refuses it", async () => {
    await render(RawMmolSchedulesAlert, {});
    await button("Correct the values", "Weekday: Target range").click();
    await overlayFocused();
    await type("Low from 00:00", "5.9");
    server.refuse = Object.assign(new Error("refused"), {
      status: 400,
      body: { message: "Some targets still look like mmol/L. Correct each time block." },
    });

    await page.getByRole("button", { name: "Save" }).click();

    await expect.element(page.getByText(/Some targets still look like mmol/)).toBeVisible();
    await expect.element(field("Low from 00:00")).toHaveValue(5.9);
  });

  it.each(["Weekday: Target range", "Weekday: Insulin sensitivity (ISF)"])(
    "fits the correction of %s on a phone",
    async (schedule) => {
      await page.viewport(390, 844);
      glucoseUnits.current = "mmol";
      await render(RawMmolSchedulesAlert, {});
      await button("Correct the values", schedule).click();
      await overlayFocused();

      const dialog = page.getByRole("dialog").element();
      const tooWide = [dialog, ...dialog.querySelectorAll("*")].filter(
        (e) => e.scrollWidth > e.clientWidth && getComputedStyle(e).overflowX === "auto"
      );
      expect(tooWide).toEqual([]);

      await page.viewport(320, 640);
      const right = (e: Element) => e.getBoundingClientRect().right;
      await expect
        .poll(() => right(page.getByRole("button", { name: "Save" }).element()) < right(dialog))
        .toBe(true);
    }
  );

  it("warns about a value typed in the other unit", async () => {
    await render(RawMmolSchedulesAlert, {
      wrongUnitRules: [
        { field: TherapyGlucoseField.Target, glucoseUnits: "mg/dl", below: 30, above: undefined },
      ],
    });
    await button("Correct the values", "Weekday: Target range").click();
    await overlayFocused();

    await expect
      .element(page.getByText(/This looks like a value in mmol\/L/).first())
      .toBeVisible();
  });

  it("changes nothing when the dialog is canceled", async () => {
    await render(RawMmolSchedulesAlert, {});
    await button("Correct the values", "Weekday: Target range").click();
    await overlayFocused();

    await page.getByRole("button", { name: "Cancel" }).click();

    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    expect(server.answers).toEqual([]);
    await expect
      .element(notice().getByRole("heading", { name: "Weekday: Target range" }))
      .toBeVisible();
  });

  it("shows the values of now when they changed since", async () => {
    await render(RawMmolSchedulesAlert, {});
    await expect.element(notice().getByText("6.1 mg/dL", { exact: true })).toBeVisible();
    server.refuse = Object.assign(new Error("changed"), {
      status: 409,
      body: { message: "These settings changed after they were shown. Check them again." },
    });
    server.schedules = [
      { ...target, revision: "r3", entries: [{ time: "00:00", low: 6.5, high: 6.5 }] },
    ];

    await button("These values are right", "Weekday: Target range").click();

    await expect.element(page.getByRole("alert")).toBeVisible();
    await expect.element(notice().getByText("6.5 mg/dL", { exact: true })).toBeVisible();
    expect(server.answers).toEqual([]);
  });
});
