import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({
  relationship: {} as { relationship?: string; patientName?: string },
  hubState: "Open" as string | undefined,
  handover: undefined as { callerIsHelper: boolean } | undefined,
  roles: [] as {
    id: string;
    slug: string;
    name: string;
    accessLevel?: string;
    permissions?: string[];
    canGrant: boolean;
  }[],
  rolesError: undefined as unknown,
  refreshRoles: vi.fn(),
}));

const SEEDED_ROLES = [
  { slug: "owner", accessLevel: "Manage" },
  { slug: "admin", accessLevel: "Manage" },
  { slug: "caretaker", accessLevel: "ReadAndLogTreatments" },
  {
    slug: "viewer",
    accessLevel: "ReadOnly",
    permissions: ["glucose.read", "reports.read", "device.notify", "device.actuate"],
  },
  { slug: "clinician", accessLevel: "ReadOnly" },
].map((r) => ({ ...r, id: `role-${r.slug}`, name: r.slug, canGrant: true }));

let share = $state.raw<Record<string, unknown>>({});
const SHAREABLE = ["glucose.read", "treatments.read"];

const commands = vi.hoisted(() => ({
  setState: vi.fn(),
  createInvite: vi.fn(),
  createGuestLink: vi.fn(),
  rotateShareLink: vi.fn(),
  goto: vi.fn(),
  refreshHub: vi.fn(),
}));
const refreshHub = commands.refreshHub;

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: commands.goto,
}));
vi.mock("$app/state", () => ({ page: { data: { effectivePermissions: ["*"] } } }));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () =>
    remoteQuery(
      () =>
        state.hubState === undefined
          ? undefined
          : {
              items: [{ key: "Sharing", state: state.hubState }],
              resolvedCount: 0,
              openCount: 1,
              totalCount: 1,
              revision: "r",
              showStrip: false,
              handover: state.handover,
            },
      { refresh: commands.refreshHub }
    ),
  setSetupHubItemState: commands.setState,
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => state.relationship),
}));
vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () =>
    remoteQuery(() => state.roles, {
      error: () => state.rolesError,
      refresh: state.refreshRoles,
    }),
}));
vi.mock("#lib/api/generated/memberInvites.generated.remote.js", () => ({
  createInvite: commands.createInvite,
}));
vi.mock("#lib/api/generated/guestLinks.generated.remote.js", () => ({
  getGuestLinks: () => remoteQuery(() => []),
  getGuestLinkScopeOptions: () =>
    remoteQuery(() => ({ available: ["glucose.read"], defaults: ["glucose.read"] })),
  createGuestLink: remoteCommand((request) => commands.createGuestLink(request)),
  revokeGuestLink: vi.fn(),
  dismissGuestLink: vi.fn(),
}));
vi.mock("#lib/api/generated/shareLinks.generated.remote.js", () => ({
  getShareLink: () => remoteQuery(() => share),
  rotateShareLink: commands.rotateShareLink,
  revealShareLink: vi.fn(),
  disableShareLink: vi.fn(),
  setShareLinkFullHistory: vi.fn(),
  setShareLinkScope: vi.fn(),
}));

import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
import { writePlan } from "#lib/setup-plan/plan-storage.js";
import { readPlanFragment, type PlanProductId } from "#lib/constants/setup-plan.js";
import SharingPage from "./+page.svelte";
import { words } from "#lib/test-utils/words.js";

const card = (id: string) => page.getByTestId(`sharing-audience-${id}`);
const flow = (id: string) => page.getByTestId(`sharing-flow-${id}`);

beforeEach(() => {
  vi.clearAllMocks();
  pageState.data.isHandedOffSession = false;
  state.relationship = { relationship: "Caregiver", patientName: "Sam" };
  state.hubState = "Open";
  state.handover = undefined;
  state.roles = SEEDED_ROLES;
  state.rolesError = undefined;
  share = { enabled: false, scopes: [], shareableScopes: SHAREABLE, fullHistory: false };
});

function failRoles() {
  state.roles = undefined as never;
  state.rolesError = new Error("no answer");
}

function readsRolesOnRetry() {
  state.refreshRoles.mockImplementationOnce(async () => {
    state.roles = SEEDED_ROLES;
    state.rolesError = undefined;
  });
}

