import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";
import type {
  TeamAccessLinkSummary,
  TeamManagerInvite,
  TeamStaffInviteSummary,
} from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  revokeManagerInvite: vi.fn(),
  revokeStaffInvite: vi.fn(),
  revokeAccessLink: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  revokeManagerInvite: (arg: unknown) => remoteCommand(mocks.revokeManagerInvite)(arg),
  revokeStaffInvite: (arg: unknown) => remoteCommand(mocks.revokeStaffInvite)(arg),
  revokeAccessLink: (arg: unknown) => remoteCommand(mocks.revokeAccessLink)(arg),
}));

import WaitingLinks from "./WaitingLinks.svelte";

const teamId = "11111111-1111-1111-1111-111111111111";
const roles = [{ slug: "viewer", name: "Viewer", permissions: ["glucose.read"] }];
const expiresAt = new Date(Date.now() + 3 * 86_400_000).toISOString();

const managerInvite = (overrides: Partial<TeamManagerInvite> = {}): TeamManagerInvite => ({
  id: "m1",
  label: "For Kim",
  createdByName: "Alex",
  expiresAt,
  maxUses: 1,
  useCount: 0,
  ...overrides,
});

const staffInvite = (overrides: Partial<TeamStaffInviteSummary> = {}): TeamStaffInviteSummary => ({
  id: "s1",
  label: "Nurses",
  createdByName: "Alex",
  expiresAt,
  maxUses: 10,
  useCount: 3,
  narrowing: { limitTo24Hours: false },
  ...overrides,
});

const accessLink = (overrides: Partial<TeamAccessLinkSummary> = {}): TeamAccessLinkSummary => ({
  id: "a1",
  label: "Parents",
  createdByName: "Alex",
  expiresAt,
  maxUses: undefined,
  useCount: 2,
  suggestion: { roleSlug: "viewer", limitTo24Hours: true },
  ...overrides,
});

const revoke = (label: string) => page.getByRole("button", { name: `Revoke the link ${label}` });
const dialog = () => page.getByRole("alertdialog");

describe("WaitingLinks", () => {
  beforeEach(() => {
    mocks.revokeManagerInvite.mockReset().mockResolvedValue(undefined);
    mocks.revokeStaffInvite.mockReset().mockResolvedValue(undefined);
    mocks.revokeAccessLink.mockReset().mockResolvedValue(undefined);
  });

  it("says so when no link works", async () => {
    await render(WaitingLinks, { teamId, roles });

    await expect.element(page.getByText("No link works now.")).toBeVisible();
  });

  it("lists each link with its kind, uses and maker", async () => {
    await render(WaitingLinks, {
      teamId,
      roles,
      managerInvites: [managerInvite()],
      staffInvites: [staffInvite()],
      accessLinks: [accessLink()],
    });

    await expect.element(page.getByText("Manager link")).toBeVisible();
    await expect.element(page.getByText("Staff link")).toBeVisible();
    await expect.element(page.getByText("Access link")).toBeVisible();
    await expect.element(page.getByText(/Used 3 of 10/)).toBeVisible();
    await expect.element(page.getByText(/Used 2, no limit/)).toBeVisible();
    await expect.element(page.getByText(/Suggests the role Viewer/)).toBeVisible();
    await expect.element(page.getByText(/Only the last 24 hours/)).toBeVisible();
  });

  it("revokes a link one person can still use at once", async () => {
    await render(WaitingLinks, { teamId, roles, managerInvites: [managerInvite()] });

    await revoke("For Kim").click();

    await vi.waitFor(() =>
      expect(mocks.revokeManagerInvite).toHaveBeenCalledWith({ teamId, inviteId: "m1" })
    );
    expect(dialog().elements()).toHaveLength(0);
    await expect.element(page.getByRole("status")).toMatchTextContent("Link revoked.");
  });

  it("says that a link has no label in the button and the question", async () => {
    await render(WaitingLinks, {
      teamId,
      roles,
      staffInvites: [staffInvite({ label: undefined })],
    });

    await page.getByRole("button", { name: "Revoke the link with no label" }).click();

    await expect.element(dialog()).toMatchTextContent("Revoke the link with no label?");
  });

  it("asks before it revokes a link several people can still use", async () => {
    await render(WaitingLinks, { teamId, roles, staffInvites: [staffInvite()] });

    await revoke("Nurses").click();

    await expect.element(dialog()).toBeVisible();
    await expect.element(dialog()).toMatchTextContent("7 more people can use it.");
    expect(mocks.revokeStaffInvite).not.toHaveBeenCalled();

    await dialog().getByRole("button", { name: "Revoke link" }).click();
    await vi.waitFor(() =>
      expect(mocks.revokeStaffInvite).toHaveBeenCalledWith({ teamId, inviteId: "s1" })
    );
  });

  it("asks before it revokes a link with no limit, and revokes nothing on cancel", async () => {
    await render(WaitingLinks, { teamId, roles, accessLinks: [accessLink()] });

    await revoke("Parents").click();
    await expect.element(dialog()).toMatchTextContent("No one else can use it.");
    await dialog().getByRole("button", { name: "Cancel" }).click();

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(mocks.revokeAccessLink).not.toHaveBeenCalled();
  });

  it("moves focus to the next link once one is revoked", async () => {
    const first = managerInvite({ id: "m1", label: "For Kim" });
    const second = managerInvite({ id: "m2", label: "For Lee" });
    const screen = await render(WaitingLinks, { teamId, roles, managerInvites: [first, second] });
    mocks.revokeManagerInvite.mockImplementation(async () => {
      await screen.rerender({ managerInvites: [second] });
    });

    await revoke("For Kim").click();

    await expect.element(revoke("For Lee")).toHaveFocus();
  });

  it("moves focus to the heading once the last link is revoked", async () => {
    const screen = await render(WaitingLinks, { teamId, roles, managerInvites: [managerInvite()] });
    mocks.revokeManagerInvite.mockImplementation(async () => {
      await screen.rerender({ managerInvites: [] });
    });

    await revoke("For Kim").click();

    await expect.element(page.getByRole("heading", { name: "Waiting" })).toHaveFocus();
  });

  it("shows why a revoke failed", async () => {
    mocks.revokeManagerInvite.mockRejectedValue({ status: 500, body: {} });
    await render(WaitingLinks, { teamId, roles, managerInvites: [managerInvite()] });

    await revoke("For Kim").click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Could not revoke the link. Try again.");
  });
});
