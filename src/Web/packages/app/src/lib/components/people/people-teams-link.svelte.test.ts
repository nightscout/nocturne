import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { MyTeamsResponse } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  teams: undefined as unknown as MyTeamsResponse,
  getMyTeams: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  getMyTeams: () => {
    mocks.getMyTeams();
    return remoteQuery(() => mocks.teams);
  },
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: (...args: unknown[]) => mocks.goto(...args),
}));

import PeopleTeamsLink from "./PeopleTeamsLink.svelte";

describe("PeopleTeamsLink", () => {
  beforeEach(() => {
    pageState.data = {};
    mocks.getMyTeams.mockReset();
    mocks.goto.mockReset();
  });

  it("shows nothing to a viewer on no team", async () => {
    mocks.teams = { items: [], canCreate: true };
    await render(PeopleTeamsLink);

    await vi.waitFor(() => expect(mocks.getMyTeams).toHaveBeenCalled());
    expect(page.getByTestId("people-teams").elements()).toHaveLength(0);
  });

  it("links straight to the one team a viewer is on", async () => {
    mocks.teams = { items: [{ id: "t1", name: "Camp clinic", kind: "manager" }], canCreate: true };
    await render(PeopleTeamsLink);

    await expect
      .element(page.getByRole("link", { name: "Camp clinic" }))
      .toHaveAttribute("href", "/people/teams/t1");
  });

  it("offers a menu of the teams a viewer is on", async () => {
    mocks.teams = {
      items: [
        { id: "t1", name: "Camp clinic", kind: "manager" },
        { id: "t2", name: "Ward 4", kind: "staff" },
      ],
      canCreate: true,
    };
    await render(PeopleTeamsLink);

    await page.getByRole("button", { name: "Teams" }).click();
    await page.getByRole("menuitem", { name: "Ward 4" }).click();

    await vi.waitFor(() => expect(mocks.goto).toHaveBeenCalledWith("/people/teams/t2"));
  });

  it("asks the API for nothing when the viewer cannot read teams", async () => {
    pageState.data = { refusedAsDemoSubject: true };
    mocks.teams = { items: [{ id: "t1", name: "Camp clinic", kind: "manager" }], canCreate: true };
    await render(PeopleTeamsLink);

    expect(mocks.getMyTeams).not.toHaveBeenCalled();
    expect(page.getByTestId("people-teams").elements()).toHaveLength(0);
  });
});
