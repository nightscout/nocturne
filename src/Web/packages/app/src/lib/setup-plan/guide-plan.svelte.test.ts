import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { clearIfSignedOut, SIGNED_OUT_COOKIE } from "#lib/stores/member-storage.js";
import { guidePlan, watchPlanLinks } from "./guide-plan.svelte.js";
import { readPlan, takePlanFromAddress, writePlan } from "./plan-storage.js";

const KEY = "nocturne.setup.plan";
const startAddress = location.pathname + location.search;

/** Puts a link in the address without the event that a person's own navigation has. */
const open = (address: string) => history.replaceState({ kept: true }, "", address);

beforeEach(() => {
  writePlan(null);
  guidePlan.restore();
});

afterEach(() => {
  vi.restoreAllMocks();
  writePlan(null);
  open(startAddress);
});

describe("a plan in the address", () => {
  it("goes to this tab, and leaves the rest of the address and its history entry", () => {
    open("/setup?step=path#plan=dexcom.unknown.discord");
    const entries = history.length;

    expect(takePlanFromAddress()).toBe(true);

    expect(location.pathname + location.search + location.hash).toBe("/setup?step=path");
    expect(location.href).not.toContain("#");
    expect(history.length).toBe(entries);
    expect(history.state).toEqual({ kept: true });
    expect(readPlan()).toEqual({ ids: ["dexcom", "discord"], accepted: false });
    expect(localStorage.getItem(KEY)).toBeNull();
    expect(document.cookie).not.toContain("dexcom");
  });

  it("is taken on the sign-in page too, where the browser carries it", () => {
    open("/auth/login?returnUrl=%2Fsetup#plan=loop");

    takePlanFromAddress();

    expect(location.pathname + location.search + location.hash).toBe(
      "/auth/login?returnUrl=%2Fsetup"
    );
    expect(readPlan()?.ids).toEqual(["loop"]);
  });

  it("leaves another fragment alone", () => {
    open("/settings#units");

    expect(takePlanFromAddress()).toBe(false);
    expect(location.hash).toBe("#units");
    expect(readPlan()).toBeNull();
  });

  it("with no known id is removed, and does not replace the plan of this tab", () => {
    writePlan({ ids: ["loop"], accepted: true });
    open("/setup#plan=nothing-we-know");

    takePlanFromAddress();

    expect(location.hash).toBe("");
    expect(readPlan()).toEqual({ ids: ["loop"], accepted: true });
  });

  it("asks again when a new link replaces a plan in use", () => {
    writePlan({ ids: ["loop"], accepted: true });
    open("/setup#plan=trio");

    takePlanFromAddress();

    expect(readPlan()).toEqual({ ids: ["trio"], accepted: false });
  });

  it("opened later in the same tab is gone before the router reads the address", async () => {
    watchPlanLinks();
    const seenByTheRouter: string[] = [];
    const router = () => seenByTheRouter.push(location.hash);
    window.addEventListener("popstate", router);

    location.hash = "plan=dexcom";

    await vi.waitFor(() => expect(guidePlan.asked).toEqual(["dexcom"]));
    expect(location.hash).toBe("");
    expect(seenByTheRouter).toEqual([""]);
    window.removeEventListener("popstate", router);
  });
});

describe("a plan in the tab", () => {
  it.each([
    ["not JSON", "{"],
    ["not a plan", "[1]"],
    ["ids that are no list", '{"ids":"dexcom","accepted":true}'],
    ["no known id", '{"ids":["<b>x</b>",3,null],"accepted":true}'],
  ])("is no plan when the storage holds %s", (_what, stored) => {
    sessionStorage.setItem(KEY, stored);
    expect(readPlan()).toBeNull();
  });

  it("holds until the page goes when the browser stores nothing", () => {
    for (const method of ["getItem", "setItem", "removeItem"] as const)
      vi.spyOn(Storage.prototype, method).mockImplementation(() => {
        throw new DOMException("blocked", "SecurityError");
      });
    open("/setup#plan=dexcom");

    takePlanFromAddress();
    guidePlan.restore();

    expect(guidePlan.asked).toEqual(["dexcom"]);
    guidePlan.accept();
    expect([...guidePlan.accepted]).toEqual(["dexcom"]);
    guidePlan.discard();
    expect(readPlan()).toBeNull();
  });

  it("outlives a sign-out only while nobody said yes to it", () => {
    writePlan({ ids: ["dexcom"], accepted: false });
    document.cookie = `${SIGNED_OUT_COOKIE}=1; path=/`;
    clearIfSignedOut();
    expect(readPlan()?.ids).toEqual(["dexcom"]);

    writePlan({ ids: ["dexcom"], accepted: true });
    clearIfSignedOut();
    expect(readPlan()?.ids).toEqual(["dexcom"]);

    document.cookie = `${SIGNED_OUT_COOKIE}=1; path=/`;
    clearIfSignedOut();
    expect(readPlan()).toBeNull();
  });
});
