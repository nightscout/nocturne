import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { invalidate } from "$app/navigation";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  invalidate: vi.fn(() => Promise.resolve()),
}));
const mounted = vi.hoisted(() => ({
  onsaved: undefined as (() => void) | undefined,
  parts: [] as string[],
  explained: [] as string[],
}));
vi.mock("#lib/components/patient/index.js", () => ({
  PatientClinicalDetails: () => {
    mounted.parts.push("details");
  },
  PatientClinicalForm: (_: unknown, props: { onsaved?: () => void }) => {
    mounted.parts.push("form");
    mounted.onsaved = props.onsaved;
  },
  PatientDeviceManager: () => {
    mounted.parts.push("devices");
  },
  PatientInsulinManager: () => {},
}));
vi.mock("#lib/components/patient/CarbAbsorptionRateCard.svelte", () => ({
  default: (_: unknown, props: { explainReadOnly?: boolean }) => {
    if (props.explainReadOnly) mounted.explained.push("carbs");
  },
}));
vi.mock("#lib/components/patient/TargetGroupCard.svelte", () => ({
  default: (_: unknown, props: { explainReadOnly?: boolean }) => {
    if (props.explainReadOnly) mounted.explained.push("targets");
  },
}));

import PatientPage from "./+page.svelte";

const PAGE_NOTE = "You can see this page but not change it.";
const CARD_NOTE = "You can see this card but not change it.";
/** Each note, after the heading of the card it is in. */
const notes = () =>
  page
    .getByTestId("cannot-change-note")
    .elements()
    .map((note) => {
      const title = note.closest("[data-slot=card]")?.querySelector("[data-slot=card-title]");
      return [title?.textContent?.trim(), note.textContent!.trim()];
    });

const open = async (...scopes: string[]) => {
  pageState.data = { effectivePermissions: scopes };
  await render(PatientPage, {});
  await expect.element(page.getByRole("heading", { name: "Patient record" })).toBeVisible();
};

describe("patient record page", () => {
  beforeEach(() => {
    mounted.onsaved = undefined;
    mounted.parts = [];
    mounted.explained = [];
  });

  it("reads the shell again after a save, which can change the zone of the report pages", async () => {
    await open("*");
    expect(invalidate).not.toHaveBeenCalled();

    mounted.onsaved?.();

    expect(invalidate).toHaveBeenCalledExactlyOnceWith(SHELL_DATA_KEY);
  });

  it("gives a writer of everything the form and no note", async () => {
    await open("therapy.readwrite", "devices.readwrite");

    expect(mounted.parts).toEqual(["form", "devices"]);
    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeVisible();
    expect(notes()).toEqual([]);
    await expect.element(page.getByText(/^Manage your clinical/)).toBeVisible();
  });

  it("tells a reader of everything once that the page cannot change", async () => {
    await open("therapy.read", "devices.read");

    expect(mounted.parts).toEqual(["details", "devices"]);
    expect(page.getByRole("button", { name: "Save changes" }).elements()).toHaveLength(0);
    expect(notes()).toEqual([[undefined, PAGE_NOTE]]);
    expect(mounted.explained).toEqual([]);
    expect(page.getByText(/^Manage your clinical/).elements()).toHaveLength(0);
  });

  it("leaves out the devices, and so asks for none, for a member who may not read them", async () => {
    await open("therapy.read");

    expect(mounted.parts).toEqual(["details"]);
    expect(page.getByText("Pumps, CGMs, meters").elements()).toHaveLength(0);
    expect(notes()).toEqual([[undefined, PAGE_NOTE]]);
  });

  it("tells a writer of therapy in the devices card only", async () => {
    await open("therapy.readwrite", "devices.read");

    expect(mounted.parts).toEqual(["form", "devices"]);
    expect(notes()).toEqual([["Devices", CARD_NOTE]]);
  });

  it("tells a writer of devices in each therapy card", async () => {
    await open("therapy.read", "devices.readwrite");

    expect(mounted.parts).toEqual(["details", "devices"]);
    expect(notes()).toEqual([
      ["Clinical information", CARD_NOTE],
      ["Insulins", CARD_NOTE],
    ]);
    expect(mounted.explained.toSorted()).toEqual(["carbs", "targets"]);
  });
});
