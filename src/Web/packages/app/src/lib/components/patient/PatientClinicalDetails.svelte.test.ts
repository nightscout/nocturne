import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { BodyWeight, PatientRecord } from "#lib/api/index.js";
import { BiologicalSex, DiabetesType } from "#lib/api/index.js";
import {
  pendingQuery,
  remoteQuery,
  remoteQueryError,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";
import { formatLocale } from "#lib/utils/formatting.js";

let record: () => RemoteQueryStub<unknown>;
let weights: () => RemoteQueryStub<unknown>;

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getPatientRecord: () => record(),
}));
vi.mock("#lib/api/generated/bodyWeights.generated.remote.js", () => ({
  getBodyWeights: () => weights(),
}));

import PatientClinicalDetails from "./PatientClinicalDetails.svelte";

/** Each label with the text beside it. */
async function shown(): Promise<Record<string, string>> {
  await expect.element(page.getByRole("term").first()).toBeVisible();
  const values = page.getByRole("definition").elements();
  return Object.fromEntries(
    page
      .getByRole("term")
      .elements()
      .map((term, i) => [term.textContent!.trim(), values[i].textContent!.trim()])
  );
}

describe("PatientClinicalDetails", () => {
  beforeEach(() => {
    pageState.data = {};
    record = () => remoteQuery((): PatientRecord => ({ id: "r1" }) as PatientRecord);
    weights = () => remoteQuery((): BodyWeight[] => []);
  });

  it("shows each value as text, with no field to change", async () => {
    record = () =>
      remoteQuery(() => ({
        id: "r1",
        diabetesType: DiabetesType.Other,
        diabetesTypeOther: "type 3c",
        diagnosisDate: "2010-05-06",
        dateOfBirth: "2001-03-04",
        sex: BiologicalSex.Female,
        preferredName: "Sam",
        pronouns: "they/them",
        timezone: "Pacific/Auckland",
      }));
    weights = () => remoteQuery(() => [{ _id: "w1", weightKg: 72.5, mills: 1 }]);
    await render(PatientClinicalDetails);

    // Noon, so the calendar day is the same in the zone of the machine that runs the test.
    const day = (y: number, m: number, d: number) =>
      new Date(y, m - 1, d, 12).toLocaleDateString(formatLocale(), {
        year: "numeric",
        month: "short",
        day: "numeric",
      });
    expect(await shown()).toEqual({
      "Diabetes type": "Other (type 3c)",
      "Diagnosis date": day(2010, 5, 6),
      "Date of birth": day(2001, 3, 4),
      Sex: "Female",
      "Preferred name": "Sam",
      Pronouns: "they/them",
      Timezone: "Pacific/Auckland",
      Weight: "72.5 kg",
    });
    for (const role of ["textbox", "combobox", "spinbutton", "button"] as const)
      expect(page.getByRole(role).elements()).toHaveLength(0);
  });

  it("says that an empty value is not set, the timezone too", async () => {
    await render(PatientClinicalDetails);

    const values = await shown();
    expect(Object.keys(values)).toHaveLength(8);
    expect(new Set(Object.values(values))).toEqual(new Set(["Not set"]));
  });

  it("does not say that a weight is not set when the 24-hour limit can hide it", async () => {
    pageState.data = { limitTo24Hours: true };
    await render(PatientClinicalDetails);

    expect((await shown()).Weight).toBe("Not available with your access");
  });

  it("claims nothing while the record loads, or when it did not load", async () => {
    record = () => pendingQuery();
    const view = await render(PatientClinicalDetails);
    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("Not set").elements()).toHaveLength(0);
    await view.unmount();

    record = () => remoteQueryError(new Error("boom"));
    await render(PatientClinicalDetails);
    await expect.element(page.getByText("We could not load the patient record.")).toBeVisible();
    expect(page.getByText("Not set").elements()).toHaveLength(0);
  });

  it("shows the record while the weight loads, and when it did not load", async () => {
    weights = () => pendingQuery();
    const view = await render(PatientClinicalDetails);
    expect(await shown()).toHaveProperty("Timezone");
    expect(await shown()).not.toHaveProperty("Weight");
    await view.unmount();

    weights = () => remoteQueryError(new Error("boom"));
    await render(PatientClinicalDetails);
    await expect.element(page.getByText("Could not load the weight")).toBeVisible();
    expect((await shown()).Timezone).toBe("Not set");
  });
});
