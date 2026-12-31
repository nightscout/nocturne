import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { deferredQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { page as appPage } from "#lib/test-stubs/app-state.js";

const hub = vi.hoisted(() => ({
  status: undefined as unknown,
  asked: 0,
  dismiss: vi.fn(),
  query: undefined as unknown,
}));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => {
    hub.asked += 1;
    return hub.query ?? remoteQuery(() => hub.status);
  },
  dismissSetupStrip: hub.dismiss,
}));

import { AlertsProblemCause, SetupHubItemKey, SetupHubItemState } from "#lib/api/index.js";
import SetupStrip from "./SetupStrip.svelte";

const strip = () => page.getByTestId("setup-strip");

function status(showStrip: boolean, revision = "r3") {
  return { items: [], resolvedCount: 3, openCount: 3, totalCount: 6, revision, showStrip };
}

beforeEach(() => {
  appPage.data.effectivePermissions = ["*"];
  hub.status = status(true);
  hub.asked = 0;
  hub.query = undefined;
  hub.dismiss.mockReset().mockResolvedValue(status(false));
});

describe("SetupStrip", () => {
  it("offers the hub with how far setup has got", async () => {
    await render(SetupStrip);

    await expect.element(strip()).toMatchTextContent(/3 of 6 set up/);
    await expect
      .element(strip().getByRole("link", { name: "Continue" }))
      .toHaveAttribute("href", "/setup");
  });

  it("stays away when the server says not to offer it", async () => {
    hub.status = status(false);
    await render(SetupStrip);

    await expect.poll(() => hub.asked).toBe(1);
    await expect.element(strip()).not.toBeInTheDocument();
  });

  it("hides at once on dismissal and tells the server the revision it showed", async () => {
    await render(SetupStrip);

    await strip().getByRole("button", { name: "Dismiss setup reminder" }).click();

    await expect.element(strip()).not.toBeInTheDocument();
    expect(hub.dismiss).toHaveBeenCalledWith({ revision: "r3" });
  });

  it("comes back when the hub has moved on from the dismissed revision", async () => {
    const view = await render(SetupStrip);
    await strip().getByRole("button", { name: "Dismiss setup reminder" }).click();
    await expect.element(strip()).not.toBeInTheDocument();

    hub.status = status(true, "r4");
    view.unmount();
    await render(SetupStrip);

    await expect.element(strip()).toBeVisible();
  });

  it("never asks for the hub of a member who is not an owner", async () => {
    appPage.data.effectivePermissions = ["glucose.read"];
    await render(SetupStrip);

    await expect.element(strip()).not.toBeInTheDocument();
    expect(hub.asked).toBe(0);
  });

  it("says that alerts are not sent and why, and cannot be dismissed then", async () => {
    hub.status = {
      ...status(true),
      items: [
        {
          key: SetupHubItemKey.Alerts,
          state: SetupHubItemState.Open,
          alertsProblem: {
            cause: AlertsProblemCause.Stopped,
            notSent: true,
            ruleName: "Night low",
          },
        },
      ],
    };
    await render(SetupStrip);

    await expect.element(strip()).toMatchTextContent(/Some alerts are not sent/);
    await expect.element(strip()).toMatchTextContent(/Night low: The channel stopped\./);
    await expect
      .element(strip().getByRole("link", { name: "Check your alerts" }))
      .toHaveAttribute("href", "/setup/alerts");
    expect(page.getByRole("button", { name: "Dismiss setup reminder" }).elements()).toHaveLength(0);
  });

  it("leads to the page of an alert that setup does not show", async () => {
    hub.status = {
      ...status(true),
      items: [
        {
          key: SetupHubItemKey.Alerts,
          state: SetupHubItemState.Open,
          alertsProblem: { cause: AlertsProblemCause.Stopped, notSent: true, ownRuleId: "rule-9" },
        },
      ],
    };
    await render(SetupStrip);

    await expect
      .element(strip().getByRole("link", { name: "Check your alerts" }))
      .toHaveAttribute("href", "/alerts/rule-9");
  });

  it("offers the hub as usual when a test is all that is missing", async () => {
    hub.status = {
      ...status(true),
      items: [
        {
          key: SetupHubItemKey.Alerts,
          state: SetupHubItemState.Open,
          alertsProblem: { cause: AlertsProblemCause.NotTested, notSent: false },
        },
      ],
    };
    await render(SetupStrip);

    await expect.element(strip()).toMatchTextContent(/3 of 6 set up/);
    await expect.element(strip()).not.toMatchTextContent(/not sent/);
  });

  const notSent = {
    key: SetupHubItemKey.Alerts,
    state: SetupHubItemState.Open,
    alertsProblem: { cause: AlertsProblemCause.Stopped, notSent: true, ruleName: "Night low" },
  };

  describe("in two places", () => {
    it.each([
      [[notSent], "alerts", true],
      [[notSent], "rest", false],
      [[], "alerts", false],
      [[], "rest", true],
    ] as const)("%# has each thing in one of them", async (items, part, there) => {
      hub.status = { ...status(true), items };
      await render(SetupStrip, { part });
      await expect.poll(() => strip().elements().length).toBe(there ? 1 : 0);
    });
  });

  it("does not say from an older answer that alerts are not sent", async () => {
    hub.status = { ...status(true), items: [notSent] };
    const held = remoteQuery(() => hub.status);
    let answer = () => {};
    vi.spyOn(held, "refresh").mockReturnValue(new Promise((resolve) => (answer = resolve)));
    hub.query = held;
    await render(SetupStrip, { part: "alerts" });
    await expect.poll(() => strip().elements().length).toBe(0);
    answer();
    await expect.element(strip()).toBeVisible();
  });

  it("has the notice in one place when the hub is asked for the first time", async () => {
    const first = deferredQuery();
    hub.query = first.query;
    await render(SetupStrip, { part: "rest" });
    first.settle({ ...status(true), items: [notSent] });
    await first.query;
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(strip().elements()).toHaveLength(0);
  });

  it("asks again when another part of the page holds an older answer", async () => {
    const held = remoteQuery(() => status(true));
    const refresh = vi.spyOn(held, "refresh");
    hub.query = held;

    await render(SetupStrip);

    await expect.element(strip()).toBeVisible();
    expect(refresh).toHaveBeenCalledOnce();
  });
});
