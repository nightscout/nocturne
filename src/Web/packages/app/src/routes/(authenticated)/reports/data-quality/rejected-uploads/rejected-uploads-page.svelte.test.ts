import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/rejectedUploads.generated.remote.js", () => ({
  getRejectedUploads: () =>
    remoteQuery(() => ({
      data: [
        { id: "1", recordType: "treatment", reason: "Too long", payload: '{"notes":"hi"}' },
        { id: "2", recordType: "profile", reason: "The units is too long", payload: "{}" },
      ],
      pagination: { total: 2 },
    })),
  clearRejectedUploads: remoteCommand(() => ({})),
}));

import RejectedUploadsPage from "./+page.svelte";

describe("rejected uploads page", () => {
  it("opens the copy of a treatment and shows only the cause of another record", async () => {
    await render(RejectedUploadsPage, {});

    const treatment = page.getByRole("row", { name: /Too long/ });
    await treatment.getByText("treatment", { exact: true }).click();
    await expect.element(treatment.getByText('"notes": "hi"')).toBeVisible();

    const profile = page.getByRole("row", { name: /The units is too long/ });
    await expect.element(profile).toBeVisible();
    await expect.element(profile.getByText("{}")).not.toBeInTheDocument();
  });
});
