import { flushSync, hydrate, unmount, type Component } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import LateHydration from "./LateHydration.svelte";
import StandIn from "./LateHydrationStandIn.test-stub.svelte";
import { LATE_HYDRATION_SERVER_HTML } from "./late-hydration-server-html";

interface StandInProps {
  component: typeof StandIn;
  props: { text: string };
}

function standInProps(): StandInProps {
  const props: StandInProps = $state({ component: StandIn, props: { text: "drawn" } });
  return props;
}

const Late = LateHydration as unknown as Component<StandInProps>;

describe("LateHydration in the browser", () => {
  let target: HTMLElement;
  let props: StandInProps;
  let app: Record<string, unknown>;
  const warn = vi.spyOn(console, "warn");
  const text = () => target.querySelector("p")?.textContent;

  beforeEach(() => {
    warn.mockClear();
    target = document.createElement("div");
    target.innerHTML = LATE_HYDRATION_SERVER_HTML;
    document.body.append(target);
    props = standInProps();
  });
  afterEach(async () => {
    await unmount(app);
    target.remove();
  });

  it("keeps the server's nodes while the page hydrates, then puts the component there", async () => {
    const drawn = target.querySelector("p");
    app = hydrate(Late, { target, props, recover: false });
    flushSync();

    expect(target.querySelector("p")).toBe(drawn);
    expect(target.querySelectorAll("p")).toHaveLength(2);

    await vi.waitFor(() => expect(target.querySelector("p")).not.toBe(drawn));
    expect(text()).toBe("drawn");
    expect(target.querySelectorAll("p")).toHaveLength(2);
    expect(warn).not.toHaveBeenCalled();
  });

  it("puts the component there at once when its props change first", () => {
    app = hydrate(Late, { target, props, recover: false });
    flushSync();

    props.props = { text: "changed" };
    flushSync();

    expect(text()).toBe("changed");
  });
});
