import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createAttachmentKey } from "svelte/attachments";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({
  record: {} as Record<string, unknown>,
  relationship: {} as { relationship?: string; patientName?: string },
  submitted: vi.fn(),
  hubRefreshed: vi.fn(),
  confirmed: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: state.goto,
}));

/** Submits the form's own fields, so the test sees exactly what the page would send. */
function submittingForm() {
  return {
    method: "POST",
    action: "?/remote=stub",
    pending: 0,
    enhance: (callback: (helpers: { submit: () => Promise<boolean> }) => Promise<void>) => ({
      method: "POST",
      action: "?/remote=stub",
      [createAttachmentKey()]: (node: HTMLFormElement) => {
        const onsubmit = (event: SubmitEvent) => {
          event.preventDefault();
          void callback({
            submit: async () => {
              state.submitted(Object.fromEntries(new FormData(node)));
              return true;
            },
          });
        };
        node.addEventListener("submit", onsubmit);
        return () => node.removeEventListener("submit", onsubmit);
      },
    }),
  };
}

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", async () => {
  const { remoteFormFields } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getPatientRecord: () => remoteQuery(() => state.record),
    updatePatientRecord: { ...submittingForm(), fields: remoteFormFields() },
  };
});
vi.mock("#lib/api/generated/bodyWeights.generated.remote.js", () => ({
  getBodyWeights: () => remoteQuery(() => []),
  create: vi.fn(),
}));
vi.mock("#lib/api/generated/insulinCatalogs.generated.remote.js", () => ({
  getCatalog: () => remoteQuery(() => []),
  getNameMatch: () => remoteQuery(() => ({ formulation: undefined })),
}));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => remoteQuery(() => undefined, { refresh: state.hubRefreshed }),
  confirmAboutSetupItem: state.confirmed,
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => state.relationship),
}));

import { tryToLeave } from "#lib/test-stubs/app-navigation.js";
import AboutPage from "./+page.svelte";

beforeEach(() => {
  vi.clearAllMocks();
  state.record = { id: "rec-1", preferredName: "Sam", timezone: "Pacific/Auckland" };
  state.relationship = { relationship: "Caregiver", patientName: "Sam" };
});

describe("About the patient", () => {
  it("speaks of the patient by name and shows what the core saved, from the same record", async () => {
    await render(AboutPage);

    await expect
      .element(page.getByTestId("about-intro"))
      .toMatchTextContent(/Printed reports show Sam's name and date of birth/);
    await expect.element(page.getByLabelText("Preferred Name")).toHaveValue("Sam");
    await expect.element(page.getByLabelText("Timezone")).toMatchTextContent("Pacific/Auckland");
  });

  it("speaks to the patient when the owner is the patient", async () => {
    state.relationship = { relationship: "Self" };
    await render(AboutPage);

    await expect
      .element(page.getByTestId("about-intro"))
      .toMatchTextContent(/Everything here is optional/);
  });

  it("asks before it loses a change", async () => {
    await render(AboutPage);
    await expect.element(page.getByLabelText("Preferred Name")).toHaveValue("Sam");
    expect(tryToLeave("/setup")).toBe(false);

    await page.getByLabelText("Preferred Name").fill("Alex");
    expect(tryToLeave("/setup")).toBe(true);
    await page.getByRole("alertdialog").getByRole("button", { name: "Stay" }).click();
    await expect.element(page.getByLabelText("Preferred Name")).toHaveValue("Alex");
  });

  it("saves without a diabetes type and returns to the hub", async () => {
    await render(AboutPage);

    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => state.goto.mock.calls.length).toBe(1);
    expect(state.submitted).toHaveBeenCalledTimes(1);
    const posted = state.submitted.mock.calls[0][0];
    expect(posted).toEqual(expect.objectContaining({ preferredName: "Sam" }));
    expect(posted.diabetesType ?? "").toBe("");
    expect(state.confirmed).toHaveBeenCalledTimes(1);
  });

  it("saves the record as shown and returns to the hub", async () => {
    await render(AboutPage);

    await page.getByLabelText("Diabetes Type").click();
    await page.getByRole("option", { name: "Type 1" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => state.goto.mock.calls.length).toBe(1);
    expect(state.submitted).toHaveBeenCalledWith(
      expect.objectContaining({
        diabetesType: "Type1",
        preferredName: "Sam",
        timezone: "Pacific/Auckland",
      })
    );
    expect(state.confirmed).toHaveBeenCalledTimes(1);
    expect(state.hubRefreshed).toHaveBeenCalled();
    expect(state.goto).toHaveBeenCalledWith("/setup");
  });
});
