import { beforeEach, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import PebblePage from "./+page.svelte";

const mocks = vi.hoisted(() => ({ googleHealth: vi.fn() }));
vi.mock("#lib/api/generated/googleHealths.generated.remote.js", () => ({
  getGoogleHealth: mocks.googleHealth,
}));

const openGoogleHealth = () => browserPage.getByRole("link", { name: "Open Google Health" });

beforeEach(() => {
  page.data = { effectivePermissions: ["*"] } as typeof page.data;
  mocks.googleHealth.mockReset();
  mocks.googleHealth.mockReturnValue(remoteQuery(() => ({ available: true })));
});

it("leads to the Google Health connector", async () => {
  await render(PebblePage);

  await expect
    .element(openGoogleHealth())
    .toHaveAttribute("href", "/settings/connectors/google-health");
  await expect
    .element(browserPage.getByText("Nocturne cannot read Apple Health itself."))
    .toBeVisible();
});

it("names the way that is left when the server has no Google Health", async () => {
  mocks.googleHealth.mockReturnValue(remoteQuery(() => ({ available: false })));
  await render(PebblePage);

  await expect
    .element(
      browserPage.getByRole("status").filter({
        hasText:
          "On an Android phone, you can use Prelude. On an iPhone, there is no other way yet.",
      })
    )
    .toBeVisible();
  await expect.element(openGoogleHealth()).not.toBeInTheDocument();
});

it("does not ask for the Google Health status without the permission", async () => {
  page.data = { effectivePermissions: ["health.read"] } as typeof page.data;
  await render(PebblePage);

  await expect
    .element(browserPage.getByText("A person who can change the settings of this site"))
    .toBeVisible();
  await expect.element(openGoogleHealth()).not.toBeInTheDocument();
  expect(mocks.googleHealth).not.toHaveBeenCalled();
});
