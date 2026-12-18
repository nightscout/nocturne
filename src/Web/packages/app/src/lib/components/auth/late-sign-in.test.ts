import { describe, it, expect, vi, beforeEach } from "vitest";

const invalidate = vi.hoisted(() => vi.fn(async (_key: string) => {}));
const goto = vi.hoisted(() => vi.fn(async () => {}));
const invalidateAll = vi.hoisted(() => vi.fn(async () => {}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  invalidate,
  goto,
  invalidateAll,
}));

import { lateSignIn } from "./late-sign-in.svelte";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";

describe("lateSignIn", () => {
  beforeEach(() => {
    invalidate.mockClear();
    goto.mockClear();
    invalidateAll.mockClear();
  });

  it("holds nothing before a late sign-in", () => {
    expect(lateSignIn.recoveryCodes).toEqual([]);
    expect(lateSignIn.recoveryEnrolment).toBeNull();
    expect(lateSignIn.waiting).toBe(false);
  });

  it("refreshes only the shell's data and starts no navigation", async () => {
    await lateSignIn.land([]);

    expect(invalidate).toHaveBeenCalledExactlyOnceWith(SHELL_DATA_KEY);
    expect(invalidateAll).not.toHaveBeenCalled();
    expect(goto).not.toHaveBeenCalled();
    expect(lateSignIn.recoveryCodes).toEqual([]);
  });

  it("keeps first recovery codes until the person saves them", async () => {
    await lateSignIn.land(["AAAAA-BBBBB"]);
    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB"]);

    lateSignIn.dismiss();
    expect(lateSignIn.recoveryCodes).toEqual([]);
  });

  it("does not drop unsaved codes when a later sign-in issues none", async () => {
    await lateSignIn.land(["AAAAA-BBBBB"]);
    await lateSignIn.land([]);

    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB"]);
    lateSignIn.dismiss();
  });

  it("shows a second set of codes only after the first is saved", async () => {
    await lateSignIn.land(["AAAAA-BBBBB"]);
    await lateSignIn.land(["CCCCC-DDDDD"]);
    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB"]);

    lateSignIn.dismiss();
    expect(lateSignIn.recoveryCodes).toEqual(["CCCCC-DDDDD"]);
    expect(lateSignIn.waiting).toBe(true);

    lateSignIn.dismiss();
    expect(lateSignIn.recoveryCodes).toEqual([]);
    expect(lateSignIn.waiting).toBe(false);
  });

  it("waits with a recovery session's enrolment address until it is dismissed, refreshing nothing", () => {
    lateSignIn.holdRecoveryEnrolment("/auth/recovery/passkey?username=alex");

    expect(lateSignIn.recoveryEnrolment).toBe("/auth/recovery/passkey?username=alex");
    expect(lateSignIn.waiting).toBe(true);
    expect(invalidate).not.toHaveBeenCalled();
    expect(goto).not.toHaveBeenCalled();

    lateSignIn.dismissRecoveryEnrolment();
    expect(lateSignIn.recoveryEnrolment).toBeNull();
    expect(lateSignIn.waiting).toBe(false);
  });
});
