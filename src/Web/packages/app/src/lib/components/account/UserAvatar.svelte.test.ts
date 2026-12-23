import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  artworkLoaded,
  releaseWatercolour,
  resetWatercolour,
} from "#lib/test-stubs/watercolour-deferral.svelte.js";
import UserAvatar, { initialsOf } from "./UserAvatar.svelte";

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

describe("initialsOf", () => {
  it("takes the first letter of the first two words", () => {
    expect(initialsOf("alex carer smith")).toBe("AC");
  });

  it("tolerates repeated spaces", () => {
    expect(initialsOf("  Sam   Lee ")).toBe("SL");
  });

  it("falls back to a question mark when there is no name", () => {
    expect(initialsOf(undefined)).toBe("?");
    expect(initialsOf("   ")).toBe("?");
  });
});

describe("UserAvatar", () => {
  beforeEach(releaseWatercolour);

  it("draws only the initials until the first-interaction window is over", async () => {
    resetWatercolour();
    const { container } = await render(UserAvatar, { props: { name: "Sam Lee" } });

    await expect.element(page.getByText("SL")).toBeVisible();
    // Settles an import that was asked for too early.
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(container.querySelector("canvas")).toBeNull();

    releaseWatercolour();
    await artworkLoaded();

    await vi.waitFor(() =>
      expect(container.querySelector("[data-slot='avatar-fallback'] canvas")).not.toBeNull()
    );
  });

  it("draws the initials over a wash when there is no picture", async () => {
    const { container } = await render(UserAvatar, { props: { name: "Sam Lee" } });

    await expect.element(page.getByText("SL")).toBeVisible();
    await vi.waitFor(() =>
      expect(container.querySelector("[data-slot='avatar-fallback'] canvas")).not.toBeNull()
    );
  });
  it("paints no wash behind a picture that loaded", async () => {
    const pixel =
      "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
    const { container } = await render(UserAvatar, { props: { name: "Sam Lee", src: pixel } });

    await expect.element(page.getByRole("img")).toBeInTheDocument();
    expect(container.querySelector("canvas")).toBeNull();
  });

  it("falls back to the wash when the picture fails to load", async () => {
    const { container } = await render(UserAvatar, {
      props: { name: "Sam Lee", src: "data:image/png;base64,AAAA" },
    });

    await expect.element(page.getByText("SL")).toBeVisible();
    await vi.waitFor(() =>
      expect(container.querySelector("[data-slot='avatar-fallback'] canvas")).not.toBeNull()
    );
  });
});
