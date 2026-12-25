import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { pendingQuery, remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

let stored: () => unknown;

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getCarbAbsorptionRate: () => stored(),
  setCarbAbsorptionRate: remoteCommand(() => ({})),
}));

import CarbAbsorptionRateCard from "./CarbAbsorptionRateCard.svelte";

describe("CarbAbsorptionRateCard", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    stored = () => remoteQuery(() => ({ gramsPerHour: 25 }));
  });

  it("gives a writer the field and the save", async () => {
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    await render(CarbAbsorptionRateCard, { explainReadOnly: true });

    await expect.element(page.getByRole("spinbutton")).toHaveValue(25);
    await expect.element(page.getByRole("button", { name: "Save" })).toBeVisible();
    expect(page.getByTestId("cannot-change-note").elements()).toHaveLength(0);
  });

  it("shows a reader the value as text, with no field and no save", async () => {
    await render(CarbAbsorptionRateCard);

    await expect.element(page.getByRole("definition")).toHaveTextContent("25 g/hr");
    expect(page.getByRole("spinbutton").elements()).toHaveLength(0);
    expect(page.getByRole("button").elements()).toHaveLength(0);
    expect(page.getByTestId("cannot-change-note").elements()).toHaveLength(0);
  });

  it("says that an empty value is not set, once it is known", async () => {
    stored = () => pendingQuery();
    const view = await render(CarbAbsorptionRateCard, { explainReadOnly: true });
    await expect.element(page.getByText("You can see this card but not change it.")).toBeVisible();
    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("Not set", { exact: true }).elements()).toHaveLength(0);
    await view.unmount();

    stored = () => remoteQuery(() => ({ gramsPerHour: null }));
    await render(CarbAbsorptionRateCard);
    await expect.element(page.getByRole("definition")).toHaveTextContent("Not set");
  });
});
