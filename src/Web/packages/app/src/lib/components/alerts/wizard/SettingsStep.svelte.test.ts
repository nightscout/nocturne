import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ALERT_PRESETS } from "#lib/test-stubs/alert-presets.js";
import { glucoseUnits, regionFormat } from "#lib/stores/appearance-store.svelte.js";
import { convertRateFromDisplayUnits } from "#lib/utils/formatting.js";

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSettingOptions: () => remoteQuery(() => undefined),
    classifyForecastUse: remoteCommand(() => ({ forecastUse: "none" })),
  };
});

const forecast = vi.hoisted(() => ({ missingSetting: null as string | null }));

vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getPredictionStatus: () =>
      remoteQuery(() => ({
        available: true,
        source: "OrefWasm",
        missingSetting: forecast.missingSetting,
      })),
  };
});

import { parseRule } from "../types";
import SettingsStep from "./SettingsStep.svelte";
import { newDraft, templatesFrom, type TemplateId } from "./templates.svelte";

const TEMPLATES = templatesFrom(ALERT_PRESETS);

function draftFor(id: TemplateId) {
  return newDraft(TEMPLATES.find((t) => t.id === id)!);
}

async function renderStep(draft: ReturnType<typeof draftFor>) {
  await render(SettingsStep, {
    props: { draft, editor: parseRule(null), availableRules: [] },
  });
}

const rateInput = () =>
  page.getByRole("spinbutton", {
    name: "Alert when glucose decreases faster than this",
  });

describe("SettingsStep rate input", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("shows a rate of 1.5 mg/dL per minute as 1.5", async () => {
    const draft = draftFor("falling_fast");
    draft.leaf!.rate_of_change!.value = -1.5;
    await renderStep(draft);

    await expect.element(rateInput()).toHaveValue(1.5);
    await expect.element(rateInput()).toHaveAttribute("step", "0.1");
  });

  it("shows the same rate as its fraction in mmol/L per minute", async () => {
    glucoseUnits.current = "mmol";
    const draft = draftFor("falling_fast");
    draft.leaf!.rate_of_change!.value = -1.5;
    await renderStep(draft);

    await expect.element(rateInput()).toHaveValue(0.08);
    await expect.element(rateInput()).toHaveAttribute("step", "0.01");
  });

  it("stores a typed 0.08 mmol/L per minute without losing the fraction", async () => {
    glucoseUnits.current = "mmol";
    const draft = draftFor("falling_fast");
    await renderStep(draft);

    await rateInput().fill("0.08");

    const stored = draft.leaf!.rate_of_change!.value;
    expect(stored).toBe(-convertRateFromDisplayUnits(0.08, "mmol"));
    expect(stored).toBeCloseTo(-1.44, 2);
  });

  it("shows a rise as it is stored, and a fall without its sign", async () => {
    const rising = draftFor("rising_fast");
    await renderStep(rising);

    const input = page.getByRole("spinbutton", {
      name: "Alert when glucose increases faster than this",
    });
    await expect.element(input).toHaveValue(3);
    await input.fill("2");
    expect(rising.leaf!.rate_of_change).toEqual({ operator: ">", value: 2 });
  });
});

describe("SettingsStep wait", () => {
  it.each([
    [0, "The alert starts with the first reading that matches."],
    [10, "The alert starts only if glucose stays like this for the full time."],
  ])("says when an alert that waits %i minutes starts", async (minutes, says) => {
    const draft = draftFor("low");
    draft.waitMinutes = minutes;
    await renderStep(draft);

    await expect.element(page.getByText(says)).toBeVisible();
  });
});

describe("SettingsStep age input", () => {
  it("edits a site age in days and stores whole minutes", async () => {
    const draft = draftFor("site_change_due");
    await renderStep(draft);

    const input = page.getByRole("spinbutton", {
      name: "Alert when the infusion site is this old, or older",
    });
    await expect.element(input).toHaveValue(3);
    await input.fill("2.5");
    expect(draft.leaf!.site_age).toEqual({ operator: ">=", minutes: 2.5 * 1440 });
  });

  it("edits a sensor age in days and stores whole minutes", async () => {
    const draft = draftFor("sensor_change_due");
    await renderStep(draft);

    const input = page.getByRole("spinbutton", {
      name: "Alert when the sensor is this old, or older",
    });
    await expect.element(input).toHaveValue(10);
    await input.fill("14");
    expect(draft.leaf!.sensor_age).toEqual({ operator: ">=", minutes: 14 * 1440 });
  });
});

describe("SettingsStep glucose input", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
    regionFormat.current = "";
  });

  it("fills a number input with a plain number in a comma-decimal locale, on open and after a blur", async () => {
    glucoseUnits.current = "mmol";
    regionFormat.current = "de-DE";
    const draft = draftFor("low");
    draft.leaf!.threshold!.value = 72;
    await renderStep(draft);

    const input = page.getByRole("spinbutton", {
      name: "Alert when glucose is below",
    });
    await expect.element(input).toHaveValue(4);
    await input.fill("4.5");
    await input.fill("4");
    await input.element().blur();
    await expect.element(input).toHaveValue(4);
  });

  it("keeps converting a threshold as glucose", async () => {
    glucoseUnits.current = "mmol";
    const draft = draftFor("low");
    draft.leaf!.threshold!.value = 72;
    await renderStep(draft);

    const input = page.getByRole("spinbutton", {
      name: "Alert when glucose is below",
    });
    await expect.element(input).toHaveValue(4);
    await expect.element(input).toHaveAttribute("step", "0.1");
  });
});

describe("SettingsStep with the forecast off", () => {
  afterEach(() => {
    forecast.missingSetting = null;
  });

  it("names the setting the forecast lacks under the urgent-low-soon levels", async () => {
    forecast.missingSetting = "insulin_action_time";
    await renderStep(draftFor("urgent_low_soon"));

    await expect
      .element(page.getByTestId("forecast-off"))
      .toMatchTextContent("Forecast off: no insulin action time set.");
  });

  it("shows no note while the forecast runs", async () => {
    await renderStep(draftFor("urgent_low_soon"));

    await expect.element(page.getByRole("spinbutton", { name: "In the next" })).toBeVisible();
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });
});
