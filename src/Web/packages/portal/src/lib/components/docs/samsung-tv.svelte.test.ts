import { render } from "svelte/server";
import { expect, it } from "vitest";
import Page from "../../../content/docs/samsung-tv.svx";

it("has the steps of every system in the prerendered page, and no choice that needs JavaScript", () => {
  const { body } = render(Page);
  for (const command of ["Read-Host", "read -rs password", "sdb.exe", "tools/sdb"]) {
    expect(body).toContain(command);
  }
  for (const system of ["Windows 10 and later", "macOS 11.4", "Ubuntu 20.04"]) {
    expect(body).toContain(system);
  }
  expect(body).toContain("This page has the steps for Windows, Mac and Linux.");
  expect(body).not.toContain('role="radio"');
});
