import { beforeEach, describe, expect, it, vi } from "vitest";

let event: { locals: { isAuthenticated: boolean; user: unknown } };

vi.mock("$app/server", async () =>
  (await import("#lib/test-utils/app-server-stub.js")).appServerStub(() => event)
);

const generatedUpdate = vi.fn();
vi.mock("#lib/api/generated/userPreferences.generated.remote.js", () => ({
  updatePreferences: (...args: unknown[]) => generatedUpdate(...args),
}));

const { updateLanguagePreference, updateDisplayPreferences } =
  await import("./user-preferences.remote");

const stored = { preferredLanguage: "fr" };

beforeEach(() => {
  vi.spyOn(console, "error").mockImplementation(() => {});
  generatedUpdate.mockReset().mockResolvedValue(stored);
  event = { locals: { isAuthenticated: true, user: { id: "u1" } } };
});

describe.each([
  [
    "the language preference",
    () => updateLanguagePreference({ preferredLanguage: "fr" }),
    { preferredLanguage: "fr" },
  ],
  [
    "the display preferences",
    () => updateDisplayPreferences({ timeFormat: "24" }),
    { preferences: { timeFormat: "24" } },
  ],
])("saving %s", (_name, save, payload) => {
  it("sends the payload through the generated command and returns its answer", async () => {
    await expect(save()).resolves.toBe(stored);

    expect(generatedUpdate).toHaveBeenCalledExactlyOnceWith(payload);
  });

  it.each([
    ["a signed-out caller", { isAuthenticated: false, user: { id: "u1" } }],
    ["a caller with no user", { isAuthenticated: true, user: undefined }],
  ])("answers null for %s without calling the API", async (_who, locals) => {
    event = { locals };

    await expect(save()).resolves.toBeNull();

    expect(generatedUpdate).not.toHaveBeenCalled();
  });

  it("answers null when the generated command fails", async () => {
    generatedUpdate.mockRejectedValue(Object.assign(new Error("Unauthorized"), { status: 401 }));

    await expect(save()).resolves.toBeNull();
  });
});
