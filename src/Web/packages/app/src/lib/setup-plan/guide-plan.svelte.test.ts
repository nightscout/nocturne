import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import { guidePlan, watchPlanLinks } from "./guide-plan.svelte.js";
import { readPlan, takePlanFromAddress, writePlan } from "./plan-storage.js";

const KEY = "nocturne.setup.plan";
const startAddress = location.pathname + location.search;

/** Puts a link in the address without the event that a person's own navigation has. */
const open = (address: string) => history.replaceState({ kept: true }, "", address);

const ME = "subject-1";
const signIn = (subjectId?: string) => {
  page.data = subjectId ? { tenantSlug: "dev", user: { subjectId } } : {};
};

beforeEach(() => {
  signIn("subject-1");
  writePlan(null);
  guidePlan.restore();
});

afterEach(() => {
  vi.restoreAllMocks();
  signIn();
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
    expect(readPlan()).toEqual({ ids: ["dexcom", "discord"] });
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
    writePlan({ ids: ["loop"], acceptedBy: ME });
    open("/setup#plan=nothing-we-know");

    takePlanFromAddress();

    expect(location.hash).toBe("");
    expect(readPlan()).toEqual({ ids: ["loop"], acceptedBy: ME });
  });

  it("asks again when a new link replaces a plan in use", () => {
    writePlan({ ids: ["loop"], acceptedBy: ME });
    open("/setup#plan=trio");

    takePlanFromAddress();

    expect(readPlan()).toEqual({ ids: ["trio"] });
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
    ["ids that are no list", '{"ids":"dexcom","acceptedBy":"subject-1"}'],
    ["no known id", '{"ids":["<b>x</b>",3,null],"acceptedBy":"subject-1"}'],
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

  it("is not used for another owner who signs in on the same tab, and goes", () => {
    writePlan({ ids: ["dexcom"], acceptedBy: ME });
    signIn("subject-2");

    guidePlan.restore();

    expect(guidePlan.accepted.size).toBe(0);
    expect(guidePlan.asked).toBeNull();
    expect(readPlan()).toBeNull();
  });

  it("waits, unused and unasked, while its owner is signed out", () => {
    writePlan({ ids: ["dexcom"], acceptedBy: ME });
    signIn();
    guidePlan.restore();
    expect(guidePlan.accepted.size).toBe(0);
    expect(guidePlan.asked).toBeNull();

    signIn("subject-1");
    guidePlan.restore();
    expect([...guidePlan.accepted]).toEqual(["dexcom"]);
  });

  it("stays in use on a site whose address names no tenant", () => {
    page.data = { tenantSlug: null, user: { subjectId: "subject-1" } };
    writePlan({ ids: ["dexcom"] });
    guidePlan.restore();
    guidePlan.accept();
    guidePlan.restore();
    expect([...guidePlan.accepted]).toEqual(["dexcom"]);

    page.data = { tenantSlug: null, user: { subjectId: "subject-2" } };
    guidePlan.restore();
    expect(guidePlan.accepted.size).toBe(0);
    expect(readPlan()).toBeNull();
  });

  describe("with the yes of an account that the page does not know yet", () => {
    beforeEach(() => {
      signIn();
      writePlan({ ids: ["dexcom"] });
      guidePlan.restore();
      guidePlan.accept();
    });

    it("is in use, and goes to that account when the page knows it", () => {
      expect([...guidePlan.accepted]).toEqual(["dexcom"]);
      expect(guidePlan.asked).toBeNull();

      signIn("subject-1");
      guidePlan.restore();

      expect([...guidePlan.accepted]).toEqual(["dexcom"]);
      expect(readPlan()?.acceptedBy).toBe(ME);
    });

    it("is asked about again after a load, when nobody can tell whose yes it was", () => {
      const stored = sessionStorage.getItem(KEY)!;
      guidePlan.discard();
      sessionStorage.setItem(KEY, stored);
      signIn("subject-2");

      guidePlan.restore();

      expect(guidePlan.accepted.size).toBe(0);
      expect(guidePlan.asked).toEqual(["dexcom"]);
    });

    it("does not give the yes to a new link", () => {
      open("/setup#plan=trio");
      takePlanFromAddress();
      signIn("subject-1");

      guidePlan.restore();

      expect(guidePlan.asked).toEqual(["trio"]);
    });
  });
});
