import { describe, expect, it } from "vitest";
import { CONNECTORS } from "./connectors";

const namesFor = (term: string) =>
  CONNECTORS.filter((c) => c.aliases?.some((alias) => alias.includes(term))).map((c) => c.name);

describe("the end of mylife Cloud", () => {
  it.each(["CamAPS", "YpsoPump"])("leads a search for %s to Glooko only", (term) => {
    expect(namesFor(term)).toEqual(["Glooko"]);
  });

  it("keeps myLife in the list, with its end", () => {
    expect(CONNECTORS.find((c) => c.name === "myLife")?.note).toBe("ends 2026");
  });
});
