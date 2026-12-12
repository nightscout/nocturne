import { describe, expect, it, vi } from "vitest";
import { isRedirect } from "@sveltejs/kit";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
import { load } from "./+layout.server";

type LoadEvent = Parameters<typeof load>[0];

function run(isPlatformAdmin: boolean) {
  const depends = vi.fn();
  const result = load({ locals: { isPlatformAdmin }, depends } as unknown as LoadEvent);
  return { depends, result };
}

describe("administration layout load", () => {
  it("sends a person who is not a platform admin to settings", async () => {
    const { result } = run(false);

    const thrown = await Promise.resolve(result).catch((err: unknown) => err);

    expect(isRedirect(thrown)).toBe(true);
    expect(thrown).toMatchObject({ status: 303, location: "/settings" });
  });

  it("runs again when the shell data is refreshed", async () => {
    const { depends, result } = run(true);

    await result;

    expect(depends).toHaveBeenCalledExactlyOnceWith(SHELL_DATA_KEY);
  });

  it("registers the dependency before it redirects", async () => {
    const { depends, result } = run(false);

    await Promise.resolve(result).catch(() => {});

    expect(depends).toHaveBeenCalledWith(SHELL_DATA_KEY);
  });
});
