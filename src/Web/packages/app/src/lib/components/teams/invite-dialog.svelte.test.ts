import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";
import type { TeamSuggestableRole } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  createStaffInvite: vi.fn(),
  createManagerInvite: vi.fn(),
  createAccessLink: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  createStaffInvite: (arg: unknown) => remoteCommand(mocks.createStaffInvite)(arg),
  createManagerInvite: (arg: unknown) => remoteCommand(mocks.createManagerInvite)(arg),
  createAccessLink: (arg: unknown) => remoteCommand(mocks.createAccessLink)(arg),
}));

import InviteDialog from "./InviteDialog.svelte";
import { followerRole, followerWords } from "#lib/test-stubs/follower-role.js";
import { words } from "#lib/test-utils/words.js";

const teamId = "11111111-1111-1111-1111-111111111111";
const roles: TeamSuggestableRole[] = [
  { slug: "caretaker", name: "Caretaker", permissions: ["glucose.read", "treatments.readwrite"] },
  { slug: "viewer", name: "Viewer", permissions: ["glucose.read"] },
];

const props = (overrides: Partial<Parameters<typeof InviteDialog>[1]> = {}) => ({
  open: true,
  teamId,
  roles,
  narrowsToGroups: false,
  kind: "staff" as const,
  direct: false,
  ...overrides,
});

const makeLink = () => page.getByRole("button", { name: "Make link" });

