import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const stepDown = vi.hoisted(() => vi.fn());
const roles = vi.hoisted(() => ({
  list: [] as object[] | undefined,
  error: undefined as unknown,
  refresh: vi.fn(),
}));

vi.mock("#lib/api/generated/memberInvites.generated.remote.js", () => ({ stepDown }));
vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () =>
    remoteQuery(() => roles.list, { error: () => roles.error, refresh: roles.refresh }),
}));

import HubStepDown from "./HubStepDown.svelte";

describe("stepping down from the setup hub", () => {
  beforeEach(() => {
    stepDown.mockReset();
    Object.assign(roles, { list: [], error: undefined });
    pageState.data.isHandedOffSession = false;
  });

  it("offers Step down to the person's own sign-in", async () => {
    await render(HubStepDown);

    await expect.element(page.getByRole("button", { name: "Step down" })).toBeVisible();
    expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
  });

  it("says that the access did not load, and names it after a retry", async () => {
    Object.assign(roles, { list: undefined, error: new Error("no answer") });
    roles.refresh.mockImplementationOnce(async () => {
      const caretaker = { id: "r", slug: "caretaker", accessLevel: "ReadAndLogTreatments" };
      Object.assign(roles, { list: [caretaker], error: undefined });
    });
    await render(HubStepDown);

    await expect.element(page.getByText("Could not load the roles.")).toBeVisible();
    await page.getByRole("button", { name: "Try again" }).click();

    await expect.element(page.getByText("Can see and log treatments")).toBeVisible();
    expect(page.getByText("Could not load the roles.").elements()).toHaveLength(0);
  });

  it("shows that the access loads, at a width that a person can see", async () => {
    roles.list = undefined;
    await render(HubStepDown);

    const loading = page.getByRole("status", { name: "Loading" });
    await expect.element(loading).toBeVisible();
    expect(loading.element().getBoundingClientRect().width).toBeGreaterThan(200);
  });

  it("offers a handed-off session a sign-in in place of Step down", async () => {
    pageState.data.isHandedOffSession = true;
    await render(HubStepDown);

    await expect.element(page.getByText("Sign in again to step down.")).toBeVisible();
    expect(page.getByRole("button", { name: "Step down" }).elements()).toHaveLength(0);
    expect(stepDown).not.toHaveBeenCalled();
  });
});
