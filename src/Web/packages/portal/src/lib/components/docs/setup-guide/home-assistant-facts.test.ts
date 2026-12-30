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
    expect(row).toContain(
      `From version ${HOME_ASSISTANT.marketplaceFrom}, add the repository in the Marketplace`
    );
    expect(row).toContain(`Up to version ${HOME_ASSISTANT.hacsUntil}, add it in HACS`);
    expect(row).toContain("The way through the Marketplace is not confirmed");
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
