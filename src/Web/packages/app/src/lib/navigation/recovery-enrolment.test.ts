import { describe, it, expect } from "vitest";
import { recoveryEnrolmentAddress } from "./recovery-enrolment";

describe("recoveryEnrolmentAddress", () => {
  it("names the account on the enrolment page, encoded", () => {
    expect(recoveryEnrolmentAddress("alex")).toBe(
      "/auth/recovery/passkey?username=alex"
    );
    expect(recoveryEnrolmentAddress("a&b c")).toBe(
      "/auth/recovery/passkey?username=a%26b+c"
    );
  });
});
