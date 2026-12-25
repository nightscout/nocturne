import { render } from "vitest-browser-svelte";
import { expect, it, vi } from "vitest";
import { invalidate } from "$app/navigation";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  invalidate: vi.fn(() => Promise.resolve()),
}));
const form = vi.hoisted(() => ({ onsaved: undefined as (() => void) | undefined }));
vi.mock("#lib/components/patient/index.js", () => ({
  PatientClinicalForm: (_: unknown, props: { onsaved?: () => void }) => {
    form.onsaved = props.onsaved;
  },
  PatientDeviceManager: () => {},
  PatientInsulinManager: () => {},
}));
vi.mock("#lib/components/patient/CarbAbsorptionRateCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/patient/TargetGroupCard.svelte", () => ({ default: () => {} }));

import PatientPage from "./+page.svelte";

it("reads the shell again after a save, which can change the zone of the report pages", async () => {
  await render(PatientPage, {});
  expect(invalidate).not.toHaveBeenCalled();

  form.onsaved?.();

  expect(invalidate).toHaveBeenCalledExactlyOnceWith(SHELL_DATA_KEY);
});
