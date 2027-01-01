import { CONNECTOR_SOURCES, UPLOADER_SOURCES } from "@nocturne/api-client/data-sources";
import { PLAN_PRODUCT_IDS } from "@nocturne/app/constants/setup-plan";
import { KNOWN_OAUTH_CLIENTS } from "@nocturne/api-client/known-oauth-clients";
import * as catalog from "osaid-compatibility-matrix";
import { describe, expect, it } from "vitest";
import { CONNECTORS } from "#lib/data/connectors.js";
import { DOCS_NAV_SECTIONS } from "#lib/data/docs-nav.js";
import { matrix } from "./matrix.js";
import {
  AUTOMATION_ACCOUNT,
  CLIENT_PRODUCTS,
  PRODUCTS,
  PUMP_ACCOUNT,
  SENSOR_ACCOUNT,
  SYSTEM_PRODUCTS,
  UNLISTED_SYSTEMS,
  onlyPhone,
  product,
} from "./products.js";

const ids = PRODUCTS.map(({ id }) => id as string);
const byRole = (...roles: string[]) =>
  PRODUCTS.filter(({ role }) => roles.includes(role)).map(({ id }) => id as string);

describe("the ids", () => {
  it("are unique", () => {
    expect(new Set(ids).size).toBe(ids.length);
  });

  it("are the ids that a plan link can bring into the app", () => {
    expect([...ids].sort()).toEqual([...PLAN_PRODUCT_IDS].sort());
  });

  it("hold every connector and uploader app of Nocturne, and nothing else that brings data", () => {
    const nocturne = [...CONNECTOR_SOURCES, ...UPLOADER_SOURCES].map(({ id }) => id as string);
    expect(ids).toEqual(expect.arrayContaining(nocturne));
    expect(byRole("account", "app", "extra").filter((id) => !nocturne.includes(id))).toEqual([]);
  });

  it("hold a product for each app that Nocturne knows", () => {
    expect(Object.keys(CLIENT_PRODUCTS).sort()).toEqual(
      KNOWN_OAUTH_CLIENTS.map(({ softwareId }) => softwareId).sort()
    );
    expect(ids).toEqual(expect.arrayContaining(Object.values(CLIENT_PRODUCTS)));
  });

  it("cover every system, sensor, pump and automation of the matrix", () => {
    const { pumps, sensors } = matrix;
    expect(Object.keys(PUMP_ACCOUNT).sort()).toEqual(pumps.map(({ id }) => id).sort());
    expect(Object.keys(SENSOR_ACCOUNT).sort()).toEqual(sensors.map(({ id }) => id).sort());
    const automations = catalog.pumps.flatMap(({ id }) => matrix.ownAutomationsOf(id));
    expect(Object.keys(AUTOMATION_ACCOUNT).sort()).toEqual([...new Set(automations)].sort());
  });

  it("name each AID uploader as a system of the matrix or as one it does not list", () => {
    const aid = UPLOADER_SOURCES.filter(({ category }) => category === "AidSystem");
    expect([...Object.values(SYSTEM_PRODUCTS), ...Object.keys(UNLISTED_SYSTEMS)].sort()).toEqual(
      aid.map(({ id }) => id).sort()
    );
  });
});

it("has the phone of each app that is only for one kind", () => {
  expect(onlyPhone("loopfollow")).toBe("iphone");
  expect(onlyPhone("nightwatch")).toBe("android");
  expect(onlyPhone("rockit")).toBeUndefined();
});

