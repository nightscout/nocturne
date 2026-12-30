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
  pairs(text, new RegExp(`(?:[Ss]et|, |and) ([A-Z][\\w &]*) to ${LEVEL}`, "g"));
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
        const first = rows.some(({ permission }) => permission === "All permissions")
          ? []
          : [{ permission: "All health data", level: "No access" }];
        expect(changes(said(text)), id).toEqual([...first, ...rows]);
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

  it("says where All permissions is only when the person must set it by hand", () => {
    for (const { id, text } of steps()) {
      expect(said(text).includes("at the end of the list"), id).toBe(!knows && id === "loopfollow");
    }
  });

  it("says of LoopFollow only what is true on a Nocturne site", () => {
    const token = said(steps().find(({ id }) => id === "loopfollow")!.text);
    expect(token).toContain("LoopFollow reads the data with this token.");
    expect(token).not.toMatch(/one time, to make|token of its own/);

    const enter = (id: TokenAppId) =>
      said(stepText({ id: "x", kind: "enter-site-in-app", product: id }, "followers", SELF));
    expect(enter("loopfollow")).toContain("Do not revoke this token while you use LoopFollow.");
    expect(enter("loopfollow")).not.toMatch(/can be revoked|you can revoke|Create one for me/);
    expect(enter("sugarmate")).not.toContain("revoke");
  });

  it("says that it only reads where it does, and what nobody could confirm", () => {
    for (const { id, kind, text } of steps()) {
      const { scopes, confirmed }: TokenApp = TOKEN_APPS[id];
      const readsOnly = scopes.every((scope) => scope.endsWith(".read"));
      expect(kind === "create-read-token", id).toBe(readsOnly);
      expect(text.title.includes("only read"), id).toBe(readsOnly);
      expect(said(text).includes("could not confirm"), id).toBe(!confirmed);
    }
  });

  it("asks for the smallest access for an app that the list does not have", () => {
    const text = unlisted();
    expect(text.picture).toBeUndefined();
    expect(changes(said(text)).at(-1)).toEqual({ permission: "Blood glucose", level: "Read" });
    expect(said(text)).toContain("could not confirm");
  });
});
