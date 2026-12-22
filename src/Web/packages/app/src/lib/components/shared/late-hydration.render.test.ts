import { describe, expect, it } from "vitest";
import type { Component } from "svelte";
import { render } from "svelte/server";
import { Window } from "happy-dom";
import { stillMarkup } from "#lib/server/still-markup.js";
import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
import LateHydration from "./LateHydration.svelte";
import StandIn from "./LateHydrationStandIn.test-stub.svelte";
import { LATE_HYDRATION_SERVER_HTML } from "./late-hydration-server-html";

const props = { percentages: { target: 70, high: 30 }, orientation: "vertical", showLabels: true };

describe("LateHydration on the server", () => {
  it("draws the component", async () => {
    const { body } = await render(LateHydration, { props: { component: TIRStackedChart, props } });

    const labels = (html: string) => {
      const document = new Window().document;
      document.body.innerHTML = html;
      return document.body.textContent?.replace(/\s+/g, " ").trim();
    };
    const direct = await render(TIRStackedChart, { props: { ...props, orientation: "vertical" } });
    expect(labels(body)).toContain("70");
    expect(labels(body)).toBe(labels(direct.body));
  });

  it("renders what the browser test hydrates", async () => {
    const { body } = await render(LateHydration, {
      props: { component: StandIn as Component<object>, props: { text: "drawn" } },
    });
    expect(body).toBe(LATE_HYDRATION_SERVER_HTML);
  });

  it("leaves no comment in the still markup, since an empty one would end its block early", () => {
    const html = stillMarkup(
      TIRStackedChart,
      { ...props, orientation: "vertical" },
      new Map(),
      "s1"
    );
    expect(html).toContain("70");
    expect(html).not.toContain("<!--");
  });
});
