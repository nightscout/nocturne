import { describe, expect, it } from "vitest";
import { CONNECTOR_SOURCES, UPLOADER_SOURCES } from "@nocturne/api-client/data-sources";
import { PLAN_IDS_WITHOUT_STEP, PLAN_PRODUCT_IDS, planHasStep } from "#lib/constants/setup-plan.js";
import { SET_UP_ELSEWHERE } from "#lib/components/connectors/set-up-elsewhere.js";
import { CHANNEL_META } from "#lib/components/alerts/channelMeta.js";
import { ChannelType } from "#lib/api/index.js";
import { planParts } from "./plan-marks.js";
import { PLAN_MEANING, planProductName } from "./plan-meaning.svelte.js";

describe("what a product of a plan stands for", () => {
  it("is said for each product, and for nothing else", () => {
    expect(Object.keys(PLAN_MEANING).sort()).toEqual([...PLAN_PRODUCT_IDS].sort());
  });

  it("is a data source for each connector and app that the list offers", () => {
    const offered = [...CONNECTOR_SOURCES, ...UPLOADER_SOURCES]
      .map(({ id }) => id as string)
      .filter((id) => !SET_UP_ELSEWHERE.has(id) && id !== "nightscout");
    const sources = PLAN_PRODUCT_IDS.filter((id) => PLAN_MEANING[id].kind === "source");

    expect([...sources].sort()).toEqual(offered.sort());
  });

  it("is a place for alerts for each service that alerts can go to", () => {
    const places = PLAN_PRODUCT_IDS.filter((id) => PLAN_MEANING[id].kind === "alert");
    const channels = new Set(
      CHANNEL_META.flatMap(({ type, platform }) => {
        if (type === ChannelType.Webhook) return "webhook";
        if (type === ChannelType.ResendEmail) return "email";
        return platform ?? [];
      })
    );

    expect([...places].sort()).toEqual([...channels].sort());
  });

  it("is nothing in setup for the ids that a guide leaves out of a link when they are alone", () => {
    const later = PLAN_PRODUCT_IDS.filter((id) => PLAN_MEANING[id].kind === "later");

    expect([...PLAN_IDS_WITHOUT_STEP].sort()).toEqual([...later].sort());
  });

  it("gives a plan a step exactly when setup marks something of it", () => {
    for (const [index, one] of PLAN_PRODUCT_IDS.entries()) {
      for (const other of PLAN_PRODUCT_IDS.slice(index)) {
        for (const stage of ["core", "hub"] as const) {
          const ids = [...new Set([one, other])];
          const { marked, covered } = planParts(ids, { stage, connected: new Set() });
          if (covered.length > 0) continue;
          expect(planHasStep(ids, stage === "hub"), `${ids} ${stage}`).toBe(marked.length > 0);
        }
      }
    }
  });

  it("has a name of its own for each product", () => {
    const names = PLAN_PRODUCT_IDS.map(planProductName);

    for (const name of names) expect(name).toBeTruthy();
    expect(new Set(names).size).toBe(names.length);
  });
});