describe("the website's list of connectors", () => {
  const words = ({ name, searchTerms }: (typeof PRODUCTS)[number]) => [name, ...searchTerms];
  const found = (term: string) =>
    PRODUCTS.filter((p) => words(p).some((w) => w.toLowerCase() === term.toLowerCase()));

  // Omnipod and Medtrum are devices, which the guide takes from the matrix.
  const listed = CONNECTORS.filter(({ name }) => !["Omnipod", "Medtrum"].includes(name));

  it.each(listed.filter((c) => !c.comingSoon).map(({ name }) => name))(
    "has %s here, with a way to use it",
    (name) => {
      const aliases = CONNECTORS.find((c) => c.name === name)?.aliases ?? [];
      const matches = [name, ...aliases].flatMap(found);
      expect(matches.length).toBeGreaterThan(0);
      expect(matches.some(({ support }) => support !== "not-yet")).toBe(true);
    }
  );

  it.each(
    // Webhooks and their guide exist, and the website has not caught up.
    listed.filter((c) => c.comingSoon && c.name !== "n8n").map(({ name }) => name)
  )("does not promise %s, which is coming soon", (name) => {
    const aliases = CONNECTORS.find((c) => c.name === name)?.aliases ?? [];
    const supports = [name, ...aliases].flatMap(found).map(({ support }) => support);
    expect([...new Set(supports)]).toEqual(["not-yet"]);
  });
});

describe("each product", () => {
  const pages = DOCS_NAV_SECTIONS.flatMap(({ items }) => items.map(({ href }) => href as string));

  it.each(PRODUCTS.map((p) => [p.id, p] as const))("%s is complete", (_id, p) => {
    expect(p.name).not.toBe("");
    expect(p.lastChecked).toMatch(/^20\d\d-[01]\d-[0-3]\d$/);
    expect(p.steps.length > 0).toBe(p.support !== "not-yet");
    // A limit is said when there is one, and only then.
    expect(p.limits.length > 0).toBe(p.support === "limited" || p.support === "ending");
    expect(p.leadsTo !== undefined).toBe(p.support === "ending");
    expect(p.needs.includes("server-turned-on")).toBe(p.ownerSetsUp === true);
    if (p.late && p.role === "account" && p.support !== "ending") {
      expect(p.limits).toContain("late-data");
    }
    for (const link of p.links)
      expect(link.startsWith("https://") || pages.includes(link)).toBe(true);
  });

  it("carries what its connector reads", () => {
    expect(product("dexcom").carries).toEqual(["glucose"]);
    expect(product("carelink").carries).toEqual(["glucose", "insulin", "carbs"]);
    expect(product("loop").carries).toEqual(["glucose", "insulin", "carbs"]);
    expect(product("juggluco").carries).toEqual(["glucose"]);
    expect(product("googlehealth").carries).toEqual([]);
    expect(product("homeassistant").carries).toEqual([]);
    expect(product("prelude").carries).toEqual([]);
  });

  it("needs the account that its connector signs in to", () => {
    const needs = PRODUCTS.filter(({ role }) => role === "account").map((p) => [p.id, p.needs]);
    expect(Object.fromEntries(needs)).toEqual({
      dexcom: ["dexcom-share"],
      librelinkup: ["librelinkup-follower"],
      eversense: ["eversense-follower"],
      carelink: ["carelink-account"],
      tandem: ["tandem-account"],
      twiist: ["twiist-follower"],
      glooko: ["glooko-account"],
      mylife: [],
      tidepool: ["tidepool-account"],
      gluroo: ["gluroo-secret"],
      nightscout: ["nightscout-secret"],
      nocturneremote: ["other-nocturne-token"],
    });
  });

  it("is claimed for a pump, a sensor or an automation only where the docs name it", () => {
    const without = (accounts: Record<string, string | null>) =>
      Object.keys(accounts).filter((id) => accounts[id] === null);
    expect(without(SENSOR_ACCOUNT)).toEqual(["dexcom-one-plus"]);
    expect(without(AUTOMATION_ACCOUNT)).toEqual(["TouchCare"]);
    const claimed = Object.entries(PUMP_ACCOUNT).filter(([, account]) => account !== null);
    expect(Object.fromEntries(claimed)).toEqual({
      "omnipod-dash": "glooko",
      "omnipod-5": "glooko",
      "tslim-x2": "tandem",
      "tandem-mobi": "tandem",
      "minimed-780g": "carelink",
      twiist: "twiist",
    });
  });

  it("is late when its connector fetches in batches", () => {
    const late = PRODUCTS.filter((p) => p.role === "account" && p.late).map(({ id }) => id);
    expect(late.sort()).toEqual(["glooko", "mylife", "tandem", "tidepool"]);
  });
});
