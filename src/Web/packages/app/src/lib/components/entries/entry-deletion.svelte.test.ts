import { beforeEach, describe, expect, it, vi } from "vitest";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";

type ToastOptions = { action: { label: string; onClick: () => Promise<void> } };
const toasts = vi.hoisted(() => ({
  said: vi.fn((_message: string, _options: ToastOptions) => {}),
  error: vi.fn((_message: string, _options?: ToastOptions) => {}),
  success: vi.fn(),
  info: vi.fn(),
}));
vi.mock("svelte-sonner", () => ({
  toast: Object.assign(toasts.said, {
    success: toasts.success,
    error: toasts.error,
    info: toasts.info,
  }),
}));

const refreshAll = vi.hoisted(() => vi.fn(async () => {}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  refreshAll,
}));

const restored = vi.hoisted(() =>
  vi.fn(
    async (
      _module: string,
      _ids: string[]
    ): Promise<{ conflicts?: string[]; hidden?: string[] }> => ({})
  )
);
const remote = vi.hoisted(() => (module: string) => ({
  remove: () => Promise.resolve(),
  bulkRestore: (ids: string[]) => restored(module, ids),
}));
vi.mock("#lib/api/generated/bolus.generated.remote.js", () => remote("bolus"));
vi.mock("#lib/api/generated/carbIntakes.generated.remote.js", () => remote("carbIntakes"));
vi.mock("#lib/api/generated/bgChecks.generated.remote.js", () => remote("bgChecks"));
vi.mock("#lib/api/generated/notes.generated.remote.js", () => remote("notes"));
vi.mock("#lib/api/generated/deviceEvents.generated.remote.js", () => remote("deviceEvents"));
vi.mock("#lib/api/generated/basalInjections.generated.remote.js", () => remote("basalInjections"));
vi.mock("#lib/api/generated/tempBasals.generated.remote.js", () => remote("tempBasals"));
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  bulkRestoreStateSpans: (ids: string[]) => restored("stateSpans", ids),
}));

import { offerUndo, type LoggedRecord, type RestorableKind } from "./entry-deletion.svelte";

const noteTreatmentWrite = vi.fn();
const store = { noteTreatmentWrite } as unknown as RealtimeStore;

function offer(records: LoggedRecord[]) {
  offerUndo(records, store);
  const [message, { action }] = toasts.said.mock.calls[0];
  return { message, undo: action.onClick };
}

