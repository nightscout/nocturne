import { render } from "svelte/server";
import { expect, it } from "vitest";
import Page from "../../../content/docs/samsung-tv.svx";

it("has the steps of every system in the prerendered page, and no choice that needs JavaScript", () => {
  const { body } = render(Page);
  for (const command of ["Read-Host", "read -rs password", "sdb.exe", "tools/sdb"]) {
    expect(body).toContain(command);
  }
  for (const system of ["Windows 11 (64-bit)", "macOS 15 or later", "Ubuntu 22.04 or later"]) {
    expect(body).toContain(system);
  }
  expect(body).toContain("This page has the steps for Windows, Mac and Linux.");
  expect(body).not.toContain('role="radio"');
});
