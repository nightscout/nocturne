import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import RelayCard from "./RelayCard.svelte";
import {
  RelayConnectionPhase,
  RelayEntitlementStanding,
  RelayEntitlementState,
  RelayProblem,
  type RelayStatus,
} from "#lib/api/index.js";

const toast = vi.hoisted(() => ({ error: vi.fn(), success: vi.fn(), warning: vi.fn() }));

vi.mock("svelte-sonner", () => ({ toast }));

const connected: RelayStatus = {
  relayUrl: "https://relay.nocturne.run",
  phase: RelayConnectionPhase.Connected,
  instanceId: "inst-7",
  entitlement: {
    standing: RelayEntitlementStanding.Current,
    state: RelayEntitlementState.Active,
    relayDelivers: true,
  },
  socket: {
    connected: true,
    heldHere: true,
    since: "2026-12-14T09:00:00Z",
    transports: [
      { name: "discord", ok: false, reason: "gateway_down" },
      { name: "telegram", ok: true },
    ],
  },
};

function props(status: RelayStatus | null) {
  return {
    status,
    onConnect: vi.fn().mockResolvedValue(undefined),
    onCancel: vi.fn().mockResolvedValue(undefined),
    onDisconnect: vi.fn().mockResolvedValue({ confirmed: true }),
  };
}

describe("RelayCard", () => {
  beforeEach(() => {
    toast.error.mockReset();
    toast.success.mockReset();
    toast.warning.mockReset();
    vi.spyOn(window, "confirm").mockReturnValue(true);
  });

  it("offers to connect a server that is not connected", async () => {
    const p = props({
      relayUrl: "https://relay.nocturne.run",
      phase: RelayConnectionPhase.NotConnected,
    });
    render(RelayCard, p);

    await page.getByRole("button", { name: "Connect", exact: true }).click();

    expect(p.onConnect).toHaveBeenCalledOnce();
  });

  it("shows the code to enter and the page to enter it on while it waits", async () => {
    render(
      RelayCard,
      props({
        phase: RelayConnectionPhase.Pending,
        pending: {
          userCode: "WDJB-MJHT",
          verificationUri: "https://relay.nocturne.run/device",
          verificationUriComplete: "https://relay.nocturne.run/device?user_code=WDJB-MJHT",
          expiresAt: "2026-12-14T09:15:00Z",
        },
      })
    );

    await expect.element(page.getByText("WDJB-MJHT")).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "https://relay.nocturne.run/device" }))
      .toHaveAttribute("href", "https://relay.nocturne.run/device?user_code=WDJB-MJHT");
    await expect.element(page.getByRole("button", { name: "Cancel" })).toBeVisible();
  });

  it("shows the plan and what the relay reports of each service", async () => {
    render(RelayCard, props(connected));

    await expect.element(page.getByTestId("relay-plan")).toHaveTextContent("Paid");
    await expect.element(page.getByText("(gateway_down)")).toBeVisible();
    await expect.element(page.getByText("telegram")).toBeVisible();
  });

  it("warns when the server has no current plan token", async () => {
    render(
      RelayCard,
      props({
        ...connected,
        entitlement: { ...connected.entitlement, standing: RelayEntitlementStanding.Expired },
      })
    );

    await expect
      .element(page.getByText(/could not get a current plan token from the relay/))
      .toBeVisible();
  });

  it("asks to connect again when the relay refused the key", async () => {
    render(
      RelayCard,
      props({
        ...connected,
        phase: RelayConnectionPhase.KeyRefused,
        problem: RelayProblem.KeyRefused,
      })
    );

    await expect.element(page.getByText(/does not accept the key of this server/)).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Connect again" })).toBeVisible();
  });

  it("says when the relay did not confirm a disconnect", async () => {
    const p = props(connected);
    p.onDisconnect.mockResolvedValue({ confirmed: false });
    render(RelayCard, p);

    await page.getByRole("button", { name: "Disconnect" }).click();

    await expect.poll(() => toast.warning.mock.calls.length).toBe(1);
    expect(toast.warning.mock.calls[0]?.[0]).toBe("Disconnected on this server only");
  });

  it("offers both ways out when this server cannot read its relay key", async () => {
    const p = props({
      relayUrl: "https://relay.nocturne.run",
      phase: RelayConnectionPhase.NotConnected,
      instanceId: "inst-7",
      problem: RelayProblem.KeyUnreadable,
      hasPublicOrigin: true,
    });
    render(RelayCard, p);

    await expect.element(page.getByText(/cannot read its relay key/)).toBeVisible();
    await expect
      .element(
        page.getByText(/Select Connect again: the server makes a new key for the same connection/)
      )
      .toBeVisible();
    await page.getByRole("button", { name: "Disconnect" }).click();
    await page.getByRole("button", { name: "Connect again" }).click();

    expect(p.onDisconnect).toHaveBeenCalledOnce();
    expect(p.onConnect).toHaveBeenCalledOnce();
  });

  it("does not offer to connect a server with no public address", async () => {
    render(RelayCard, props({ phase: RelayConnectionPhase.NotConnected, hasPublicOrigin: false }));

    await expect.element(page.getByTestId("relay-no-public-origin")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Connect", exact: true })).toBeDisabled();
  });

  it("does not show a failed connect again as a fault of the connection in use", async () => {
    render(RelayCard, props({ ...connected, problem: RelayProblem.AccessDenied }));

    await expect.element(page.getByTestId("relay-earlier-connect")).toBeVisible();
    await expect
      .element(page.getByText(/was refused in your Nocturne account/))
      .not.toBeInTheDocument();
  });

  it("names a missing public address when the server refuses to connect", async () => {
    const p = props({ phase: RelayConnectionPhase.NotConnected });
    p.onConnect.mockRejectedValue({ status: 409, body: { code: "relay_no_public_origin" } });
    render(RelayCard, p);

    await page.getByRole("button", { name: "Connect", exact: true }).click();

    await expect.poll(() => toast.error.mock.calls.length).toBe(1);
    expect(toast.error.mock.calls[0]?.[1]?.description).toMatch(/no public address/);
  });

  it("names a rate limit when the relay asks to wait", async () => {
    const p = props({ phase: RelayConnectionPhase.NotConnected });
    p.onConnect.mockRejectedValue({ status: 429, body: { code: "relay_rate_limited" } });
    render(RelayCard, p);

    await page.getByRole("button", { name: "Connect", exact: true }).click();

    await expect.poll(() => toast.error.mock.calls.length).toBe(1);
    expect(toast.error.mock.calls[0]?.[1]?.description).toMatch(/asked this server to wait/);
  });
});
