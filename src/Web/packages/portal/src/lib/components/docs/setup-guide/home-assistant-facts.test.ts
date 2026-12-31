import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { HOME_ASSISTANT } from "@nocturne/app/constants/home-assistant";

const file = (path: string) =>
  readFileSync(new URL(`../../../../../../../../../${path}`, import.meta.url), "utf8");

describe("Home Assistant", () => {
  it("is the same in the skill for agents", () => {
    const row = file("skills/nocturne-connect-data/SKILL.md")
      .split("\n")
      .find((line) => line.startsWith("| Home Assistant |"))!;

    expect(row).toContain(`\`${HOME_ASSISTANT.repository}\``);
    const [marketplace, hacs] = row
      .split(`From version ${HOME_ASSISTANT.marketplaceFrom}: `)[1]
      .split(`Up to version ${HOME_ASSISTANT.hacsUntil}: in HACS, `);
    for (const name of Object.values(HOME_ASSISTANT.marketplace)) {
      expect(marketplace).toContain(`"${name}"`);
    }
    expect(marketplace).toContain("needs a connected GitHub account");
    expect(marketplace).not.toContain("restart");
    expect(hacs).toContain(`"${HOME_ASSISTANT.hacs.add}"`);
    expect(hacs).toContain("restart Home Assistant");
    expect(row.match(/\d{4}\.\d+/g)).toEqual([
      HOME_ASSISTANT.marketplaceFrom,
      HOME_ASSISTANT.hacsUntil,
    ]);
  });

  it("has no way to install it in the name of the connector, because that depends on the version", () => {
    const connector = file(
      "src/Connectors/Nocturne.Connectors.HomeAssistant/Configurations/HomeAssistantConnectorConfiguration.cs"
    );
    expect(connector).toContain("Nocturne integration for Home Assistant");
    expect(connector).not.toMatch(/HACS|Marketplace/);
  });
});