describe("sharing guided page", () => {
  it("offers a handed-off session a sign-in in place of each way to share", async () => {
    pageState.data.isHandedOffSession = true;
    await render(SharingPage);

    await card("family").click();
    await card("school").click();
    await card("temporary").click();
    await card("public").click();

    for (const id of ["family", "school"]) {
      await expect
        .element(flow(id).getByText("Sign in again to make an invite link."))
        .toBeVisible();
      expect(flow(id).getByTestId("create-invite-card").elements()).toHaveLength(0);
    }
    await expect
      .element(flow("temporary").getByText("Sign in again to make a guest link."))
      .toBeVisible();
    await expect
      .element(
        flow("public").getByText(
          "Sign in again to make a public link, show it, or change what it shares."
        )
      )
      .toBeVisible();
  });

  it("asks who else should see the patient's data, with a card per kind of person", async () => {
    await render(SharingPage);

    await expect
      .element(page.getByRole("heading", { name: "Who else can see Sam's data?" }))
      .toBeVisible();
    for (const id of ["family", "school", "temporary", "public", "just-me"])
      await expect.element(card(id)).toHaveAttribute("aria-pressed", "false");
    expect(document.querySelector('[data-testid^="sharing-flow-"]')).toBeNull();
  });

  it("opens the member invite with the roles in plain words, and refreshes the hub once someone is invited", async () => {
    commands.createInvite.mockResolvedValue({ inviteUrl: "https://example.test/invite/x" });
    await render(SharingPage);

    await card("family").click();
    const invite = flow("family");
    await expect.element(invite.getByTestId("create-invite-card")).toBeVisible();
    await expect.element(invite.getByText("Can see everything")).toBeVisible();
    await expect.element(invite.getByText("Can see and log treatments")).toBeVisible();
    await expect.element(invite.getByText("Can manage settings")).toBeVisible();
    expect(invite.getByText("Direct Permissions").elements()).toHaveLength(0);

    const create = invite.getByRole("button", { name: "Create Link" });
    await expect.element(create).toBeDisabled();
    await invite.getByText("Can see and log treatments").click();
    await create.click();

    await vi.waitFor(() =>
      expect(commands.createInvite).toHaveBeenCalledWith(
        expect.objectContaining({ roleIds: ["role-caretaker"] })
      )
    );
    await vi.waitFor(() => expect(refreshHub).toHaveBeenCalled());
  });

  it("does not offer the Follower role", async () => {
    state.roles = [
      ...SEEDED_ROLES,
      {
        id: "role-follower",
        slug: "follower",
        name: "Follower",
        accessLevel: "ReadOnly",
        canGrant: true,
      },
    ];
    await render(SharingPage);
    await card("family").click();

    const invite = flow("family");
    await expect.element(invite.getByText("Can see everything")).toBeVisible();
    expect(invite.getByText(/follow/i).elements()).toHaveLength(0);
  });

  it("drops an access level whose role was edited past what its words promise", async () => {
    state.roles = SEEDED_ROLES.map((r) =>
      r.slug === "clinician" || r.slug === "caretaker" ? { ...r, accessLevel: "Manage" } : r
    );
    await render(SharingPage);

    await card("family").click();
    const invite = flow("family");
    await expect.element(invite.getByText("Can manage settings")).toBeVisible();
    expect(invite.getByText("Can see everything").elements()).toHaveLength(0);
    expect(invite.getByText("Can see and log treatments").elements()).toHaveLength(0);
  });

  it("falls back to the role picker when no seeded role is left to offer", async () => {
    state.roles = [
      {
        id: "role-custom",
        slug: "custom",
        name: "Custom",
        accessLevel: "ReadOnly",
        canGrant: true,
      },
    ];
    await render(SharingPage);

    await card("family").click();
    const invite = flow("family");
    await expect.element(invite.getByText("Roles", { exact: true })).toBeVisible();
    await expect.element(invite.getByText("Custom")).toBeVisible();
    expect(invite.getByText("What can they do?").elements()).toHaveLength(0);
  });

  it("offers a school an invite that only sees glucose and reports, not a guest link", async () => {
    commands.createInvite.mockResolvedValue({ inviteUrl: "https://example.test/invite/x" });
    await render(SharingPage);

    await card("school").click();
    const invite = page.getByRole("region", { name: "A school or a teacher" });
    await expect
      .element(invite.getByRole("radio", { name: /Can see glucose and reports/ }))
      .toBeChecked();
    expect(invite.getByRole("radio").elements()).toHaveLength(1);
    expect(page.getByTestId("guest-links").elements()).toHaveLength(0);
    await invite.getByRole("button", { name: "Create link" }).click();

    await vi.waitFor(() =>
      expect(commands.createInvite).toHaveBeenCalledWith(
        expect.objectContaining({ roleIds: ["role-viewer"], maxUses: 1 })
      )
    );
    await vi.waitFor(() => expect(refreshHub).toHaveBeenCalled());

    await invite.getByRole("button", { name: "Done" }).click();
    await expect.element(card("school")).toHaveAttribute("aria-pressed", "false");
  });

  it.each([
    ["reads more than its words say", ["glucose.read", "reports.read", "treatments.read"]],
    ["reads less than its words say", ["glucose.read"]],
  ])(
    "names the roles that change nothing to a school when the viewer role %s",
    async (_, permissions) => {
      state.roles = SEEDED_ROLES.map((r) => (r.slug === "viewer" ? { ...r, permissions } : r));
      await render(SharingPage);

      await card("school").click();

      const invite = flow("school");
      await expect.element(invite.getByRole("checkbox", { name: "viewer" })).toBeVisible();
      await expect.element(invite.getByRole("checkbox", { name: "clinician" })).toBeVisible();
      expect(invite.getByText("Can see glucose and reports").elements()).toHaveLength(0);
      for (const name of ["owner", "admin", "caretaker"])
        expect(invite.getByRole("checkbox", { name }).elements()).toHaveLength(0);
      expect(invite.getByText(/Direct permissions/).elements()).toHaveLength(0);
    }
  );

  it.each([
    ["there is none", []],
    ["the caller can give none", SEEDED_ROLES.map((r) => ({ ...r, canGrant: false }))],
  ])("says that a school needs a role that only reads when %s", async (_, roles) => {
    state.roles = roles;
    await render(SharingPage);

    await card("school").click();

    await expect.element(page.getByTestId("sharing-school-no-role")).toBeVisible();
    expect(page.getByTestId("create-invite-card").elements()).toHaveLength(0);
  });

  it("makes no invite before the roles are read", async () => {
    state.roles = undefined as never;
    await render(SharingPage);
    await card("family").click();
    await card("school").click();

    for (const id of ["family", "school"])
      await expect.element(flow(id).getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByTestId("create-invite-card").elements()).toHaveLength(0);
  });

  it("offers to read the roles again when that failed", async () => {
    failRoles();
    await render(SharingPage);
    await card("school").click();

    await expect.element(flow("school").getByText("Could not load the roles.")).toBeVisible();
    readsRolesOnRetry();
    await flow("school").getByRole("button", { name: "Try again" }).click();

    await expect.element(flow("school").getByTestId("create-invite-card")).toBeVisible();
  });

  it("keeps the invites of a family and a school apart when both are open", async () => {
    commands.createInvite.mockResolvedValue({ inviteUrl: "https://example.test/invite/x" });
    await render(SharingPage);
    await card("family").click();
    await card("school").click();

    const school = flow("school");
    await expect.element(school.getByTestId("create-invite-card")).toBeVisible();
    const ids = [...document.querySelectorAll("[id]")].map((element) => element.id);
    expect(ids.filter((id, i) => ids.indexOf(id) !== i)).toEqual([]);

    await school.getByText("Only last 24 hours").click();
    await expect
      .element(school.getByRole("checkbox", { name: "Only last 24 hours" }))
      .toBeChecked();
    await expect
      .element(flow("family").getByRole("checkbox", { name: "Only last 24 hours" }))
      .not.toBeChecked();
  });

  it("offers the guest link for a short visit alone, and says when it stops", async () => {
    await render(SharingPage);

    await expect
      .element(card("temporary"))
      .toMatchTextContent(/clinic visit or another short visit/);
    await expect.element(card("temporary")).toMatchTextContent(/one time.*48 hours/);
    await expect.element(card("temporary")).not.toMatchTextContent(/school|teacher/i);
    await expect.element(card("school")).toMatchTextContent(/their own account/);
  });

  it("opens the guest links for a short visit", async () => {
    commands.createGuestLink.mockResolvedValue({
      code: "ABC-DEFG",
      fullUrl: "https://example.test/guest/ABC-DEFG",
    });
    await render(SharingPage);

    await card("temporary").click();
    await expect.element(flow("temporary").getByTestId("guest-links")).toBeVisible();

    await page.getByRole("button", { name: "Create Guest Link" }).click();
    await page.getByLabelText("Who is this for?").fill("Dr. Smith");
    await page.getByRole("button", { name: "Create Link" }).click();

    await vi.waitFor(() => expect(refreshHub).toHaveBeenCalled());
  });

  it("opens the public link switched off, and once on shows what it reveals over the last 24 hours", async () => {
    commands.rotateShareLink.mockImplementation(async () => {
      share = {
        enabled: true,
        scopes: ["glucose.read"],
        shareableScopes: SHAREABLE,
        fullHistory: false,
        redactedUrl: "https://x.share.test",
      };
      return { ...share, url: "https://abc.share.test" };
    });
    await render(SharingPage);

    await card("public").click();
    const publicFlow = flow("public");
    await expect
      .element(publicFlow.getByText(words("only the last 24 hours unless you choose all history")))
      .toBeVisible();
    await expect.element(publicFlow.getByTestId("public-access-toggle")).not.toBeChecked();
    await expect.element(publicFlow.getByText("Public access is off.")).toBeVisible();

    await publicFlow.getByTestId("public-access-toggle").click();

    await expect.element(publicFlow.getByText(words("Anyone with the link can see"))).toBeVisible();
    await expect.element(publicFlow.getByText("the last 24 hours", { exact: true })).toBeVisible();
    await expect.element(publicFlow.getByText(words("They cannot see: Treatments"))).toBeVisible();
    await vi.waitFor(() => expect(refreshHub).toHaveBeenCalled());
  });

  it("clears the other choices for just me, and sets the item aside", async () => {
    commands.setState.mockResolvedValue({});
    commands.goto.mockResolvedValue(undefined);
    await render(SharingPage);

    await card("family").click();
    await card("public").click();
    await card("just-me").click();

    await expect.element(card("family")).toHaveAttribute("aria-pressed", "false");
    await expect.element(card("public")).toHaveAttribute("aria-pressed", "false");
    expect(document.querySelectorAll('[data-testid^="sharing-flow-"]')).toHaveLength(1);

    await page.getByTestId("sharing-keep-to-me").click();

    await vi.waitFor(() =>
      expect(commands.setState).toHaveBeenCalledWith({
        key: "Sharing",
        request: { state: "NotForMe" },
      })
    );
  });

  it("sets the item aside even before the hub has loaded", async () => {
    state.hubState = undefined;
    commands.setState.mockResolvedValue({});
    commands.goto.mockResolvedValue(undefined);
    await render(SharingPage);

    await card("just-me").click();
    await page.getByTestId("sharing-keep-to-me").click();

    await vi.waitFor(() =>
      expect(commands.setState).toHaveBeenCalledWith({
        key: "Sharing",
        request: { state: "NotForMe" },
      })
    );
  });

  it("does not set aside an item that is already done", async () => {
    state.hubState = "Done";
    commands.goto.mockResolvedValue(undefined);
    await render(SharingPage);

    await card("just-me").click();
    await page.getByTestId("sharing-keep-to-me").click();

    await vi.waitFor(() => expect(commands.goto).toHaveBeenCalledWith("/setup"));
    expect(commands.setState).not.toHaveBeenCalled();
  });

  describe("for a helper", () => {
    beforeEach(() => {
      state.relationship = { relationship: "Helper", patientName: "Sam" };
      state.handover = { callerIsHelper: true };
    });

    it("offers a handed-off session a sign-in in place of the owner invite", async () => {
      pageState.data.isHandedOffSession = true;
      await render(SharingPage);

      const handover = page.getByTestId("sharing-handover");
      await expect
        .element(handover.getByText("Sign in again to make an invite link."))
        .toBeVisible();
      expect(handover.getByTestId("create-invite-card").elements()).toHaveLength(0);
    });

    it("hands it over with a single-use owner invite and says what that gives away", async () => {
      await render(SharingPage);

      const handover = page.getByTestId("sharing-handover");
      await expect.element(handover.getByRole("heading", { name: "Hand it over" })).toBeVisible();
      await expect
        .element(handover.getByText("They can do everything you can do, including remove you."))
        .toBeVisible();
      await expect.element(handover.getByRole("radio", { name: /Owner/ })).toBeChecked();
      expect(handover.getByRole("radio").elements()).toHaveLength(1);
      expect(handover.getByText("Allow multiple uses").elements()).toHaveLength(0);
      expect(handover.getByText("Only last 24 hours").elements()).toHaveLength(0);
      expect(document.querySelector('[data-testid^="sharing-audience-"]')).toBeNull();
    });

    it("says that the roles load before it can make the owner invite", async () => {
      state.roles = undefined as never;
      await render(SharingPage);

      const handover = page.getByTestId("sharing-handover");
      await expect.element(handover.getByRole("status", { name: "Loading" })).toBeVisible();
      expect(handover.getByTestId("create-invite-card").elements()).toHaveLength(0);
    });

    it("says that the roles did not load, and makes the owner invite after a retry", async () => {
      failRoles();
      await render(SharingPage);

      const handover = page.getByTestId("sharing-handover");
      await expect.element(handover.getByText("Could not load the roles.")).toBeVisible();
      expect(handover.getByTestId("create-invite-card").elements()).toHaveLength(0);
      readsRolesOnRetry();
      await handover.getByRole("button", { name: "Try again" }).click();

      await expect.element(handover.getByRole("radio", { name: /Owner/ })).toBeChecked();
      expect(handover.getByText("Could not load the roles.").elements()).toHaveLength(0);
    });

    it("keeps the owner invite when a later read of the roles fails", async () => {
      state.rolesError = new Error("no answer");
      await render(SharingPage);

      const handover = page.getByTestId("sharing-handover");
      await expect.element(handover.getByTestId("create-invite-card")).toBeVisible();
      expect(handover.getByText("Could not load the roles.").elements()).toHaveLength(0);
    });

    it("creates the invite, shows the link, and waits for them to accept", async () => {
      commands.createInvite.mockResolvedValue({ inviteUrl: "https://example.test/invite/x" });
      await render(SharingPage);

      const handover = page.getByTestId("sharing-handover");
      await handover.getByRole("button", { name: "Create Link" }).click();

      await vi.waitFor(() =>
        expect(commands.createInvite).toHaveBeenCalledWith(
          expect.objectContaining({ roleIds: ["role-owner"], maxUses: 1, limitTo24Hours: false })
        )
      );
      await expect
        .element(handover.getByRole("textbox"))
        .toHaveValue("https://example.test/invite/x");
      await expect
        .element(page.getByTestId("sharing-handover-waiting"))
        .toMatchTextContent("Waiting for them to accept.");
      await vi.waitFor(() => expect(refreshHub).toHaveBeenCalled());
    });

    it("shows the person it was handed to the usual choices, not another owner invite", async () => {
      state.handover = { callerIsHelper: false };
      await render(SharingPage);

      await expect.element(card("family")).toBeVisible();
      for (const id of ["school", "temporary", "public", "just-me"])
        await expect.element(card(id)).toHaveAttribute("aria-pressed", "false");
      expect(page.getByTestId("sharing-handover").elements()).toHaveLength(0);
      expect(page.getByTestId("create-invite-card").elements()).toHaveLength(0);
    });
  });
});

