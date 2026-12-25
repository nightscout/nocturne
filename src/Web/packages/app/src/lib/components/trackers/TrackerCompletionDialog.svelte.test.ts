import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  completeInstance: vi.fn(),
  startInstance: vi.fn(),
}));

import TrackerCompletionDialog from "./TrackerCompletionDialog.svelte";

const open = (instanceName?: string) =>
  render(TrackerCompletionDialog, {
    open: true,
    instanceId: "instance-1",
    definitionId: "definition-1",
    instanceName,
    onClose: vi.fn(),
  });

describe("TrackerCompletionDialog", () => {
  it.each([
    ["CGM Sensor", "Complete CGM Sensor", "Start another CGM Sensor after completion"],
    [undefined, "Complete tracker", "Start another tracker after completion"],
    ["", "Complete tracker", "Start another tracker after completion"],
  ])("words the title and the option for the name %s", async (name, title, option) => {
    await open(name);

    await expect.element(page.getByRole("dialog", { name: title, exact: true })).toBeVisible();
    await expect.element(page.getByRole("checkbox", { name: option, exact: true })).toBeVisible();
  });
});
