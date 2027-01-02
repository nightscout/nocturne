import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { TOKEN_APPS, type TokenApp, type TokenAppId } from "@nocturne/app/constants/token-apps";
import { levelsOf, rowState } from "@nocturne/app/components/rbac/permission-categories.svelte.ts";
import { scopeCategories } from "@nocturne/app/constants/scope-labels.svelte";
import manifest from "@nocturne/screenshots/manifest.json";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { close, show, text as screenText } from "#lib/test-stubs/guide-screen.js";
import { permissionRows } from "../known-client-rows.js";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import { PRODUCTS, product } from "./products.js";
import StepScreen from "./StepScreen.svelte";
import { stepText } from "./steps.svelte.js";
import type { StepText } from "./types.js";

const release = vi.hoisted(() => ({ RELEASE_KNOWS_GUIDE: false }));
vi.mock("#lib/data/nocturne-release.js", () => release);

const ids = Object.keys(TOKEN_APPS) as TokenAppId[];
const TOKEN_STEPS = ["create-read-token", "create-app-token"] as const;

/** The steps of the guide that make a token for an app of the list. */
const steps = () =>
  PRODUCTS.flatMap(({ id, steps: kinds }) =>
    TOKEN_STEPS.filter((kind) => (kinds as readonly string[]).includes(kind)).flatMap((kind) => {
      const app = ids.find((known) => known === id);
      const step = { id: "x", kind, product: id };
      return app ? [{ id: app, kind, text: stepText(step, "followers", SELF) }] : [];
    })
  );
const SELF = { asker: { self: true, name: "" } };
/** An app of the matrix, which the list does not have. */
const unlisted = () => stepText({ id: "x", kind: "create-read-token" }, "followers", SELF);
const rowsOf = (id: TokenAppId) =>
  permissionRows(TOKEN_APPS[id].scopes).map(({ permission, level }) => ({ permission, level }));

const LEVEL = "([A-Z][a-z]+(?: & write| access)?)";
const pairs = (text: string, pattern: RegExp) =>
  [...text.matchAll(pattern)].map(([, permission, level]) => ({ permission, level }));
/** The rows that a text says are set. */
const states = (text: string) => pairs(text, new RegExp(`([A-Z][\\w &]*) is set to ${LEVEL}`, "g"));
const said = ({ body, access }: StepText) =>
  [...body, access?.lead, ...(access?.then ?? [])].join(" ");
const listed = ({ access }: StepText) =>
  access?.rows.map(({ permission, level }) => ({ permission, level }));

it("is a step for each app of the list, and each read step is for an app of the list", () => {
  expect(steps().map(({ id }) => id)).toEqual(expect.arrayContaining([...ids]));
  for (const { id, steps: kinds } of PRODUCTS) {
    // The other site makes its token, so it has no box here.
    if (id === "nocturneremote") continue;
    if ((kinds as readonly string[]).includes("create-read-token")) expect(ids).toContain(id);
  }
});