describe("InviteDialog", () => {
  beforeEach(() => {
    mocks.createStaffInvite
      .mockReset()
      .mockResolvedValue({ inviteUrl: "https://x.test/join-staff?t=s" });
    mocks.createManagerInvite
      .mockReset()
      .mockResolvedValue({ inviteUrl: "https://x.test/join?t=m" });
    mocks.createAccessLink.mockReset().mockResolvedValue({ linkUrl: "https://x.test/access?t=a" });
    Object.defineProperty(navigator, "clipboard", {
      configurable: true,
      value: { writeText: async () => {} },
    });
  });

  it("asks for the kind first, then shows only that kind's fields", async () => {
    await render(InviteDialog, props());

    await expect.element(page.getByRole("heading", { name: "Invite" })).toBeVisible();
    await page.getByText("A manager", { exact: true }).click();
    await page.getByRole("button", { name: "Next" }).click();

    await expect.element(page.getByRole("heading", { name: "Make a manager link" })).toBeVisible();
    expect(page.getByText("Number of people who can use the link").elements()).toHaveLength(0);
    expect(page.getByText("Role that the link suggests").elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Back" }).click();
    await expect.element(page.getByRole("heading", { name: "Invite" })).toBeVisible();
  });

  it("opens on the fields of the kind it names when direct", async () => {
    await render(InviteDialog, props({ kind: "access", direct: true }));

    await expect.element(page.getByRole("heading", { name: "Make an access link" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Cancel" })).toBeVisible();
    expect(page.getByRole("button", { name: "Back" }).elements()).toHaveLength(0);
  });

  it("makes a staff link with the number of uses and the expiry chosen", async () => {
    await render(InviteDialog, props({ direct: true }));

    await page.getByLabelText("Label (optional)").fill("  Camp nurses  ");
    await page.getByText("10 people").click();
    await page.getByText("30 days").click();
    await makeLink().click();

    await vi.waitFor(() =>
      expect(mocks.createStaffInvite).toHaveBeenCalledWith({
        teamId,
        request: {
          label: "Camp nurses",
          roleCeilingSlug: undefined,
          limitTo24Hours: false,
          staffEndsAt: undefined,
          expiresInDays: 30,
          maxUses: 10,
        },
      })
    );
    await expect.element(page.getByRole("heading", { name: "Your link is ready" })).toBeVisible();
    await expect
      .element(page.getByLabelText("The link", { exact: true }))
      .toHaveValue("https://x.test/join-staff?t=s");
    await expect.element(page.getByRole("button", { name: "Copy the link" })).toHaveFocus();
  });

  it("says a new staff member sees no one when the team narrows to groups", async () => {
    await render(InviteDialog, props({ direct: true, narrowsToGroups: true }));

    await expect
      .element(
        page.getByText(
          words("A new staff member sees no one through the team until you add them to a group")
        )
      )
      .toBeVisible();
  });

  it("makes a manager link for one person", async () => {
    await render(InviteDialog, props({ kind: "manager", direct: true }));

    await makeLink().click();

    await vi.waitFor(() =>
      expect(mocks.createManagerInvite).toHaveBeenCalledWith({
        teamId,
        request: { label: undefined, expiresInDays: 7, maxUses: 1 },
      })
    );
  });

  it("needs a role before it makes an access link", async () => {
    await render(InviteDialog, props({ kind: "access", direct: true }));

    await expect.element(makeLink()).toBeDisabled();
    await expect.element(page.getByText("Choose a role to make the link.")).toBeVisible();

    await page.getByLabelText("Role that the link suggests").click();
    await page.getByRole("option", { name: "Viewer" }).click();
    await expect.element(makeLink()).toBeEnabled();
    await makeLink().click();

    await vi.waitFor(() =>
      expect(mocks.createAccessLink).toHaveBeenCalledWith({
        teamId,
        request: {
          label: undefined,
          roleSlug: "viewer",
          limitTo24Hours: false,
          accessEndsAt: undefined,
          expiresInDays: 7,
        },
      })
    );
    await expect
      .element(page.getByLabelText("The link", { exact: true }))
      .toHaveValue("https://x.test/access?t=a");
  });

  it("says in plain words what a team that is given the Follower role can see", async () => {
    await render(
      InviteDialog,
      props({ kind: "access", direct: true, roles: [...roles, followerRole] })
    );

    await page.getByLabelText("Role that the link suggests").click();
    await page.getByRole("option", { name: "Follower" }).click();
    await page.getByRole("button", { name: "What the team can see with this role" }).click();

    await expect.element(page.getByTestId("invite-dialog")).toMatchTextContent(followerWords);
  });

  it("names what a team can also change with a role that has no words of its own", async () => {
    await render(InviteDialog, props({ kind: "access", direct: true }));

    await page.getByLabelText("Role that the link suggests").click();
    await page.getByRole("option", { name: "Viewer" }).click();

    await expect
      .element(
        page.getByRole("button", { name: "What the team can see and change with this role" })
      )
      .toBeVisible();
  });

  it("shows the refusal and stays on the fields when making fails", async () => {
    mocks.createManagerInvite.mockRejectedValue({ status: 500, body: {} });
    await render(InviteDialog, props({ kind: "manager", direct: true }));

    await makeLink().click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Could not make the link. Try again.");
    await expect.element(page.getByRole("heading", { name: "Make a manager link" })).toBeVisible();
  });

  it("warns before it closes on a link that was not copied", async () => {
    await render(InviteDialog, props({ kind: "manager", direct: true }));
    await makeLink().click();
    await expect.element(page.getByRole("heading", { name: "Your link is ready" })).toBeVisible();

    await page.getByRole("button", { name: "Done" }).click();
    await expect.element(page.getByText(/You did not copy the link/)).toBeVisible();

    await page.getByRole("button", { name: "Go back" }).click();
    expect(page.getByText(/You did not copy the link/).elements()).toHaveLength(0);
    await expect.element(page.getByRole("heading", { name: "Your link is ready" })).toBeVisible();

    await userEvent.keyboard("{Escape}");
    await expect.element(page.getByText(/You did not copy the link/)).toBeVisible();
    await page.getByRole("button", { name: "Close without the link" }).click();

    await expect.element(page.getByTestId("invite-dialog")).not.toBeInTheDocument();
  });

  it("closes at once once the link was copied", async () => {
    await render(InviteDialog, props({ kind: "manager", direct: true }));
    await makeLink().click();

    await page.getByRole("button", { name: "Copy the link" }).click();
    await page.getByRole("button", { name: "Done" }).click();

    await expect.element(page.getByTestId("invite-dialog")).not.toBeInTheDocument();
  });
});