describe("the plan of a setup guide link", () => {
  const hold = (
    accepted: boolean,
    ids: PlanProductId[] = ["member-account", "public-link", "clock"]
  ) => {
    writePlan({
      ids,
      acceptedBy: accepted ? "subject-1" : undefined,
    });
    Object.assign(pageState.data, { tenantSlug: "dev", user: { subjectId: "subject-1" } });
    guidePlan.restore();
  };
  afterEach(() => {
    writePlan(null);
    guidePlan.restore();
  });

  it("selects who the plan shares with, shares nothing, and leaves the choice to the person", async () => {
    hold(true);
    await render(SharingPage);

    await expect.element(card("family")).toHaveAttribute("aria-pressed", "true");
    await expect.element(card("public")).toHaveAttribute("aria-pressed", "true");
    await expect.element(card("school")).toHaveAttribute("aria-pressed", "false");
    await expect.element(card("temporary")).toHaveAttribute("aria-pressed", "false");
    await expect.element(flow("public")).toBeVisible();
    for (const send of [
      commands.createInvite,
      commands.createGuestLink,
      commands.rotateShareLink,
      commands.setState,
    ])
      expect(send).not.toHaveBeenCalled();

    await expect.element(card("family")).toMatchTextContent(/From your plan/);
    await expect.element(card("temporary")).not.toMatchTextContent(/From your plan/);

    await card("family").click();
    await card("public").click();
    await expect.element(card("family")).toHaveAttribute("aria-pressed", "false");
    await expect.element(card("public")).toHaveAttribute("aria-pressed", "false");
  });

  it.each([
    ["a school alone", "#plan=school-account", ["school"]],
    ["a family and a school", "#plan=member-account.school-account", ["family", "school"]],
    ["a member account, as each older link has it", "#plan=member-account", ["family"]],
  ])("selects the card of each person: %s", async (_, link, cards) => {
    hold(true, readPlanFragment(link)!);
    await render(SharingPage);

    for (const id of ["family", "school", "temporary", "public"]) {
      const planned = cards.includes(id);
      await expect.element(card(id)).toHaveAttribute("aria-pressed", `${planned}`);
      expect(card(id).element().textContent?.includes("From your plan"), id).toBe(planned);
    }
  });

  it("selects nothing before the owner says yes", async () => {
    hold(false);
    await render(SharingPage);

    await expect.element(card("family")).toHaveAttribute("aria-pressed", "false");
    await expect.element(card("public")).toHaveAttribute("aria-pressed", "false");
    expect(page.getByText("From your plan").elements()).toHaveLength(0);
  });
});