describe.each([true, false])("when it is %s that the newest release knows the link", (knows) => {
  beforeEach(() => {
    release.RELEASE_KNOWS_GUIDE = knows;
    guide.clear();
  });
  afterEach(close);

  it("names the label and the access of the list, and shows them in the picture", () => {
    for (const { id, text } of steps()) {
      const { label } = TOKEN_APPS[id];
      const rows = rowsOf(id);
      expect(rows.length, id).toBe(TOKEN_APPS[id].scopes.length);
      expect(product(id).name).toBe(label);

      expect(text.picture, id).toMatchObject({ kind: "screenshot", id: `api-token-${id}` });
      const { alt } = manifest[`api-token-${id}`];
      expect(alt, id).toContain(`The label is ${label}.`);
      expect(states(alt), id).toEqual(rows);

      expect(listed(text), id).toEqual(rows);
      expect(said(text), id).toContain(
        knows ? `The label is ${label}.` : `Enter ${label} as the label`
      );
      expect(text.access?.lead, id).toBe(
        knows ? "The permissions are:" : "Then set the permissions:"
      );
      expect(text.access?.then.at(-1), id).toContain("one time");
    }
  });

  it("says by hand that the other rows open only after All health data is at No access", () => {
    const first =
      "Set All health data to No access. The other rows of health data open after that. Until then, they are locked.";
    for (const text of [...steps().map((step) => step.text), unlisted()]) {
      expect(text.body.join(" ").includes(first)).toBe(!knows);
    }
  });

  it("shows the permissions as a list on the screen, and names it on paper", () => {
    guide.answer("start", ["nightscout"]);
    guide.answer("glucose", ["dexcom-g7"]);
    guide.answer("places", ["phone", "home"]);
    guide.answer("displays", ["sugarmate", "loopfollow"]);
    guide.reachMap();
    const made = guide.plan.chapters
      .flatMap((chapter) => chapter.steps)
      .filter(({ kind }) => kind === "create-read-token");
    expect(made.map((step) => step.product).sort()).toEqual(["loopfollow", "sugarmate"]);
    for (const step of made) {
      show(StepScreen, { place: guide.find(step.id)!, stuck: false });
      const list = document.querySelector("[aria-labelledby=step-access]")!;
      const rows = rowsOf(step.product as TokenAppId);
      expect([...list.querySelectorAll("li")].map((row) => row.textContent)).toEqual(
        rows.map(({ permission, level }) => `${permission}: ${level}`)
      );
    }
    show(OnePage, {});
    expect(screenText()).toContain(
      "Permissions of the token: Blood glucose (Read), Treatments (Read), Device status (Read), and Therapy settings (Read). No other permission."
    );
    expect(screenText()).toContain(
      "Permissions of the token: Blood glucose (Read). No other permission."
    );
  });

  it("opens the page with the id of the app in both cases, and names the button for what it does", () => {
    for (const { id, text } of steps()) {
      expect(text.action, id).toEqual({
        label: knows ? "Create the token in Nocturne" : "Open Connectors & apps",
        path: `/settings/connectors?create-token=${id}`,
      });
    }
    expect(unlisted().action).toMatchObject({ path: "/settings/connectors?create-token=other" });
    expect(ids).not.toContain("other");
  });

  it("says the way to the box only when the button does not open it", () => {
    const way =
      "select “Add a connection”, and then “An app on your phone or computer”. Below “Set up manually”, select “Create API token”.";
    for (const text of [...steps().map((step) => step.text), unlisted()]) {
      expect(said(text).includes(way)).toBe(!knows);
      expect(said(text).includes("The button opens “Create API token”")).toBe(knows);
      // Nobody can update to a release that does not exist.
      expect(JSON.stringify(text.fixes).includes("Update it")).toBe(knows);
      // A session from a sign-in link has a sign-in there in place of the row.
      expect(JSON.stringify(text.fixes).includes("Select “Sign in”")).toBe(!knows);
    }
  });

  it("says of LoopFollow where the token goes, in its first setup and later", () => {
    const enter = (id: TokenAppId) =>
      stepText({ id: "x", kind: "enter-site-in-app", product: id }, "followers", SELF);
    const text = enter("loopfollow");
    expect(said(text)).toContain("open Menu, then Settings, and select Nightscout");
    expect(said(text)).toContain("the token as Access Token");
    expect(said(text)).toContain("as Site URL, and select Continue");
    expect(said(text)).toContain("select “I have a token”, and enter the token");
    expect(said(text)).toContain("also when the token is missing");
    expect(said(text)).toContain("open Home, and make sure that it shows a glucose number");
    expect(text.fixes.slice(0, 2).map(({ problem }) => problem)).toEqual([
      "LoopFollow still says that the site needs a token",
      "LoopFollow shows no glucose",
    ]);
    expect(said(enter("sugarmate"))).not.toContain("also when the token");
    expect(JSON.stringify(text)).not.toMatch(/revoke|one time|Create one for me/);
  });

  it("gives read access only", () => {
    for (const { id, kind, text } of steps()) {
      const { scopes }: TokenApp = TOKEN_APPS[id];
      expect(
        scopes.every((scope) => scope.endsWith(".read")),
        id
      ).toBe(true);
      expect(kind, id).toBe("create-read-token");
      expect(text.title, id).toContain("only read");
    }
  });

  it("asks for the smallest access for an app that the list does not have", () => {
    const text = unlisted();
    expect(text.picture).toBeUndefined();
    expect(listed(text)).toEqual([{ permission: "Blood glucose", level: "Read" }]);
    expect(said(text)).toContain("could not confirm");
  });
});

it("is right that All health data locks each other row that a token needs, until No access", () => {
  const health = scopeCategories().find(({ read }) => read === "health.read")!;
  for (const id of ids) {
    for (const { id: scope } of permissionRows(TOKEN_APPS[id].scopes)) {
      const levels = levelsOf(scopeCategories().find(({ read }) => read === scope)!);
      expect(rowState(levels, [health.readwrite!]).coveredInFull, scope).toBe(true);
      expect(rowState(levels, []).coveredInFull, scope).toBe(false);
    }
  }
});

it("gives LoopFollow the same access as the page about app keys", () => {
  const page = readFileSync(
    resolve(import.meta.dirname, "../../../../content/docs/connecting-apps/aid-app-keys.svx"),
    "utf8"
  );
  const part = page.split("\n## ").find((text) => text.startsWith("LoopFollow\n"))!;
  const named = [...part.matchAll(/^- \*\*(.+)\*\*$/gm)].map(([, row]) => row);
  expect(part).toContain("set these four to **Read**");
  expect(named).toEqual(rowsOf("loopfollow").map(({ permission }) => permission));
  expect(rowsOf("loopfollow").every(({ level }) => level === "Read")).toBe(true);
});
