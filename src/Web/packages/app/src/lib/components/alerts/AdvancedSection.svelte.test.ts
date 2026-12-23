import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const { ALERT_SETTING_OPTIONS } = await import("#lib/test-stubs/alert-setting-options.js");
  return { getSettingOptions: () => remoteQuery(() => ALERT_SETTING_OPTIONS) };
});

import AdvancedSection from "./AdvancedSection.svelte";
import { parseRule } from "./types";

const show = (canEdit: boolean) =>
  render(AdvancedSection, { editor: { ...parseRule(null), onUnknown: "met" }, canEdit });

const caution = () => page.getByTestId("alert-on-unknown-caution");

describe("AdvancedSection, the caution for a choice that is not the default", () => {
  it("tells a reader who can change the rule to set a bound", async () => {
    await show(true);

    await page.getByRole("button", { name: "Advanced" }).click();

    await expect.element(caution()).toMatchTextContent("set a bound for this rule");
  });

  it("tells a reader who cannot change the rule only what can go wrong", async () => {
    await show(false);

    await expect.element(caution()).toMatchTextContent("this choice can give a wrong result");
    await expect.element(caution()).not.toMatchTextContent("set a bound");
  });
});
