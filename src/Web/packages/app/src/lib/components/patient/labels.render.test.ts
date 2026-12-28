import type { ComponentProps } from "svelte";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";
import {
  AidAlgorithm,
  BiologicalSex,
  DeviceCategory,
  DiabetesType,
  InsulinCategory,
  InsulinRole,
} from "@nocturne/api-client";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import { remoteFormFields, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import InsulinFormFields from "./InsulinFormFields.svelte";
import {
  aidAlgorithmLabels,
  biologicalSexLabels,
  deviceCategoryLabels,
  diabetesTypeLabels,
  insulinCategoryDescriptions,
  insulinCategoryLabels,
  insulinRoleDescriptions,
  insulinRoleLabels,
} from "./labels.svelte.js";

vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getNameMatch: () => remoteQuery(() => undefined),
}));
// Shown only with the extended fields, which this form leaves out.
vi.mock("./UsageDateFields.svelte", () => ({ default: () => {} }));

let restore: () => void;

beforeAll(async () => {
  restore = await seedCatalogue([
    { text: "Gestational", de: "Schwangerschaft" },
    { text: "Female", de: "Weiblich" },
    { text: "Insulin pump", de: "Insulinpumpe" },
    { text: "None", de: "Keiner" },
    { text: "Rapid acting", de: "Schnell wirkend" },
    { text: "Examples: Humalog, NovoRapid, Fiasp", de: "Beispiele: Humalog, NovoRapid, Fiasp" },
    { text: "Both", de: "Beides" },
    { text: "Used for both basal and bolus", de: "Basal und Bolus" },
  ]);
}, 120_000);

afterAll(() => restore());

describe("the labels of the patient record under the production translation transform", () => {
  it.each([
    [() => diabetesTypeLabels()[DiabetesType.Gestational], "Gestational", "Schwangerschaft"],
    [() => biologicalSexLabels()[BiologicalSex.Female], "Female", "Weiblich"],
    [() => deviceCategoryLabels()[DeviceCategory.InsulinPump], "Insulin pump", "Insulinpumpe"],
    [() => aidAlgorithmLabels()[AidAlgorithm.None], "None", "Keiner"],
    [() => insulinCategoryLabels()[InsulinCategory.RapidActing], "Rapid acting", "Schnell wirkend"],
    [
      () => insulinCategoryDescriptions()[InsulinCategory.RapidActing],
      "Examples: Humalog, NovoRapid, Fiasp",
      "Beispiele: Humalog, NovoRapid, Fiasp",
    ],
    [() => insulinRoleLabels()[InsulinRole.Both], "Both", "Beides"],
    [
      () => insulinRoleDescriptions()[InsulinRole.Both],
      "Used for both basal and bolus",
      "Basal und Bolus",
    ],
  ])("reads label %# in the language of the page", async (read, english, german) => {
    expect(await renderInLanguage("en", { read })).toBe(english);
    expect(await renderInLanguage("de", { read })).toBe(german);
  });

  it("shows an insulin form in the language of each render", async () => {
    const viewProps: ComponentProps<typeof InsulinFormFields> = {
      fields: remoteFormFields() as ComponentProps<typeof InsulinFormFields>["fields"],
      category: InsulinCategory.RapidActing,
      role: InsulinRole.Both,
    };
    const form = (language: "en" | "de") =>
      renderInLanguage(language, { component: InsulinFormFields, viewProps });

    const english = await form("en");
    expect(english).toContain("Rapid acting");
    expect(english).toContain("Both");

    const german = await form("de");
    expect(german).toContain("Schnell wirkend");
    expect(german).toContain("Beides");
    expect(german).not.toContain("Rapid acting");
  });
});
