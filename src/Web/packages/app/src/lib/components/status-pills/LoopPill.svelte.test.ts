import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect } from "vitest";
import { LoopFailureKind } from "@nocturne/api-client";
import { setGlucoseUnits, timeFormat } from "#lib/stores/appearance-store.svelte.js";
import type { LoopPillData } from "#lib/types/status-pills.js";
import { readServerClock } from "#lib/stores/server-clock.svelte.js";
import LoopPill from "./LoopPill.svelte";

type LastEnacted = NonNullable<LoopPillData["lastEnacted"]>;

function loop(lastEnacted: Partial<LastEnacted>): LoopPillData {
  const now = Date.now();
  return {
    status: "enacted",
    loopName: "AAPS",
    lastLoopTime: now,
    level: "none",
    lastEnacted: { time: now, type: "temp_basal", ...lastEnacted },
  };
}

async function openPopover() {
  await page.getByRole("button", { name: /AAPS · enacted/ }).click();
}

describe("LoopPill last enacted action", () => {
  it("leads an automatic bolus with its volume", async () => {
    await render(LoopPill, { data: loop({ type: "bolus", bolusVolume: 0.3 }) });

    await openPopover();
    await expect.element(page.getByText("Automatic bolus")).toBeVisible();
    await expect.element(page.getByText(/0\.3U/)).toBeVisible();
  });

  it("says a temp basal was canceled", async () => {
    await render(LoopPill, { data: loop({ type: "cancel" }) });

    await openPopover();
    await expect.element(page.getByText("Temp basal canceled")).toBeVisible();
  });

  it("says an automatic bolus came with a canceled temp basal", async () => {
    await render(LoopPill, { data: loop({ type: "cancel", bolusVolume: 0.3 }) });

    await openPopover();
    await expect.element(page.getByText("0.3U (temp basal canceled)")).toBeVisible();
  });

  it("marks the eventual glucose of a loop that started past the sensor's range as an estimate", async () => {
    await render(LoopPill, { data: { ...loop({}), eventualBG: 390, eventualIsEstimate: true } });

    await expect.element(page.getByText(/eventual ≈390 mg\/dL/)).toBeVisible();
  });

  it("gives the IOB, COB and eventual glucose as items of their own", async () => {
    await render(LoopPill, {
      data: {
        ...loop({ type: "temp_basal", rate: 1, duration: 30 }),
        iob: 1.234,
        cob: 20.4,
        eventualBG: 108,
      },
    });

    await openPopover();
    await expect.element(page.getByText("IOB", { exact: true })).toBeVisible();
    await expect.element(page.getByText("1.23U", { exact: true })).toBeVisible();
    await expect.element(page.getByText("COB", { exact: true })).toBeVisible();
    await expect.element(page.getByText("20g", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Eventual BG", { exact: true })).toBeVisible();
  });

  it("states the rate and duration of a started temp basal", async () => {
    await render(LoopPill, { data: loop({ type: "temp_basal", rate: 1.5, duration: 30 }) });

    await openPopover();
    await expect.element(page.getByText("Temp basal started")).toBeVisible();
    await expect.element(page.getByText("1.50U/h for 30 mins")).toBeVisible();
  });

  it("says that a temp basal of 0 was started, not canceled", async () => {
    await render(LoopPill, { data: loop({ type: "temp_basal", rate: 0, duration: 30 }) });

    await openPopover();
    await expect.element(page.getByText("Temp basal started")).toBeVisible();
    await expect.element(page.getByText("0.00U/h for 30 mins")).toBeVisible();
  });

  it("gives a duration of 1 minute in the singular", async () => {
    await render(LoopPill, { data: loop({ type: "temp_basal", rate: 1.5, duration: 1 }) });

    await openPopover();
    await expect.element(page.getByText(/1\.50U\/h for 1 min(?!s)/)).toBeVisible();
  });

  it("states the rate alone when the duration is not known", async () => {
    await render(LoopPill, { data: loop({ type: "temp_basal", rate: 1.5 }) });

    await openPopover();
    await expect.element(page.getByText(/1\.50U\/h\s*$/)).toBeVisible();
  });
});

describe("LoopPill eventual glucose", () => {
  const data = { ...loop({ type: "temp_basal", rate: 1, duration: 30 }), eventualBG: 108 };

  afterEach(() => setGlucoseUnits("mg/dl"));

  it.each([
    ["mg/dl", "eventual 108 mg/dL", "108"],
    ["mmol", "eventual 6.0 mmol/L", "6.0"],
  ] as const)("is in %s, on the pill and in its details", async (units, onPill, inDetails) => {
    setGlucoseUnits(units);
    await render(LoopPill, { data });

    await expect.element(page.getByText(onPill)).toBeVisible();
    await openPopover();
    await expect.element(page.getByText("Eventual BG", { exact: true })).toBeVisible();
    await expect.element(page.getByText(inDetails, { exact: true })).toBeVisible();
  });

  it.each([
    ["mg/dl", "↝ 108"],
    ["mmol", "↝ 6.0"],
  ] as const)("is in %s in the Nightscout layout", async (units, text) => {
    setGlucoseUnits(units);
    await render(LoopPill, { data, variant: "nightscout" });

    await expect.element(page.getByText(text)).toBeVisible();
  });
});

describe("LoopPill level", () => {
  it.each([
    ["warning", "warn", /AAPS · not recent\s*Warning:/],
    ["warning", "urgent", /AAPS · not recent\s*Urgent:/],
    ["error", "urgent", /AAPS · error\s*Urgent:/],
  ] as const)("says that a loop with status %s and level %s is so", async (status, level, text) => {
    await render(LoopPill, { data: { ...loop({}), status, level } });

    await expect.element(page.getByRole("button")).toMatchTextContent(text);
  });
});

describe("LoopPill failed cycle", () => {
  it("shows the loop's own reason", async () => {
    await render(LoopPill, {
      data: {
        ...loop({}),
        status: "error",
        level: "urgent",
        failure: LoopFailureKind.Reported,
        failureReason: "Missing glucose",
      },
    });

    await page.getByRole("button", { name: /AAPS · error/ }).click();
    await expect.element(page.getByText("Missing glucose")).toBeVisible();
  });

  it("says that no reason is available", async () => {
    await render(LoopPill, {
      data: { ...loop({}), status: "error", level: "urgent", failure: LoopFailureKind.Reported },
    });

    await page.getByRole("button", { name: /AAPS · error/ }).click();
    await expect.element(page.getByText("No reason available")).toBeVisible();
  });

  it("says that the pump did not receive the command", async () => {
    await render(LoopPill, {
      data: {
        ...loop({}),
        status: "error",
        level: "urgent",
        failure: LoopFailureKind.CommandNotReceived,
      },
    });

    await page.getByRole("button", { name: /AAPS · error/ }).click();
    await expect.element(page.getByText("The pump did not receive the command")).toBeVisible();
  });
});

describe("LoopPill loop time", () => {
  const at = new Date(2026, 0, 15, 14, 30).getTime();

  afterEach(() => timeFormat.hydrate("12"));

  it("follows the 24-hour preference", async () => {
    timeFormat.hydrate("24");
    await render(LoopPill, { data: { ...loop({}), lastLoopTime: at } });

    await expect.element(page.getByText(/14:30/)).toBeVisible();
  });

  it("follows the 12-hour preference", async () => {
    timeFormat.hydrate("12");
    await render(LoopPill, { data: { ...loop({}), lastLoopTime: at } });

    await expect.element(page.getByText(/2:30\s?PM/i)).toBeVisible();
  });
});

describe("LoopPill on a device whose clock is wrong", () => {
  const MINUTE = 60_000;

  function serverAhead(minutes: number) {
    const asked = Date.now();
    readServerClock(asked + minutes * MINUTE, asked);
  }

  afterEach(() => serverAhead(0));

  it.each([
    [10, "slow"],
    [-15, "fast"],
  ])("gives the ages by the server's clock %d minutes ahead: %s", async (ahead) => {
    serverAhead(ahead);
    const minutesAgo = (minutes: number) => Date.now() + (ahead - minutes) * MINUTE;
    await render(LoopPill, {
      data: { ...loop({ time: minutesAgo(7), type: "cancel" }), lastLoopTime: minutesAgo(5) },
      variant: "nightscout",
    });

    const pill = page.getByRole("button", { name: /AAPS/ });
    await expect.element(pill).toMatchTextContent(/5\s*m ago/);
    await pill.click();
    await expect.element(page.getByText(/^7\s*m ago$/)).toBeVisible();
  });
});
