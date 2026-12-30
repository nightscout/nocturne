import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { TOKEN_APPS, type TokenApp, type TokenAppId } from "@nocturne/app/constants/token-apps";
import manifest from "@nocturne/screenshots/manifest.json";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { permissionRows } from "../known-client-rows.js";
import { PRODUCTS, product } from "./products.js";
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
/** The rows that a text tells the person to set. */
const changes = (text: string) =>
  pairs(text, new RegExp(`(?:[Ss]et |, and |, | and )([A-Z][\\w &]*) to ${LEVEL}`, "g"));
const said = ({ body }: StepText) => body.join(" ");

it("is a step for each app of the list, and each read step is for an app of the list", () => {
  expect(steps().map(({ id }) => id)).toEqual(expect.arrayContaining([...ids]));
  for (const { id, steps: kinds } of PRODUCTS) {
    if ((kinds as readonly string[]).includes("create-read-token")) expect(ids).toContain(id);
  }
});

describe.each([true, false])("when it is %s that the newest release knows the link", (knows) => {
  beforeEach(() => {
    release.RELEASE_KNOWS_GUIDE = knows;
  });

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

      if (knows) {
        expect(said(text), id).toContain(`The label is ${label},`);
        expect(states(said(text)), id).toEqual(rows);
      } else {
        expect(said(text), id).toContain(`Enter ${label} as the label`);
        // The box starts with write access to all health data when the person opens it by hand.
        const first = { permission: "All health data", level: "No access" };
        expect(changes(said(text)), id).toEqual([first, ...rows]);
      }
    }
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

  it("says of LoopFollow where the token goes, and to look at the glucose", () => {
    const enter = (id: TokenAppId) =>
      stepText({ id: "x", kind: "enter-site-in-app", product: id }, "followers", SELF);
    const text = enter("loopfollow");
    expect(said(text)).toContain("open Menu, then Settings, and select Nightscout");
    expect(said(text)).toContain("the token as Access Token");
    expect(said(text)).toContain("asks only for the address, and not for the token");
    expect(text.fixes[0]).toMatchObject({ problem: "LoopFollow shows no glucose" });
    expect(text.fixes[0].fix).toContain("Copy the token to Access Token again");
    expect(said(text)).toContain("also when the token is wrong or missing");
    expect(said(text)).toContain("open Home, and make sure that it shows a glucose number");
    expect(JSON.stringify(text)).not.toMatch(/revoke|one time|Create one for me|token is wrong"/);
    expect(said(enter("sugarmate"))).not.toContain("wrong or missing");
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
    expect(changes(said(text)).at(-1)).toEqual({ permission: "Blood glucose", level: "Read" });
    expect(said(text)).toContain("could not confirm");
  });
});

it("gives LoopFollow the same access as the page about app keys", () => {
  const page = readFileSync(
    resolve(import.meta.dirname, "../../../../content/docs/connecting-apps/aid-app-keys.svx"),
    "utf8"
  );
  const part = page.split("\n## ").find((text) => text.startsWith("LoopFollow\n"))!;
  const listed = [...part.matchAll(/^- \*\*(.+)\*\*$/gm)].map(([, row]) => row);
  expect(part).toContain("set these four to **Read**");
  expect(listed).toEqual(rowsOf("loopfollow").map(({ permission }) => permission));
  expect(rowsOf("loopfollow").every(({ level }) => level === "Read")).toBe(true);
});