describe("the Undo of a delete", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    restored.mockReset().mockResolvedValue({});
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  it.each<[RestorableKind, string, string]>([
    ["bolus", "bolus", "a bolus"],
    ["carbs", "carbIntakes", "a carb entry"],
    ["bgCheck", "bgChecks", "a BG check"],
    ["note", "notes", "a note"],
    ["deviceEvent", "deviceEvents", "a device event"],
    ["basalInjection", "basalInjections", "a long-acting injection"],
    ["override", "stateSpans", "an override"],
    ["tempBasal", "tempBasals", "a temp basal"],
    ["temporaryTarget", "stateSpans", "a temporary target"],
  ])("names a record of kind %s and restores it through %s", async (kind, module, name) => {
    const { message, undo } = offer([{ kind, id: "x-1" }]);
    expect(message).toBe(`Deleted ${name}`);
    expect(restored).not.toHaveBeenCalled();

    await undo();

    expect(restored.mock.calls).toEqual([[module, ["x-1"]]]);
    expect(toasts.success).toHaveBeenCalledWith("Entry restored");
    expect(noteTreatmentWrite).toHaveBeenCalledOnce();
    expect(refreshAll).toHaveBeenCalledOnce();
  });

  it("restores many records with one call for each kind, and counts them", async () => {
    const boluses = Array.from({ length: 6 }, (_, i) => ({ kind: "bolus" as const, id: `b-${i}` }));
    const { message, undo } = offer([...boluses, { kind: "carbs", id: "c-1", amount: 45 }]);
    expect(message).toBe("Deleted 7 entries");

    await undo();

    expect(restored.mock.calls).toEqual([
      ["bolus", boluses.map((b) => b.id)],
      ["carbIntakes", ["c-1"]],
    ]);
    expect(toasts.success).toHaveBeenCalledWith("7 entries restored");
  });

  it("counts records that their names do not tell apart", () => {
    const { message } = offer([
      { kind: "note", id: "n-1" },
      { kind: "note", id: "n-2" },
    ]);

    expect(message).toBe("Deleted 2 entries");
  });

  it("names the record that a newer one replaced, and still shows the ones it restored", async () => {
    restored.mockResolvedValueOnce({ conflicts: ["b-2"] });
    const { undo } = offer([
      { kind: "bolus", id: "b-1", amount: 4 },
      { kind: "bolus", id: "b-2", amount: 5 },
    ]);

    await undo();

    expect(toasts.error.mock.calls).toEqual([
      ["Nocturne did not restore 5 U, because newer records exist."],
    ]);
    expect(toasts.success).not.toHaveBeenCalled();
    expect(refreshAll).toHaveBeenCalledOnce();
  });

  it("says that a copy already shows in place of a restored record, and counts only the others", async () => {
    restored.mockResolvedValueOnce({ conflicts: [], hidden: ["b-2", "b-3"] });
    const { undo } = offer([
      { kind: "bolus", id: "b-1", amount: 4 },
      { kind: "bolus", id: "b-2", amount: 5 },
      { kind: "bolus", id: "b-3", amount: 6 },
    ]);

    await undo();

    expect(toasts.info.mock.calls).toEqual([
      ["Nocturne restored 5 U and 6 U, but already shows another copy of the same data."],
    ]);
    expect(toasts.success.mock.calls).toEqual([["Entry restored"]]);
    expect(refreshAll).toHaveBeenCalledOnce();
  });

  it("claims no success when another copy already shows in place of the only record", async () => {
    restored.mockResolvedValueOnce({ hidden: ["b-1"] });
    const { undo } = offer([{ kind: "bolus", id: "b-1", amount: 4 }]);

    await undo();

    expect(toasts.info).toHaveBeenCalledOnce();
    expect(toasts.success).not.toHaveBeenCalled();
  });

  it("refreshes nothing when a newer record replaced the only one", async () => {
    restored.mockResolvedValueOnce({ conflicts: ["b-1"] });
    const { undo } = offer([{ kind: "bolus", id: "b-1", amount: 4 }]);

    await undo();

    expect(refreshAll).not.toHaveBeenCalled();
    expect(noteTreatmentWrite).not.toHaveBeenCalled();
  });

  it("offers only the kind that failed again", async () => {
    restored.mockImplementationOnce(() => Promise.reject({ status: 503 }));
    const { undo } = offer([
      { kind: "bolus", id: "b-1", amount: 4 },
      { kind: "carbs", id: "c-1", amount: 45 },
    ]);

    await undo();
    const [message, options] = toasts.error.mock.calls[0];
    expect(message).toBe("Nocturne did not restore 4 U. Try again.");
    await options?.action.onClick();

    expect(restored.mock.calls.slice(2)).toEqual([["bolus", ["b-1"]]]);
    expect(toasts.success).toHaveBeenCalledWith("Entry restored");
  });

  it("refreshes the page when the answer to a restore was lost", async () => {
    restored.mockRejectedValueOnce(new TypeError("Failed to fetch"));
    const { undo } = offer([{ kind: "bolus", id: "b-1", amount: 4 }]);

    await undo();

    expect(refreshAll).toHaveBeenCalledOnce();
  });

  it("asks to try again, in its own words, when a newer record arrived during the call", async () => {
    restored.mockRejectedValueOnce({ status: 409, body: { message: "Bolus key is held" } });
    const { undo } = offer([{ kind: "bolus", id: "b-1", amount: 4 }]);

    await undo();

    expect(toasts.error.mock.calls[0][0]).toBe("Nocturne did not restore 4 U. Try again.");
    expect(refreshAll).not.toHaveBeenCalled();
  });
});
