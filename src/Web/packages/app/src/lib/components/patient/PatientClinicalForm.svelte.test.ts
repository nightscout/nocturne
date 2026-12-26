import { remoteForm, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/generated/bodyWeights.generated.remote.js", () => ({
  getBodyWeights: () => remoteQuery(() => [{ weightKg: 69.85 }]),
  create: vi.fn(),
}));
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getPatientRecord: () => remoteQuery(() => ({ id: "p1" })),
  updatePatientRecord: remoteForm(),
}));
vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => []),
}));

import PatientClinicalForm from "./PatientClinicalForm.svelte";

describe("PatientClinicalForm", () => {
  it("does not hold a save for the decimals of the stored weight", async () => {
    const { container } = await render(PatientClinicalForm);

    await expect.element(page.getByLabelText("Weight")).toHaveValue(69.85);
    expect(container.querySelector("form")!.checkValidity()).toBe(true);
  });
});
