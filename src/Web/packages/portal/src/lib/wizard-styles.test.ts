import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

const read = (path: string) => readFileSync(new URL(path, import.meta.url), "utf8");
const wizard = "@nocturne/app/src/lib/components/wizard/";

describe("the styles of the site", () => {
  // Tailwind does not read a package by itself, and a class that it does not find has no style.
  it("have the classes of the setup wizard's card and of each component in it", () => {
    const card = read("../../../app/src/lib/components/wizard/ChoiceCard.svelte");
    const parts = [...card.matchAll(/from "\.\/(\w+\.svelte)"/g)].map(([, name]) => name);
    expect(parts).toContain("ChoiceWash.svelte");
    for (const name of ["ChoiceCard.svelte", ...parts]) {
      expect(read("../app.css")).toContain(`@source "../node_modules/${wizard}${name}";`);
    }
  });
});
